import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Link, Navigate, useLocation, useNavigate, useParams } from 'react-router';
import { AxiosError } from 'axios';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Flag, Trash2 } from 'lucide-react';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import { DatePickerField } from '@/components/common/DatePickerField';
import { EmptyState } from '@/components/common/EmptyState';
import Modal from '@/components/common/Modal';
import { PageSizeSelect } from '@/components/common/PageSizeSelect';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { SignedAmount } from '@/components/common/SignedAmount';
import { KpiCard } from '@/components/dashboard/KpiCard';
import { PeriodoSelector } from '@/components/dashboard/PeriodoSelector';
import ExtractoTable from '@/components/extractos/ExtractoTable';
import { BASE_COLUMNS } from '@/components/extractos/extractoColumns';
import type { InsertExtractoDraftPayload } from '@/components/extractos/ExtractoTable';
import AuditCellModal from '@/components/extractos/AuditCellModal';
import DesgloseModal from '@/components/extractos/DesgloseModal';
import type { DesgloseDraftPayload } from '@/components/extractos/DesgloseModal';
import { useDebouncedValue } from '@/hooks/useDebouncedValue';
import { useInvalidateAfterMutation } from '@/hooks/queries/useInvalidateAfterMutation';
import api from '@/services/api';
import { QUERY_STALE_TIMES, QUERY_GC_TIMES } from '@/services/queryClient';
import { queryKeys } from '@/queries/queryKeys';
import { useAuthStore } from '@/stores/authStore';
import { usePaisScopeStore } from '@/stores/paisScopeStore';
import { usePermisosStore } from '@/stores/permisosStore';
import { IMPORTACION_COMPLETADA_EVENT } from '@/utils/appEvents';
import type { AuditCellEntry, CuentaResumenKpi, Extracto, ExtractoDesgloseResumen, PaginatedResponse, PeriodoDashboard, UpdateExtractoPayload } from '@/types';
// S-2: la REGLA de columnas del administrador (`columnas_restringidas`) y la
// PREFERENCIA del usuario (`columnas_visibles`) son conjuntos distintos. El
// conjunto efectivo es la interseccion: el usuario solo puede estrechar.
import { columnasExcluidasPorAdmin, columnasPermitidas } from '@/utils/columnasPermitidas';
import { extractErrorMessage } from '@/utils/errorMessage';
import { formatCurrency, formatDate, formatDateTime, parseDecimalInput } from '@/utils/formatters';
import { computeBulkFlagToggle } from '@/utils/bulkFlagToggle';
import { hoy } from '@/utils/hoy';
import { rangoMostrado } from '@/utils/paginacion';
import '@/styles/layout/routes/cuenta-detail.css';

const BULK_DELETE_PREVIEW_LIMIT = 6;

// F-7: respuesta de los endpoints de lote (/extractos/lote/eliminar y /flag).
interface LoteExtractosResponse {
  procesados: number;
  ids: string[];
  message: string;
}

const PLAZO_ESTADO_LABELS: Record<string, string> = {
  ACTIVO: 'Activo',
  PROXIMO_VENCER: 'Próximo a vencer',
  VENCIDO: 'Vencido',
  RENOVADO: 'Renovado',
  CANCELADO: 'Cancelado',
};

function getDateOnlyDiffDays(value: string): number {
  const [year, month, day] = value.split('-').map(Number);
  // B-16: "hoy" viene del helper comun (fecha local), no de UTC: entre las
  // 00:00 y las 02:00 en Espana la fecha en UTC es la del dia anterior.
  const [hoyYear, hoyMonth, hoyDay] = hoy().split('-').map(Number);

  return Math.round((Date.UTC(year, month - 1, day) - Date.UTC(hoyYear, hoyMonth - 1, hoyDay)) / 86_400_000);
}

function formatPlazoTiming(fechaVencimiento: string): string {
  const diffDays = getDateOnlyDiffDays(fechaVencimiento);

  if (diffDays < 0) return `Vencido hace ${Math.abs(diffDays)} días`;
  if (diffDays === 0) return 'Vence hoy';
  if (diffDays === 1) return 'Vence mañana';
  return `Faltan ${diffDays} días`;
}

function formatPlazoEstado(estado: string): string {
  return PLAZO_ESTADO_LABELS[estado] ?? estado.toLowerCase().replace(/_/g, ' ');
}

function formatIban(value: string | null | undefined): string {
  const normalized = (value ?? '').replace(/\s+/g, '').trim();
  if (!normalized) return 'Sin IBAN';
  return normalized.replace(/(.{4})/g, '$1 ').trim();
}

export default function CuentaDetailPage() {
  const { id } = useParams();
  const cuentaId = id ?? '';
  const location = useLocation();
  const navigate = useNavigate();
  const usuario = useAuthStore((state) => state.usuario);
  const canViewDashboard = usePermisosStore((state) => state.canViewDashboard);
  const canViewCuenta = usePermisosStore((state) => state.canViewCuenta);
  const canEditCuenta = usePermisosStore((state) => state.canEditCuenta);
  const canDeleteInCuenta = usePermisosStore((state) => state.canDeleteInCuenta);
  const canAddInCuenta = usePermisosStore((state) => state.canAddInCuenta);
  const canImportInCuenta = usePermisosStore((state) => state.canImportInCuenta);
  const getColumnasEditables = usePermisosStore((state) => state.getColumnasEditables);
  // Se suscribe a `permisos` porque las funciones del store leen `get().permisos`.
  const permisos = usePermisosStore((state) => state.permisos);
  const selectedPaisId = usePaisScopeStore((state) => state.selectedPaisId);
  const invalidate = useInvalidateAfterMutation();

  const [summary, setSummary] = useState<CuentaResumenKpi | null>(null);
  const [rows, setRows] = useState<Extracto[]>([]);
  const [rowsPage, setRowsPage] = useState(1);
  const [rowsPageSize, setRowsPageSize] = useState(200);
  const [modo, setModo] = useState<'revision' | 'edicion'>('revision');
  const [search, setSearch] = useState('');
  const searchDebounced = useDebouncedValue(search, 250);
  const [fechaDesde, setFechaDesde] = useState('');
  const [fechaHasta, setFechaHasta] = useState('');
  const invalidRange = Boolean(fechaDesde && fechaHasta && fechaDesde > fechaHasta);
  const [sortBy, setSortBy] = useState('fila_numero');
  const [sortDir, setSortDir] = useState<'asc' | 'desc'>('desc');
  const [visibleColumns, setVisibleColumns] = useState<string[] | null>(null);
  const [columnOrder, setColumnOrder] = useState<string[] | null>(null);
  // S-2: whitelist del administrador para el alcance de esta cuenta.
  // null = el administrador no restringe.
  const [columnasRestringidas, setColumnasRestringidas] = useState<string[] | null>(null);
  const [columnPreferencesSaving, setColumnPreferencesSaving] = useState(false);
  const columnPreferencesSavingRef = useRef(false);
  const preferenceScopeRef = useRef(cuentaId);
  useEffect(() => {
    preferenceScopeRef.current = cuentaId;
    setVisibleColumns(null);
    setColumnOrder(null);
  }, [cuentaId]);
  const [auditColumn, setAuditColumn] = useState<string | null>(null);
  const [auditData, setAuditData] = useState<AuditCellEntry[]>([]);
  const auditAbortRef = useRef<AbortController | null>(null);
  const desgloseAbortRef = useRef<AbortController | null>(null);
  const [auditLoading, setAuditLoading] = useState(false);
  const [auditError, setAuditError] = useState<string | null>(null);
  const [desgloseRow, setDesgloseRow] = useState<Extracto | null>(null);
  const [desgloseData, setDesgloseData] = useState<ExtractoDesgloseResumen | null>(null);
  const [desgloseLoading, setDesgloseLoading] = useState(false);
  const [desgloseSaving, setDesgloseSaving] = useState(false);
  const [desgloseError, setDesgloseError] = useState<string | null>(null);
  const [rowsTotal, setRowsTotal] = useState(0);
  const [rowsTotalPages, setRowsTotalPages] = useState(1);
  const [periodo, setPeriodo] = useState<PeriodoDashboard>('1m');
  const [isImportModalOpen, setIsImportModalOpen] = useState(false);
  const [bulkDeleteOpen, setBulkDeleteOpen] = useState(false);
  const [selectedRowIds, setSelectedRowIds] = useState<Set<string>>(new Set());
  const [actionLoading, setActionLoading] = useState(false);
  const [bulkActionStatus, setBulkActionStatus] = useState<string | null>(null);
  const [notesDraft, setNotesDraft] = useState('');
  const [notesSaving, setNotesSaving] = useState(false);
  const [notesStatus, setNotesStatus] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // V-02.08: separa fallos de CARGA (queries iniciales) de errores de ACCION
  // (guardar celda, marcar, etc.). Antes ambos compartian `error` y un fallo
  // cualquiera reemplazaba toda la pagina por un parrafo sin salida.
  const [loadError, setLoadError] = useState<string | null>(null);
  const [forbidden, setForbidden] = useState(false);

  const allowedDashboard = usuario?.rol === 'ADMIN' || canViewDashboard();
  const canImport = Boolean(cuentaId) && summary ? canImportInCuenta(cuentaId, summary.titular_id, summary.pais_id) : false;
  const canAddRows = Boolean(cuentaId) && summary ? canAddInCuenta(cuentaId, summary.titular_id, summary.pais_id) : false;
  const canDeleteRows = Boolean(cuentaId) && summary ? canDeleteInCuenta(cuentaId, summary.titular_id, summary.pais_id) : false;
  const canOpenAccount = Boolean(cuentaId) && summary ? canViewCuenta(cuentaId, summary.titular_id, summary.pais_id) : false;
  const canEditAccountNotes = Boolean(cuentaId) && summary ? canEditCuenta(cuentaId, summary.titular_id, summary.pais_id) : false;
  const plazoFijo = summary?.tipo_cuenta === 'PLAZO_FIJO' ? summary.plazo_fijo : null;
  const hasBankName = Boolean(summary?.banco_nombre?.trim());
  const hasIban = Boolean(summary?.iban?.trim());
  const bankLabel = hasBankName ? summary?.banco_nombre?.trim() : summary?.tipo_cuenta === 'EFECTIVO' ? 'Efectivo' : 'Sin banco';
  const closeImportModal = useCallback(() => setIsImportModalOpen(false), []);

  const canEditCell = useCallback(
    (column: string) => {
      // `permisos` se lee aqui para que la funcion cambie cuando cambian los
      // permisos del store (las funciones de permiso leen `get().permisos`).
      if (modo !== 'edicion' || !cuentaId || !summary || !permisos) {
        return false;
      }

      if (!canEditCuenta(cuentaId, summary.titular_id, summary.pais_id)) {
        return false;
      }

      const editableColumns = getColumnasEditables(cuentaId, summary.titular_id, summary.pais_id);
      return editableColumns === null || editableColumns.includes(column);
    },
    [canEditCuenta, cuentaId, getColumnasEditables, modo, permisos, summary]
  );
  const canFlagRows = canEditCell('flagged');
  const canSelectRows = modo === 'edicion' && (canDeleteRows || canFlagRows);

  const loadCuentaDataRequestIdRef = useRef(0);
  const queryClient = useQueryClient();
  const usuarioId = usuario?.id ?? '';

  const excludedColumns = useMemo(
    // S-2: ni las columnas del encabezado de la cuenta ni las que el
    // administrador prohibio se ofrecen en el interruptor.
    () => [...columnasExcluidasPorAdmin(columnasRestringidas, BASE_COLUMNS), 'cuenta_nombre', 'banco_nombre', 'titular_nombre'],
    [columnasRestringidas]
  );
  const columnPreferencesQuery = useQuery({
    queryKey: queryKeys.extractos.columnasVisibles({ usuarioId, cuentaId, titularId: summary?.titular_id ?? null, paisId: summary?.pais_id ?? selectedPaisId ?? null }),
    queryFn: () => api.get<{ columnas_visibles: string[] | null; orden_columnas: string[] | null; columnas_restringidas: string[] | null }>('/extractos/columnas-visibles', {
      params: { cuentaId, titularId: summary?.titular_id, paisId: summary?.pais_id ?? (selectedPaisId || undefined) },
    }).then((res) => res.data),
    enabled: Boolean(usuarioId && cuentaId && summary?.cuenta_id === cuentaId),
    staleTime: QUERY_STALE_TIMES.EXTRACTOS_MS,
  });
  useEffect(() => {
    if (columnPreferencesQuery.data && !columnPreferencesSaving) {
      setVisibleColumns(columnPreferencesQuery.data.columnas_visibles ?? null);
      setColumnOrder(columnPreferencesQuery.data.orden_columnas ?? null);
      setColumnasRestringidas(columnPreferencesQuery.data.columnas_restringidas ?? null);
    }
  }, [columnPreferencesQuery.data, columnPreferencesSaving]);
  useEffect(() => {
    if (columnPreferencesQuery.error) {
      setColumnasRestringidas(null);
      setError(extractErrorMessage(columnPreferencesQuery.error, 'No se pudieron cargar las preferencias de columnas.'));
    }
  }, [columnPreferencesQuery.error]);

  // S-2: conjunto efectivo de columnas de la tabla: la preferencia del usuario
  // recortada por la regla del administrador.
  const permittedVisibleColumns = useMemo(
    () => (visibleColumns === null ? null : columnasPermitidas(columnasRestringidas, visibleColumns)),
    [columnasRestringidas, visibleColumns]
  );

  const summaryQuery = useQuery({
    queryKey: queryKeys.extractos.cuentaResumen({ usuarioId, cuentaId, periodo, paisId: selectedPaisId || null }),
    queryFn: ({ signal }) =>
      api.get<CuentaResumenKpi>(`/extractos/cuentas/${id}/resumen`, {
        params: { periodo, paisId: selectedPaisId || undefined },
        signal,
      }).then((res) => res.data),
    enabled: Boolean(allowedDashboard && id && usuarioId),
    // Mantiene el resumen anterior mientras llega el nuevo, pero SOLO si la
    // consulta anterior era de la misma cuenta, usuario y pais.
    placeholderData: (previousData, previousQuery) => {
      const previousParams = previousQuery?.queryKey[2] as { usuarioId?: string; cuentaId?: string; paisId?: string | null } | undefined;
      return previousParams?.usuarioId === usuarioId &&
        previousParams?.cuentaId === cuentaId &&
        (previousParams?.paisId ?? null) === (selectedPaisId || null)
        ? previousData
        : undefined;
    },
    staleTime: QUERY_STALE_TIMES.CUENTA_RESUMEN_MS,
  });

  const rowsQuery = useQuery({
    queryKey: queryKeys.extractos.list({
      usuarioId,
      cuentaId,
      paisId: selectedPaisId || null,
      page: rowsPage,
      pageSize: rowsPageSize,
      search: searchDebounced || null, fechaDesde: fechaDesde || null, fechaHasta: fechaHasta || null,
      sortBy,
      sortDir,
    }),
    queryFn: ({ signal }) =>
      api.get<PaginatedResponse<Extracto>>('/extractos', {
        params: {
          cuentaId: id,
          paisId: selectedPaisId || undefined,
          page: rowsPage,
          pageSize: rowsPageSize,
          search: searchDebounced || undefined, fechaDesde: fechaDesde || undefined, fechaHasta: fechaHasta || undefined,
          sortBy,
          sortDir,
        },
        signal,
      }).then((res) => res.data),
    enabled: Boolean(allowedDashboard && id && usuarioId && !invalidRange),
    // Mantiene las filas anteriores mientras llega la nueva pagina, pero SOLO
    // si la consulta anterior era de la misma cuenta, usuario y pais.
    placeholderData: (previousData, previousQuery) => {
      const previousParams = previousQuery?.queryKey[2] as { usuarioId?: string; cuentaId?: string; paisId?: string | null } | undefined;
      return previousParams?.usuarioId === usuarioId &&
        previousParams?.cuentaId === cuentaId &&
        (previousParams?.paisId ?? null) === (selectedPaisId || null)
        ? previousData
        : undefined;
    },
    staleTime: QUERY_STALE_TIMES.EXTRACTOS_MS,
    gcTime: QUERY_GC_TIMES.EXTRACTOS_MS,
  });

  const selectionEnabled = canSelectRows && search === searchDebounced && !rowsQuery.isFetching && !invalidRange;

  // Funciones estables para ExtractoTable: si se recrean en cada render se
  // anula su cache de permisos por celda (createCanEditCellCache). Con datos
  // provisionales (isPlaceholderData) no se deja editar una fila vieja.
  const rowsEsPlaceholder = rowsQuery.isPlaceholderData;
  const tableCanEditCell = useCallback(
    (_row: Extracto, column: string) => canEditCell(column) && !actionLoading && !rowsEsPlaceholder,
    [actionLoading, canEditCell, rowsEsPlaceholder]
  );
  const tableCanAddRow = useCallback(
    (_row: Extracto) => modo === 'edicion' && canAddRows && !actionLoading,
    [actionLoading, canAddRows, modo]
  );

  // S-2: las columnas extra que se ofrecen son las que el administrador
  // permite (el backend ya las recorta por cuenta; aqui se recorta por el
  // alcance de la pantalla).
  const permittedExtraColumns = useMemo(
    () => columnasPermitidas(columnasRestringidas, rowsQuery.data?.columnas_disponibles ?? []),
    [columnasRestringidas, rowsQuery.data?.columnas_disponibles]
  );

  useEffect(() => {
    if (summaryQuery.error) {
      if (summaryQuery.error instanceof AxiosError && summaryQuery.error.response?.status === 403) {
        setForbidden(true);
        setSummary(null);
        setRows([]);
        setRowsTotal(0);
        setRowsTotalPages(1);
      } else {
        setLoadError(extractErrorMessage(summaryQuery.error, 'No se pudo cargar la cuenta'));
      }
    } else {
      setForbidden(false);
      setLoadError(null);
    }
  }, [summaryQuery.error]);

  useEffect(() => {
    if (rowsQuery.error) {
      setLoadError(extractErrorMessage(rowsQuery.error, 'No se pudo cargar la cuenta'));
    }
  }, [rowsQuery.error]);

  useEffect(() => {
    const summary = summaryQuery.data;
    if (summary) {
      setSummary(summary);
      setLoadError(null);
    } else if (!summaryQuery.isLoading && !summaryQuery.error) {
      setSummary(null);
    }
  }, [summaryQuery.data, summaryQuery.isLoading, summaryQuery.error]);

  useEffect(() => {
    const data = rowsQuery.data;
    if (data) {
      setRows(data.data ?? []);
      setRowsTotal(data.total ?? data.data?.length ?? 0);
      setRowsTotalPages(Math.max(1, data.total_pages ?? 1));
    } else if (!rowsQuery.isLoading && !rowsQuery.error) {
      setRows([]);
      setRowsTotal(0);
      setRowsTotalPages(1);
    }
  }, [rowsQuery.data, rowsQuery.isLoading, rowsQuery.error]);

  useEffect(() => {
    const loadingNow = summaryQuery.isLoading || rowsQuery.isLoading;
    if (!loadingNow && !summaryQuery.isFetching && !rowsQuery.isFetching) {
      setLoading(false);
    } else if (loadingNow) {
      setLoading(true);
    }
  }, [summaryQuery.isLoading, rowsQuery.isLoading, summaryQuery.isFetching, rowsQuery.isFetching]);

  const loadCuentaData = useCallback(async () => {
    if (!id || !allowedDashboard) {
      return;
    }

    loadCuentaDataRequestIdRef.current += 1;
    setError(null);
    setForbidden(false);

    try {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.extractos.cuentaResumen({ usuarioId, cuentaId, periodo, paisId: selectedPaisId || null }) }),
        queryClient.invalidateQueries({ queryKey: queryKeys.extractos.list({ usuarioId, cuentaId, paisId: selectedPaisId || null, page: rowsPage, pageSize: rowsPageSize, search: searchDebounced || null, fechaDesde: fechaDesde || null, fechaHasta: fechaHasta || null, sortBy, sortDir }) }),
      ]);
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo cargar la cuenta'));
    }
  }, [allowedDashboard, id, periodo, rowsPage, rowsPageSize, selectedPaisId, queryClient, usuarioId, cuentaId, sortBy, sortDir, searchDebounced, fechaDesde, fechaHasta]);

  // R-4: cambiar de pagina o de periodo ya cambia la clave de la consulta,
  // que se vuelve a pedir sola. Invalidar aqui (y recargar) pedia otra vez la
  // consulta que la propia pagina tenia activa: una peticion duplicada en
  // cada cambio de pagina o de periodo. Solo se limpian los avisos.
  useEffect(() => {
    setError(null);
    setForbidden(false);
  }, [id, periodo, rowsPage, rowsPageSize, selectedPaisId, searchDebounced, fechaDesde, fechaHasta, sortBy, sortDir]);

  useEffect(() => {
    setRowsPage(1);
  }, [id]);

  useEffect(() => {
    if (rowsPage > rowsTotalPages) {
      setRowsPage(rowsTotalPages);
    }
  }, [rowsPage, rowsTotalPages]);

  useEffect(() => {
    setNotesDraft(summary?.notas ?? '');
    setNotesStatus(null);
  }, [summary?.cuenta_id, summary?.notas]);

  useEffect(() => {
    setSelectedRowIds((current) => {
      if (current.size === 0) {
        return current;
      }

      const validIds = new Set(rows.map((row) => row.id));
      const next = new Set<string>();
      current.forEach((rowId) => {
        if (validIds.has(rowId)) {
          next.add(rowId);
        }
      });
      return next;
    });
  }, [rows]);

  useEffect(() => {
    if (!canSelectRows) {
      setSelectedRowIds(new Set());
      setBulkDeleteOpen(false);
    }
  }, [canSelectRows]);

  useEffect(() => {
    if (bulkDeleteOpen && rows.every((row) => !selectedRowIds.has(row.id))) {
      setBulkDeleteOpen(false);
    }
  }, [bulkDeleteOpen, rows, selectedRowIds]);

  useEffect(() => {
    if (!id || !allowedDashboard) {
      return;
    }

    const handleImportCompleted = (event: MessageEvent) => {
      if (event.origin !== window.location.origin) {
        return;
      }

      const payload = event.data as { type?: string; cuentaId?: string } | null;
      if (!payload || payload.type !== IMPORTACION_COMPLETADA_EVENT || payload.cuentaId !== id) {
        return;
      }

      setIsImportModalOpen(false);
      void loadCuentaData();
    };

    window.addEventListener('message', handleImportCompleted);
    return () => window.removeEventListener('message', handleImportCompleted);
  }, [allowedDashboard, id, loadCuentaData]);

  const selectedRows = useMemo(
    () => rows.filter((row) => selectedRowIds.has(row.id)),
    [rows, selectedRowIds]
  );
  const selectedRowsCount = selectedRows.length;
  const bulkDeleteConfirmLabel = `Eliminar ${selectedRowsCount} ${selectedRowsCount === 1 ? 'movimiento' : 'movimientos'}`;
  const selectedRowsPreview = selectedRows.slice(0, BULK_DELETE_PREVIEW_LIMIT).map((row) => row.fila_numero).join(', ');
  const hiddenSelectedRows = Math.max(0, selectedRowsCount - BULK_DELETE_PREVIEW_LIMIT);
  // R-3 (seccion 9): el rango mostrado se calcula con el helper compartido, el
  // mismo que usa la paginacion de conciliacion.
  const filasMostradas = rangoMostrado(rowsPage, rowsPageSize, rowsTotal);

  const importUrl = useMemo(() => {
    if (!summary) {
      return '/importacion';
    }

    const params = new URLSearchParams({
      cuentaId: summary.cuenta_id,
      autoClose: '1',
      embedded: '1',
      returnTo: `${location.pathname}${location.search}`,
      source: 'dashboard-cuenta',
    });

    return `/importacion?${params.toString()}`;
  }, [location.pathname, location.search, summary]);

  const toggleRowSelection = (rowId: string, selected: boolean) => {
    setBulkActionStatus(null);
    setSelectedRowIds((current) => {
      const next = new Set(current);
      if (selected) {
        next.add(rowId);
      } else {
        next.delete(rowId);
      }
      return next;
    });
  };

  const confirmDeleteSelectedRows = async () => {
    if (selectedRowsCount === 0) {
      return;
    }

    setActionLoading(true);
    setError(null);

    try {
      // F-7: una sola peticion atomica. Si alguna fila falla (no existe, sin
      // permiso) el backend no aplica ninguna y el error dice cuales.
      const { data } = await api.post<LoteExtractosResponse>('/extractos/lote/eliminar', {
        ids: selectedRows.map((row) => row.id),
      });
      const deletedIds = new Set(data.ids);
      setRows((current) => current.filter((row) => !deletedIds.has(row.id)));
      setRowsTotal((current) => Math.max(0, current - deletedIds.size));
      setSelectedRowIds((current) => {
        const next = new Set(current);
        deletedIds.forEach((rowId) => next.delete(rowId));
        return next;
      });
      setBulkDeleteOpen(false);
      // El borrado soft toca el saldo derivado (no recalcula), pero
      // cambia la lista y debe liberar el cache para que Dashboard,
      // Alertas y Revision que estuvieran abiertas re-consulten al
      // recuperar el foco.
      await invalidate('extractoDelete');
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo eliminar el lote de movimientos. No se aplicó ningún cambio.'));
    } finally {
      setActionLoading(false);
    }
  };

  const saveCell = async (row: Extracto, column: string, value: string) => {
    if (!canEditCell(column)) {
      return;
    }

    const payload: UpdateExtractoPayload = {};
    try {
      if (column === 'fecha') payload.fecha = value;
      else if (column === 'concepto') payload.concepto = value;
      else if (column === 'comentarios') payload.comentarios = value;
      else if (column === 'monto') payload.monto = parseDecimalInput(value, 'Importe');
      else if (column === 'saldo') payload.saldo = parseDecimalInput(value, 'Saldo');
      else payload.columnas_extra = { [column]: value };
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Valor inválido.');
      throw err;
    }

    setActionLoading(true);
    setError(null);

    try {
      await api.put(`/extractos/${row.id}`, payload);
      // Una sola ronda: invalidate('extractoUpdate') invalida el prefijo
      // ['extractos'], que ya cubre las claves de loadCuentaData (resumen y
      // listado). PUT /extractos puede cambiar monto/saldo, lo que recalcula el
      // dashboard y dispara EvaluateSaldoPostAsync.
      await invalidate('extractoUpdate');
    } catch (err) {
      // V-02.08: resincroniza si otro usuario gano la carrera sobre la celda
      // (409), como ya hace ExtractosPage.
      if (err instanceof AxiosError && err.response?.status === 409) {
        try {
          await loadCuentaData();
        } catch {
          // la carga ya gestiona sus propios errores
        }
      }
      setError(extractErrorMessage(err, 'No se pudo modificar el movimiento.'));
      throw err;
    } finally {
      setActionLoading(false);
    }
  };

  const toggleCheck = async (row: Extracto, checked: boolean) => {
    if (!canEditCell('checked')) {
      return;
    }

    setActionLoading(true);
    setError(null);

    const changedAt = new Date().toISOString();
    setRows((current) =>
      current.map((item) =>
        item.id === row.id
          ? {
              ...item,
              checked,
              checked_at: checked ? changedAt : null,
              checked_by_id: checked ? usuario?.id ?? item.checked_by_id : null,
              fecha_modificacion: changedAt,
            }
          : item
      )
    );

    try {
      await api.patch(`/extractos/${row.id}/check`, { checked });
      // PATCH /check no cambia saldo, pero el campo `checked` se proyecta
      // en /extractos; invalida para que otras vistas que filtren por
      // ese campo re-consulten al recuperar foco.
      await invalidate('extractoCheck');
    } catch (err) {
      // V-02.08: en vez de restaurar un snapshot de closure (que pisa datos
      // frescos si llego un refetch durante el PATCH), resincroniza con el
      // servidor.
      await rowsQuery.refetch().catch(() => undefined);
      setError(extractErrorMessage(err, 'No se pudo marcar el movimiento como revisado.'));
    } finally {
      setActionLoading(false);
    }
  };

  const flagSelectedRows = async () => {
    if (!canFlagRows) {
      return;
    }

    if (selectedRowsCount === 0) {
      setBulkActionStatus('Selecciona al menos un movimiento.');
      return;
    }

    const { action, targetIds } = computeBulkFlagToggle(selectedRows);

    setActionLoading(true);
    setError(null);
    setBulkActionStatus(null);

    const changedAt = new Date().toISOString();
    const isUnflag = action === 'unflag';
    const objetivos = selectedRows.filter((row) => targetIds.includes(row.id));

    try {
      // F-7: una sola peticion atomica. Si alguna fila falla el backend no
      // aplica ninguna y el error dice cuales.
      const { data } = await api.post<LoteExtractosResponse>('/extractos/lote/flag', {
        flagged: !isUnflag,
        items: objetivos.map((row) => ({
          id: row.id,
          nota: isUnflag ? undefined : row.flagged_nota ?? undefined,
        })),
      });
      const marcadosIds = new Set(data.ids);
      setRows((current) =>
        current.map((item) => {
          if (!marcadosIds.has(item.id)) {
            return item;
          }

          return isUnflag
            ? {
                ...item,
                flagged: false,
                flagged_nota: null,
                flagged_at: null,
                flagged_by_id: null,
                fecha_modificacion: changedAt,
              }
            : {
                ...item,
                flagged: true,
                flagged_at: changedAt,
                flagged_by_id: usuario?.id ?? item.flagged_by_id,
                fecha_modificacion: changedAt,
              };
        })
      );
      setBulkActionStatus(
        isUnflag
          ? `Quitada la alerta de ${data.procesados} ${data.procesados === 1 ? 'movimiento' : 'movimientos'}.`
          : `${data.procesados} ${data.procesados === 1 ? 'movimiento marcado' : 'movimientos marcados'} con alerta.`
      );
      await invalidate('extractoFlag');
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo actualizar el lote de movimientos. No se aplicó ningún cambio.'));
    } finally {
      setActionLoading(false);
    }
  };

  const bulkFlagIntent = useMemo(() => computeBulkFlagToggle(selectedRows), [selectedRows]);
  const bulkFlagAction = bulkFlagIntent.targetIds.length === 0 ? null : bulkFlagIntent.action;

  const saveColumnPreferences = async (nextVisible: string[] | null, nextOrder: string[] | null) => {
    if (!summary || summary.cuenta_id !== cuentaId || !columnPreferencesQuery.data || columnPreferencesQuery.isLoading || columnPreferencesQuery.error || columnPreferencesSavingRef.current) return;
    columnPreferencesSavingRef.current = true;
    setColumnPreferencesSaving(true);
    const savingScope = cuentaId;
    const previousVisible = visibleColumns;
    const previousOrder = columnOrder;
    // S-2: el usuario solo puede estrechar. Las columnas que el administrador
    // prohibio no se ofrecen, no se guardan y no se pintan.
    const permitidas = nextVisible === null ? null : columnasPermitidas(columnasRestringidas, nextVisible);
    const ordenPermitido = nextOrder === null ? null : columnasPermitidas(columnasRestringidas, nextOrder);
    setVisibleColumns(permitidas);
    setColumnOrder(ordenPermitido);
    try {
      await api.put('/extractos/columnas-visibles', {
        cuenta_id: cuentaId, titular_id: summary.titular_id, pais_id: summary.pais_id,
        columnas_visibles: permitidas, orden_columnas: ordenPermitido,
      });
      await queryClient.invalidateQueries({ queryKey: queryKeys.extractos.columnasVisibles({ usuarioId, cuentaId, titularId: summary.titular_id, paisId: summary.pais_id ?? selectedPaisId ?? null }) });
    } catch (err) {
      if (preferenceScopeRef.current === savingScope) {
        setVisibleColumns(previousVisible === null ? null : columnasPermitidas(columnasRestringidas, previousVisible));
        setColumnOrder(previousOrder === null ? null : columnasPermitidas(columnasRestringidas, previousOrder));
        setError(extractErrorMessage(err, 'No se pudieron guardar las preferencias de columnas.'));
      }
    } finally {
      columnPreferencesSavingRef.current = false;
      setColumnPreferencesSaving(false);
    }
  };

  const completeOrder = (available: string[]) => [...new Set([...(columnOrder ?? BASE_COLUMNS), ...available])];
  const currentVisibleColumns = (available: string[]) => {
    const known = new Set(columnOrder ?? BASE_COLUMNS);
    return visibleColumns === null
      ? completeOrder(available)
      : [...new Set([...visibleColumns, ...available.filter((column) => !known.has(column))])];
  };
  const toggleColumn = async (column: string, available: string[]) => {
    const current = currentVisibleColumns(available);
    const next = current.includes(column) ? current.filter((item) => item !== column) : [...current, column];
    await saveColumnPreferences(next, completeOrder(available));
  };
  const showAllColumns = (available: string[]) => {
    const current = currentVisibleColumns(available);
    void saveColumnPreferences([...new Set([...current, ...available])], completeOrder(available));
  };
  const reorderColumns = (available: string[]) => {
    const complete = completeOrder(available);
    const remaining = [...available];
    const availableSet = new Set(available);
    const reordered = complete.map((column) => availableSet.has(column) ? remaining.shift()! : column);
    void saveColumnPreferences(currentVisibleColumns(available), reordered);
  };

  const toggleSelectVisible = (ids: string[], selected: boolean) => {
    setSelectedRowIds((current) => {
      const next = new Set(current);
      ids.forEach((item) => selected ? next.add(item) : next.delete(item));
      return next;
    });
  };
  const retainVisibleSelection = useCallback((ids: string[]) => {
    const visible = new Set(ids);
    setSelectedRowIds((current) => {
      const next = new Set([...current].filter((item) => visible.has(item)));
      return next.size === current.size ? current : next;
    });
  }, []);

  const toggleFlag = async (row: Extracto, flagged: boolean, nota?: string) => {
    try {
      await api.patch(`/extractos/${row.id}/flag`, { flagged, nota: flagged ? nota : undefined });
      setRows((current) => current.map((item) => item.id === row.id ? { ...item, flagged, flagged_nota: flagged ? nota ?? null : null } : item));
      await invalidate('extractoFlag');
    } catch (err) { setError(extractErrorMessage(err, 'No se pudo actualizar la alerta.')); }
  };
  const insertRow = async (_row: Extracto, payload: InsertExtractoDraftPayload) => {
    try {
      await api.post('/extractos', payload);
      // Igual que en saveCell: invalidate('extractoCreate') ya cubre las claves
      // de loadCuentaData, no hace falta una segunda ronda.
      await invalidate('extractoCreate');
    } catch (err) {
      const message = extractErrorMessage(err, 'No se pudo insertar el movimiento.');
      setError(message);
      throw new Error(message, { cause: err });
    }
  };
  const openAudit = async (row: Extracto, column: string) => {
    auditAbortRef.current?.abort();
    const controller = new AbortController();
    auditAbortRef.current = controller;
    setAuditColumn(column); setAuditData([]); setAuditError(null); setAuditLoading(true);
    try {
      const { data } = await api.get<AuditCellEntry[]>(`/extractos/${row.id}/audit-celda`, { params: { columna: column }, signal: controller.signal });
      if (!controller.signal.aborted) setAuditData(data);
    } catch (err) { if (!controller.signal.aborted) setAuditError(extractErrorMessage(err, 'No se pudo cargar la auditoría.')); }
    finally { if (!controller.signal.aborted) setAuditLoading(false); }
  };
  const openDesglose = async (row: Extracto) => {
    desgloseAbortRef.current?.abort();
    const controller = new AbortController();
    desgloseAbortRef.current = controller;
    setDesgloseRow(row); setDesgloseData(null); setDesgloseError(null); setDesgloseLoading(true);
    try {
      const { data } = await api.get<ExtractoDesgloseResumen>(`/extractos/${row.id}/desglose`, { signal: controller.signal });
      if (!controller.signal.aborted) setDesgloseData(data);
    } catch (err) { if (!controller.signal.aborted) setDesgloseError(extractErrorMessage(err, 'No se pudo cargar el desglose.')); }
    finally { if (!controller.signal.aborted) setDesgloseLoading(false); }
  };
  const saveDesglose = async (lineas: DesgloseDraftPayload[], version: string) => {
    if (!desgloseRow) return;
    setDesgloseSaving(true); setDesgloseError(null);
    try {
      const { data } = await api.put<ExtractoDesgloseResumen>(`/extractos/${desgloseRow.id}/desglose`, { lineas, version });
      setDesgloseData(data);
      setRows((current) => current.map((item) => item.id === desgloseRow.id ? { ...item, desglose_count: data.count, desglose_total: data.total, desglose_estado: data.estado } : item));
      await invalidate('extractoDesglose');
    } catch (err) { setDesgloseError(extractErrorMessage(err, 'No se pudo guardar el desglose.')); }
    finally { setDesgloseSaving(false); }
  };

  const saveGeneralNotes = async () => {
    if (!summary || !canEditAccountNotes) {
      return;
    }

    setNotesSaving(true);
    setNotesStatus(null);

    try {
      const { data } = await api.patch<{ notas: string | null }>(`/cuentas/${summary.cuenta_id}/notas`, {
        notas: notesDraft,
      });
      setSummary((current) => (current ? { ...current, notas: data.notas ?? null } : current));
      setNotesStatus('Notas guardadas');
      // PATCH /cuentas/:id/notas actualiza `Cuenta.Notas` (entrada
      // de DashboardCacheInvalidationInterceptor). Invalida cuentas.
      await invalidate('cuentaNotas');
    } catch (err) {
      setNotesStatus(extractErrorMessage(err, 'No se pudieron guardar las notas'));
    } finally {
      setNotesSaving(false);
    }
  };

  if (!allowedDashboard) {
    return <Navigate to="/extractos" replace />;
  }

  if (!id) {
    return <Navigate to="/dashboard" replace />;
  }

  if (forbidden) {
    return (
      <section className="page-placeholder">
        <EmptyState
          variant="permission"
          title="No tienes permiso para abrir esta cuenta."
          subtitle="La cuenta existe, pero tu usuario no tiene acceso a su desglose."
          primaryAction={<button type="button" onClick={() => navigate(-1)}>Volver</button>}
          secondaryAction={<Link to="/extractos">Ir a Extractos</Link>}
        />
      </section>
    );
  }

  if (loading) return <PageSkeleton rows={4} />;
  // V-02.08: fallo de carga inicial con estado propio y salida (reintentar).
  // Antes cualquier `error` —incluido uno de validacion local de una celda—
  // reemplazaba la pagina completa por un parrafo.
  if (!summary && loadError && !forbidden) {
    return (
      <section className="page-placeholder">
        <EmptyState
          title="No se pudo cargar esta cuenta."
          subtitle={loadError}
          primaryAction={
            <button
              type="button"
              onClick={() => {
                setLoadError(null);
                void summaryQuery.refetch();
                void rowsQuery.refetch();
              }}
            >
              Reintentar
            </button>
          }
          secondaryAction={<Link to="/extractos">Ir a Extractos</Link>}
        />
      </section>
    );
  }
  if (!summary) {
    return (
      <EmptyState
        title="Esta cuenta no tiene movimientos visibles."
        subtitle="Ajusta los filtros, importa movimientos o revisa tus permisos."
      />
    );
  }
  if (!canOpenAccount) {
    return (
      <section className="page-placeholder">
        <EmptyState
          variant="permission"
          title="No tienes permiso para abrir esta cuenta."
          subtitle="Pide acceso sobre la cuenta o el titular si necesitas consultar estos movimientos."
          primaryAction={<Link to="/extractos">Ir a Extractos</Link>}
        />
      </section>
    );
  }

  return (
    <section className="dashboard-page cuenta-detail-page page page--wide">
      {error && (
        <p className="auth-error" role="alert">
          {error}
          <button type="button" className="cuenta-error-dismiss" onClick={() => setError(null)}>
            Cerrar
          </button>
        </p>
      )}
      <header className="dashboard-toolbar page-header">
        <div className="dashboard-toolbar-main page-header__lead">
          <div className="cuenta-heading-block">
            <h1 className="page-header__title">{summary.cuenta_nombre}</h1>
            <p className="page-header__subtitle">Dashboard por cuenta</p>
          </div>
          <dl className="account-identity-strip" aria-label="Datos de la cuenta">
            <div>
              <dt>Titular</dt>
              <dd>{summary.titular_nombre}</dd>
            </div>
            <div>
              <dt>Banco</dt>
              <dd className={hasBankName || summary.tipo_cuenta === 'EFECTIVO' ? undefined : 'account-identity-value--muted'}>
                {bankLabel}
              </dd>
            </div>
            <div>
              <dt>País</dt>
              <dd className={summary.pais_nombre ? undefined : 'account-identity-value--muted'}>
                {summary.pais_nombre || 'Sin país'}
              </dd>
            </div>
            <div className="account-identity-iban">
              <dt>IBAN</dt>
              <dd className={hasIban ? undefined : 'account-identity-value--muted'}>{formatIban(summary.iban)}</dd>
            </div>
          </dl>
          {plazoFijo ? (
            <div className="cuenta-plazo-summary" aria-label={`Vencimiento del plazo fijo ${formatDate(plazoFijo.fecha_vencimiento)}`}>
              <span className="pill">Plazo fijo</span>
              <strong>Vence el {formatDate(plazoFijo.fecha_vencimiento)}</strong>
              <span>{formatPlazoTiming(plazoFijo.fecha_vencimiento)}</span>
              <span>Estado: {formatPlazoEstado(plazoFijo.estado)}</span>
            </div>
          ) : null}
        </div>
        <div className="dashboard-toolbar-actions">
          <PeriodoSelector value={periodo} onChange={setPeriodo} />
          <button type="button" className="button-secondary cuenta-action" onClick={() => navigate(`/dashboard/titular/${summary.titular_id}`)}>
            Volver al titular
          </button>
          <Link to={`/extractos?cuentaId=${summary.cuenta_id}`} className="button-secondary cuenta-action">
            Ver en extractos
          </Link>
          <button
            type="button"
            className={`button-primary cuenta-action ${canImport ? '' : 'dashboard-open-link--disabled'}`.trim()}
            disabled={!canImport}
            onClick={(event) => {
              if (!canImport) {
                event.preventDefault();
                return;
              }
              setIsImportModalOpen(true);
            }}
          >
            Importar movimientos
          </button>
        </div>
      </header>

      <div className="dashboard-kpi-grid">
        <KpiCard
          headingLevel="h2"
          title="Saldo total"
          value={<SignedAmount value={summary.saldo_actual}>{formatCurrency(summary.saldo_actual, summary.divisa)}</SignedAmount>}
          featured
        />
        <KpiCard
          headingLevel="h2"
          title="Ingresos período"
          value={<SignedAmount value={summary.ingresos_mes}>{formatCurrency(summary.ingresos_mes, summary.divisa)}</SignedAmount>}
        />
        <KpiCard
          headingLevel="h2"
          title="Egresos período"
          value={
            <SignedAmount value={summary.egresos_mes} tone="negative">
              {formatCurrency(summary.egresos_mes, summary.divisa)}
            </SignedAmount>
          }
        />
      </div>

      <section className="dashboard-card account-notes-card">
        <header className="dashboard-card-header">
          <h2>Notas generales</h2>
          <span className="dashboard-subtitle">{canEditAccountNotes ? 'Editables para esta cuenta' : 'Solo lectura'}</span>
        </header>
        <textarea
          className="account-notes-textarea"
          aria-label={`Notas generales de ${summary.cuenta_nombre}`}
          value={notesDraft}
          disabled={!canEditAccountNotes || notesSaving}
          placeholder="Anotaciones generales de la cuenta"
          onChange={(event) => {
            setNotesDraft(event.target.value);
            setNotesStatus(null);
          }}
        />
        <div className="account-notes-actions">
          <span className="dashboard-subtitle">{notesStatus ?? ' '}</span>
          {canEditAccountNotes ? (
            <button
              type="button"
              disabled={notesSaving || notesDraft === (summary.notas ?? '')}
              onClick={() => void saveGeneralNotes()}
            >
              {notesSaving ? 'Guardando...' : 'Guardar notas'}
            </button>
          ) : null}
        </div>
      </section>

      <section className="dashboard-card">
        <header className="dashboard-card-header">
          <h2>Desglose de la cuenta</h2>
          <span className="dashboard-subtitle">
            Última actualización:{' '}
            {summary.ultima_actualizacion ? formatDateTime(summary.ultima_actualizacion) : 'Sin movimientos'}
          </span>
        </header>
        <div className="extractos-mode-toggle" role="group" aria-label="Modo de extractos">
          <button type="button" className={modo === 'revision' ? 'active' : ''} aria-pressed={modo === 'revision'} disabled={actionLoading} onClick={() => { setModo('revision'); setSelectedRowIds(new Set()); }}>
            Revisión
          </button>
          <button type="button" className={modo === 'edicion' ? 'active' : ''} aria-pressed={modo === 'edicion'} disabled={actionLoading} onClick={() => setModo('edicion')}>
            Edición avanzada
          </button>
        </div>
        <div className="extractos-filters">
          <label>Buscar por concepto o comentario<input type="search" value={search} onChange={(event) => { setSearch(event.target.value); setRowsPage(1); setSelectedRowIds(new Set()); }} /></label>
          <DatePickerField label="Desde" ariaLabel="Fecha desde" value={fechaDesde} onChange={(value) => { setFechaDesde(value); setRowsPage(1); setSelectedRowIds(new Set()); }} />
          <DatePickerField label="Hasta" ariaLabel="Fecha hasta" value={fechaHasta} onChange={(value) => { setFechaHasta(value); setRowsPage(1); setSelectedRowIds(new Set()); }} />
        </div>
        {invalidRange ? <p className="auth-error" role="alert">La fecha desde no puede ser posterior a la fecha hasta.</p> : null}
        <p className="dashboard-subtitle">Los filtros de columna se aplican a la página actual. La selección se limpia cuando los movimientos dejan de estar visibles.</p>
        {selectionEnabled && rows.length > 0 ? (
          <div className="dashboard-bulk-actions">
            <span className="dashboard-bulk-selection">
              {selectedRowsCount > 0
                ? `${selectedRowsCount} ${selectedRowsCount === 1 ? 'línea seleccionada' : 'líneas seleccionadas'}`
                : 'Selecciona movimientos desde la primera columna'}
            </span>
            <div className="dashboard-bulk-actions-buttons">
              <span className="dashboard-subtitle" aria-live="polite">
                {bulkActionStatus ?? (selectedRowsCount > 0 ? 'Acciones sobre selección' : 'Sin selección activa')}
              </span>
              {canFlagRows ? (
                <button
                  type="button"
                  className="dashboard-icon-action dashboard-flag-selected"
                  disabled={actionLoading || selectedRowsCount === 0}
                  aria-label={bulkFlagAction === 'unflag' ? 'Quitar alerta de la selección' : 'Marcar selección con alerta'}
                  title={bulkFlagAction === 'unflag' ? 'Quitar alerta de la selección' : 'Marcar selección con alerta'}
                  aria-pressed={bulkFlagAction === 'unflag'}
                  onClick={() => void flagSelectedRows()}
                >
                  <Flag size={16} aria-hidden="true" />
                </button>
              ) : null}
              {canDeleteRows ? (
              <button
                type="button"
                className="dashboard-icon-action dashboard-row-delete"
                disabled={actionLoading || selectedRowsCount === 0}
                aria-label="Eliminar movimientos seleccionados"
                title="Eliminar movimientos seleccionados"
                onClick={() => setBulkDeleteOpen(true)}
              >
                <Trash2 size={16} aria-hidden="true" />
              </button>
              ) : null}
            </div>
          </div>
        ) : null}

        {rowsTotal > 0 ? (
          <div className="account-rows-pagination" aria-label="Paginación del desglose de cuenta">
            <span>
              Mostrando {filasMostradas.desde}-{filasMostradas.hasta} de {rowsTotal} movimientos
            </span>
            <div className="account-rows-pagination-actions">
              <button
                type="button"
                disabled={actionLoading || rowsPage <= 1}
                onClick={() => { setSelectedRowIds(new Set()); setRowsPage((current) => Math.max(1, current - 1)); }}
              >
                Anterior
              </button>
              <span>Página {rowsPage} / {rowsTotalPages}</span>
              <button
                type="button"
                disabled={actionLoading || rowsPage >= rowsTotalPages}
                onClick={() => { setSelectedRowIds(new Set()); setRowsPage((current) => Math.min(rowsTotalPages, current + 1)); }}
              >
                Siguiente
              </button>
              <PageSizeSelect
                value={rowsPageSize}
                options={[100, 200, 500]}
                ariaLabel="Movimientos por página"
                onChange={(next) => {
                  setRowsPageSize(next);
                  setSelectedRowIds(new Set());
                  setRowsPage(1);
                }}
              />
            </div>
          </div>
        ) : null}

        <ExtractoTable
          rows={invalidRange ? [] : rows}
          loading={loading}
          sortBy={sortBy}
          sortDir={sortDir}
          visibleColumns={permittedVisibleColumns}
          columnOrder={columnOrder}
          columnPreferencesSaving={columnPreferencesSaving || !columnPreferencesQuery.data || columnPreferencesQuery.isLoading || Boolean(columnPreferencesQuery.error)}
          excludedColumns={excludedColumns}
          availableExtraColumns={permittedExtraColumns}
          onSort={(field) => { if (field === sortBy) setSortDir((dir) => dir === 'asc' ? 'desc' : 'asc'); else { setSortBy(field); setSortDir('asc'); } setRowsPage(1); setSelectedRowIds(new Set()); }}
          onToggleColumn={(column, available) => void toggleColumn(column, available)}
          onShowAllColumns={showAllColumns}
          onReorderColumns={reorderColumns}
          onSaveCell={saveCell}
          onToggleCheck={toggleCheck}
          onToggleFlag={toggleFlag}
          onInsertRow={insertRow}
          onOpenAudit={(row, column) => void openAudit(row, column)}
          onOpenDesglose={(row) => void openDesglose(row)}
          canAddRow={tableCanAddRow}
          canEditCell={tableCanEditCell}
          inlineInsertEnabled={modo === 'edicion' && canAddRows}
          onClearFilters={() => { setSearch(''); setFechaDesde(''); setFechaHasta(''); setRowsPage(1); setSelectedRowIds(new Set()); }}
          hasExternalFilters={Boolean(search || fechaDesde || fechaHasta)}
          selectedRowIds={selectionEnabled ? selectedRowIds : undefined}
          onSelectRow={selectionEnabled ? toggleRowSelection : undefined}
          onSelectAllRows={selectionEnabled ? toggleSelectVisible : undefined}
          onFilteredRowsChange={selectionEnabled ? retainVisibleSelection : undefined}
        />
      </section>

      <Modal
        open={isImportModalOpen}
        onClose={closeImportModal}
        titleId="import-modal-title"
        title="Importar movimientos"
        subtitleId="import-modal-description"
        subtitle={`Cuenta: ${summary.cuenta_nombre}`}
        subtitleClassName="import-muted"
        descriptionId="import-modal-description"
        variant="stack-top"
        panelClassName="import-modal"
        headerClassName="import-modal-header"
        bareBody
        closeButtonClassName="import-modal-close"
        closeLabel="Cerrar modal de importación"
      >
        <div className="import-modal-body">
          <iframe
            title={`Importación cuenta ${summary.cuenta_nombre}`}
            src={importUrl}
            className="import-modal-frame"
            tabIndex={0}
          />
        </div>
      </Modal>

      <AuditCellModal open={auditColumn !== null} column={auditColumn} data={auditData} loading={auditLoading} error={auditError} onClose={() => { auditAbortRef.current?.abort(); setAuditColumn(null); }} />
      <DesgloseModal open={Boolean(desgloseRow)} row={desgloseRow} data={desgloseData} loading={desgloseLoading} saving={desgloseSaving} error={desgloseError} canEdit={canEditCell('desglose')} onClose={() => { if (!desgloseSaving) { desgloseAbortRef.current?.abort(); setDesgloseRow(null); } }} onSave={saveDesglose} />
      <ConfirmDialog
        open={bulkDeleteOpen}
        title="Eliminar movimientos seleccionados"
        message={
          selectedRowsCount > 0
            ? `Vas a enviar a papelera ${selectedRowsCount} ${selectedRowsCount === 1 ? 'movimiento' : 'movimientos'}${selectedRowsPreview ? ` (Nº ${selectedRowsPreview}${hiddenSelectedRows > 0 ? ` y ${hiddenSelectedRows} más` : ''})` : ''}. Se auditarán y podrás restaurarlos desde Papelera.`
            : ''
        }
        confirmLabel={bulkDeleteConfirmLabel}
        tone="reversible"
        loading={actionLoading}
        onCancel={() => setBulkDeleteOpen(false)}
        onConfirm={confirmDeleteSelectedRows}
      />
    </section>
  );
}
