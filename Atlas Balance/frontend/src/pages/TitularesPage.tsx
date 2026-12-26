import { lazy, Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { Link, useNavigate } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { AppSelect } from '@/components/common/AppSelect';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import { EmptyState } from '@/components/common/EmptyState';
import { PageSizeSelect } from '@/components/common/PageSizeSelect';
import { Pagination } from '@/components/common/Pagination';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { SignedAmount } from '@/components/common/SignedAmount';
import { EvolucionCard } from '@/components/dashboard/EvolucionCard';
import { DivisaSelector } from '@/components/dashboard/DivisaSelector';
import { PeriodoSelector } from '@/components/dashboard/PeriodoSelector';
import { SaldoPorDivisaCard } from '@/components/dashboard/SaldoPorDivisaCard';
import Modal from '@/components/common/Modal';
import { useConfirmDialog } from '@/hooks/useConfirmDialog';
import { useDebouncedValue } from '@/hooks/useDebouncedValue';
import { useUnsavedChanges } from '@/hooks/useUnsavedChanges';
import api from '@/services/api';
import { QUERY_STALE_TIMES } from '@/services/queryClient';
import { queryKeys } from '@/queries/queryKeys';
import { useAuthStore } from '@/stores/authStore';
import { usePaisScopeStore } from '@/stores/paisScopeStore';
import { usePermisosStore } from '@/stores/permisosStore';
import type {
  DashboardEvolucion,
  DashboardPrincipal,
  DashboardSaldosDivisa,
  PaginatedResponse,
  PeriodoDashboard,
  TipoTitular,
  Titular,
} from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';
import { formatCurrency } from '@/utils/formatters';
import { crearSecuenciaPeticion, type SecuenciaPeticion } from '@/utils/peticionSecuencial';
import '@/styles/layout/routes/titulares.css';

const TitularSaldoBarChart = lazy(() => import('@/components/dashboard/TitularSaldoBarChart'));

interface TitularCard extends Titular {
  cuentas_count: number;
  deleted_at: string | null;
}

interface TitularFormState {
  nombre: string;
  tipo: TipoTitular;
  notas: string;
}

interface DeleteCandidate {
  id: string;
  nombre: string;
}

const emptyForm: TitularFormState = {
  nombre: '',
  tipo: 'EMPRESA',
  notas: '',
};

function getTitularInitials(nombre: string) {
  const initials = nombre
    .trim()
    .split(/\s+/)
    .slice(0, 2)
    .map((part) => part[0]?.toUpperCase())
    .join('');

  return initials || 'T';
}

const tipoTitularLabels: Record<string, string> = {
  EMPRESA: 'Empresa',
  AUTONOMO: 'Autónomo',
  PARTICULAR: 'Particular',
};

function formatTipoTitular(value?: string | null) {
  if (!value) return 'Sin dato';
  return tipoTitularLabels[value] ?? value;
}

export default function TitularesPage() {
  const navigate = useNavigate();
  const usuario = useAuthStore((state) => state.usuario);
  const canViewDashboard = usePermisosStore((state) => state.canViewDashboard);
  usePermisosStore((state) => state.permisos);
  const isAdmin = usuario?.rol === 'ADMIN';
  const canSeeDashboard = usuario?.rol === 'ADMIN' || canViewDashboard();
  const selectedPaisId = usePaisScopeStore((state) => state.selectedPaisId);

  const [items, setItems] = useState<TitularCard[]>([]);
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(24);
  const [totalPages, setTotalPages] = useState(1);
  const [search, setSearch] = useState('');
  const [tipoFilter, setTipoFilter] = useState('');
  const [incluirEliminados, setIncluirEliminados] = useState(false);
  const debouncedSearch = useDebouncedValue(search);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [formError, setFormError] = useState<string | null>(null);

  const [periodo, setPeriodo] = useState<PeriodoDashboard>('1m');
  const [divisaPrincipal, setDivisaPrincipal] = useState('EUR');

  const principalQuery = useQuery({
    queryKey: queryKeys.dashboard.principal({ usuarioId: usuario?.id ?? '', paisId: selectedPaisId || null, divisaPrincipal }),
    queryFn: ({ signal }) =>
      api.get<DashboardPrincipal>('/dashboard/principal', {
        params: { divisaPrincipal, paisId: selectedPaisId || undefined },
        signal,
      }).then((res) => res.data),
    enabled: Boolean(canSeeDashboard && usuario?.id),
    staleTime: QUERY_STALE_TIMES.DASHBOARD_MS,
  });

  const evolucionQuery = useQuery({
    queryKey: queryKeys.dashboard.evolucion({ usuarioId: usuario?.id ?? '', paisId: selectedPaisId || null, divisaPrincipal, periodo }),
    queryFn: ({ signal }) =>
      api.get<DashboardEvolucion>('/dashboard/evolucion', {
        params: { periodo, divisaPrincipal, paisId: selectedPaisId || undefined },
        signal,
      }).then((res) => res.data),
    enabled: Boolean(canSeeDashboard && usuario?.id),
    staleTime: QUERY_STALE_TIMES.DASHBOARD_MS,
  });

  const saldosDivisaQuery = useQuery({
    queryKey: queryKeys.dashboard.saldosDivisa({ usuarioId: usuario?.id ?? '', paisId: selectedPaisId || null, divisaPrincipal }),
    queryFn: ({ signal }) =>
      api.get<DashboardSaldosDivisa>('/dashboard/saldos-divisa', {
        params: { divisaPrincipal, paisId: selectedPaisId || undefined },
        signal,
      }).then((res) => res.data),
    enabled: Boolean(canSeeDashboard && usuario?.id),
    staleTime: QUERY_STALE_TIMES.DASHBOARD_MS,
  });

  const principal = principalQuery.data ?? null;
  const evolucion = evolucionQuery.data ?? null;
  const saldosDivisa = saldosDivisaQuery.data ?? null;
  const dashboardLoading = principalQuery.isLoading || evolucionQuery.isLoading || saldosDivisaQuery.isLoading;
  const dashboardError =
    principalQuery.error ? extractErrorMessage(principalQuery.error, 'No se pudo cargar el dashboard de titulares.') :
    evolucionQuery.error ? extractErrorMessage(evolucionQuery.error, 'No se pudo cargar el dashboard de titulares.') :
    saldosDivisaQuery.error ? extractErrorMessage(saldosDivisaQuery.error, 'No se pudo cargar el dashboard de titulares.') :
    null;

  useEffect(() => {
    if (principal?.divisa_principal && principal.divisa_principal !== divisaPrincipal) {
      setDivisaPrincipal(principal.divisa_principal);
    }
  }, [principal, divisaPrincipal]);

  const [editingId, setEditingId] = useState<string | null>(null);
  const [form, setForm] = useState<TitularFormState>(emptyForm);
  const [isFormModalOpen, setIsFormModalOpen] = useState(false);
  const formBaselineRef = useRef<string | null>(null);
  const { confirm: confirmDiscard, dialogProps: discardDialogProps } = useConfirmDialog();
  const isFormDirty = isFormModalOpen && formBaselineRef.current !== null && JSON.stringify(form) !== formBaselineRef.current;
  useUnsavedChanges(isFormDirty);
  const [saving, setSaving] = useState(false);
  const [deleteCandidate, setDeleteCandidate] = useState<DeleteCandidate | null>(null);

  const chartRows = useMemo(
    () => principal?.saldos_por_titular ?? [],
    [principal?.saldos_por_titular],
  );

  const divisaOptions = useMemo(() => {
    const options = new Set<string>();
    Object.keys(principal?.saldos_por_divisa ?? {}).forEach((item) => options.add(item));
    if (principal?.divisa_principal) {
      options.add(principal.divisa_principal);
    }
    if (options.size === 0) {
      options.add('EUR');
      options.add('USD');
      options.add('MXN');
      options.add('DOP');
    }

    return Array.from(options).sort();
  }, [principal]);

  const saldoTitularById = useMemo(
    () => new Map((principal?.saldos_por_titular ?? []).map((item) => [item.titular_id, item.total_convertido])),
    [principal],
  );

  const saldoDivisa = principal?.divisa_principal ?? divisaPrincipal;

  // Una respuesta que llega fuera de orden (el usuario cambia de filtro o de
  // pagina mientras la peticion esta en vuelo) no debe pisar la vigente ni
  // apagar su estado de carga.
  const secuenciaTitularesRef = useRef<SecuenciaPeticion>(crearSecuenciaPeticion());

  const loadTitulares = async () => {
    const secuencia = secuenciaTitularesRef.current.siguiente();
    setLoading(true);
    setError(null);
    try {
      const { data } = await api.get<PaginatedResponse<TitularCard>>('/titulares', {
        params: {
          page,
          pageSize,
          search: debouncedSearch || undefined,
          tipoTitular: tipoFilter || undefined,
          paisId: selectedPaisId || undefined,
          incluirEliminados: incluirEliminados && isAdmin,
          sortBy: 'nombre',
          sortDir: 'asc',
        },
      });
      if (!secuenciaTitularesRef.current.esActual(secuencia)) {
        return;
      }
      setItems(data.data ?? []);
      setTotalPages(Math.max(data.total_pages ?? 1, 1));
    } catch (err) {
      if (!secuenciaTitularesRef.current.esActual(secuencia)) {
        return;
      }
      setError(extractErrorMessage(err, 'No se pudieron cargar titulares'));
    } finally {
      if (secuenciaTitularesRef.current.esActual(secuencia)) {
        setLoading(false);
      }
    }
  };

  useEffect(() => {
    void loadTitulares();
    // eslint-disable-next-line react-hooks/exhaustive-deps -- recarga controlada por filtros y paginacion
  }, [page, pageSize, debouncedSearch, tipoFilter, selectedPaisId, incluirEliminados, isAdmin]);

  useEffect(() => {
    setPage(1);
  }, [selectedPaisId]);

  const resetForm = () => {
    setEditingId(null);
    setForm(emptyForm);
  };

  const openCreateModal = () => {
    setEditingId(null);
    setForm(emptyForm);
    formBaselineRef.current = JSON.stringify(emptyForm);
    setFormError(null);
    setIsFormModalOpen(true);
  };

  const closeFormModal = async () => {
    if (saving) {
      return;
    }

    if (isFormDirty) {
      const discard = await confirmDiscard({
        title: 'Descartar cambios',
        message: 'Tienes cambios sin guardar en este titular. Si cierras, se perderán. ¿Descartar?',
        confirmLabel: 'Descartar',
        tone: 'reversible',
        cancelLabel: 'Seguir editando',
      });
      if (!discard) {
        return;
      }
    }

    formBaselineRef.current = null;
    setIsFormModalOpen(false);
    setFormError(null);
    resetForm();
  };

  const startEdit = async (id: string) => {
    setSaving(true);
    setError(null);
    setFormError(null);
    try {
      const { data } = await api.get<TitularCard>(`/titulares/${id}`, {
        params: { incluirEliminados: true },
      });
      setEditingId(id);
      const loadedForm: TitularFormState = {
        nombre: data.nombre ?? '',
        tipo: (data.tipo ?? 'EMPRESA') as TipoTitular,
        notas: data.notas ?? '',
      };
      setForm(loadedForm);
      formBaselineRef.current = JSON.stringify(loadedForm);
      setIsFormModalOpen(true);
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo cargar titular'));
    } finally {
      setSaving(false);
    }
  };

  const save = async () => {
    if (!isAdmin) return;
    if (!form.nombre.trim()) {
      setFormError('Escribe el nombre del titular.');
      return;
    }

    setSaving(true);
    setFormError(null);
    const payload = {
      nombre: form.nombre.trim(),
      tipo: form.tipo,
      notas: form.notas.trim() || null,
    };

    try {
      if (editingId) {
        await api.put(`/titulares/${editingId}`, payload);
      } else {
        await api.post('/titulares', payload);
      }
      resetForm();
      setIsFormModalOpen(false);
      await loadTitulares();
    } catch (err) {
      setFormError(extractErrorMessage(err, 'No se pudo guardar titular'));
    } finally {
      setSaving(false);
    }
  };

  const remove = async () => {
    if (!isAdmin || !deleteCandidate) return;
    setSaving(true);
    setError(null);
    try {
      await api.delete(`/titulares/${deleteCandidate.id}`);
      setDeleteCandidate(null);
      await loadTitulares();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo eliminar titular'));
    } finally {
      setSaving(false);
    }
  };

  const restore = async (id: string) => {
    if (!isAdmin) return;
    try {
      await api.post(`/titulares/${id}/restaurar`);
      await loadTitulares();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo restaurar titular'));
    }
  };

  return (
    <section className="entity-page titulares-page page">
      <header className="entity-header page-header">
        <div className="page-header__lead">
          <h1 className="page-header__title">Titulares</h1>
          <p className="page-header__subtitle">Personas y empresas que agrupan cuentas, saldos y permisos.</p>
        </div>
        {isAdmin && <button type="button" className="button-primary" onClick={openCreateModal}>Nuevo titular</button>}
      </header>

      {canSeeDashboard ? (
        <section className="dashboard-card titulares-dashboard-card">
          <header className="dashboard-card-header titulares-dashboard-header">
            <div>
              <h2>Saldos por titular</h2>
              <p className="dashboard-subtitle">Vista de saldos por titular y evolución consolidada.</p>
            </div>
            <div className="dashboard-toolbar-actions">
              <PeriodoSelector value={periodo} onChange={setPeriodo} />
              <DivisaSelector value={principal?.divisa_principal ?? divisaPrincipal} options={divisaOptions} onChange={setDivisaPrincipal} />
            </div>
          </header>

          {dashboardError ? <p className="auth-error" role="alert">{dashboardError}</p> : null}
          {dashboardLoading ? <PageSkeleton variant="inline" label="Cargando dashboard de titulares..." /> : null}

          {!dashboardLoading && !dashboardError && principal ? (
            <>
              <div className="titulares-chart-wrap">
                {chartRows.length === 0 ? (
                  <EmptyState
                    title="No hay titulares con saldo visible."
                    subtitle="Importa movimientos o revisa permisos para poblar este resumen."
                  />
                ) : (
                  <Suspense fallback={<PageSkeleton variant="inline" label="Cargando gráfica..." />}>
                    <TitularSaldoBarChart rows={chartRows} divisa={principal.divisa_principal} />
                  </Suspense>
                )}
              </div>

              <div className="titulares-balance-list" aria-label={`Saldos por titular en ${principal.divisa_principal}`}>
                <div className="titulares-balance-heading" aria-hidden="true">
                  <span>Titular</span>
                  <span>Saldo total ({principal.divisa_principal})</span>
                  <span>Detalle</span>
                </div>

                {principal.saldos_por_titular.map((item) => (
                  <Link
                    className="titulares-balance-row"
                    key={item.titular_id}
                    to={`/dashboard/titular/${item.titular_id}?periodo=${periodo}&divisa=${principal.divisa_principal}`}
                    aria-label={`Abrir dashboard de ${item.titular_nombre}`}
                  >
                    <span className="titulares-balance-owner">
                      <span className="titulares-balance-avatar" aria-hidden="true">
                        {getTitularInitials(item.titular_nombre)}
                      </span>
                      <span className="titulares-balance-name">{item.titular_nombre}</span>
                    </span>
                    <SignedAmount value={item.total_convertido}>
                      {formatCurrency(item.total_convertido, principal.divisa_principal)}
                    </SignedAmount>
                    <span className="titulares-balance-open" aria-hidden="true">Abrir</span>
                  </Link>
                ))}
              </div>

              {evolucion ? (
                <EvolucionCard
                  puntos={evolucion.puntos}
                  divisa={principal.divisa_principal}
                  colors={principal.chart_colors}
                  divisasSinTipoCambio={evolucion.divisas_sin_tipo_cambio}
                />
              ) : null}

              {saldosDivisa ? (
                <div className="titulares-divisa-banners">
                  <SaldoPorDivisaCard items={saldosDivisa.divisas} divisaPrincipal={saldosDivisa.divisa_principal} />
                </div>
              ) : null}
            </>
          ) : null}
        </section>
      ) : null}

      <div className="entity-filters">
        <input
          type="search"
          autoComplete="off"
          autoCapitalize="none"
          autoCorrect="off"
          spellCheck={false}
          enterKeyHint="search"
          aria-label="Buscar titular"
          placeholder="Buscar titular"
          value={search}
          onChange={(e) => {
            setPage(1);
            setSearch(e.target.value);
          }}
        />
        <PageSizeSelect
          value={pageSize}
          options={[12, 24, 48]}
          onChange={(next) => {
            setPage(1);
            setPageSize(next);
          }}
        />
        <AppSelect
          ariaLabel="Tipo de titular"
          value={tipoFilter}
          options={[
            { value: '', label: 'Todos los tipos' },
            { value: 'EMPRESA', label: 'Empresa' },
            { value: 'AUTONOMO', label: 'Autónomo' },
            { value: 'PARTICULAR', label: 'Particular' },
          ]}
          onChange={(next) => {
            setPage(1);
            setTipoFilter(next);
          }}
        />
        {isAdmin && (
          <label>
            <input
              type="checkbox"
              checked={incluirEliminados}
              onChange={(e) => {
                setPage(1);
                setIncluirEliminados(e.target.checked);
              }}
            />
            Ver eliminados
          </label>
        )}
      </div>

      {error && <p className="auth-error" role="alert">{error}</p>}

      <div className="entity-grid">
        <div className="entity-cards">
          {loading ? (
            <div className="import-muted">
              <PageSkeleton variant="table" rows={3} columns={3} label="Cargando titulares..." />
            </div>
          ) : null}
          {!loading && items.length === 0 ? (
            <EmptyState
              title="No hay titulares con estos filtros."
              subtitle="Ajusta la búsqueda o crea un titular nuevo."
            />
          ) : null}
          {!loading && items.map((item) => {
            const saldoTotal = saldoTitularById.get(item.id);

            return (
              <article className="titular-card" key={item.id}>
                <div className="titular-card-title">
                  <h3>{item.nombre}</h3>
                  <span className="pill">{formatTipoTitular(item.tipo)}</span>
                </div>
                <div className="titular-card-meta">
                  <div className="titular-card-meta-item titular-card-notes">
                    <span className="cuenta-card-meta-label">Notas</span>
                    <strong className="cuenta-card-meta-value">{item.notas || 'Sin notas'}</strong>
                  </div>
                  <div className="titular-card-meta-item">
                    <span className="cuenta-card-meta-label">Estado</span>
                    <strong className="cuenta-card-meta-value">{item.deleted_at ? 'Eliminado' : 'Activo'}</strong>
                  </div>
                  <div className="titular-card-meta-item titular-card-balance">
                    <span className="cuenta-card-meta-label">Saldo total</span>
                    {typeof saldoTotal === 'number' ? (
                      <SignedAmount value={saldoTotal}>
                        {formatCurrency(saldoTotal, saldoDivisa)}
                      </SignedAmount>
                    ) : (
                      <strong className="cuenta-card-meta-value">Sin saldo</strong>
                    )}
                  </div>
                </div>
                <div className="entity-row-actions">
                  {canSeeDashboard && !item.deleted_at ? (
                    <button
                      type="button"
                      className="titular-open-button"
                      onClick={() => navigate(`/dashboard/titular/${item.id}?periodo=${periodo}&divisa=${principal?.divisa_principal ?? divisaPrincipal}`)}
                      aria-label={`Abrir dashboard de titular ${item.nombre}`}
                    >
                      Abrir
                    </button>
                  ) : null}
                  {isAdmin ? (
                    <button type="button" onClick={() => startEdit(item.id)} disabled={saving} aria-label={`Editar titular ${item.nombre}`}>Editar</button>
                  ) : null}
                  {isAdmin && !item.deleted_at ? (
                    <button
                      type="button"
                      className="button-danger"
                      onClick={() => setDeleteCandidate({ id: item.id, nombre: item.nombre })}
                      disabled={saving}
                      aria-label={`Eliminar titular ${item.nombre}`}
                    >
                      Eliminar
                    </button>
                  ) : null}
                  {isAdmin && item.deleted_at ? (
                    <button type="button" onClick={() => restore(item.id)} disabled={saving} aria-label={`Restaurar titular ${item.nombre}`}>Restaurar</button>
                  ) : null}
                </div>
              </article>
            );
          })}
          <Pagination
            label={<>Página {page} / {totalPages}</>}
            onPrev={() => setPage((p) => Math.max(1, p - 1))}
            onNext={() => setPage((p) => Math.min(totalPages, p + 1))}
            prevDisabled={page <= 1}
            nextDisabled={page >= totalPages}
          />
        </div>
      </div>

      {isAdmin ? (
        <Modal
          open={isFormModalOpen}
          onClose={() => void closeFormModal()}
          titleId="titulares-modal-title"
          title={editingId ? 'Editar titular' : 'Nuevo titular'}
          subtitle="Alta y edición de titulares usados para agrupar cuentas y permisos."
          variant="fullscreen-mobile"
          panelClassName="users-modal modal-form"
          headerClassName="users-modal-header"
          bareBody
          busy={saving}
          closeButtonClassName="users-modal-close"
          closeLabel="Cerrar modal de titular"
        >
          <form
            className="users-modal-body modal-form-body"
            onSubmit={(e) => {
              e.preventDefault();
              void save();
            }}
          >
            {formError ? <p className="auth-error" role="alert">{formError}</p> : null}

            <section className="users-modal-section">
              <h3>Datos del titular</h3>
              <div className="users-form-grid">
                <label>
                  <span>Nombre</span>
                  <input value={form.nombre} onChange={(e) => setForm((f) => ({ ...f, nombre: e.target.value }))} />
                </label>

                <AppSelect
                  label="Tipo"
                  value={form.tipo}
                  options={[
                    { value: 'EMPRESA', label: 'Empresa' },
                    { value: 'AUTONOMO', label: 'Autónomo' },
                    { value: 'PARTICULAR', label: 'Particular' },
                  ]}
                  onChange={(next) => setForm((f) => ({ ...f, tipo: next as TipoTitular }))}
                />

                <label className="modal-form-wide-field">
                  <span>Notas</span>
                  <textarea rows={4} value={form.notas} onChange={(e) => setForm((f) => ({ ...f, notas: e.target.value }))} />
                </label>
              </div>
            </section>

            <div className="users-form-actions modal-form-actions">
              <button type="button" className="button-secondary" onClick={() => void closeFormModal()} disabled={saving}>Cancelar</button>
              <button type="submit" className="button-primary" disabled={saving}>{saving ? 'Guardando...' : 'Guardar'}</button>
            </div>
          </form>
        </Modal>
      ) : null}

      <ConfirmDialog
        open={!!deleteCandidate}
        title="Eliminar titular"
        message={
          deleteCandidate
            ? `Vas a enviar a papelera a ${deleteCandidate.nombre}. Las cuentas asociadas quedarán ocultas y la acción se auditará.`
            : ''
        }
        confirmLabel="Confirmar eliminación"
        tone="reversible"
        loadingLabel="Enviando..."
        loading={saving}
        onCancel={() => setDeleteCandidate(null)}
        onConfirm={remove}
      />
      <ConfirmDialog {...discardDialogProps} />
    </section>
  );
}
