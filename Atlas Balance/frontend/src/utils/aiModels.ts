// V-03.04: logica pura de la eleccion de modelo y esfuerzo del chat. La
// configuracion de IA es general (una sola conexion activa) y el backend
// publica en /ia/config los modelos detectados de esa conexion con sus niveles
// de pensamiento. Aqui solo se resuelve, se filtra y se normaliza: no se
// inventa ningun modelo ni ningun nivel.
//
// Sin imports del alias "@/" a proposito: los tests unitarios se cargan con
// node --test y no resuelven los alias de Vite.

import type { IaConfigModelo } from '../types/index.js';

// Niveles canonicos que puede publicar el backend. La lista real llega siempre
// del servidor: este tipo solo documenta los valores conocidos.
export type ThinkingMode = 'auto' | 'off' | 'minimal' | 'low' | 'medium' | 'high' | 'xhigh' | 'max' | 'on';

// Etiquetas cortas del boton de esfuerzo en la caja del chat.
const NIVEL_CORTO_LABELS: Record<string, string> = {
  auto: 'Auto',
  off: 'Desactivado',
  minimal: 'Mínimo',
  low: 'Bajo',
  medium: 'Medio',
  high: 'Alto',
  xhigh: 'Muy alto',
  max: 'Máximo',
  on: 'Activado',
};

export function etiquetaCortaNivelPensamiento(value: string | null | undefined): string {
  const trimmed = (value ?? '').trim();
  if (!trimmed) {
    return NIVEL_CORTO_LABELS.auto;
  }

  return NIVEL_CORTO_LABELS[trimmed] ?? trimmed;
}

// Modelo efectivo del chat: el elegido por el usuario si sigue en la lista; si
// no, el modelo inicial que publica la configuracion; si no, el unico modelo
// de la lista; si no, ninguno (cadena vacia, sin poder preguntar).
export function resolveActiveModel(
  selectedModel: string | null | undefined,
  configuredModel: string | null | undefined,
  models: ReadonlyArray<{ id: string }> | null | undefined,
): string {
  const list = models ?? [];
  const chosen = (selectedModel ?? '').trim();
  if (chosen && list.some((model) => model.id === chosen)) {
    return chosen;
  }

  const configured = (configuredModel ?? '').trim();
  if (configured) {
    return configured;
  }

  return list.length === 1 ? list[0].id : '';
}

// Niveles que admite un modelo: "auto" siempre el primero y, detras, los que
// informa la conexion (sin repetir "auto").
export function nivelesAdmitidos(
  modelo: { niveles_pensamiento?: string[] | null } | null | undefined,
): string[] {
  const niveles = modelo?.niveles_pensamiento ?? [];
  const valores = ['auto', ...niveles.filter((nivel) => nivel && nivel !== 'auto')];
  return [...new Set(valores)];
}

// Normaliza el nivel de pensamiento contra los niveles del modelo elegido: si
// el nivel actual no lo admite, vuelve a "auto".
export function normalizeThinkingMode(
  value: string | null | undefined,
  allowedModes: ReadonlyArray<string> | null | undefined,
): ThinkingMode {
  const trimmed = (value ?? '').trim();
  if (!trimmed || trimmed === 'auto') {
    return 'auto';
  }

  return (allowedModes ?? []).includes(trimmed) ? (trimmed as ThinkingMode) : 'auto';
}

// Filtra un catalogo de modelos por id o por nombre. Con el texto vacio
// devuelve el catalogo entero.
export function filtrarModelos<T extends { id: string; nombre?: string | null }>(
  modelos: ReadonlyArray<T> | null | undefined,
  texto: string | null | undefined,
): T[] {
  const lista = modelos ?? [];
  const busqueda = (texto ?? '').trim().toLowerCase();
  if (!busqueda) {
    return [...lista];
  }

  return lista.filter(
    (modelo) =>
      modelo.id.toLowerCase().includes(busqueda) ||
      (modelo.nombre ?? '').toLowerCase().includes(busqueda),
  );
}

// Etiqueta de un modelo en el desplegable del chat: su nombre (o el id si no
// trae nombre) y, si es gratuito, la marca "(gratis)".
export function etiquetaModelo(modelo: IaConfigModelo | null | undefined): string {
  if (!modelo) {
    return '';
  }

  const base = modelo.nombre?.trim() || modelo.id;
  return modelo.gratuito ? `${base} (gratis)` : base;
}
