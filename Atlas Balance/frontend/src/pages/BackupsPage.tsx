import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Cloud, CloudOff, DownloadCloud, Link2, RefreshCcw, RotateCcw, Save, ShieldCheck, UploadCloud } from 'lucide-react';
import { AppSelect } from '@/components/common/AppSelect';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import { EmptyState } from '@/components/common/EmptyState';
import Modal from '@/components/common/Modal';
import { Pagination } from '@/components/common/Pagination';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { useConfirmDialog } from '@/hooks/useConfirmDialog';
import api from '@/services/api';
import { useAuthStore } from '@/stores/authStore';
import type {
  BackupConfig,
  BackupDestination,
  BackupFrequency,
  BackupItem,
  GoogleDriveBackupFile,
  GoogleDriveLinkStart,
  GoogleDriveLinkStatus,
  PaginatedResponse,
  SaveBackupConfigRequest,
} from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';
import { formatBytes, formatDateTime } from '@/utils/formatters';
import { crearSecuenciaPeticion, type SecuenciaPeticion } from '@/utils/peticionSecuencial';
import { createPollLifecycle, type PollLifecycle } from '@/utils/pollLifecycle';
import '@/styles/layout/routes/backups.css';

const pageSizeOptions = [10, 20, 50];
const dayOptions = [
  { value: 0, label: 'Domingo' },
  { value: 1, label: 'Lunes' },
  { value: 2, label: 'Martes' },
  { value: 3, label: 'Miercoles' },
  { value: 4, label: 'Jueves' },
  { value: 5, label: 'Viernes' },
  { value: 6, label: 'Sabado' },
];
const frequencyOptions = [
  { value: 'HOURLY', label: 'Cada X horas' },
  { value: 'DAILY', label: 'Diaria' },
  { value: 'WEEKLY', label: 'Semanal' },
  { value: 'MONTHLY', label: 'Mensual' },
];
const destinationOptions = [
  { value: 'LOCAL', label: 'Solo local' },
  { value: 'LOCAL_Y_GOOGLE_DRIVE', label: 'Local + Google Drive' },
];

const estadoCopiaLabels: Record<string, string> = {
  PENDING: 'Pendiente',
  SUCCESS: 'Lista',
  FAILED: 'Fallida',
};
const tipoCopiaLabels: Record<string, string> = {
  AUTO: 'Automática',
  MANUAL: 'Manual',
};
const cloudEstadoLabels: Record<string, string> = {
  PENDING: 'Subiendo',
  SUCCESS: 'En Drive',
  FAILED: 'Fallida',
  IMPORTED: 'Importada',
};

function formatEstadoCopia(value: string) {
  return estadoCopiaLabels[value.toUpperCase()] ?? value;
}

function formatTipoCopia(value: string) {
  return tipoCopiaLabels[value.toUpperCase()] ?? value;
}

function formatCloudEstado(value: string | null | undefined) {
  if (!value) return 'Solo local';
  return cloudEstadoLabels[value.toUpperCase()] ?? value;
}

function createDraft(config: BackupConfig): SaveBackupConfigRequest {
  return {
    auto_enabled: config.auto_enabled,
    frequency: config.frequency,
    time_utc: config.time_utc,
    day_of_week: config.day_of_week,
    day_of_month: config.day_of_month,
    interval_hours: config.interval_hours,
    destination: config.destination,
    google_drive_client_id: config.google_drive.client_id ?? '',
    google_drive_client_secret: '',
    google_drive_folder_id: config.google_drive.folder_id ?? '',
  };
}

function normalizeFrequency(value: string): BackupFrequency {
  return ['HOURLY', 'DAILY', 'WEEKLY', 'MONTHLY'].includes(value) ? (value as BackupFrequency) : 'WEEKLY';
}

function normalizeDestination(value: string): BackupDestination {
  return value === 'LOCAL_Y_GOOGLE_DRIVE' ? 'LOCAL_Y_GOOGLE_DRIVE' : 'LOCAL';
}

export default function BackupsPage() {
  const [rows, setRows] = useState<BackupItem[]>([]);
  const [loading, setLoading] = useState(false);
  const [creating, setCreating] = useState(false);
  const [restoring, setRestoring] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const [config, setConfig] = useState<BackupConfig | null>(null);
  const [draft, setDraft] = useState<SaveBackupConfigRequest | null>(null);
  const [configLoading, setConfigLoading] = useState(false);
  const [savingConfig, setSavingConfig] = useState(false);

  const [cloudBusy, setCloudBusy] = useState(false);
  const { confirm, dialogProps: confirmDialogProps } = useConfirmDialog();
  const [linkStart, setLinkStart] = useState<GoogleDriveLinkStart | null>(null);
  const [linkStatus, setLinkStatus] = useState<GoogleDriveLinkStatus | null>(null);
  const [driveFiles, setDriveFiles] = useState<GoogleDriveBackupFile[]>([]);
  const [driveFilesLoading, setDriveFilesLoading] = useState(false);
  const [importingFileId, setImportingFileId] = useState<string | null>(null);
  const [retryingBackupId, setRetryingBackupId] = useState<string | null>(null);

  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(20);
  const [totalPages, setTotalPages] = useState(1);

  const [confirmTarget, setConfirmTarget] = useState<BackupItem | null>(null);
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [doubleConfirmOpen, setDoubleConfirmOpen] = useState(false);

  const [overlayVisible, setOverlayVisible] = useState(false);
  const [overlayMessage, setOverlayMessage] = useState('No cierres esta ventana; al terminar volverás al inicio de sesión.');

  // F-4: sondeo de las operaciones de backup; se detiene al desmontar la pagina.
  const backupPollRef = useRef<PollLifecycle | null>(null);

  const logout = useAuthStore((state) => state.logout);

  const totalRowsText = useMemo(() => `${rows.length} copias en esta página`, [rows.length]);
  const latestSuccessfulBackup = useMemo(
    () => rows.find((row) => row.estado.toUpperCase() === 'SUCCESS') ?? null,
    [rows],
  );
  const driveConfigured = Boolean(
    draft?.destination === 'LOCAL_Y_GOOGLE_DRIVE' &&
    draft.google_drive_client_id.trim() &&
    (config?.google_drive.client_secret_configured || draft.google_drive_client_secret.trim()),
  );
  const driveConnected = Boolean(config?.google_drive.connected);
  const linkTerminalState = (linkStatus?.estado ?? '').toUpperCase();
  const linkCanRetry = linkTerminalState === 'FAILED' || linkTerminalState === 'EXPIRED';

  // Una respuesta que llega fuera de orden (el usuario cambia de pagina o
  // lanza otra carga mientras la peticion esta en vuelo) no debe pisar la
  // vigente ni apagar su estado de carga.
  const secuenciaRowsRef = useRef<SecuenciaPeticion>(crearSecuenciaPeticion());
  const secuenciaConfigRef = useRef<SecuenciaPeticion>(crearSecuenciaPeticion());
  const secuenciaDriveRef = useRef<SecuenciaPeticion>(crearSecuenciaPeticion());

  const fetchRows = useCallback(async () => {
    const secuencia = secuenciaRowsRef.current.siguiente();
    setLoading(true);
    setError(null);
    try {
      const { data } = await api.get<PaginatedResponse<BackupItem>>('/backups', {
        params: {
          page,
          pageSize,
          sortBy: 'fecha_creacion',
          sortDir: 'desc',
        },
      });
      if (!secuenciaRowsRef.current.esActual(secuencia)) {
        return;
      }
      setRows(data.data ?? []);
      setTotalPages(Math.max(1, data.total_pages ?? 1));
    } catch (err) {
      if (!secuenciaRowsRef.current.esActual(secuencia)) {
        return;
      }
      setError(extractErrorMessage(err, 'No se pudieron cargar las copias de seguridad.'));
      setRows([]);
      setTotalPages(1);
    } finally {
      if (secuenciaRowsRef.current.esActual(secuencia)) {
        setLoading(false);
      }
    }
  }, [page, pageSize]);

  const fetchConfig = useCallback(async () => {
    const secuencia = secuenciaConfigRef.current.siguiente();
    setConfigLoading(true);
    try {
      const { data } = await api.get<BackupConfig>('/backups/config');
      if (!secuenciaConfigRef.current.esActual(secuencia)) {
        return;
      }
      setConfig(data);
      setDraft(createDraft(data));
    } catch (err) {
      if (!secuenciaConfigRef.current.esActual(secuencia)) {
        return;
      }
      setError(extractErrorMessage(err, 'No se pudo cargar la configuración de copias.'));
    } finally {
      if (secuenciaConfigRef.current.esActual(secuencia)) {
        setConfigLoading(false);
      }
    }
  }, []);

  const fetchDriveFiles = useCallback(async () => {
    if (!driveConnected) return;
    const secuencia = secuenciaDriveRef.current.siguiente();
    setDriveFilesLoading(true);
    try {
      const { data } = await api.get<{ data: GoogleDriveBackupFile[] }>('/backups/google-drive/files');
      if (!secuenciaDriveRef.current.esActual(secuencia)) {
        return;
      }
      setDriveFiles(data.data ?? []);
    } catch (err) {
      if (!secuenciaDriveRef.current.esActual(secuencia)) {
        return;
      }
      setError(extractErrorMessage(err, 'No se pudieron cargar las copias de Google Drive.'));
      setDriveFiles([]);
    } finally {
      if (secuenciaDriveRef.current.esActual(secuencia)) {
        setDriveFilesLoading(false);
      }
    }
  }, [driveConnected]);

  const createBackup = async () => {
    setCreating(true);
    setError(null);
    try {
      const { data } = await api.post<{ operation_id: string }>('/backups/manual');
      const terminado = await pollBackupOperation(data.operation_id);
      if (!terminado) {
        return;
      }
      await fetchRows();
      await fetchConfig();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo crear la copia de seguridad manual.'));
    } finally {
      setCreating(false);
    }
  };

  const saveConfig = async () => {
    if (!draft) return;
    setSavingConfig(true);
    setError(null);
    try {
      await api.put('/backups/config', draft);
      await fetchConfig();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo guardar la configuración de copias.'));
    } finally {
      setSavingConfig(false);
    }
  };

  const startDriveLink = async () => {
    if (!draft) return;
    setCloudBusy(true);
    setError(null);
    setLinkStatus(null);
    try {
      await api.put('/backups/config', draft);
      const { data } = await api.post<GoogleDriveLinkStart>('/backups/google-drive/link/start');
      setLinkStart(data);
      await fetchConfig();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo iniciar la vinculación con Google Drive.'));
      setCloudBusy(false);
    }
  };

  const testDrive = async () => {
    setCloudBusy(true);
    setError(null);
    try {
      if (draft) {
        await api.put('/backups/config', draft);
      }
      const { data } = await api.post<GoogleDriveLinkStatus>('/backups/google-drive/test');
      setLinkStatus(data);
      await fetchConfig();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo validar Google Drive.'));
    } finally {
      setCloudBusy(false);
    }
  };

  const disconnectDrive = async () => {
    const confirmed = await confirm({
      title: 'Desvincular Google Drive',
      message: 'Se cerrará la conexión con Google Drive. Las copias dejarán de subirse a la nube hasta que vuelvas a vincular la cuenta. ¿Continuar?',
      confirmLabel: 'Desvincular Google Drive',
      tone: 'reversible',
    });
    if (!confirmed) {
      return;
    }

    setCloudBusy(true);
    setError(null);
    try {
      await api.post('/backups/google-drive/disconnect');
      setLinkStart(null);
      setLinkStatus(null);
      setDriveFiles([]);
      await fetchConfig();
      await fetchRows();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo desvincular Google Drive.'));
    } finally {
      setCloudBusy(false);
    }
  };

  const retryDriveUpload = async (backup: BackupItem) => {
    setRetryingBackupId(backup.id);
    setError(null);
    try {
      // V-02.06 (PR F1): reintento de subida a Drive puede tardar varios
      // minutos (cifrado + subida del blob). Override a 10 min.
      await api.post(`/backups/${backup.id}/google-drive/retry`, undefined, { timeout: 600_000 });
      await fetchRows();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo subir esta copia a Google Drive.'));
    } finally {
      setRetryingBackupId(null);
    }
  };

  const importDriveFile = async (file: GoogleDriveBackupFile) => {
    setImportingFileId(file.file_id);
    setError(null);
    try {
      const { data } = await api.post<{ operation_id: string }>('/backups/google-drive/import', { file_id: file.file_id });
      const terminado = await pollBackupOperation(data.operation_id);
      if (!terminado) {
        return;
      }
      await fetchRows();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo importar la copia desde Google Drive.'));
    } finally {
      setImportingFileId(null);
    }
  };

  const pollBackupOperation = async (operationId: string, restore = false): Promise<boolean> => {
    setOverlayVisible(true);
    setOverlayMessage('No cierres esta ventana; al terminar volverás al inicio de sesión.');
    const timeoutAt = Date.now() + 10 * 60 * 1000;
    // F-4: el sondeo se cancela al desmontar la pagina y pide el estado sin
    // toast: durante una restauracion la API esta caida a proposito.
    const poll = createPollLifecycle();
    backupPollRef.current = poll;

    try {
      while (Date.now() < timeoutAt) {
        if (!poll.active) {
          return false;
        }
        try {
          const { data } = await api.get<{ status: string; error?: string }>(`/backups/operations/${operationId}`, { skipErrorToast: true });
          if (!poll.active) {
            return false;
          }
          const state = (data.status ?? '').toUpperCase();
          if (state === 'RUNNING') {
            setOverlayMessage(restore ? 'Restauración en curso; no cierres esta ventana.' : 'Operación de backup en curso.');
          } else if (state === 'SUCCESS') {
            if (restore) {
              setOverlayMessage('Restauración completada. Volverás al inicio de sesión.');
              await new Promise((resolve) => setTimeout(resolve, 1200));
              logout();
              window.location.href = '/login';
            } else {
              setOverlayVisible(false);
            }
            return true;
          } else if (state === 'FAILED') {
            setOverlayVisible(false);
            setError(data.error || 'La operación falló. Revisa el estado del sistema antes de intentarlo de nuevo.');
            return true;
          }
        } catch {
          // Keep polling.
        }

        const continuar = await poll.wait(2500);
        if (!continuar) {
          return false;
        }
      }

      if (poll.active) {
        setOverlayVisible(false);
        setError('La restauración está tardando más de lo esperado. Comprueba el estado antes de iniciar otra restauración.');
      }
      return true;
    } finally {
      poll.stop();
      if (backupPollRef.current === poll) {
        backupPollRef.current = null;
      }
    }
  };

  const triggerRestore = async () => {
    if (!confirmTarget) return;
    setRestoring(true);
    setError(null);
    try {
      const { data } = await api.post<{ operation_id: string }>(`/backups/${confirmTarget.id}/restaurar`, { confirmacion: 'RESTAURAR' });
      setConfirmTarget(null);
      setDoubleConfirmOpen(false);
      await pollBackupOperation(data.operation_id, true);
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo iniciar la restauración.'));
    } finally {
      setRestoring(false);
    }
  };

  useEffect(() => {
    fetchRows();
  }, [fetchRows]);

  // F-4: al desmontar la pagina el sondeo de la operacion de backup se detiene:
  // limpia el timer y no vuelve a consultar ni a tocar el estado.
  useEffect(() => () => {
    backupPollRef.current?.stop();
  }, []);

  useEffect(() => {
    fetchConfig();
  }, [fetchConfig]);

  useEffect(() => {
    if (!linkStart) return;

    let timer: number | undefined;
    let cancelled = false;

    const poll = async () => {
      try {
        const { data } = await api.get<GoogleDriveLinkStatus>(`/backups/google-drive/link/${linkStart.session_id}`, { skipErrorToast: true });
        if (cancelled) return;
        setLinkStatus(data);
        const state = (data.estado ?? '').toUpperCase();

        if (state === 'CONNECTED') {
          setLinkStart(null);
          setCloudBusy(false);
          await fetchConfig();
          return;
        }

        if (state === 'FAILED' || state === 'EXPIRED') {
          setLinkStart(null);
          setCloudBusy(false);
          return;
        }

        const waitSeconds = Math.max(2, data.poll_after_seconds || linkStart.interval_seconds || 5);
        timer = window.setTimeout(poll, waitSeconds * 1000);
      } catch (err) {
        if (cancelled) return;
        setError(extractErrorMessage(err, 'No se pudo completar la vinculación con Google Drive.'));
        setCloudBusy(false);
      }
    };

    timer = window.setTimeout(poll, 1200);
    return () => {
      cancelled = true;
      if (timer) window.clearTimeout(timer);
    };
  }, [fetchConfig, linkStart]);

  useEffect(() => {
    if (driveConnected) {
      fetchDriveFiles();
    } else {
      setDriveFiles([]);
    }
  }, [driveConnected, fetchDriveFiles]);

  return (
    <section className="backups-page page">
      <header className="backups-header page-header">
        <div className="page-header__lead">
          <h1 className="page-header__title">Copias de seguridad</h1>
          <p className="page-header__subtitle">Programación, copias locales y subida cifrada a Google Drive</p>
        </div>
        <button type="button" className="button-primary" onClick={createBackup} disabled={creating || loading}>
          <UploadCloud size={18} aria-hidden="true" />
          {creating ? 'Creando...' : 'Crear copia manual'}
        </button>
      </header>

      {error ? <p className="auth-error" role="alert">{error}</p> : null}

      <section className="backup-admin-grid" aria-label="Configuración de copias">
        <article className="backup-config-panel">
          <div className="backup-panel-heading">
            <h2>Programación</h2>
            <button type="button" className="button-secondary" onClick={saveConfig} disabled={!draft || savingConfig || configLoading}>
              <Save size={17} aria-hidden="true" />
              {savingConfig ? 'Guardando...' : 'Guardar'}
            </button>
          </div>

          {draft ? (
            <div className="backup-config-form">
              <label className="config-check">
                <input
                  type="checkbox"
                  checked={draft.auto_enabled}
                  onChange={(event) => setDraft((prev) => prev ? { ...prev, auto_enabled: event.target.checked } : prev)}
                />
                <span>Copias automáticas activas</span>
              </label>

              <AppSelect
                className="config-field"
                label="Frecuencia"
                value={normalizeFrequency(draft.frequency)}
                options={frequencyOptions}
                onChange={(next) => setDraft((prev) => prev ? { ...prev, frequency: next as BackupFrequency } : prev)}
              />

              {draft.frequency === 'HOURLY' ? (
                <label className="config-field">
                  <span>Intervalo horario</span>
                  <input
                    type="number"
                    min={1}
                    max={168}
                    value={draft.interval_hours}
                    onChange={(event) => setDraft((prev) => prev ? { ...prev, interval_hours: Number(event.target.value) } : prev)}
                  />
                </label>
              ) : (
                <label className="config-field">
                  <span>Hora UTC</span>
                  <input
                    type="time"
                    value={draft.time_utc}
                    onChange={(event) => setDraft((prev) => prev ? { ...prev, time_utc: event.target.value } : prev)}
                  />
                </label>
              )}

              {draft.frequency === 'WEEKLY' ? (
                <AppSelect
                  className="config-field"
                  label="Dia de la semana"
                  value={String(draft.day_of_week ?? 1)}
                  options={dayOptions.map((day) => ({ value: String(day.value), label: day.label }))}
                  onChange={(next) => setDraft((prev) => prev ? { ...prev, day_of_week: Number(next) } : prev)}
                />
              ) : null}

              {draft.frequency === 'MONTHLY' ? (
                <label className="config-field">
                  <span>Día del mes</span>
                  <input
                    type="number"
                    min={1}
                    max={31}
                    value={draft.day_of_month}
                    onChange={(event) => setDraft((prev) => prev ? { ...prev, day_of_month: Number(event.target.value) } : prev)}
                  />
                </label>
              ) : null}

              <AppSelect
                className="config-field"
                label="Destino"
                value={normalizeDestination(draft.destination)}
                options={destinationOptions}
                onChange={(next) => setDraft((prev) => prev ? { ...prev, destination: next as BackupDestination } : prev)}
              />

              <dl className="backup-config-facts">
                <div>
                  <dt>Última ejecución</dt>
                  <dd>{config?.last_started_utc ? formatDateTime(config.last_started_utc) : 'Sin registro'}</dd>
                </div>
                <div>
                  <dt>Resultado</dt>
                  <dd>{config?.last_result || 'Sin registro'}</dd>
                </div>
              </dl>
            </div>
          ) : (
            <PageSkeleton variant="inline" label="Cargando configuración..." />
          )}
        </article>

        <article className="backup-config-panel">
          <div className="backup-panel-heading">
            <h2>Google Drive</h2>
            <span className={`backup-status-pill ${driveConnected ? 'backup-status-pill--ok' : 'backup-status-pill--muted'}`}>
              {driveConnected ? <Cloud size={16} aria-hidden="true" /> : <CloudOff size={16} aria-hidden="true" />}
              {driveConnected ? 'Vinculado' : 'Sin vincular'}
            </span>
          </div>

          {draft ? (
            <div className="backup-drive-form">
              <label className="config-field">
                <span>OAuth Client ID</span>
                <input
                  value={draft.google_drive_client_id}
                  onChange={(event) => setDraft((prev) => prev ? { ...prev, google_drive_client_id: event.target.value } : prev)}
                  autoComplete="off"
                />
              </label>
              <label className="config-field">
                <span>OAuth Client Secret</span>
                <input
                  type="password"
                  value={draft.google_drive_client_secret}
                  placeholder={config?.google_drive.client_secret_configured ? 'Configurado; escribe para reemplazar' : ''}
                  onChange={(event) => setDraft((prev) => prev ? { ...prev, google_drive_client_secret: event.target.value } : prev)}
                  autoComplete="new-password"
                />
              </label>
              <label className="config-field">
                <span>Carpeta Drive ID</span>
                <input
                  value={draft.google_drive_folder_id}
                  placeholder="Se creará una carpeta si está vacío"
                  onChange={(event) => setDraft((prev) => prev ? { ...prev, google_drive_folder_id: event.target.value } : prev)}
                  autoComplete="off"
                />
              </label>

              <div className="backup-drive-state">
                <p><strong>Cuenta:</strong> {config?.google_drive.account_email ?? 'Sin cuenta vinculada'}</p>
                <p><strong>Cifrado:</strong> {config?.google_drive.encryption_key_configured ? 'Clave activa' : 'Se generará en la primera subida'}</p>
                {config?.google_drive.last_error ? <p className="backup-drive-error">{config.google_drive.last_error}</p> : null}
              </div>

              <div className="backup-drive-actions">
                <button type="button" className="button-secondary" onClick={startDriveLink} disabled={!driveConfigured || savingConfig || cloudBusy}>
                  <Link2 size={17} aria-hidden="true" />
                  Vincular
                </button>
                <button type="button" className="button-secondary" onClick={testDrive} disabled={!driveConnected || cloudBusy}>
                  <ShieldCheck size={17} aria-hidden="true" />
                  Probar
                </button>
                <button type="button" className="button-danger" onClick={disconnectDrive} disabled={!driveConnected || cloudBusy}>
                  <CloudOff size={17} aria-hidden="true" />
                  Desvincular
                </button>
              </div>

              {linkStart ? (
                <div className="backup-link-box" role="status">
                  <span>Código</span>
                  <strong>{linkStart.user_code}</strong>
                  <a href={linkStart.verification_url} target="_blank" rel="noreferrer">{linkStart.verification_url}</a>
                  <small>{linkStatus?.message ?? 'Esperando autorización de Google...'}</small>
                </div>
              ) : linkStatus?.message ? (
                <div className="backup-link-box backup-link-box--status" role="status">
                  <small>{linkStatus.message}</small>
                  {linkCanRetry ? (
                    <button type="button" className="button-secondary" onClick={startDriveLink} disabled={!driveConfigured || cloudBusy}>
                      <Link2 size={17} aria-hidden="true" />
                      Generar nuevo código
                    </button>
                  ) : null}
                </div>
              ) : null}
            </div>
          ) : (
            <PageSkeleton variant="inline" label="Cargando Google Drive..." />
          )}
        </article>
      </section>

      {!loading && page === 1 && latestSuccessfulBackup ? (
        <section className="backup-summary-grid" aria-label="Resumen de la última copia correcta en esta página">
          <article className="backup-summary-card backup-summary-card--primary">
            <span>Última copia correcta en esta página</span>
            <strong>{formatDateTime(latestSuccessfulBackup.fecha_creacion)}</strong>
          </article>
          <article className="backup-summary-card">
            <span>Tamaño</span>
            <strong>{formatBytes(latestSuccessfulBackup.tamanio_bytes)}</strong>
          </article>
          <article className="backup-summary-card">
            <span>Tipo</span>
            <strong>{formatTipoCopia(latestSuccessfulBackup.tipo)}</strong>
          </article>
          <article className="backup-summary-card">
            <span>Nube</span>
            <strong>{formatCloudEstado(latestSuccessfulBackup.cloud_estado)}</strong>
          </article>
        </section>
      ) : null}

      {!loading && page === 1 && rows.length > 0 && !latestSuccessfulBackup ? (
        <p className="config-note config-note--warning" role="status">No hay ninguna copia correcta en esta página.</p>
      ) : null}

      {driveConnected ? (
        <section className="backup-config-panel">
          <div className="backup-panel-heading">
            <h2>Copias en Google Drive</h2>
            <button type="button" className="button-secondary" onClick={fetchDriveFiles} disabled={driveFilesLoading}>
              <RefreshCcw size={17} aria-hidden="true" />
              {driveFilesLoading ? 'Cargando...' : 'Actualizar'}
            </button>
          </div>
          {driveFilesLoading ? <PageSkeleton variant="inline" label="Cargando archivos de Drive..." /> : null}
          {!driveFilesLoading && driveFiles.length === 0 ? (
            <p className="import-muted">No hay copias creadas por Atlas Balance en esta cuenta.</p>
          ) : null}
          {!driveFilesLoading && driveFiles.length > 0 ? (
            <div className="backup-drive-files">
              {driveFiles.map((file) => (
                <article key={file.file_id} className="backup-drive-file">
                  <div>
                    <strong>{file.name}</strong>
                    <span>{file.created_time ? formatDateTime(file.created_time) : 'Sin fecha'} - {formatBytes(file.size_bytes)}</span>
                  </div>
                  <button
                    type="button"
                    className="button-secondary"
                    onClick={() => importDriveFile(file)}
                    disabled={Boolean(importingFileId)}
                  >
                    <DownloadCloud size={17} aria-hidden="true" />
                    {importingFileId === file.file_id ? 'Importando...' : 'Importar'}
                  </button>
                </article>
              ))}
            </div>
          ) : null}
        </section>
      ) : null}

      <div className="users-table-card">
        {loading ? <PageSkeleton variant="table" rows={5} columns={7} label="Cargando copias de seguridad..." /> : null}
        {!loading && rows.length === 0 ? (
          <EmptyState
            title="No hay copias de seguridad registradas."
            subtitle="Crea una copia manual antes de hacer cambios de riesgo."
          />
        ) : null}

        {!loading && rows.length > 0 ? (
          <>
            <div className="users-table-scroll" role="region" tabIndex={0} aria-label="Tabla de backups">
              <table>
                <caption className="sr-only">Copias de seguridad</caption>
                <thead>
                  <tr>
                    <th scope="col">Fecha</th>
                    <th scope="col">Estado</th>
                    <th scope="col">Tipo</th>
                    <th scope="col">Tamaño</th>
                    <th scope="col">Nube</th>
                    <th scope="col">Archivo</th>
                    <th scope="col">Acciones</th>
                  </tr>
                </thead>
                <tbody>
                  {rows.map((row) => (
                    <tr key={row.id}>
                      <td>{formatDateTime(row.fecha_creacion)}</td>
                      <td>{formatEstadoCopia(row.estado)}</td>
                      <td>{formatTipoCopia(row.tipo)}</td>
                      <td>{formatBytes(row.tamanio_bytes)}</td>
                      <td>
                        <span className={`backup-cloud-badge backup-cloud-badge--${(row.cloud_estado ?? 'local').toLowerCase()}`}>
                          {formatCloudEstado(row.cloud_estado)}
                        </span>
                        {row.cloud_error_message ? <small className="backup-cloud-error">{row.cloud_error_message}</small> : null}
                      </td>
                      <td><span className="backup-file-path" title={row.ruta_archivo}>{row.ruta_archivo}</span></td>
                      <td className="users-row-actions">
                        <button
                          type="button"
                          className="button-secondary"
                          onClick={() => retryDriveUpload(row)}
                          disabled={!driveConnected || config?.destination !== 'LOCAL_Y_GOOGLE_DRIVE' || row.estado !== 'SUCCESS' || retryingBackupId === row.id}
                          aria-label={`Subir copia del ${formatDateTime(row.fecha_creacion)} a Google Drive`}
                        >
                          <RotateCcw size={16} aria-hidden="true" />
                          {retryingBackupId === row.id ? 'Subiendo...' : 'Drive'}
                        </button>
                        <button
                          type="button"
                          className="button-danger"
                          onClick={() => {
                            setConfirmTarget(row);
                            setConfirmOpen(true);
                          }}
                          disabled={row.estado !== 'SUCCESS' || restoring}
                          aria-label={`Restaurar copia del ${formatDateTime(row.fecha_creacion)}`}
                        >
                          Restaurar
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>

            <Pagination
              label={<>Página {page} / {totalPages} - {totalRowsText}</>}
              onPrev={() => setPage((prev) => Math.max(1, prev - 1))}
              onNext={() => setPage((prev) => Math.min(totalPages, prev + 1))}
              prevDisabled={page <= 1}
              nextDisabled={page >= totalPages}
              pageSize={{
                value: pageSize,
                options: pageSizeOptions,
                onChange: (next) => {
                  setPageSize(next);
                  setPage(1);
                },
              }}
            />
          </>
        ) : null}
      </div>

      <ConfirmDialog
        open={confirmOpen}
        title="Restaurar copia"
        message={confirmTarget ? `Vas a restaurar la copia del ${formatDateTime(confirmTarget.fecha_creacion)}.` : 'Confirma que copia quieres restaurar.'}
        confirmLabel="Revisar restauración"
        tone="reversible"
        onCancel={() => {
          setConfirmOpen(false);
          setConfirmTarget(null);
        }}
        onConfirm={() => {
          setConfirmOpen(false);
          setDoubleConfirmOpen(true);
        }}
      />

      <ConfirmDialog
        open={doubleConfirmOpen}
        title="Última confirmación"
        message="Esto reemplazará toda la base de datos y cerrará tu sesión. No sigas si no tienes claro que esta copia es la correcta."
        confirmLabel="Restaurar base de datos"
        tone="irreversible"
        loadingLabel="Restaurando..."
        loading={restoring}
        onCancel={() => {
          setDoubleConfirmOpen(false);
          setConfirmTarget(null);
        }}
        onConfirm={triggerRestore}
      />

      <Modal
        open={overlayVisible}
        onClose={() => {}}
        titleId="backup-restore-overlay-title"
        title="Restaurando copia de seguridad"
        descriptionId="backup-restore-overlay-message"
        panelClassName="loading-overlay"
        headerClassName=""
        bareBody
        busy
        showCloseButton={false}
      >
        {/* Sin aria-busy: en una region viva difiere los anuncios hasta que el
            atributo pasa a false, y aqui nunca pasa, de modo que el progreso
            de la restauracion no se anunciaria. */}
        <p id="backup-restore-overlay-message" aria-live="assertive">
          {overlayMessage || 'No cierres esta ventana; al terminar volverás al inicio de sesión.'}
        </p>
      </Modal>
      <ConfirmDialog {...confirmDialogProps} />
    </section>
  );
}
