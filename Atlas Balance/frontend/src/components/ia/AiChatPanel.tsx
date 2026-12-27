import { FormEvent, KeyboardEvent, useCallback, useEffect, useId, useMemo, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import {
  ArrowUp,
  Check,
  ChevronDown,
  Gauge,
  RotateCcw,
  Sparkles,
  Square,
  type LucideIcon,
} from 'lucide-react';
import { CloseIconButton } from '@/components/common/CloseIconButton';
import { EmptyState } from '@/components/common/EmptyState';
import { IconAiFace, type AiFaceState } from '@/components/Icons';
import { AiMessageContent } from '@/components/ia/AiMessageContent';
import { useAuthStore } from '@/stores/authStore';
import { useAiChatStore, type ChatMessage } from '@/stores/aiChatStore';
import type { IaConfigModelo } from '@/types';
import {
  etiquetaCortaNivelPensamiento,
  etiquetaModelo,
  filtrarModelos,
  resolveActiveModel,
  type ThinkingMode,
} from '@/utils/aiModels';
import { etiquetaNivelPensamiento, opcionesNivelPensamiento } from '@/utils/iaConexiones';

interface AiChatPanelProps {
  compact?: boolean;
  onClose?: () => void;
}

// V-02.09 (Fase 10): sugerencias agrupadas por categoria. Cada
// categoria tiene una cabecera y un par de ejemplos que disparan
// el camino local (Fase 4) o el semantico (Fase 2/3) segun el
// texto. La categoria sirve para que el usuario entienda donde
// encaja su pregunta antes de escribirla.
const SUGGESTED_PROMPTS = [
  '¿Cuál fue el último gasto?',
  '¿Cuál es el saldo actual de mis cuentas?',
  '¿Cuánto hemos gastado este trimestre?',
  'Tendencia de gastos del último año',
  '¿Cuáles son las comisiones pendientes?',
  '¿Qué movimientos tienen importe atípico?',
  '¿Qué cobros o pagos tengo esperados?',
  '¿Hay conciliaciones abiertas?',
];
const COMPACT_SUGGESTED_PROMPTS = ['¿Qué cuenta baja del umbral?', 'Resumen de agosto'];
const MAX_PROMPT_LENGTH = 500;
// V-03.04: a partir de este numero de modelos el desplegable muestra un
// buscador (OpenRouter puede publicar varios cientos).
const MODEL_SEARCH_THRESHOLD = 8;

function formatMessageTime(timestamp: number) {
  const date = new Date(timestamp);
  const hours = date.getHours().toString().padStart(2, '0');
  const minutes = date.getMinutes().toString().padStart(2, '0');
  return `${hours}:${minutes}`;
}

function humanizeThinkingMode(value: string | null | undefined) {
  return etiquetaNivelPensamiento(value);
}

interface AiMenuProps {
  value: string;
  options: { value: string; label: string }[];
  onChange: (value: string) => void;
  icon: LucideIcon;
  ariaLabel: string;
  buttonLabel: string;
  disabled?: boolean;
}

function AiMenu({ value, options, onChange, icon: MenuIcon, ariaLabel, buttonLabel, disabled = false }: AiMenuProps) {
  const [open, setOpen] = useState(false);
  const rootRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    if (!open) {
      return undefined;
    }

    const handlePointerDown = (event: PointerEvent) => {
      if (!rootRef.current?.contains(event.target as Node)) {
        setOpen(false);
      }
    };

    document.addEventListener('pointerdown', handlePointerDown);
    return () => {
      document.removeEventListener('pointerdown', handlePointerDown);
    };
  }, [open]);

  return (
    <div
      ref={rootRef}
      className="ai-chat-tool-menu"
      onKeyDown={(event) => {
        // Escape cierra el desplegable y no el chat entero.
        if (event.key === 'Escape' && open) {
          event.preventDefault();
          event.stopPropagation();
          setOpen(false);
        }
      }}
    >
      <button
        type="button"
        className="ai-chat-tool"
        aria-label={ariaLabel}
        aria-haspopup="menu"
        aria-expanded={open}
        disabled={disabled}
        onClick={() => setOpen((current) => !current)}
      >
        <MenuIcon size={14} strokeWidth={1.8} aria-hidden="true" />
        <span>{buttonLabel}</span>
        <ChevronDown size={12} strokeWidth={1.8} aria-hidden="true" />
      </button>
      {open ? (
        <div className="ai-chat-tool-popover" role="menu" aria-label={ariaLabel}>
          {options.map((option) => (
            <button
              key={option.value}
              type="button"
              className="ai-chat-tool-option"
              role="menuitemradio"
              aria-checked={option.value === value}
              onClick={() => {
                onChange(option.value);
                setOpen(false);
              }}
            >
              <span>{option.label}</span>
              {option.value === value ? <Check size={14} strokeWidth={2} aria-hidden="true" /> : null}
            </button>
          ))}
        </div>
      ) : null}
    </div>
  );
}

interface AiModelPickerProps {
  models: IaConfigModelo[];
  value: string;
  label: string;
  onChange: (id: string) => void;
  disabled?: boolean;
}

interface PopoverPosition {
  left: number;
  width: number;
  maxHeight: number;
  top?: number;
  bottom?: number;
}

// V-03.04: desplegable de modelos. Siempre visible en el pie de la caja de
// texto, con scroll y buscador cuando hay muchos. Se pinta en un portal para
// que no quede cortado dentro del chat flotante ni se salga en movil.
function AiModelPicker({ models, value, label, onChange, disabled = false }: AiModelPickerProps) {
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const [activeIndex, setActiveIndex] = useState(0);
  const [position, setPosition] = useState<PopoverPosition | null>(null);
  const buttonRef = useRef<HTMLButtonElement | null>(null);
  const dialogRef = useRef<HTMLDivElement | null>(null);
  const searchRef = useRef<HTMLInputElement | null>(null);
  const listRef = useRef<HTMLDivElement | null>(null);
  const listId = useId();

  const showSearch = models.length > MODEL_SEARCH_THRESHOLD;
  const filtered = useMemo(() => filtrarModelos(models, query), [models, query]);

  const updatePosition = useCallback(() => {
    const button = buttonRef.current;
    if (!button) {
      return;
    }

    const rect = button.getBoundingClientRect();
    const viewportWidth = window.innerWidth;
    const viewportHeight = window.innerHeight;
    const width = Math.min(320, viewportWidth - 16);
    const left = Math.max(8, Math.min(rect.left, viewportWidth - width - 8));
    const spaceAbove = rect.top - 16;
    const spaceBelow = viewportHeight - rect.bottom - 16;
    // El compositor esta abajo del todo: se abre hacia arriba si cabe.
    const placeAbove = spaceAbove > spaceBelow;
    setPosition({
      left,
      width,
      maxHeight: Math.max(160, Math.min(360, placeAbove ? spaceAbove : spaceBelow)),
      ...(placeAbove ? { bottom: viewportHeight - rect.top + 8 } : { top: rect.bottom + 8 }),
    });
  }, []);

  const close = useCallback((restoreFocus: boolean) => {
    setOpen(false);
    setQuery('');
    setActiveIndex(0);
    if (restoreFocus) {
      buttonRef.current?.focus();
    }
  }, []);

  const openMenu = () => {
    if (disabled) {
      return;
    }

    const selectedIndex = models.findIndex((model) => model.id === value);
    setQuery('');
    setActiveIndex(selectedIndex >= 0 ? selectedIndex : 0);
    updatePosition();
    setOpen(true);
  };

  const select = (id: string) => {
    onChange(id);
    close(true);
  };

  useEffect(() => {
    if (!open) {
      return undefined;
    }

    updatePosition();
    const handleViewportChange = (event: Event) => {
      // El scroll de la propia lista no mueve el boton: no hay que recolocar.
      const target = event.target;
      if (target instanceof Node && dialogRef.current?.contains(target)) {
        return;
      }
      updatePosition();
    };
    window.addEventListener('resize', handleViewportChange);
    window.addEventListener('scroll', handleViewportChange, true);
    return () => {
      window.removeEventListener('resize', handleViewportChange);
      window.removeEventListener('scroll', handleViewportChange, true);
    };
  }, [open, updatePosition]);

  useEffect(() => {
    if (!open) {
      return undefined;
    }

    const handlePointerDown = (event: PointerEvent) => {
      const target = event.target as Node;
      if (buttonRef.current?.contains(target) || dialogRef.current?.contains(target)) {
        return;
      }
      close(false);
    };

    document.addEventListener('pointerdown', handlePointerDown);
    return () => {
      document.removeEventListener('pointerdown', handlePointerDown);
    };
  }, [close, open]);

  // Foco automatico al abrir: al buscador si existe; si no, a la lista.
  useEffect(() => {
    if (!open) {
      return;
    }

    if (showSearch) {
      searchRef.current?.focus();
    } else {
      listRef.current?.focus();
    }
  }, [open, showSearch]);

  useEffect(() => {
    setActiveIndex((current) => (filtered.length === 0 ? -1 : Math.min(current, filtered.length - 1)));
  }, [filtered.length]);

  useEffect(() => {
    if (!open || activeIndex < 0) {
      return;
    }

    listRef.current
      ?.querySelector<HTMLElement>(`[data-index="${activeIndex}"]`)
      ?.scrollIntoView({ block: 'nearest' });
  }, [activeIndex, filtered, open]);

  const handleKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      close(true);
      return;
    }

    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      if (filtered.length === 0) {
        return;
      }
      setActiveIndex((current) => {
        const next = current + (event.key === 'ArrowDown' ? 1 : -1);
        if (next < 0) {
          return filtered.length - 1;
        }
        return next >= filtered.length ? 0 : next;
      });
      return;
    }

    if (event.key === 'Enter') {
      event.preventDefault();
      const option = filtered[activeIndex];
      if (option) {
        select(option.id);
      }
    }
  };

  const activeOptionId = activeIndex >= 0 ? `${listId}-option-${activeIndex}` : undefined;

  return (
    <>
      <button
        ref={buttonRef}
        type="button"
        className="ai-chat-tool ai-chat-tool--model"
        aria-label="Modelo de IA"
        aria-haspopup="listbox"
        aria-expanded={open}
        title={label}
        disabled={disabled}
        onClick={() => (open ? close(false) : openMenu())}
        onKeyDown={(event) => {
          // Si el foco sigue en el boton, Escape cierra el desplegable y no el chat.
          if (event.key === 'Escape' && open) {
            event.preventDefault();
            event.stopPropagation();
            close(true);
          }
        }}
      >
        <Sparkles size={14} strokeWidth={1.8} aria-hidden="true" />
        <span>{label}</span>
        <ChevronDown size={12} strokeWidth={1.8} aria-hidden="true" />
      </button>
      {open && position
        ? createPortal(
            <div
              ref={dialogRef}
              className="ai-chat-model-popover"
              role="group"
              aria-label="Modelo de IA"
              style={{
                left: position.left,
                width: position.width,
                maxHeight: position.maxHeight,
                top: position.top,
                bottom: position.bottom,
              }}
              onKeyDown={handleKeyDown}
            >
              {showSearch ? (
                <input
                  ref={searchRef}
                  className="ai-chat-model-search"
                  type="text"
                  role="combobox"
                  aria-expanded="true"
                  aria-autocomplete="list"
                  value={query}
                  onChange={(event) => {
                    setQuery(event.target.value);
                    setActiveIndex(0);
                  }}
                  placeholder="Buscar modelo"
                  aria-label="Buscar modelo"
                  aria-controls={listId}
                  aria-activedescendant={activeOptionId}
                  autoComplete="off"
                  spellCheck={false}
                />
              ) : null}
              <div
                ref={listRef}
                id={listId}
                className="ai-chat-model-list"
                role="listbox"
                aria-label="Modelos disponibles"
                tabIndex={showSearch ? undefined : -1}
                aria-activedescendant={showSearch ? undefined : activeOptionId}
              >
                {filtered.length === 0 ? (
                  <p className="ai-chat-model-empty" role="status">
                    Sin resultados
                  </p>
                ) : (
                  filtered.map((modelo, index) => {
                    const nombre = modelo.nombre?.trim() || modelo.id;
                    return (
                      <div
                        key={modelo.id}
                        id={`${listId}-option-${index}`}
                        role="option"
                        aria-selected={modelo.id === value}
                        data-index={index}
                        data-active={index === activeIndex ? 'true' : undefined}
                        className="ai-chat-model-option"
                        onMouseDown={(event) => {
                          event.preventDefault();
                          select(modelo.id);
                        }}
                        onMouseEnter={() => setActiveIndex(index)}
                      >
                        <span className="ai-chat-model-option-name">{etiquetaModelo(modelo)}</span>
                        {modelo.id !== nombre ? <span className="ai-chat-model-option-id">{modelo.id}</span> : null}
                      </div>
                    );
                  })
                )}
              </div>
            </div>,
            document.body,
          )
        : null}
    </>
  );
}

function getUserInitials(name: string | null | undefined) {
  const source = name?.trim() || '';
  if (!source) {
    return 'TÚ';
  }

  const words = source.split(/\s+/).filter(Boolean);
  if (words.length > 1) {
    return `${words[0][0]}${words[words.length - 1][0]}`.toUpperCase();
  }

  return source.slice(0, 2).toUpperCase();
}

export function AiChatPanel({ compact = false, onClose }: AiChatPanelProps) {
  // V-02.09 (Fase 1.6): estado de conversacion (mensajes, modelo seleccionado,
  // errores, loading, config) vive en el store compartido entre el chat
  // flotante y la pagina /ia. Asi ambas instancias ven la misma conversacion
  // y la misma eleccion de modelo. El input (texto a medio escribir) sigue
  // siendo local por instancia: si los dos textareas estan visibles a la vez,
  // cada uno mantiene su propio borrador.
  const messages = useAiChatStore((state) => state.messages);
  const loading = useAiChatStore((state) => state.loading);
  const error = useAiChatStore((state) => state.error);
  const lastFailedPrompt = useAiChatStore((state) => state.lastFailedPrompt);
  const config = useAiChatStore((state) => state.config);
  const ensureConfig = useAiChatStore((state) => state.ensureConfig);
  const thinkingMode = useAiChatStore((state) => state.thinkingMode);
  const setThinkingMode = useAiChatStore((state) => state.setThinkingMode);
  const selectedModel = useAiChatStore((state) => state.selectedModel);
  const setSelectedModel = useAiChatStore((state) => state.setSelectedModel);
  const reset = useAiChatStore((state) => state.reset);
  const usuario = useAuthStore((state) => state.usuario);

  const [input, setInput] = useState('');
  const scrollRef = useRef<HTMLDivElement | null>(null);
  const inputRef = useRef<HTMLTextAreaElement | null>(null);

  const configured = Boolean(config?.configurada);
  const disabledReason = config?.mensaje_estado || 'Falta configurar la IA en Ajustes.';
  const accessBlocked = Boolean(config && (!config.habilitada || !config.usuario_puede_usar));
  const canAsk = configured && !accessBlocked;

  // V-03.04: el modelo se elige aqui, entre todos los que detecta la conexion
  // activa. Sin modelo activo no se puede preguntar.
  const models = useMemo(() => config?.modelos ?? [], [config?.modelos]);
  const activeModel = resolveActiveModel(selectedModel, config?.model, models);
  const activeModelo = models.find((model) => model.id === activeModel);
  const activeModelLabel = activeModelo
    ? activeModelo.nombre?.trim() || activeModelo.id
    : activeModel || 'Elige un modelo';
  const hasModel = Boolean(activeModel);

  // El esfuerzo ofrece "auto" mas los niveles que informa el modelo elegido.
  const thinkingModeOptions = useMemo(() => opcionesNivelPensamiento(activeModelo), [activeModelo]);

  const userInitials = useMemo(
    () => getUserInitials(usuario?.nombre_completo || usuario?.email),
    [usuario?.email, usuario?.nombre_completo],
  );

  useEffect(() => {
    void ensureConfig();
  }, [ensureConfig]);

  useEffect(() => {
    scrollRef.current?.scrollTo({ top: scrollRef.current.scrollHeight });
  }, [messages, loading]);

  useEffect(() => {
    if (canAsk && !loading) {
      inputRef.current?.focus();
    }
  }, [canAsk, loading]);

  useEffect(() => {
    const element = inputRef.current;
    if (!element) {
      return;
    }
    element.style.height = 'auto';
    element.style.height = `${Math.min(element.scrollHeight, 200)}px`;
  }, [input]);

  const canSend = canAsk && !loading && hasModel;

  const handleQuickAsk = (prompt: string) => {
    void useAiChatStore.getState().ask(prompt);
  };

  const submit = (event: FormEvent) => {
    event.preventDefault();
    const prompt = input.trim();
    if (!prompt || !canSend) {
      return;
    }
    setInput('');
    void useAiChatStore.getState().ask(prompt);
  };

  const handleInputKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    if (
      event.key !== 'Enter' ||
      event.shiftKey ||
      event.ctrlKey ||
      event.altKey ||
      event.metaKey ||
      event.nativeEvent.isComposing
    ) {
      return;
    }

    event.preventDefault();
    const prompt = input.trim();
    if (!prompt || !canSend) {
      return;
    }
    setInput('');
    void useAiChatStore.getState().ask(prompt);
  };

  const showReset = messages.length > 0;
  const faceState: AiFaceState = loading ? 'thinking' : input.trim() ? 'listening' : 'idle';
  const suggestedPrompts = compact ? COMPACT_SUGGESTED_PROMPTS : SUGGESTED_PROMPTS;

  return (
    <section
      className={`ai-chat-panel${compact ? ' ai-chat-panel--compact' : ''}`}
      aria-label="Chat IA financiero"
      onKeyDown={(event) => {
        if (event.key === 'Escape' && onClose) {
          event.stopPropagation();
          onClose();
        }
      }}
    >
      <header className="ai-chat-header">
        <div className="ai-chat-heading">
          <span
            className={`ai-chat-face${loading ? ' ai-chat-face--thinking' : ''}`}
            aria-hidden="true"
          >
            <IconAiFace state={faceState} />
          </span>
          <div className="ai-chat-heading-copy">
            <h2>Asistente</h2>
            <p>Solo ve lo que tú puedes ver</p>
          </div>
        </div>
        <div className="ai-chat-header-actions">
          {showReset ? (
            <button
              type="button"
              className="ai-chat-header-button"
              onClick={() => {
                void reset();
              }}
              disabled={loading}
              aria-label="Nueva conversación"
              title="Nueva conversación"
            >
              <RotateCcw size={16} aria-hidden="true" />
            </button>
          ) : null}
          {onClose && !compact ? (
            <CloseIconButton className="ai-chat-header-button" onClick={onClose} ariaLabel="Cerrar chat IA" title="Cerrar" />
          ) : null}
        </div>
      </header>

      {!configured ? (
        <div className="ai-chat-config-warning">
          <strong>IA no disponible</strong>
          <p>{disabledReason}</p>
        </div>
      ) : null}

      {accessBlocked ? (
        <EmptyState
          variant="permission"
          title="IA no disponible para tu usuario."
          subtitle={disabledReason}
        />
      ) : null}

      {canAsk ? (
        <>
          <div ref={scrollRef} className="ai-chat-messages" aria-live="polite">
            {messages.length === 0 ? (
              <div className="ai-chat-empty" aria-label="Preguntas sugeridas">
                {compact ? (
                  <div className="ai-chat-welcome">
                    <span className="ai-chat-message-face" aria-hidden="true">
                      <IconAiFace state="idle" size={36} />
                    </span>
                    <p>Puedo responder sobre saldos, alertas y movimientos de esta cuenta. ¿Qué necesitas revisar?</p>
                  </div>
                ) : null}
                <div className="ai-chat-suggestions">
                  {suggestedPrompts.map((prompt) => (
                    <button type="button" key={prompt} onClick={() => handleQuickAsk(prompt)} disabled={!canSend}>
                      {prompt}
                    </button>
                  ))}
                </div>
              </div>
            ) : (
              messages.map((message, index) =>
                renderMessage(message, index, messages, activeModel, loading, userInitials),
              )
            )}
            {loading ? (
              <div className="ai-chat-message-group ai-chat-message-group--role-start">
                <div className="ai-chat-message-row ai-chat-message-row--assistant" role="status" aria-label="Pensando">
                  <span className="ai-chat-message-face ai-chat-message-face--thinking" aria-hidden="true">
                    <IconAiFace state="thinking" size={36} />
                  </span>
                  <div className="ai-chat-message-column">
                    <article className="ai-chat-message ai-chat-message--assistant ai-chat-message--thinking">
                      <span className="ai-chat-loading-label">Pensando</span>
                    </article>
                  </div>
                </div>
              </div>
            ) : null}
          </div>

          {error ? (
            <div className="ai-chat-error" role="alert">
              <p>{error}</p>
              {lastFailedPrompt ? (
                <button type="button" className="button-secondary" onClick={() => handleQuickAsk(lastFailedPrompt)} disabled={!canSend}>
                  Reintentar última pregunta
                </button>
              ) : null}
            </div>
          ) : null}

          <form className="ai-chat-composer" onSubmit={submit}>
            <div className="ai-chat-composer-box">
              {hasModel ? null : (
                <p className="ai-chat-composer-aviso" role="status">
                  Elige un modelo para empezar.
                </p>
              )}
              <label className="sr-only" htmlFor={compact ? 'ai-chat-floating-question' : 'ai-chat-page-question'}>
                Pregunta para la IA financiera
              </label>
              <textarea
                ref={inputRef}
                id={compact ? 'ai-chat-floating-question' : 'ai-chat-page-question'}
                className="ai-chat-composer-input"
                value={input}
                onChange={(event) => setInput(event.target.value)}
                onKeyDown={handleInputKeyDown}
                placeholder="Pregunta sobre saldos, movimientos o alertas…"
                disabled={!canAsk || loading}
                maxLength={MAX_PROMPT_LENGTH}
                rows={1}
              />
              <div className="ai-chat-composer-footer">
                <div className="ai-chat-composer-footer-left">
                  <AiModelPicker
                    models={models}
                    value={activeModel}
                    label={activeModelLabel}
                    onChange={setSelectedModel}
                    disabled={!canAsk || loading}
                  />
                  {config?.usa_plan_chatgpt ? (
                    <span className="import-muted">Plan de ChatGPT conectado</span>
                  ) : null}
                  <AiMenu
                    value={thinkingMode}
                    options={thinkingModeOptions}
                    onChange={(value) => setThinkingMode(value as ThinkingMode)}
                    icon={Gauge}
                    ariaLabel="Modo de pensamiento"
                    buttonLabel={etiquetaCortaNivelPensamiento(thinkingMode)}
                    disabled={!canAsk || loading}
                  />
                </div>
                <button
                  type="submit"
                  className={`ai-chat-composer-send${loading ? ' ai-chat-composer-send--loading' : ''}`}
                  disabled={!canSend || !input.trim()}
                  aria-label="Enviar pregunta a IA"
                  title="Enviar"
                >
                  {loading ? <Square size={14} fill="currentColor" aria-hidden="true" /> : <ArrowUp size={24} strokeWidth={2.5} aria-hidden="true" />}
                </button>
              </div>
            </div>
            <span className="ai-chat-composer-footnote">Las respuestas citan registros. Verifica antes de operar.</span>
          </form>
        </>
      ) : null}
    </section>
  );
}

function renderMessage(
  message: ChatMessage,
  index: number,
  messages: ChatMessage[],
  activeModel: string,
  loading: boolean,
  userInitials: string,
) {
  const previous = messages[index - 1];
  const next = messages[index + 1];
  const isFirstInRole = !previous || previous.role !== message.role;
  const isLastInRole = !next || next.role !== message.role;

  if (message.role === 'user') {
    return (
      <div
        key={`user-${index}`}
        className={`ai-chat-message-group${isFirstInRole ? ' ai-chat-message-group--role-start' : ''}`}
      >
        <div className="ai-chat-message-row ai-chat-message-row--user">
          <div className="ai-chat-message-column">
            <article className="ai-chat-message ai-chat-message--user">
              <p>{message.content}</p>
            </article>
            {isLastInRole ? <span className="ai-chat-message-meta-time">{formatMessageTime(message.timestamp)}</span> : null}
          </div>
          <span className={`ai-chat-user-avatar${isFirstInRole ? '' : ' ai-chat-avatar--hidden'}`} aria-hidden="true">
            {userInitials}
          </span>
        </div>
      </div>
    );
  }

  if (message.role === 'system') {
    return (
      <div
        key={`system-${index}`}
        className={`ai-chat-message-group${isFirstInRole ? ' ai-chat-message-group--role-start' : ''}`}
      >
        <article className="ai-chat-message ai-chat-message--system">
          <p>{message.content}</p>
        </article>
      </div>
    );
  }

  return (
    <div
      key={`assistant-${index}`}
      className={`ai-chat-message-group${isFirstInRole ? ' ai-chat-message-group--role-start' : ''}`}
    >
      <div className="ai-chat-message-row ai-chat-message-row--assistant">
        <span className={`ai-chat-message-face${isFirstInRole ? '' : ' ai-chat-avatar--hidden'}`} aria-hidden="true">
          {isFirstInRole ? <IconAiFace state="idle" size={36} /> : null}
        </span>
        <div className="ai-chat-message-column">
          <article className="ai-chat-message ai-chat-message--assistant">
            <AiMessageContent content={message.content} />
            {message.meta?.opcionesAclaracion && message.meta.opcionesAclaracion.length > 0 ? (
              <div className="ai-chat-clarification">
                <p className="ai-chat-clarification-question">{message.content}</p>
                <ul>
                  {message.meta.opcionesAclaracion.map((opcion) => (
                    <li key={opcion.valor}>
                      <button
                        type="button"
                        onClick={() => useAiChatStore.getState().ask(opcion.etiqueta)}
                        disabled={loading || !activeModel}
                      >
                        {opcion.etiqueta}
                      </button>
                    </li>
                  ))}
                </ul>
              </div>
            ) : null}
            {message.meta ? (
              <details className="ai-chat-message-meta">
                <summary>Detalles de IA</summary>
                <dl>
                  <div>
                    <dt>Origen</dt>
                    <dd>{message.meta.origen === 'local' ? 'Calculado localmente' : 'Proveedor externo'}</dd>
                  </div>
                  <div>
                    <dt>Movimientos</dt>
                    <dd>{message.meta.movimientosAnalizados}</dd>
                  </div>
                  <div>
                    <dt>Modelo</dt>
                    <dd>{message.meta.model}</dd>
                  </div>
                  {message.meta.periodo ? (
                    <div>
                      <dt>Periodo</dt>
                      <dd>{message.meta.periodo}</dd>
                    </div>
                  ) : null}
                  {message.meta.divisa ? (
                    <div>
                      <dt>Divisa</dt>
                      <dd>{message.meta.divisa}</dd>
                    </div>
                  ) : null}
                  <div>
                    <dt>Tokens</dt>
                    <dd>{message.meta.tokens}</dd>
                  </div>
                  <div>
                    <dt>Coste</dt>
                    <dd>{message.meta.coste}</dd>
                  </div>
                </dl>
                {message.meta.aviso ? <p>{message.meta.aviso}</p> : null}
              </details>
            ) : null}
          </article>
          {isLastInRole ? (
            <p className="ai-chat-message-meta-inline">
              <span>{formatMessageTime(message.timestamp)}</span>
              <span aria-hidden="true">·</span>
              <span className="ai-chat-message-meta-model">
                {message.meta?.model ?? activeModel}
              </span>
              {message.meta?.thinkingModeAplicado && message.meta.thinkingModeAplicado !== 'auto' ? (
                <>
                  <span aria-hidden="true">·</span>
                  <span className="ai-chat-message-meta-thinking">{humanizeThinkingMode(message.meta.thinkingModeAplicado)}</span>
                </>
              ) : null}
            </p>
          ) : null}
        </div>
      </div>
    </div>
  );
}
