import { useEffect, useMemo, useRef, useState } from 'react';
import { AppSelect } from '@/components/common/AppSelect';
import { EmptyState } from '@/components/common/EmptyState';
import { Pagination } from '@/components/common/Pagination';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { SignedAmount } from '@/components/common/SignedAmount';
import { useInvalidateAfterMutation } from '@/hooks/queries/useInvalidateAfterMutation';
import api from '@/services/api';
import { usePaisScopeStore } from '@/stores/paisScopeStore';
import { usePermisosStore } from '@/stores/permisosStore';
import type { PaginatedResponse, RevisionComisionItem, RevisionEstadoComision, RevisionEstadoSeguro, RevisionSeguroItem, VerificarDevolucionResponse } from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';
import { formatCurrency, formatDate } from '@/utils/formatters';
import { Check, RotateCcw, X } from 'lucide-react';
import '@/styles/layout/routes/revision.css';

type RevisionTab = 'comisiones' | 'seguros';
type EstadoFiltro = 'TODAS' | 'PENDIENTE' | 'DEVUELTA' | 'CORRECTO' | 'DESCARTADA';

export default function RevisionPage() {
  const selectedPaisId = usePaisScopeStore((state) => state.selectedPaisId);
  const [tab, setTab] = useState<RevisionTab>('comisiones');
  const [estado, setEstado] = useState<EstadoFiltro>('TODAS');
  const [comisiones, setComisiones] = useState<RevisionComisionItem[]>([]);
  const [seguros, setSeguros] = useState<RevisionSeguroItem[]>([]);
  const [loading, setLoading] = useState(true);
  const [busyId, setBusyId] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(50);
  const [total, setTotal] = useState(0);
  const [totalPages, setTotalPages] = useState(0);
  // LOTE 6 (D-13): el backend revisa con `puede_revisar_lineas` O
  // `puede_editar_lineas` (UserAccessService.CanReviewCuentaAsync). Con solo
  // `puede_editar_lineas` se ocultaban acciones que el backend permite.
  const canRevisarCuenta = usePermisosStore((state) => state.canRevisarCuenta);
  usePermisosStore((state) => state.permisos);
  const invalidate = useInvalidateAfterMutation();

  // V-02.08: guard anti-carrera. Sin el, cambiar rapido de pagina/filtro podia
  // dejar pintada la respuesta de una peticion antigua que llegaba ultima.
  const loadRequestIdRef = useRef(0);

  // `aviso` es el mensaje que la accion en curso quiere dejar en pantalla: la
  // recarga no puede borrarlo. Si la propia recarga falla, su error manda
  // sobre el aviso (no puede quedar tapado).
  const load = async (aviso: string | null = null) => {
    const requestId = ++loadRequestIdRef.current;
    setLoading(true);
    setError(aviso);
    try {
      const params = estado === 'TODAS'
        ? { page, pageSize, paisId: selectedPaisId || undefined }
        : { estado, page, pageSize, paisId: selectedPaisId || undefined };
      if (tab === 'comisiones') {
        const { data } = await api.get<PaginatedResponse<RevisionComisionItem>>('/revision/comisiones', { params });
        if (requestId !== loadRequestIdRef.current) return;
        setComisiones(data?.data ?? []);
        setTotal(data?.total ?? 0);
        setTotalPages(data?.total_pages ?? 0);
      } else {
        const { data } = await api.get<PaginatedResponse<RevisionSeguroItem>>('/revision/seguros', { params });
        if (requestId !== loadRequestIdRef.current) return;
        setSeguros(data?.data ?? []);
        setTotal(data?.total ?? 0);
        setTotalPages(data?.total_pages ?? 0);
      }
    } catch (err) {
      if (requestId !== loadRequestIdRef.current) return;
      setError(extractErrorMessage(err, 'No se pudo cargar la revisión.'));
    } finally {
      if (requestId === loadRequestIdRef.current) {
        setLoading(false);
      }
    }
  };

  useEffect(() => {
    void load();
    // eslint-disable-next-line react-hooks/exhaustive-deps -- tab/filtro controlan la consulta
  }, [tab, estado, page, pageSize, selectedPaisId]);

  useEffect(() => {
    setPage(1);
  }, [selectedPaisId]);

  const filtroOptions = useMemo(() => {
    if (tab === 'comisiones') {
      return [
        { value: 'TODAS', label: 'Todas' },
        { value: 'PENDIENTE', label: 'Pendientes' },
        { value: 'DEVUELTA', label: 'Devueltas' },
        { value: 'DESCARTADA', label: 'Descartadas' },
      ];
    }

    return [
      { value: 'TODAS', label: 'Todos' },
      { value: 'PENDIENTE', label: 'Pendientes' },
      { value: 'CORRECTO', label: 'Correctos' },
      { value: 'DESCARTADA', label: 'Descartados' },
    ];
  }, [tab]);

  const setComisionEstado = async (item: RevisionComisionItem, next: RevisionEstadoComision) => {
    setBusyId(item.extracto_id);
    try {
      await api.patch(`/revision/COMISION/${item.extracto_id}`, { estado: next });
      setComisiones((current) =>
        current.map((row) => (row.extracto_id === item.extracto_id ? { ...row, estado_devolucion: next } : row))
      );
      if (estado !== 'TODAS' && estado !== next) {
        setComisiones((current) => current.filter((row) => row.extracto_id !== item.extracto_id));
      }
      await invalidate('revision');
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo guardar el estado de devolución.'));
    } finally {
      setBusyId(null);
    }
  };

  // V-02.08: empareja la comision con su bonificacion (misma cuenta e importe
  // exacto) y la marca como devuelta en un solo clic. Si el abono ya se asigno
  // a otra comision (409) o no hay candidata, se resincroniza la lista.
  const verificarDevolucion = async (item: RevisionComisionItem) => {
    setBusyId(item.extracto_id);
    setError(null);
    try {
      const { data } = await api.post<VerificarDevolucionResponse>(`/revision/comision/${item.extracto_id}/verificar-devolucion`);
      if (data?.encontrada && data.devolucion_extracto_id) {
        setComisiones((current) =>
          current.map((row) => (
            row.extracto_id === item.extracto_id
              ? {
                  ...row,
                  estado_devolucion: 'DEVUELTA' as RevisionEstadoComision,
                  devolucion_extracto_id: data.devolucion_extracto_id,
                  devolucion_fecha: data.devolucion_fecha ?? row.devolucion_fecha,
                }
              : row
          ))
        );
        if (estado !== 'TODAS' && estado !== 'DEVUELTA') {
          setComisiones((current) => current.filter((row) => row.extracto_id !== item.extracto_id));
        }
      } else {
        // El aviso tiene que sobrevivir a la recarga: si no, el usuario no se
        // entera de por que la comision sigue sin bonificacion.
        await load(data?.message || 'No hay ninguna bonificación candidata para esta comisión.');
      }
      await invalidate('revision');
    } catch (err) {
      await load(extractErrorMessage(err, 'No se pudo verificar la devolución.'));
    } finally {
      setBusyId(null);
    }
  };

  const setSeguroEstado = async (item: RevisionSeguroItem, next: RevisionEstadoSeguro) => {
    setBusyId(item.extracto_id);
    try {
      await api.patch(`/revision/SEGURO/${item.extracto_id}`, { estado: next });
      setSeguros((current) =>
        current.map((row) => (row.extracto_id === item.extracto_id ? { ...row, estado: next } : row))
      );
      if (estado !== 'TODAS' && estado !== next) {
        setSeguros((current) => current.filter((row) => row.extracto_id !== item.extracto_id));
      }
      await invalidate('revision');
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo guardar el estado del seguro.'));
    } finally {
      setBusyId(null);
    }
  };

  return (
    <section className="revision-page page">
      <header className="dashboard-toolbar page-header">
        <div className="page-header__lead">
          <h1 className="page-header__title">Revisión</h1>
          <p className="page-header__subtitle">Detección automática de comisiones y seguros en todos los extractos.</p>
        </div>
        <AppSelect
          className="revision-filter"
          label="Estado"
          value={estado}
          options={filtroOptions}
          onChange={(value) => {
            setEstado(value as EstadoFiltro);
            setPage(1);
          }}
        />
      </header>

      <div className="config-tabs config-tabs--seg" role="group" aria-label="Tipos de revisión">
        <button
          type="button"
          className={tab === 'comisiones' ? 'config-tab config-tab--active' : 'config-tab'}
          aria-pressed={tab === 'comisiones'}
          onClick={() => {
            setTab('comisiones');
            setEstado('TODAS');
            setPage(1);
          }}
        >
          Comisiones
        </button>
        <button
          type="button"
          className={tab === 'seguros' ? 'config-tab config-tab--active' : 'config-tab'}
          aria-pressed={tab === 'seguros'}
          onClick={() => {
            setTab('seguros');
            setEstado('TODAS');
            setPage(1);
          }}
        >
          Seguros
        </button>
      </div>

      {error ? <p className="auth-error" role="alert">{error}</p> : null}

      {loading ? <PageSkeleton rows={5} variant="table" /> : tab === 'comisiones' ? (
        <ComisionesTable
          rows={comisiones}
          busyId={busyId}
          canReviewItem={(item) => canRevisarCuenta(item.cuenta_id, item.titular_id, item.pais_id)}
          onSetEstado={setComisionEstado}
          onVerificar={verificarDevolucion}
        />
      ) : (
        <SegurosTable
          rows={seguros}
          busyId={busyId}
          canReviewItem={(item) => canRevisarCuenta(item.cuenta_id, item.titular_id, item.pais_id)}
          onSetEstado={setSeguroEstado}
        />
      )}

      {!loading && total > 0 ? (
        <Pagination
          className="users-pagination revision-pagination"
          ariaLabel="Paginación de revisión"
          label={<>Página {page} de {totalPages || 1} - {total} movimientos</>}
          onPrev={() => setPage((current) => Math.max(1, current - 1))}
          onNext={() => setPage((current) => current + 1)}
          prevDisabled={page <= 1}
          nextDisabled={totalPages === 0 || page >= totalPages}
          pageSize={{
            value: pageSize,
            options: [25, 50, 100, 200],
            ariaLabel: 'Filas por página de revisión',
            onChange: (next) => {
              setPageSize(next);
              setPage(1);
            },
          }}
        />
      ) : null}
    </section>
  );
}

function ComisionesTable({
  rows,
  busyId,
  canReviewItem,
  onSetEstado,
  onVerificar,
}: {
  rows: RevisionComisionItem[];
  busyId: string | null;
  canReviewItem: (item: RevisionComisionItem) => boolean;
  onSetEstado: (item: RevisionComisionItem, next: RevisionEstadoComision) => void;
  onVerificar: (item: RevisionComisionItem) => void;
}) {
  if (rows.length === 0) {
    return <EmptyState headingLevel="h2" title="Sin comisiones detectadas." subtitle="Ajusta el umbral en Configuración si necesitas afinar la revisión." />;
  }

  return (
    <div className="revision-table-wrap">
      <table className="revision-table">
        <caption className="sr-only">Comisiones detectadas</caption>
        <thead>
          <tr>
            <th scope="col">Titular</th>
            <th scope="col">Cuenta</th>
            <th scope="col">Fecha</th>
            <th scope="col">Monto</th>
            <th scope="col">Concepto</th>
            <th scope="col">Devolución</th>
            <th scope="col">Revisión</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((item) => (
            <tr key={item.extracto_id}>
              <td data-label="Titular">{item.titular}</td>
              <td data-label="Cuenta">{item.cuenta}</td>
              <td data-label="Fecha" className="revision-cell-fixed">{formatDate(item.fecha)}</td>
              <td data-label="Monto" className="revision-cell-money">
                <SignedAmount value={item.monto}>{formatCurrency(item.monto, item.divisa)}</SignedAmount>
              </td>
              <td data-label="Concepto" title={item.concepto}>{item.concepto}</td>
              <td data-label="Devolución" className="revision-cell-fixed" title={item.devolucion_fecha ? `Bonificación del ${formatDate(item.devolucion_fecha)}` : undefined}>
                {item.devolucion_fecha ? formatDate(item.devolucion_fecha) : '—'}
              </td>
              <td data-label="Revisión">
                <RevisionComisionActions
                  item={item}
                  busy={busyId === item.extracto_id}
                  canReview={canReviewItem(item)}
                  onSetEstado={onSetEstado}
                  onVerificar={onVerificar}
                />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function SegurosTable({
  rows,
  busyId,
  canReviewItem,
  onSetEstado,
}: {
  rows: RevisionSeguroItem[];
  busyId: string | null;
  canReviewItem: (item: RevisionSeguroItem) => boolean;
  onSetEstado: (item: RevisionSeguroItem, next: RevisionEstadoSeguro) => void;
}) {
  if (rows.length === 0) {
    return <EmptyState headingLevel="h2" title="Sin seguros detectados." subtitle="No hay movimientos con conceptos de seguros en las cuentas visibles." />;
  }

  return (
    <div className="revision-table-wrap">
      <table className="revision-table">
        <caption className="sr-only">Seguros detectados</caption>
        <thead>
          <tr>
            <th scope="col">Titular</th>
            <th scope="col">Cuenta</th>
            <th scope="col">Fecha</th>
            <th scope="col">Importe</th>
            <th scope="col">Concepto</th>
            <th scope="col">Estado</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((item) => (
            <tr key={item.extracto_id}>
              <td data-label="Titular">{item.titular}</td>
              <td data-label="Cuenta">{item.cuenta}</td>
              <td data-label="Fecha" className="revision-cell-fixed">{formatDate(item.fecha)}</td>
              <td data-label="Importe" className="revision-cell-money">
                <SignedAmount value={item.importe}>{formatCurrency(item.importe, item.divisa)}</SignedAmount>
              </td>
              <td data-label="Concepto" title={item.concepto}>{item.concepto}</td>
              <td data-label="Estado">
                <RevisionSeguroActions
                  item={item}
                  busy={busyId === item.extracto_id}
                  canReview={canReviewItem(item)}
                  onSetEstado={onSetEstado}
                />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function RevisionComisionActions({
  item,
  busy,
  canReview,
  onSetEstado,
  onVerificar,
}: {
  item: RevisionComisionItem;
  busy: boolean;
  canReview: boolean;
  onSetEstado: (item: RevisionComisionItem, next: RevisionEstadoComision) => void;
  onVerificar: (item: RevisionComisionItem) => void;
}) {
  if (!canReview) {
    return <span className="revision-status revision-status--readonly">Solo lectura</span>;
  }

  return (
    <div className="revision-actions">
      {item.estado_devolucion === 'DESCARTADA' ? (
        <span className="revision-status revision-status--discarded">Descartada</span>
      ) : (
        <button
          type="button"
          className={item.estado_devolucion === 'DEVUELTA' ? 'revision-status revision-status--ok' : 'revision-status'}
          disabled={busy}
          onClick={() =>
            onSetEstado(
              item,
              item.estado_devolucion === 'DEVUELTA' ? 'PENDIENTE' : 'DEVUELTA'
            )
          }
        >
          {item.estado_devolucion === 'DEVUELTA' ? 'Devuelta' : 'Pendiente'}
        </button>
      )}
      {item.estado_devolucion === 'PENDIENTE' && item.devolucion_extracto_id && item.devolucion_fecha ? (
        <button
          type="button"
          className="revision-verify-button"
          aria-label={`Verificar devolución del ${formatDate(item.devolucion_fecha)}`}
          title={`Verificar devolución del ${formatDate(item.devolucion_fecha)}`}
          disabled={busy}
          onClick={() => onVerificar(item)}
        >
          <Check aria-hidden="true" />
        </button>
      ) : null}
      <button
        type="button"
        className="revision-discard-button"
        aria-label={item.estado_devolucion === 'DESCARTADA' ? 'Restaurar comisión' : 'No es comisión'}
        title={item.estado_devolucion === 'DESCARTADA' ? 'Restaurar comisión' : 'No es comisión'}
        disabled={busy}
        onClick={() => onSetEstado(item, item.estado_devolucion === 'DESCARTADA' ? 'PENDIENTE' : 'DESCARTADA')}
      >
        {item.estado_devolucion === 'DESCARTADA' ? <RotateCcw aria-hidden="true" /> : <X aria-hidden="true" />}
      </button>
    </div>
  );
}

function RevisionSeguroActions({
  item,
  busy,
  canReview,
  onSetEstado,
}: {
  item: RevisionSeguroItem;
  busy: boolean;
  canReview: boolean;
  onSetEstado: (item: RevisionSeguroItem, next: RevisionEstadoSeguro) => void;
}) {
  if (!canReview) {
    return <span className="revision-status revision-status--readonly">Solo lectura</span>;
  }

  return (
    <div className="revision-actions">
      {item.estado === 'DESCARTADA' ? (
        <span className="revision-status revision-status--discarded">Descartado</span>
      ) : (
        <button
          type="button"
          className={item.estado === 'CORRECTO' ? 'revision-status revision-status--ok' : 'revision-status'}
          disabled={busy}
          onClick={() => onSetEstado(item, item.estado === 'CORRECTO' ? 'PENDIENTE' : 'CORRECTO')}
        >
          {item.estado === 'CORRECTO' ? 'Correcto' : 'Pendiente'}
        </button>
      )}
      <button
        type="button"
        className="revision-discard-button"
        aria-label={item.estado === 'DESCARTADA' ? 'Restaurar seguro' : 'No es seguro'}
        title={item.estado === 'DESCARTADA' ? 'Restaurar seguro' : 'No es seguro'}
        disabled={busy}
        onClick={() => onSetEstado(item, item.estado === 'DESCARTADA' ? 'PENDIENTE' : 'DESCARTADA')}
      >
        {item.estado === 'DESCARTADA' ? <RotateCcw aria-hidden="true" /> : <X aria-hidden="true" />}
      </button>
    </div>
  );
}
