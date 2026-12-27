import { FormEvent, useEffect, useMemo, useState } from 'react';
import { Link } from 'react-router';
import { AppSelect } from '@/components/common/AppSelect';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import { IconAlertaDanger, IconAlertaWarning } from '@/components/Icons';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { SignedAmount } from '@/components/common/SignedAmount';
import { useInvalidateAfterMutation } from '@/hooks/queries/useInvalidateAfterMutation';
import api from '@/services/api';
import { useAlertasStore } from '@/stores/alertasStore';
import { useAuthStore } from '@/stores/authStore';
import { usePaisScopeStore } from '@/stores/paisScopeStore';
import type { TipoTitular } from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';
import { esPlazoVencido, esSaldoNegativo } from '@/utils/alertasActivas';
import { formatCurrency, formatDate, formatDateTime, parseStrictDecimal } from '@/utils/formatters';
import '@/styles/layout/routes/alertas.css';

interface AlertaContextoCuenta {
  id: string;
  nombre: string;
  titular_id: string;
  titular_nombre: string;
  divisa: string;
}

interface AlertaContextoUsuario {
  id: string;
  nombre_completo: string;
  email: string;
}

interface AlertaDestinatario {
  usuario_id: string;
  nombre_completo: string;
  email_login: string;
}

interface AlertaItem {
  id: string;
  cuenta_id: string | null;
  tipo_titular: TipoTitular | null;
  alcance: 'GLOBAL' | 'TIPO_TITULAR' | 'CUENTA';
  cuenta_nombre: string | null;
  titular_id: string | null;
  titular_nombre: string | null;
  divisa: string | null;
  saldo_minimo: number;
  activa: boolean;
  fecha_creacion: string;
  fecha_ultima_alerta: string | null;
  destinatarios: AlertaDestinatario[];
}

interface SaveAlertaPayload {
  cuenta_id: string | null;
  tipo_titular: TipoTitular | null;
  saldo_minimo: number;
  activa: boolean;
  destinatario_usuario_ids: string[];
}

const EMPTY_FORM: SaveAlertaPayload = {
  cuenta_id: null,
  tipo_titular: null,
  saldo_minimo: 0,
  activa: true,
  destinatario_usuario_ids: [],
};

// Importe de saldo minimo en texto (coma decimal) <-> numero. Vacio = 0.
function saldoToInput(value: number): string {
  return String(value).replace('.', ',');
}

function parseSaldoInput(raw: string): number | null {
  if (!raw.trim()) {
    return 0;
  }
  const parsed = parseStrictDecimal(raw);
  return parsed === null || parsed < 0 ? null : parsed;
}

const SALDO_INVALIDO = 'El saldo mínimo debe ser un importe válido mayor o igual que 0.';

export default function AlertasPage() {
  const usuario = useAuthStore((state) => state.usuario);
  const isAdmin = usuario?.rol === 'ADMIN';
  const alertasActivas = useAlertasStore((state) => state.alertasActivas);
  const activeLoading = useAlertasStore((state) => state.loading);
  const activeError = useAlertasStore((state) => state.lastError);
  const loadAlertasActivas = useAlertasStore((state) => state.loadAlertasActivas);
  const selectedPaisId = usePaisScopeStore((state) => state.selectedPaisId);

  const [configLoading, setConfigLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [feedback, setFeedback] = useState<string | null>(null);
  const [alertas, setAlertas] = useState<AlertaItem[]>([]);
  const [cuentas, setCuentas] = useState<AlertaContextoCuenta[]>([]);
  const [usuarios, setUsuarios] = useState<AlertaContextoUsuario[]>([]);
  const [globalForm, setGlobalForm] = useState<SaveAlertaPayload>(EMPTY_FORM);
  const [cuentaForm, setCuentaForm] = useState<SaveAlertaPayload>(EMPTY_FORM);
  const [tipoForm, setTipoForm] = useState<SaveAlertaPayload>({ ...EMPTY_FORM, tipo_titular: 'AUTONOMO' });
  // Saldo minimo como texto para admitir coma decimal; se parsea al guardar
  const [globalSaldo, setGlobalSaldo] = useState('0');
  const [cuentaSaldo, setCuentaSaldo] = useState('0');
  const [tipoSaldo, setTipoSaldo] = useState('0');
  const [editingCuentaAlertId, setEditingCuentaAlertId] = useState<string | null>(null);
  const [editingTipoAlertId, setEditingTipoAlertId] = useState<string | null>(null);
  const [deleteTarget, setDeleteTarget] = useState<AlertaItem | null>(null);
  const invalidate = useInvalidateAfterMutation();

  // Clasificar por `alcance` y no por si `cuenta_id`/`tipo_titular` son null: el
  // backend serializa con DefaultIgnoreCondition=WhenWritingNull, asi que los
  // campos nulos NO llegan como null, llegan ausentes. Con `=== null` la alerta
  // global no se encontraba nunca (y "Crear global" habria creado una segunda),
  // y con `!== null` todas las alertas contaban como alertas de cuenta.
  // `alcance` es un enum que siempre viaja.
  const cuentaAlerts = useMemo(() => alertas.filter((item) => item.alcance === 'CUENTA'), [alertas]);
  const tipoAlerts = useMemo(() => alertas.filter((item) => item.alcance === 'TIPO_TITULAR'), [alertas]);
  const onlyGlobalAlert = useMemo(() => alertas.find((item) => item.alcance === 'GLOBAL') ?? null, [alertas]);
  const tipoTitularOptions: Array<{ value: TipoTitular; label: string }> = [
    { value: 'EMPRESA', label: 'Empresa' },
    { value: 'AUTONOMO', label: 'Autónomo' },
    { value: 'PARTICULAR', label: 'Particular' },
  ];
  const availableCuentas = useMemo(() => {
    const occupied = new Set(
      cuentaAlerts
        .filter((item) => item.id !== editingCuentaAlertId && item.cuenta_id)
        .map((item) => item.cuenta_id as string)
    );

    return cuentas.filter((cuenta) => cuenta.id === cuentaForm.cuenta_id || !occupied.has(cuenta.id));
  }, [cuentaAlerts, cuentas, cuentaForm.cuenta_id, editingCuentaAlertId]);

  const hydrateForms = (items: AlertaItem[]) => {
    const global = items.find((item) => item.alcance === 'GLOBAL') ?? null;
    if (global) {
      setGlobalForm({
        cuenta_id: null,
        tipo_titular: null,
        saldo_minimo: global.saldo_minimo,
        activa: global.activa,
        destinatario_usuario_ids: global.destinatarios.map((d) => d.usuario_id),
      });
      setGlobalSaldo(saldoToInput(global.saldo_minimo));
    } else {
      setGlobalForm({ ...EMPTY_FORM, cuenta_id: null });
      setGlobalSaldo('0');
    }
  };

  const loadScopedAlertasActivas = () => loadAlertasActivas(selectedPaisId || undefined);

  // El formulario global solo se rehidrata en la carga inicial y tras guardar
  // la propia alerta global: al guardar o borrar una alerta por cuenta o por
  // tipo se recarga la lista, y rehidratar borraria lo escrito sin guardar en
  // "Alerta global".
  const loadConfiguracion = async ({ rehidratarGlobal = false }: { rehidratarGlobal?: boolean } = {}) => {
    if (!isAdmin) {
      return;
    }

    setConfigLoading(true);
    setError(null);

    try {
      const [contextoRes, alertasRes] = await Promise.all([
        api.get<{ cuentas: AlertaContextoCuenta[]; usuarios: AlertaContextoUsuario[] }>('/alertas/contexto'),
        api.get<AlertaItem[]>('/alertas'),
      ]);

      setCuentas(contextoRes.data.cuentas);
      setUsuarios(contextoRes.data.usuarios);
      setAlertas(alertasRes.data);
      if (rehidratarGlobal) {
        hydrateForms(alertasRes.data);
      }
    } catch (loadError: unknown) {
      setError(extractErrorMessage(loadError, 'No se pudo cargar la configuración de alertas. Revisa la conexión con el servidor e inténtalo de nuevo.'));
    } finally {
      setConfigLoading(false);
    }
  };

  // No se recarga aqui: <Layout /> ya monta useAlertasActivasQuery (misma clave
  // y mismo pais) y sincroniza el store. El efecto duplicaba esa peticion y
  // nadie esperaba su resultado.

  useEffect(() => {
    if (!isAdmin) {
      setConfigLoading(false);
      setAlertas([]);
      setCuentas([]);
      setUsuarios([]);
      return;
    }

    void loadConfiguracion({ rehidratarGlobal: true });
    // eslint-disable-next-line react-hooks/exhaustive-deps -- se ejecuta al cambiar rol admin
  }, [isAdmin]);

  const saveGlobalAlert = async (event: FormEvent) => {
    event.preventDefault();
    const saldoMinimo = parseSaldoInput(globalSaldo);
    if (saldoMinimo === null) {
      setError(SALDO_INVALIDO);
      return;
    }

    setSaving(true);
    setError(null);
    setFeedback(null);

    try {
      const payload = { ...globalForm, saldo_minimo: saldoMinimo };
      if (onlyGlobalAlert) {
        await api.put(`/alertas/${onlyGlobalAlert.id}`, payload);
      } else {
        await api.post('/alertas', payload);
      }

      setFeedback('Alerta global guardada.');
      await Promise.all([loadConfiguracion({ rehidratarGlobal: true }), loadScopedAlertasActivas()]);
      await invalidate('alerta');
    } catch (saveError: unknown) {
      setError(extractErrorMessage(saveError, 'No se pudo guardar la alerta global. Revisa el saldo mínimo y los destinatarios e inténtalo de nuevo.'));
    } finally {
      setSaving(false);
    }
  };

  const saveCuentaAlert = async (event: FormEvent) => {
    event.preventDefault();
    if (!cuentaForm.cuenta_id) {
      setError('Selecciona una cuenta de la lista para guardar la alerta.');
      return;
    }

    const saldoMinimo = parseSaldoInput(cuentaSaldo);
    if (saldoMinimo === null) {
      setError(SALDO_INVALIDO);
      return;
    }

    setSaving(true);
    setError(null);
    setFeedback(null);

    try {
      const payload = { ...cuentaForm, tipo_titular: null, saldo_minimo: saldoMinimo };
      if (editingCuentaAlertId) {
        await api.put(`/alertas/${editingCuentaAlertId}`, payload);
      } else {
        await api.post('/alertas', payload);
      }

      setFeedback(editingCuentaAlertId ? 'Alerta de cuenta actualizada.' : 'Alerta de cuenta creada.');
      setEditingCuentaAlertId(null);
      setCuentaForm(EMPTY_FORM);
      setCuentaSaldo('0');
      await Promise.all([loadConfiguracion(), loadScopedAlertasActivas()]);
      await invalidate('alerta');
    } catch (saveError: unknown) {
      setError(extractErrorMessage(saveError, 'No se pudo guardar la alerta de cuenta. Revisa el saldo mínimo y los destinatarios e inténtalo de nuevo.'));
    } finally {
      setSaving(false);
    }
  };

  const saveTipoAlert = async (event: FormEvent) => {
    event.preventDefault();
    if (!tipoForm.tipo_titular) {
      setError('Selecciona un tipo de titular.');
      return;
    }

    const saldoMinimo = parseSaldoInput(tipoSaldo);
    if (saldoMinimo === null) {
      setError(SALDO_INVALIDO);
      return;
    }

    setSaving(true);
    setError(null);
    setFeedback(null);

    try {
      const payload = { ...tipoForm, cuenta_id: null, saldo_minimo: saldoMinimo };
      if (editingTipoAlertId) {
        await api.put(`/alertas/${editingTipoAlertId}`, payload);
      } else {
        await api.post('/alertas', payload);
      }

      setFeedback(editingTipoAlertId ? 'Alerta por tipo actualizada.' : 'Alerta por tipo creada.');
      setEditingTipoAlertId(null);
      setTipoForm({ ...EMPTY_FORM, tipo_titular: 'AUTONOMO' });
      setTipoSaldo('0');
      await Promise.all([loadConfiguracion(), loadScopedAlertasActivas()]);
      await invalidate('alerta');
    } catch (saveError: unknown) {
      setError(extractErrorMessage(saveError, 'No se pudo guardar la alerta por tipo de titular. Revisa el saldo mínimo y los destinatarios e inténtalo de nuevo.'));
    } finally {
      setSaving(false);
    }
  };

  const editCuentaAlert = (item: AlertaItem) => {
    setEditingCuentaAlertId(item.id);
    setCuentaForm({
      cuenta_id: item.cuenta_id,
      tipo_titular: null,
      saldo_minimo: item.saldo_minimo,
      activa: item.activa,
      destinatario_usuario_ids: item.destinatarios.map((d) => d.usuario_id),
    });
    setCuentaSaldo(saldoToInput(item.saldo_minimo));
    setFeedback(null);
    setError(null);
  };

  const editTipoAlert = (item: AlertaItem) => {
    setEditingTipoAlertId(item.id);
    setTipoForm({
      cuenta_id: null,
      tipo_titular: item.tipo_titular ?? 'AUTONOMO',
      saldo_minimo: item.saldo_minimo,
      activa: item.activa,
      destinatario_usuario_ids: item.destinatarios.map((d) => d.usuario_id),
    });
    setTipoSaldo(saldoToInput(item.saldo_minimo));
    setFeedback(null);
    setError(null);
  };

  const deleteAlert = async (alertId: string) => {
    setSaving(true);
    setError(null);
    setFeedback(null);

    try {
      await api.delete(`/alertas/${alertId}`);
      if (editingCuentaAlertId === alertId) {
        setEditingCuentaAlertId(null);
        setCuentaForm(EMPTY_FORM);
        setCuentaSaldo('0');
      }
      if (editingTipoAlertId === alertId) {
        setEditingTipoAlertId(null);
        setTipoForm({ ...EMPTY_FORM, tipo_titular: 'AUTONOMO' });
        setTipoSaldo('0');
      }

      setFeedback('Alerta eliminada.');
      await Promise.all([loadConfiguracion(), loadScopedAlertasActivas()]);
      await invalidate('alerta');
    } catch (deleteError: unknown) {
      setError(extractErrorMessage(deleteError, 'No se pudo eliminar la alerta. Recarga la lista de alertas e inténtalo de nuevo.'));
    } finally {
      setSaving(false);
    }
  };

  const toggleDestinatario = (
    userId: string,
    current: SaveAlertaPayload,
    setter: (value: SaveAlertaPayload) => void
  ) => {
    const exists = current.destinatario_usuario_ids.includes(userId);
    const next = exists
      ? current.destinatario_usuario_ids.filter((id) => id !== userId)
      : [...current.destinatario_usuario_ids, userId];

    setter({ ...current, destinatario_usuario_ids: next });
  };

  return (
    <section className="alertas-page page">
      <header className="page-header page-header--static">
        <h1 className="page-header__title">Alertas</h1>
        <p className="page-header__subtitle">
          {isAdmin
            ? 'Cuentas por debajo del mínimo, plazos fijos vencidos y configuración de avisos.'
            : 'Cuentas por debajo del mínimo y plazos fijos vencidos dentro de tu alcance.'}
        </p>
      </header>

      {error ? <p className="auth-error" role="alert">{error}</p> : null}
      {feedback ? <p className="config-feedback">{feedback}</p> : null}

      <article className="alertas-card">
        <div className="users-section-header">
          <div>
            <h2>Alertas activas</h2>
            <p>
              El saldo se evalúa al crear o editar extractos. Un plazo fijo vencido sigue aquí hasta que se renueva. El aviso flotante y este listado usan la misma fuente.
            </p>
          </div>
          <button type="button" className="button-secondary button-sm" onClick={() => void loadScopedAlertasActivas()} disabled={activeLoading}>
            {activeLoading ? 'Actualizando...' : 'Recargar'}
          </button>
        </div>

        {activeError ? <p className="auth-error" role="alert">{activeError}</p> : null}

        {!activeError && activeLoading && alertasActivas.length === 0 ? (
          <PageSkeleton variant="inline" label="Cargando alertas activas..." />
        ) : null}

        {!activeError && !activeLoading && alertasActivas.length === 0 ? (
          <p className="import-muted">No hay cuentas por debajo del mínimo ni plazos fijos vencidos en este momento.</p>
        ) : null}

        {alertasActivas.length > 0 ? (
          <ul className="alertas-notif-list">
            {alertasActivas.map((item) => {
              const plazoVencido = esPlazoVencido(item);
              const severity: 'danger' | 'warning' = esSaldoNegativo(item) ? 'danger' : 'warning';
              const severityLabel = plazoVencido
                ? 'Plazo fijo vencido'
                : severity === 'danger' ? 'Cuenta en negativo' : 'Por debajo del mínimo';

              return (
                <li
                  key={`${item.alerta_id}-${item.cuenta_id}`}
                  className={`alertas-notif-item alertas-notif-item--${severity}`}
                >
                  <span className={`alertas-notif-icon alertas-notif-icon--${severity}`} aria-hidden="true">
                    {severity === 'danger' ? <IconAlertaDanger /> : <IconAlertaWarning />}
                  </span>
                  <div className="alertas-notif-body">
                    <p className="alertas-notif-title">
                      {item.cuenta_nombre} <span className="alertas-notif-title-sep">·</span> {item.titular_nombre}
                    </p>
                    <p className="alertas-notif-severity-label">{severityLabel}</p>
                    <dl className="alertas-notif-amounts">
                      <div className="alertas-notif-amount">
                        <dt>Saldo actual</dt>
                        <dd>
                          <SignedAmount value={item.saldo_actual}>
                            {formatCurrency(item.saldo_actual, item.divisa ?? 'EUR')}
                          </SignedAmount>
                        </dd>
                      </div>
                      <div className="alertas-notif-amount">
                        <dt>{plazoVencido ? 'Vencimiento' : 'Saldo mínimo'}</dt>
                        <dd>
                          {plazoVencido ? (
                            item.fecha_vencimiento ? formatDate(item.fecha_vencimiento) : 'Sin fecha'
                          ) : (
                            <SignedAmount value={item.saldo_minimo}>
                              {formatCurrency(item.saldo_minimo, item.divisa ?? 'EUR')}
                            </SignedAmount>
                          )}
                        </dd>
                      </div>
                    </dl>
                  </div>
                  <Link className="alertas-notif-action" to={`/cuentas/${item.cuenta_id}`}>
                    Abrir cuenta
                  </Link>
                </li>
              );
            })}
          </ul>
        ) : null}
      </article>

      {isAdmin ? (
        <>
          <article className="alertas-card">
            <div className="users-section-header">
              <div>
                <h2>Alerta global</h2>
                <p>Aplica cuando una cuenta no tiene alerta específica.</p>
              </div>
            </div>

            {configLoading ? <PageSkeleton variant="inline" label="Cargando configuración..." /> : null}

            <form className="alertas-form" onSubmit={saveGlobalAlert}>
              <label>
                Saldo mínimo global
                <input
                  type="text"
                  inputMode="decimal"
                  autoComplete="off"
                  value={globalSaldo}
                  onChange={(event) => setGlobalSaldo(event.target.value)}
                />
              </label>
              <label className="config-check">
                <input
                  type="checkbox"
                  checked={globalForm.activa}
                  onChange={(event) => setGlobalForm({ ...globalForm, activa: event.target.checked })}
                />
                Activa
              </label>
              <div className="alertas-destinatarios">
                <h3>Destinatarios</h3>
                {usuarios.map((user) => (
                  <label key={user.id} className="users-check-row-item">
                    <input
                      type="checkbox"
                      checked={globalForm.destinatario_usuario_ids.includes(user.id)}
                      onChange={() => toggleDestinatario(user.id, globalForm, setGlobalForm)}
                    />
                    {user.nombre_completo} ({user.email})
                  </label>
                ))}
              </div>
              <button type="submit" className="button-primary" disabled={saving || configLoading}>
                {onlyGlobalAlert ? 'Actualizar global' : 'Crear global'}
              </button>
            </form>
          </article>

          <article className="alertas-card">
            <h2>{editingTipoAlertId ? 'Editar alerta por tipo de titular' : 'Nueva alerta por tipo de titular'}</h2>

            <form className="alertas-form" onSubmit={saveTipoAlert}>
              <AppSelect
                label="Tipo de titular"
                value={tipoForm.tipo_titular ?? 'AUTONOMO'}
                options={tipoTitularOptions}
                onChange={(next) => setTipoForm({ ...tipoForm, tipo_titular: next as TipoTitular })}
              />
              <label>
                Saldo mínimo
                <input
                  type="text"
                  inputMode="decimal"
                  autoComplete="off"
                  value={tipoSaldo}
                  onChange={(event) => setTipoSaldo(event.target.value)}
                />
              </label>
              <label className="config-check">
                <input
                  type="checkbox"
                  checked={tipoForm.activa}
                  onChange={(event) => setTipoForm({ ...tipoForm, activa: event.target.checked })}
                />
                Activa
              </label>
              <div className="alertas-destinatarios">
                <h3>Destinatarios</h3>
                {usuarios.map((user) => (
                  <label key={user.id} className="users-check-row-item">
                    <input
                      type="checkbox"
                      checked={tipoForm.destinatario_usuario_ids.includes(user.id)}
                      onChange={() => toggleDestinatario(user.id, tipoForm, setTipoForm)}
                    />
                    {user.nombre_completo} ({user.email})
                  </label>
                ))}
              </div>
              <div className="alertas-form-actions">
                <button type="submit" className="button-primary" disabled={saving || configLoading}>
                  {editingTipoAlertId ? 'Guardar cambios' : 'Crear alerta'}
                </button>
                {editingTipoAlertId ? (
                  <button
                    type="button"
                    className="button-secondary"
                    onClick={() => {
                      setEditingTipoAlertId(null);
                      setTipoForm({ ...EMPTY_FORM, tipo_titular: 'AUTONOMO' });
                      setTipoSaldo('0');
                    }}
                  >
                    Cancelar edición
                  </button>
                ) : null}
              </div>
            </form>
          </article>

          <article className="alertas-card">
            <h2>{editingCuentaAlertId ? 'Editar alerta por cuenta' : 'Nueva alerta por cuenta'}</h2>

            <form className="alertas-form" onSubmit={saveCuentaAlert}>
              <AppSelect
                label="Cuenta"
                value={cuentaForm.cuenta_id ?? ''}
                options={[
                  { value: '', label: 'Seleccionar cuenta' },
                  ...availableCuentas.map((cuenta) => ({
                    value: cuenta.id,
                    label: `${cuenta.titular_nombre} - ${cuenta.nombre} (${cuenta.divisa})`,
                  })),
                ]}
                onChange={(next) =>
                  setCuentaForm({
                    ...cuentaForm,
                    cuenta_id: next || null,
                  })
                }
              />
              <label>
                Saldo mínimo
                <input
                  type="text"
                  inputMode="decimal"
                  autoComplete="off"
                  value={cuentaSaldo}
                  onChange={(event) => setCuentaSaldo(event.target.value)}
                />
              </label>
              <label className="config-check">
                <input
                  type="checkbox"
                  checked={cuentaForm.activa}
                  onChange={(event) => setCuentaForm({ ...cuentaForm, activa: event.target.checked })}
                />
                Activa
              </label>
              <div className="alertas-destinatarios">
                <h3>Destinatarios</h3>
                {usuarios.map((user) => (
                  <label key={user.id} className="users-check-row-item">
                    <input
                      type="checkbox"
                      checked={cuentaForm.destinatario_usuario_ids.includes(user.id)}
                      onChange={() => toggleDestinatario(user.id, cuentaForm, setCuentaForm)}
                    />
                    {user.nombre_completo} ({user.email})
                  </label>
                ))}
              </div>
              <div className="alertas-form-actions">
                <button type="submit" className="button-primary" disabled={saving || configLoading || availableCuentas.length === 0}>
                  {editingCuentaAlertId ? 'Guardar cambios' : 'Crear alerta'}
                </button>
                {editingCuentaAlertId ? (
                  <button
                    type="button"
                    className="button-secondary"
                    onClick={() => {
                      setEditingCuentaAlertId(null);
                      setCuentaForm(EMPTY_FORM);
                      setCuentaSaldo('0');
                    }}
                  >
                    Cancelar edición
                  </button>
                ) : null}
              </div>
            </form>
          </article>

          <article className="alertas-card">
            <h2>Alertas por tipo de titular</h2>
            {configLoading ? <PageSkeleton variant="table" rows={5} columns={6} label="Cargando alertas configuradas..." /> : null}

            {!configLoading && tipoAlerts.length === 0 ? (
              <p className="import-muted">No hay alertas por tipo configuradas.</p>
            ) : null}

            {tipoAlerts.length > 0 ? (
              <div className="config-table-wrap">
                <table className="table-stack-mobile">
                  <caption className="sr-only">Alertas por tipo de titular</caption>
                  <thead>
                    <tr>
                      <th scope="col">Alcance</th>
                      <th scope="col">Mínimo</th>
                      <th scope="col">Activa</th>
                      <th scope="col">Destinatarios</th>
                      <th scope="col">Última alerta</th>
                      <th scope="col">Acciones</th>
                    </tr>
                  </thead>
                  <tbody>
                    {tipoAlerts.map((item) => (
                      <tr key={item.id}>
                        <td data-label="Alcance">Tipo: {tipoTitularOptions.find((option) => option.value === item.tipo_titular)?.label ?? item.tipo_titular}</td>
                        <td data-label="Mínimo"><SignedAmount value={item.saldo_minimo}>{formatCurrency(item.saldo_minimo, item.divisa ?? 'EUR')}</SignedAmount></td>
                        <td data-label="Activa">{item.activa ? 'Sí' : 'No'}</td>
                        <td data-label="Destinatarios">{item.destinatarios.map((d) => d.nombre_completo).join(', ') || '—'}</td>
                        <td data-label="Última alerta">{item.fecha_ultima_alerta ? formatDateTime(item.fecha_ultima_alerta) : '—'}</td>
                        <td data-label="Acciones">
                          <div className="users-row-actions">
                            <button type="button" onClick={() => editTipoAlert(item)} aria-label={`Editar alerta por tipo ${item.tipo_titular}`}>
                              Editar
                            </button>
                            <button type="button" className="button-danger" onClick={() => setDeleteTarget(item)} disabled={saving} aria-label={`Eliminar alerta por tipo ${item.tipo_titular}`}>
                              Eliminar alerta
                            </button>
                          </div>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            ) : null}
          </article>

          <article className="alertas-card">
            <h2>Alertas por cuenta</h2>
            {configLoading ? <PageSkeleton variant="table" rows={5} columns={8} label="Cargando alertas configuradas..." /> : null}

            {!configLoading && cuentaAlerts.length === 0 ? (
              <p className="import-muted">No hay alertas por cuenta configuradas.</p>
            ) : null}

            {cuentaAlerts.length > 0 ? (
              <div className="config-table-wrap">
                <table className="table-stack-mobile">
                  <caption className="sr-only">Alertas por cuenta</caption>
                  <thead>
                  <tr>
                    <th scope="col">Titular</th>
                    <th scope="col">Cuenta</th>
                    <th scope="col">Divisa</th>
                    <th scope="col">Mínimo</th>
                    <th scope="col">Activa</th>
                    <th scope="col">Destinatarios</th>
                      <th scope="col">Última alerta</th>
                    <th scope="col">Acciones</th>
                  </tr>
                </thead>
                <tbody>
                  {cuentaAlerts.map((item) => (
                    <tr key={item.id}>
                        <td data-label="Titular">{item.titular_nombre ?? '—'}</td>
                        <td data-label="Cuenta">{item.cuenta_nombre ?? '—'}</td>
                        <td data-label="Divisa">{item.divisa ?? '—'}</td>
                        <td data-label="Mínimo"><SignedAmount value={item.saldo_minimo}>{formatCurrency(item.saldo_minimo, item.divisa ?? 'EUR')}</SignedAmount></td>
                        <td data-label="Activa">{item.activa ? 'Sí' : 'No'}</td>
                        <td data-label="Destinatarios">{item.destinatarios.map((d) => d.nombre_completo).join(', ') || '—'}</td>
                        <td data-label="Última alerta">{item.fecha_ultima_alerta ? formatDateTime(item.fecha_ultima_alerta) : '—'}</td>
                        <td data-label="Acciones">
                          <div className="users-row-actions">
                            <button type="button" onClick={() => editCuentaAlert(item)} aria-label={`Editar alerta de cuenta ${item.cuenta_nombre ?? 'sin nombre'}`}>
                              Editar
                            </button>
                            <button type="button" className="button-danger" onClick={() => setDeleteTarget(item)} disabled={saving} aria-label={`Eliminar alerta de cuenta ${item.cuenta_nombre ?? 'sin nombre'}`}>
                              Eliminar alerta
                            </button>
                          </div>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            ) : null}
          </article>
        </>
      ) : null}

      <ConfirmDialog
        open={deleteTarget !== null}
        title="Eliminar alerta"
        message={
          deleteTarget?.cuenta_nombre
            ? `Vas a eliminar la alerta de ${deleteTarget.cuenta_nombre}.`
            : deleteTarget?.tipo_titular
              ? `Vas a eliminar la alerta para titulares de tipo ${deleteTarget.tipo_titular}.`
              : 'Vas a eliminar la alerta global.'
        }
        confirmLabel="Eliminar alerta"
        tone="reversible"
        loadingLabel="Eliminando..."
        loading={saving}
        onCancel={() => setDeleteTarget(null)}
        onConfirm={async () => {
          if (!deleteTarget) return;
          await deleteAlert(deleteTarget.id);
          setDeleteTarget(null);
        }}
      />
    </section>
  );
}
