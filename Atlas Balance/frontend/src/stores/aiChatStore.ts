import { create } from 'zustand';
import api from '@/services/api';
import { usePaisScopeStore } from '@/stores/paisScopeStore';
import type { IaChatResponse, IaConfig } from '@/types';
import {
  normalizeThinkingMode,
  nivelesAdmitidos,
  resolveActiveModel,
  type ThinkingMode,
} from '@/utils/aiModels';
import { friendlyIaError } from '@/utils/iaErrors';
import { getBrowserStorage, getSessionGeneration, isSessionGenerationCurrent, USER_SCOPED_STORAGE_KEYS } from '@/utils/sessionScope';

// V-02.09 (Fase 1.6): tipos del chat. Antes vivian dentro de AiChatPanel.tsx;
// se mueven al store (y se reexportan desde @/types) para que el store pueda
// importarlos sin acoplamiento circular con el componente.

export interface AssistantClarificationOption {
  etiqueta: string;
  valor: string;
}

export interface AssistantMessageMeta {
  movimientosAnalizados: number;
  model: string;
  tokens: string;
  coste: string;
  aviso: string | null;
  origen?: 'local' | 'proveedor';
  periodo?: string;
  divisa?: string;
  opcionesAclaracion?: AssistantClarificationOption[];
  thinkingModeAplicado?: string | null;
}

export interface ChatMessage {
  role: 'user' | 'assistant' | 'system';
  content: string;
  // V-02.09 (Fase UI): timestamp generado en cliente al añadir el mensaje
  // (ms epoch). Se usa para el divisor "Today" y para el pie "HH:mm · modelo".
  timestamp: number;
  meta?: AssistantMessageMeta;
}

interface AiChatState {
  messages: ChatMessage[];
  loading: boolean;
  error: string | null;
  lastFailedPrompt: string | null;
  config: IaConfig | null;
  configCheckedAt: number | null;
  configLoading: boolean;
  // V-02.09 (Fase UI): modo de pensamiento seleccionado por el usuario. Se
  // persiste entre mensajes pero no se borra con `reset()` (es preferencia).
  thinkingMode: ThinkingMode;
  // V-03.04: modelo elegido por el usuario en la caja del chat entre los
  // modelos detectados de la conexion activa.
  selectedModel: string | null;

  ensureConfig: () => Promise<void>;
  /** Fuerza una recarga de /ia/config (por ejemplo, tras cambiar una conexion). */
  refrescarConfig: () => Promise<void>;
  setThinkingMode: (mode: ThinkingMode) => void;
  setSelectedModel: (model: string) => void;
  ask: (prompt: string) => Promise<void>;
  reset: () => Promise<void>;
  clear: () => void;
}

const CONFIG_TTL_MS = 30 * 1000;
const MAX_PROMPT_LENGTH = 500;

// V-03.04: la eleccion de modelo y esfuerzo se recuerda en este navegador
// entre recargas. Si el almacenamiento esta bloqueado, la preferencia solo
// dura la sesion.
function readStored(key: string): string | null {
  try {
    return getBrowserStorage('localStorage')?.getItem(key) ?? null;
  } catch {
    return null;
  }
}

function writeStored(key: string, value: string | null): void {
  try {
    const storage = getBrowserStorage('localStorage');
    if (!storage) {
      return;
    }
    if (value) {
      storage.setItem(key, value);
    } else {
      storage.removeItem(key);
    }
  } catch {
    // Sin almacenamiento: la preferencia solo dura la sesion.
  }
}

function initialThinkingMode(): ThinkingMode {
  // Sin config todavia no se puede validar contra los niveles del modelo: se
  // valida en cuanto llega /ia/config.
  return ((readStored(USER_SCOPED_STORAGE_KEYS.aiThinkingMode) ?? '').trim() || 'auto') as ThinkingMode;
}

function initialSelectedModel(): string | null {
  return (readStored(USER_SCOPED_STORAGE_KEYS.aiModel) ?? '').trim() || null;
}

function nivelesDelModelo(config: IaConfig | null | undefined, modelId: string): string[] {
  return nivelesAdmitidos(config?.modelos?.find((modelo) => modelo.id === modelId));
}

export const useAiChatStore = create<AiChatState>((set, get) => ({
  messages: [],
  loading: false,
  error: null,
  lastFailedPrompt: null,
  config: null,
  configCheckedAt: null,
  configLoading: false,
  thinkingMode: initialThinkingMode(),
  selectedModel: initialSelectedModel(),

  ensureConfig: async () => {
    const generation = getSessionGeneration();
    const { config, configCheckedAt, configLoading } = get();
    const now = Date.now();
    if (config && configCheckedAt !== null && now - configCheckedAt < CONFIG_TTL_MS) {
      return;
    }
    if (configLoading) {
      return;
    }

    set({ configLoading: true });
    try {
      const { data } = await api.get<IaConfig>('/ia/config');
      if (!isSessionGenerationCurrent(generation)) return;
      const currentThinkingMode = get().thinkingMode;
      // V-03.04: el modelo elegido puede haber dejado de existir (el admin
      // cambio de conexion o la conexion ya no lo detecta). resolveActiveModel
      // cae al modelo inicial de la configuracion sin perder la preferencia.
      const activeModel = resolveActiveModel(get().selectedModel, data.model, data.modelos);
      set({
        config: data,
        configCheckedAt: now,
        configLoading: false,
        // Si el nivel de pensamiento actual no lo admite el modelo activo,
        // vuelve a "auto" para no enviar un valor que el backend rechazaria.
        thinkingMode: normalizeThinkingMode(currentThinkingMode, nivelesDelModelo(data, activeModel)),
        messages: data.configurada
          ? get().messages
          : [
              {
                role: 'system',
                content: data.mensaje_estado || 'Falta configurar la IA en Ajustes.',
                timestamp: Date.now(),
              },
            ],
      });
    } catch (err) {
      if (!isSessionGenerationCurrent(generation)) return;
      const friendly = friendlyIaError(err, 'No se pudo cargar la configuración de IA.');
      set({
        configLoading: false,
        error: friendly.texto,
      });
    }
  },

  refrescarConfig: async () => {
    set({ configCheckedAt: null });
    await get().ensureConfig();
  },

  setThinkingMode: (mode) => {
    writeStored(USER_SCOPED_STORAGE_KEYS.aiThinkingMode, mode);
    set({ thinkingMode: mode });
  },

  setSelectedModel: (model) => {
    writeStored(USER_SCOPED_STORAGE_KEYS.aiModel, model);
    // Al cambiar de modelo, si el nivel actual no lo admite, pasa a "auto".
    const nextThinkingMode = normalizeThinkingMode(get().thinkingMode, nivelesDelModelo(get().config, model));
    writeStored(USER_SCOPED_STORAGE_KEYS.aiThinkingMode, nextThinkingMode);
    set({ selectedModel: model, thinkingMode: nextThinkingMode });
  },

  ask: async (rawPrompt) => {
    const generation = getSessionGeneration();
    const prompt = rawPrompt.trim();
    if (!prompt || get().loading) {
      return;
    }

    const { config } = get();
    const configured = Boolean(config?.configurada);
    const accessBlocked = Boolean(config && (!config.habilitada || !config.usuario_puede_usar));
    const canAsk = configured && !accessBlocked;

    if (!canAsk) {
      set({
        error: config?.mensaje_estado || 'Falta configurar la IA en Ajustes.',
      });
      return;
    }

    if (prompt.length > MAX_PROMPT_LENGTH) {
      set({ error: `La pregunta no puede superar ${MAX_PROMPT_LENGTH} caracteres.` });
      return;
    }

    const { selectedModel, config: cfg } = get();
    const activeModel = resolveActiveModel(selectedModel, cfg?.model, cfg?.modelos);
    if (!activeModel) {
      set({ error: 'Elige un modelo para empezar.' });
      return;
    }

    const thinkingMode = normalizeThinkingMode(get().thinkingMode, nivelesDelModelo(cfg, activeModel));
    const selectedPaisId = usePaisScopeStore.getState().selectedPaisId;
    const askedAt = Date.now();

    set({
      error: null,
      lastFailedPrompt: null,
      loading: true,
      messages: [...get().messages, { role: 'user', content: prompt, timestamp: askedAt }],
    });

    try {
      const { data } = await api.post<IaChatResponse>('/ia/chat', {
        pregunta: prompt,
        model: activeModel,
        pais_id: selectedPaisId || undefined,
        thinking_mode: thinkingMode,
      }, {
        // V-03.04: el servidor espera hasta 120 s en /ia/chat (el proveedor
        // externo puede tardar con modelos grandes). El default de axios es
        // 15s y cancelaba la consulta antes de recibir respuesta: la /ia/chat
        // es la unica ruta con esta ventana amplia; el resto mantiene el
        // timeout defensivo de 15s.
        timeout: 130_000,
      });
      if (!isSessionGenerationCurrent(generation)) return;
      set({
        messages: [
          ...get().messages,
          {
            role: 'assistant',
            content: data.respuesta,
            timestamp: Date.now(),
            meta: {
              movimientosAnalizados: data.movimientos_analizados,
              model: data.model,
              tokens: `${data.tokens_entrada_estimados}/${data.tokens_salida_estimados}`,
              coste: `${data.coste_estimado_eur.toFixed(6)} EUR`,
              aviso: data.aviso,
              origen: data.origen,
              opcionesAclaracion: data.opciones_aclaracion ?? undefined,
              thinkingModeAplicado: data.thinking_mode_aplicado ?? null,
            },
          },
        ],
        loading: false,
      });
    } catch (err) {
      if (!isSessionGenerationCurrent(generation)) return;
      // V-02.09 (Fase 10): el backend lanza excepciones con tipos
      // especificos (IaAccessDeniedException, IaOutOfScopeException,
      // IaLimitExceededException, IaConfigurationException,
      // IaProviderException). El helper las mapea a mensajes
      // amigables para el usuario final en vez de mostrar el texto
      // crudo del backend.
      const friendly = friendlyIaError(err, 'La IA no pudo responder con los datos actuales.');
      set({
        error: friendly.texto,
        lastFailedPrompt: prompt,
        loading: false,
      });
      // El admin pudo cambiar la conexion con el chat abierto: se recargan los
      // modelos para que el selector no siga ofreciendo los anteriores.
      void get().refrescarConfig();
    }
  },

  reset: async () => {
    const generation = getSessionGeneration();
    // Invalida el ConversationContext estructurado del backend para que la
    // siguiente pregunta arranque limpia en el servidor (memoria de intencion).
    // Si el endpoint falla, limpiamos la UI igualmente: el siguiente mensaje
    // creara un nuevo contexto implicitamente al no encontrar nada en cache.
    // NO tocamos thinkingMode ni selectedModel: son preferencias del usuario y
    // deben sobrevivir a un "Nueva conversacion".
    try {
      await api.post('/ia/conversacion/nueva');
    } catch {
      // No bloqueamos el reset de UI por un error de red aqui.
    }
    if (!isSessionGenerationCurrent(generation)) return;
    set({
      messages: [],
      error: null,
      lastFailedPrompt: null,
    });
  },

  clear: () => {
    // Cierre de sesion: lo recordado tambien se borra para que el siguiente
    // usuario del mismo navegador no herede la eleccion.
    writeStored(USER_SCOPED_STORAGE_KEYS.aiModel, null);
    writeStored(USER_SCOPED_STORAGE_KEYS.aiThinkingMode, null);
    set({
      messages: [],
      loading: false,
      error: null,
      lastFailedPrompt: null,
      config: null,
      configCheckedAt: null,
      configLoading: false,
      thinkingMode: 'auto',
      selectedModel: null,
    });
  },
}));
