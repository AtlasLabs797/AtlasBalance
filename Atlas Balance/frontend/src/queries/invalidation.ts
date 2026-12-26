import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from './queryKeys.js';

const dashboardPrefixes = ['dashboard'] as const;
const extractosPrefixes = ['extractos'] as const;
const cuentasPrefixes = ['cuentas'] as const;
const titularesPrefixes = ['titulares'] as const;
const catalogoPrefixes = ['catalogo'] as const;
const alertasPrefixes = ['alertas'] as const;
const revisionPrefixes = ['revision'] as const;
const conciliacionPrefixes = ['conciliacion'] as const;
const notificacionesPrefixes = ['notificaciones'] as const;
const exportacionesPrefixes = ['exportaciones'] as const;
const backupsPrefixes = ['backups'] as const;
const integracionesPrefixes = ['integraciones'] as const;
const configuracionPrefixes = ['configuracion'] as const;
const usuariosPrefixes = ['usuarios'] as const;
const formatosPrefixes = ['formatos-importacion'] as const;
const papeleraPrefixes = ['papelera'] as const;
const iaPrefixes = ['ia'] as const;
const sistemaPrefixes = ['sistema'] as const;

export type QueryClientApi = ReturnType<typeof useQueryClient>;

export function invalidateExtractosFamilia(qc: QueryClientApi): Promise<void> {
  return qc.invalidateQueries({ queryKey: extractosPrefixes });
}

// Tras un cambio que altera saldos, el dashboard se queda con datos viejos
// hasta que vence su staleTime (15 s): hay que invalidarlo tambien.
export function invalidateExtractosYDashboard(qc: QueryClientApi): Promise<void> {
  return Promise.all([
    qc.invalidateQueries({ queryKey: extractosPrefixes }),
    qc.invalidateQueries({ queryKey: dashboardPrefixes }),
  ]).then(() => undefined);
}

export function invalidateAlertasFamilia(qc: QueryClientApi): Promise<void> {
  return qc.invalidateQueries({ queryKey: alertasPrefixes });
}

// Desactivar una cuenta o renovar un plazo cambia los totales y las alertas.
export function invalidateCuentasFamilia(qc: QueryClientApi): Promise<void> {
  return Promise.all([
    qc.invalidateQueries({ queryKey: cuentasPrefixes }),
    qc.invalidateQueries({ queryKey: dashboardPrefixes }),
    qc.invalidateQueries({ queryKey: alertasPrefixes }),
    qc.invalidateQueries({ queryKey: catalogoPrefixes }),
  ]).then(() => undefined);
}

export function invalidateTitularesFamilia(qc: QueryClientApi): Promise<void> {
  return qc.invalidateQueries({ queryKey: titularesPrefixes });
}

export function invalidateConfiguracionFamilia(qc: QueryClientApi): Promise<void> {
  return Promise.all([
    qc.invalidateQueries({ queryKey: configuracionPrefixes }),
    qc.invalidateQueries({ queryKey: dashboardPrefixes }),
    qc.invalidateQueries({ queryKey: iaPrefixes }),
    qc.invalidateQueries({ queryKey: sistemaPrefixes }),
  ]).then(() => undefined);
}

export const mutationInvalidation = {
  // Importaciones y extractos: la operacion toca casi todo.
  // Crear un lote solo cambia catalogos (y el historial), no los agregados.
  importacionLoteCrear: (qc: QueryClientApi) => qc.invalidateQueries({ queryKey: catalogoPrefixes }),
  importarConfirmar: invalidateExtractosYDashboard,
  // LOTE 6 (S-2): los extractos que borra una reversion caen en la papelera,
  // asi que su cache tambien queda obsoleta.
  importarRevertir: (qc: QueryClientApi) => Promise.all([
    qc.invalidateQueries({ queryKey: extractosPrefixes }),
    qc.invalidateQueries({ queryKey: papeleraPrefixes }),
    qc.invalidateQueries({ queryKey: dashboardPrefixes }),
  ]).then(() => undefined),
  extractoCreate: invalidateExtractosYDashboard,
  extractoUpdate: invalidateExtractosYDashboard,
  extractoDelete: invalidateExtractosYDashboard,
  extractoRestaurar: invalidateExtractosYDashboard,
  extractoCheck: invalidateExtractosFamilia,
  extractoFlag: invalidateExtractosFamilia,
  extractoDesglose: (qc: QueryClientApi) => invalidateExtractosFamilia(qc),
  extractoColumnasVisibles: (qc: QueryClientApi) => qc.invalidateQueries({ queryKey: extractosPrefixes }),

  // Cuentas y titulares.
  cuentaCreate: invalidateCuentasFamilia,
  cuentaUpdate: invalidateCuentasFamilia,
  cuentaDelete: invalidateCuentasFamilia,
  cuentaRestaurar: invalidateCuentasFamilia,
  cuentaNotas: invalidateCuentasFamilia,
  cuentaPlazoRenovar: invalidateCuentasFamilia,
  titularCreate: invalidateTitularesFamilia,
  titularUpdate: invalidateTitularesFamilia,
  titularDelete: invalidateTitularesFamilia,
  titularRestaurar: invalidateTitularesFamilia,

  // Catalogos y configuracion.
  divisa: invalidateConfiguracionFamilia,
  tipoCambio: invalidateConfiguracionFamilia,
  formato: (qc: QueryClientApi) => Promise.all([
    qc.invalidateQueries({ queryKey: formatosPrefixes }),
    qc.invalidateQueries({ queryKey: catalogoPrefixes }),
  ]).then(() => undefined),
  alerta: invalidateAlertasFamilia,
  pais: (qc: QueryClientApi) => Promise.all([
    qc.invalidateQueries({ queryKey: catalogoPrefixes }),
    qc.invalidateQueries({ queryKey: dashboardPrefixes }),
  ]).then(() => undefined),

  // Conciliacion y revision.
  conciliacion: (qc: QueryClientApi) => Promise.all([
    qc.invalidateQueries({ queryKey: conciliacionPrefixes }),
    qc.invalidateQueries({ queryKey: notificacionesPrefixes }),
  ]).then(() => undefined),
  revision: (qc: QueryClientApi) => qc.invalidateQueries({ queryKey: revisionPrefixes }),

  // Usuarios y permisos (afectan a cualquier GET sensible al scope).
  usuario: (qc: QueryClientApi) => Promise.all([
    qc.invalidateQueries({ queryKey: usuariosPrefixes }),
    qc.invalidateQueries({ queryKey: catalogoPrefixes }),
    qc.invalidateQueries({ queryKey: papeleraPrefixes }),
  ]).then(() => undefined),

  // Exportaciones, backups, integraciones.
  exportacion: (qc: QueryClientApi) => Promise.all([
    qc.invalidateQueries({ queryKey: exportacionesPrefixes }),
    qc.invalidateQueries({ queryKey: notificacionesPrefixes }),
  ]).then(() => undefined),
  backup: (qc: QueryClientApi) => qc.invalidateQueries({ queryKey: backupsPrefixes }),
  integracionToken: (qc: QueryClientApi) => qc.invalidateQueries({ queryKey: integracionesPrefixes }),
} as const;

export { queryKeys };
