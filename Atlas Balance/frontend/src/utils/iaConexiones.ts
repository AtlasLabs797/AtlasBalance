// V-03.04: logica pura de las conexiones de IA. Se extrae aqui para poder
// probarla sin montar React (no hay DOM en los tests unitarios del repo).
// La configuracion es general: no hay conexiones personales ni modelo por
// conexion, asi que aqui solo quedan las etiquetas que se pintan.

import { nivelesAdmitidos } from './aiModels.js';

// Etiquetas en espanol de los niveles de pensamiento canonicos. Los valores
// llegan del backend; aqui solo se les da nombre legible.
const NIVEL_PENSAMIENTO_LABELS: Record<string, string> = {
  auto: 'Esfuerzo automático',
  off: 'Pensamiento desactivado',
  minimal: 'Esfuerzo mínimo',
  low: 'Esfuerzo bajo',
  medium: 'Esfuerzo medio',
  high: 'Esfuerzo alto',
  xhigh: 'Esfuerzo muy alto',
  max: 'Esfuerzo máximo',
  on: 'Pensamiento activado',
};

export function etiquetaNivelPensamiento(value: string | null | undefined): string {
  const trimmed = (value ?? '').trim();
  if (!trimmed) {
    return NIVEL_PENSAMIENTO_LABELS.auto;
  }

  return NIVEL_PENSAMIENTO_LABELS[trimmed] ?? trimmed;
}

// Opciones del selector "Nivel de pensamiento" del modelo elegido. "auto" va
// siempre la primera; si el modelo no declara niveles, solo hay "auto".
export function opcionesNivelPensamiento(
  modelo: { niveles_pensamiento?: string[] | null } | null | undefined,
): Array<{ value: string; label: string }> {
  return nivelesAdmitidos(modelo).map((value) => ({ value, label: etiquetaNivelPensamiento(value) }));
}

// El estado se anuncia con texto, no solo con color.
export function etiquetaEstadoConexion(estado: string | null | undefined): string {
  switch (estado) {
    case 'conectada':
      return 'Conectada';
    case 'requiere_reautenticacion':
      return 'Requiere volver a autenticar';
    default:
      return 'Error';
  }
}
