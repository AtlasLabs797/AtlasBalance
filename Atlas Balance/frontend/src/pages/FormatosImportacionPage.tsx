import { useEffect, useId, useRef, useState } from 'react';
import { ArrowDown, ArrowUp } from 'lucide-react';
import { AppSelect } from '@/components/common/AppSelect';
import { Combobox } from '@/components/common/Combobox';
import type { ComboboxOption } from '@/components/common/Combobox';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import { EmptyState } from '@/components/common/EmptyState';
import { PageSizeSelect } from '@/components/common/PageSizeSelect';
import { Pagination } from '@/components/common/Pagination';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { useDebouncedValue } from '@/hooks/useDebouncedValue';
import api from '@/services/api';
import { useAuthStore } from '@/stores/authStore';
import type { PaginatedResponse } from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';
import { crearSecuenciaPeticion, type SecuenciaPeticion } from '@/utils/peticionSecuencial';
import '@/styles/layout/routes/formatos-importacion.css';

interface ColumnaExtra {
  nombre: string;
  indice: number;
  etiqueta?: string;
}

interface MapeoColumnas {
  tipo_monto?: TipoMontoImportacion;
  fecha: number;
  concepto: number;
  monto?: number | null;
  ingreso?: number | null;
  egreso?: number | null;
  saldo: number;
  columnas_extra?: ColumnaExtra[];
}

type TipoMontoImportacion = 'una_columna' | 'dos_columnas' | 'tres_columnas';

interface FormatoRow {
  id: string;
  nombre: string;
  banco_nombre: string | null;
  divisa: string | null;
  mapeo_json: MapeoColumnas;
  activo: boolean;
  deleted_at: string | null;
}

interface ColumnaOrdenada {
  nombre: string;
  tipo: 'base' | 'extra';
  indice: number;
}

interface FormatoFormState {
  banco_nombre: string;
  divisa: string;
  activo: boolean;
  tipo_monto: TipoMontoImportacion;
  columnas: ColumnaOrdenada[];
  columnas_extra_nuevas: string[];
}

interface DeleteCandidate {
  id: string;
  nombre: string;
}

interface DivisaOption {
  codigo: string;
  nombre: string | null;
}

const emptyForm: FormatoFormState = {
  banco_nombre: '',
  divisa: 'EUR',
  activo: true,
  tipo_monto: 'una_columna',
  columnas: [
    { nombre: 'Fecha', tipo: 'base', indice: 0 },
    { nombre: 'Concepto', tipo: 'base', indice: 1 },
    { nombre: 'Importe', tipo: 'base', indice: 2 },
    { nombre: 'Saldo', tipo: 'base', indice: 3 },
  ],
  columnas_extra_nuevas: [],
};

const EMPTY_VALUE = 'Sin dato';

function getBaseColumns(tipoMonto: TipoMontoImportacion): ColumnaOrdenada[] {
  const labels = tipoMonto === 'tres_columnas'
    ? ['Fecha', 'Concepto', 'Ingreso', 'Egreso', 'Importe', 'Saldo']
    : tipoMonto === 'dos_columnas'
      ? ['Fecha', 'Concepto', 'Ingreso', 'Egreso', 'Saldo']
      : ['Fecha', 'Concepto', 'Importe', 'Saldo'];

  return labels.map((nombre, indice) => ({
    nombre,
    tipo: 'base',
    indice,
  }));
}

function normalizeTipoMonto(mapeo: Partial<MapeoColumnas>): TipoMontoImportacion {
  if (mapeo.tipo_monto === 'tres_columnas' || (mapeo.ingreso !== undefined && mapeo.egreso !== undefined && mapeo.monto !== undefined)) {
    return 'tres_columnas';
  }

  if (mapeo.tipo_monto === 'dos_columnas' || (mapeo.ingreso !== undefined && mapeo.egreso !== undefined)) {
    return 'dos_columnas';
  }

  return 'una_columna';
}

export default function FormatosImportacionPage() {
  const usuario = useAuthStore((state) => state.usuario);
  const isAdmin = usuario?.rol === 'ADMIN';
  const bancoInputId = useId();

  const [items, setItems] = useState<FormatoRow[]>([]);
  const [divisas, setDivisas] = useState<DivisaOption[]>([]);
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(20);
  const [totalPages, setTotalPages] = useState(1);
  const [search, setSearch] = useState('');
  const debouncedSearch = useDebouncedValue(search);
  const [incluirEliminados, setIncluirEliminados] = useState(false);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const [editingId, setEditingId] = useState<string | null>(null);
  const [form, setForm] = useState<FormatoFormState>(emptyForm);
  const [saving, setSaving] = useState(false);
  const [deleteCandidate, setDeleteCandidate] = useState<DeleteCandidate | null>(null);
  const [suggestedTags, setSuggestedTags] = useState<ComboboxOption[]>([]);

  // Una respuesta que llega fuera de orden (el usuario cambia de filtro o de
  // pagina mientras la peticion esta en vuelo) no debe pisar la vigente ni
  // apagar su estado de carga.
  const secuenciaSugeridasRef = useRef<SecuenciaPeticion>(crearSecuenciaPeticion());
  const secuenciaDivisasRef = useRef<SecuenciaPeticion>(crearSecuenciaPeticion());
  const secuenciaFormatosRef = useRef<SecuenciaPeticion>(crearSecuenciaPeticion());

  const loadSuggestedTags = async () => {
    const secuencia = secuenciaSugeridasRef.current.siguiente();
    try {
      const { data } = await api.get<{ data: string[] }>('/formatos-importacion/columnas-extra-sugeridas');
      if (!secuenciaSugeridasRef.current.esActual(secuencia)) {
        return;
      }
      const nombres = (data?.data ?? []).filter((nombre) => !!nombre && !!nombre.trim());
      setSuggestedTags(nombres.map((nombre) => ({ value: nombre })));
    } catch {
      if (!secuenciaSugeridasRef.current.esActual(secuencia)) {
        return;
      }
      setSuggestedTags([]);
    }
  };

  const loadDivisas = async () => {
    const secuencia = secuenciaDivisasRef.current.siguiente();
    try {
      const { data } = await api.get<DivisaOption[]>('/cuentas/divisas-activas');
      if (!secuenciaDivisasRef.current.esActual(secuencia)) {
        return;
      }
      setDivisas(data ?? []);
      if ((data?.length ?? 0) > 0) {
        setForm((prev) => ({
          ...prev,
          divisa: prev.divisa || data[0].codigo,
        }));
      }
    } catch {
      if (!secuenciaDivisasRef.current.esActual(secuencia)) {
        return;
      }
      setDivisas([]);
    }
  };

  const loadData = async () => {
    const secuencia = secuenciaFormatosRef.current.siguiente();
    setLoading(true);
    setError(null);
    try {
      const { data } = await api.get<PaginatedResponse<FormatoRow>>('/formatos-importacion', {
        params: {
          page,
          pageSize,
          search: debouncedSearch || undefined,
          incluirEliminados: incluirEliminados && isAdmin,
          sortBy: 'fecha_creacion',
          sortDir: 'desc',
        },
      });
      if (!secuenciaFormatosRef.current.esActual(secuencia)) {
        return;
      }
      setItems(data.data ?? []);
      setTotalPages(Math.max(data.total_pages ?? 1, 1));
    } catch (err) {
      if (!secuenciaFormatosRef.current.esActual(secuencia)) {
        return;
      }
      setError(extractErrorMessage(err, 'No se pudieron cargar formatos'));
    } finally {
      if (secuenciaFormatosRef.current.esActual(secuencia)) {
        setLoading(false);
      }
    }
  };

  useEffect(() => {
    void loadDivisas();
    if (isAdmin) {
      void loadSuggestedTags();
    }
  }, [isAdmin]);

  useEffect(() => {
    void loadData();
    // eslint-disable-next-line react-hooks/exhaustive-deps -- recarga controlada por filtros y paginación
  }, [page, pageSize, debouncedSearch, incluirEliminados, isAdmin]);

  const resetForm = () => {
    setEditingId(null);
    setForm({
      ...emptyForm,
      divisa: divisas[0]?.codigo ?? emptyForm.divisa,
    });
  };

  const startEdit = async (id: string) => {
    setSaving(true);
    setError(null);
    try {
      const { data } = await api.get<FormatoRow>(`/formatos-importacion/${id}`, { params: { incluirEliminados: true } });
      setEditingId(id);

      const mapeo = data.mapeo_json ?? {};
      const tipoMonto = normalizeTipoMonto(mapeo);
      const columnasBase: ColumnaOrdenada[] = tipoMonto === 'tres_columnas'
        ? [
            { nombre: 'Fecha', tipo: 'base', indice: mapeo.fecha ?? 0 },
            { nombre: 'Concepto', tipo: 'base', indice: mapeo.concepto ?? 1 },
            { nombre: 'Ingreso', tipo: 'base', indice: mapeo.ingreso ?? 2 },
            { nombre: 'Egreso', tipo: 'base', indice: mapeo.egreso ?? 3 },
            { nombre: 'Importe', tipo: 'base', indice: mapeo.monto ?? 4 },
            { nombre: 'Saldo', tipo: 'base', indice: mapeo.saldo ?? 5 },
          ]
        : tipoMonto === 'dos_columnas'
          ? [
              { nombre: 'Fecha', tipo: 'base', indice: mapeo.fecha ?? 0 },
              { nombre: 'Concepto', tipo: 'base', indice: mapeo.concepto ?? 1 },
              { nombre: 'Ingreso', tipo: 'base', indice: mapeo.ingreso ?? 2 },
              { nombre: 'Egreso', tipo: 'base', indice: mapeo.egreso ?? 3 },
              { nombre: 'Saldo', tipo: 'base', indice: mapeo.saldo ?? 4 },
            ]
          : [
              { nombre: 'Fecha', tipo: 'base', indice: mapeo.fecha ?? 0 },
              { nombre: 'Concepto', tipo: 'base', indice: mapeo.concepto ?? 1 },
              { nombre: 'Importe', tipo: 'base', indice: mapeo.monto ?? 2 },
              { nombre: 'Saldo', tipo: 'base', indice: mapeo.saldo ?? 3 },
            ];

      const columnasExtra: ColumnaOrdenada[] = (mapeo.columnas_extra ?? []).map((col) => ({
        nombre: col.nombre,
        tipo: 'extra',
        indice: col.indice,
      }));

      const todasLasColumnas = [...columnasBase, ...columnasExtra].sort((a, b) => a.indice - b.indice);

      setForm({
        banco_nombre: data.banco_nombre ?? '',
        divisa: data.divisa ?? 'EUR',
        activo: data.activo,
        tipo_monto: tipoMonto,
        columnas: todasLasColumnas,
        columnas_extra_nuevas: [],
      });
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo cargar formato'));
    } finally {
      setSaving(false);
    }
  };

  const addExtraColumn = () => {
    const newName = `Columna ${form.columnas_extra_nuevas.length + 1}`;
    setForm((prev) => ({
      ...prev,
      columnas: [...prev.columnas, { nombre: newName, tipo: 'extra', indice: prev.columnas.length }],
      columnas_extra_nuevas: [...prev.columnas_extra_nuevas, newName],
    }));
  };

  const removeColumn = (index: number) => {
    setForm((prev) => ({
      ...prev,
      columnas: prev.columnas.filter((_, idx) => idx !== index),
    }));
  };

  const updateColumnName = (index: number, newName: string) => {
    setForm((prev) => ({
      ...prev,
      columnas: prev.columnas.map((col, idx) => (idx === index ? { ...col, nombre: newName } : col)),
    }));
  };

  const moveColumn = (index: number, direction: 'up' | 'down') => {
    setForm((prev) => {
      const newColumnas = [...prev.columnas];
      const newIndex = direction === 'up' ? index - 1 : index + 1;
      if (newIndex < 0 || newIndex >= newColumnas.length) return prev;
      [newColumnas[index], newColumnas[newIndex]] = [newColumnas[newIndex], newColumnas[index]];
      return { ...prev, columnas: newColumnas };
    });
  };

  const buildMapeo = (): MapeoColumnas => {
    const mapeo: MapeoColumnas = {
      tipo_monto: form.tipo_monto,
      fecha: 0,
      concepto: 0,
      saldo: 0,
    };

    const columnasExtra: ColumnaExtra[] = [];

    form.columnas.forEach((col, index) => {
      if (col.tipo === 'base') {
        if (col.nombre === 'Fecha') mapeo.fecha = index;
        else if (col.nombre === 'Concepto') mapeo.concepto = index;
        else if (col.nombre === 'Monto' || col.nombre === 'Importe') mapeo.monto = index;
        else if (col.nombre === 'Ingreso') mapeo.ingreso = index;
        else if (col.nombre === 'Egreso') mapeo.egreso = index;
        else if (col.nombre === 'Saldo') mapeo.saldo = index;
      } else {
        const nombre = col.nombre.trim();
        columnasExtra.push({
          nombre,
          indice: index,
          etiqueta: nombre.toLowerCase(),
        });
      }
    });

    if (columnasExtra.length > 0) {
      mapeo.columnas_extra = columnasExtra;
    }

    return mapeo;
  };

  const save = async () => {
    if (!isAdmin) return;
    const bancoNombre = form.banco_nombre.trim();
    if (!bancoNombre) {
      setError('Escribe el banco del formato.');
      return;
    }

    if (!form.divisa.trim()) {
      setError('Selecciona la divisa del formato.');
      return;
    }

    if (form.columnas.length === 0) {
      setError('Manten al menos las columnas base necesarias para importar.');
      return;
    }

    const baseColumnas = form.columnas.filter((col) => col.tipo === 'base');
    const expectedBaseCount = form.tipo_monto === 'tres_columnas' ? 6 : form.tipo_monto === 'dos_columnas' ? 5 : 4;
    const expectedBaseLabels = form.tipo_monto === 'tres_columnas'
      ? 'Fecha, Concepto, Ingreso, Egreso, Importe, Saldo'
      : form.tipo_monto === 'dos_columnas'
        ? 'Fecha, Concepto, Ingreso, Egreso, Saldo'
        : 'Fecha, Concepto, Importe, Saldo';
    if (baseColumnas.length !== expectedBaseCount) {
      setError(`Manten exactamente ${expectedBaseCount} columnas base: ${expectedBaseLabels}.`);
      return;
    }

    const extraClaves = new Set<string>();
    for (const col of form.columnas) {
      if (col.tipo === 'extra') {
        const trimmedName = col.nombre.trim();
        if (trimmedName.length === 0) {
          setError('Escribe un nombre para cada columna extra.');
          return;
        }
        const clave = trimmedName.toLowerCase();
        if (extraClaves.has(clave)) {
          setError(`No repitas nombres de columnas extra: "${trimmedName}"`);
          return;
        }
        extraClaves.add(clave);
      }
    }

    setSaving(true);
    setError(null);
    const payload = {
      nombre: bancoNombre,
      banco_nombre: bancoNombre,
      divisa: form.divisa.trim().toUpperCase(),
      activo: form.activo,
      mapeo_json: buildMapeo(),
    };

    try {
      if (editingId) {
        await api.put(`/formatos-importacion/${editingId}`, payload);
      } else {
        await api.post('/formatos-importacion', payload);
      }
      resetForm();
      await loadData();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo guardar formato'));
    } finally {
      setSaving(false);
    }
  };

  const remove = async () => {
    if (!isAdmin || !deleteCandidate) return;
    setSaving(true);
    setError(null);
    try {
      await api.delete(`/formatos-importacion/${deleteCandidate.id}`);
      setDeleteCandidate(null);
      await loadData();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo eliminar formato'));
    } finally {
      setSaving(false);
    }
  };

  const restore = async (id: string) => {
    if (!isAdmin) return;
    try {
      await api.post(`/formatos-importacion/${id}/restaurar`);
      await loadData();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo restaurar formato'));
    }
  };

  const updateTipoMonto = (tipoMonto: TipoMontoImportacion) => {
    setForm((prev) => {
      const extras = prev.columnas.filter((col) => col.tipo === 'extra');
      return {
        ...prev,
        tipo_monto: tipoMonto,
        columnas: [...getBaseColumns(tipoMonto), ...extras],
      };
    });
  };

  return (
    <section className="entity-page formatos-page page">
      <header className="entity-header page-header">
        <div className="page-header__lead">
          <h1 className="page-header__title">Formatos de importación</h1>
          <p className="page-header__subtitle">Define cómo se leen las columnas de cada banco al importar extractos.</p>
        </div>
        {isAdmin && <button type="button" className="users-primary-button" onClick={resetForm}>Nuevo formato</button>}
      </header>

      <div className="entity-filters">
        <input
          type="search"
          autoComplete="off"
          autoCapitalize="none"
          autoCorrect="off"
          spellCheck={false}
          enterKeyHint="search"
          aria-label="Buscar formatos por nombre, banco o divisa"
          placeholder="Buscar por nombre/banco/divisa"
          value={search}
          onChange={(e) => {
            setPage(1);
            setSearch(e.target.value);
          }}
        />
        <PageSizeSelect
          value={pageSize}
          options={[10, 20, 50]}
          onChange={(next) => {
            setPage(1);
            setPageSize(next);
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
        <div className="users-table-card">
          {loading ? <PageSkeleton variant="table" rows={5} columns={6} label="Cargando formatos..." /> : null}
          {!loading && items.length === 0 ? (
            <EmptyState
              headingLevel="h2"
              title="No hay formatos con estos filtros."
              subtitle="Crea un formato para importar extractos bancarios sin mapear columnas a mano cada vez."
            />
          ) : null}
          {!loading && items.length > 0 && (
            <div className="users-table-scroll" role="region" tabIndex={0} aria-label="Tabla de formatos de importación">
            <table>
              <caption className="sr-only">Formatos de importación</caption>
              <colgroup>
                <col className="formatos-col-banco" />
                <col className="formatos-col-divisa" />
                <col className="formatos-col-base" />
                <col className="formatos-col-extra" />
                <col className="formatos-col-estado" />
                {isAdmin && <col className="formatos-col-acciones" />}
              </colgroup>
              <thead>
                <tr>
                  <th scope="col">Banco</th>
                  <th scope="col">Divisa</th>
                  <th scope="col">Columnas base</th>
                  <th scope="col">Extra</th>
                  <th scope="col">Estado</th>
                  {isAdmin && <th scope="col">Acciones</th>}
                </tr>
              </thead>
              <tbody>
                {items.map((item) => (
                  <tr key={item.id}>
                    <td>{item.banco_nombre || EMPTY_VALUE}</td>
                    <td>{item.divisa || EMPTY_VALUE}</td>
                    <td>
                      {(item.mapeo_json?.tipo_monto ?? 'una_columna') === 'tres_columnas'
                        ? `F:${item.mapeo_json?.fecha ?? '-'} / C:${item.mapeo_json?.concepto ?? '-'} / I:${item.mapeo_json?.ingreso ?? '-'} / E:${item.mapeo_json?.egreso ?? '-'} / M:${item.mapeo_json?.monto ?? '-'} / S:${item.mapeo_json?.saldo ?? '-'}`
                        : (item.mapeo_json?.tipo_monto ?? 'una_columna') === 'dos_columnas'
                          ? `F:${item.mapeo_json?.fecha ?? '-'} / C:${item.mapeo_json?.concepto ?? '-'} / I:${item.mapeo_json?.ingreso ?? '-'} / E:${item.mapeo_json?.egreso ?? '-'} / S:${item.mapeo_json?.saldo ?? '-'}`
                          : `F:${item.mapeo_json?.fecha ?? '-'} / C:${item.mapeo_json?.concepto ?? '-'} / M:${item.mapeo_json?.monto ?? '-'} / S:${item.mapeo_json?.saldo ?? '-'}`}
                    </td>
                    <td>
                      {(item.mapeo_json?.columnas_extra?.length ?? 0) === 0
                        ? <span className="import-muted">—</span>
                        : (
                          <span className="formatos-extra-list">
                            {item.mapeo_json!.columnas_extra!.map((col, i) => (
                              <span key={i} className="formatos-extra-chip">
                                {col.nombre}
                              </span>
                            ))}
                          </span>
                        )
                      }
                    </td>
                    <td>
                      {item.deleted_at
                        ? <span className="users-badge users-badge--danger">Eliminado</span>
                        : item.activo
                          ? <span className="users-badge users-badge--ok">Activo</span>
                          : <span className="users-badge">Inactivo</span>}
                    </td>
                    {isAdmin && (
                      <td>
                        <div className="users-row-actions formatos-row-actions">
                        <button type="button" onClick={() => startEdit(item.id)} disabled={saving} aria-label={`Editar formato ${item.nombre}`}>Editar</button>
                        {!item.deleted_at ? (
                          <button
                            type="button"
                            className="button-danger"
                            onClick={() => setDeleteCandidate({ id: item.id, nombre: item.nombre })}
                            disabled={saving}
                            aria-label={`Eliminar formato ${item.nombre}`}
                          >
                            Eliminar
                          </button>
                        ) : (
                          <button type="button" onClick={() => restore(item.id)} disabled={saving} aria-label={`Restaurar formato ${item.nombre}`}>Restaurar</button>
                        )}
                        </div>
                      </td>
                    )}
                  </tr>
                ))}
              </tbody>
            </table>
            </div>
          )}
          <Pagination
            label={<>Página {page} / {totalPages}</>}
            onPrev={() => setPage((p) => Math.max(1, p - 1))}
            onNext={() => setPage((p) => Math.min(totalPages, p + 1))}
            prevDisabled={page <= 1}
            nextDisabled={page >= totalPages}
          />
        </div>

        {isAdmin && (
          <form
            className="users-form-card"
            onSubmit={(e) => {
              e.preventDefault();
              void save();
            }}
          >
            <h2>{editingId ? 'Editar formato' : 'Nuevo formato'}</h2>

            <label htmlFor={bancoInputId}>Banco</label>
            <input id={bancoInputId} value={form.banco_nombre} onChange={(e) => setForm((prev) => ({ ...prev, banco_nombre: e.target.value }))} />

            <AppSelect
              label="Divisa"
              value={form.divisa}
              options={divisas.map((divisa) => ({
                value: divisa.codigo,
                label: `${divisa.codigo} ${divisa.nombre ? `- ${divisa.nombre}` : ''}`,
              }))}
              onChange={(next) => setForm((prev) => ({ ...prev, divisa: next }))}
            />

            <AppSelect
              label="Tipo de importe"
              value={form.tipo_monto}
              options={[
                { value: 'una_columna', label: 'Una columna: Importe firmado' },
                { value: 'dos_columnas', label: 'Dos columnas: Ingreso y Egreso' },
                { value: 'tres_columnas', label: 'Tres columnas: Ingreso, Egreso e Importe' },
              ]}
              onChange={(next) => updateTipoMonto(next as TipoMontoImportacion)}
            />

            <fieldset>
              <legend>Orden de columnas de importación</legend>
              <p className="formatos-fieldset-help">
                Define el orden real del archivo bancario. En dos/tres columnas, Ingreso/Egreso calculan el importe firmado; Importe banco solo valida cuadre.
              </p>
              <div className="formatos-column-list">
                {form.columnas.map((col, index) => (
                  <div key={`${col.tipo}-${index}`} className="extra-col-row">
                    <span className="formatos-column-name">
                      <strong className="formatos-column-index">
                        [{index}]
                      </strong>
                      {col.tipo === 'base' ? (
                        <span>{col.nombre}</span>
                      ) : (
                        <Combobox
                          value={col.nombre}
                          options={suggestedTags}
                          onChange={(next) => updateColumnName(index, next)}
                          placeholder="Nombre de columna"
                          ariaLabel={`Nombre de columna ${index}`}
                          className="formatos-column-input"
                          emptyHint={`Crear "${col.nombre || 'nuevo tag'}" como columna nueva`}
                        />
                      )}
                    </span>
                    <div className="formatos-column-actions">
                      <button
                        type="button"
                        className="extra-col-btn-icon"
                        onClick={() => moveColumn(index, 'up')}
                        disabled={index === 0}
                        title="Mover arriba"
                        aria-label={`Mover columna ${col.nombre} arriba`}
                      >
                        <ArrowUp size={16} aria-hidden="true" />
                      </button>
                      <button
                        type="button"
                        className="extra-col-btn-icon"
                        onClick={() => moveColumn(index, 'down')}
                        disabled={index === form.columnas.length - 1}
                        title="Mover abajo"
                        aria-label={`Mover columna ${col.nombre} abajo`}
                      >
                        <ArrowDown size={16} aria-hidden="true" />
                      </button>
                      {col.tipo === 'extra' && (
                        <button type="button" onClick={() => removeColumn(index)} aria-label={`Quitar columna ${col.nombre}`}>Quitar</button>
                      )}
                    </div>
                  </div>
                ))}
              </div>
              <button type="button" className="formatos-add-column" onClick={addExtraColumn}>Añadir columna extra</button>
            </fieldset>

            <label className="users-check-row-item">
              <input
                type="checkbox"
                className="users-check-input"
                checked={form.activo}
                onChange={(e) => setForm((prev) => ({ ...prev, activo: e.target.checked }))}
              />
              <span>Formato activo</span>
            </label>

            <div className="users-form-actions">
              <button type="button" className="button-secondary" onClick={resetForm} disabled={saving}>Limpiar</button>
              <button type="submit" className="button-primary" disabled={saving}>{saving ? 'Guardando...' : 'Guardar'}</button>
            </div>
          </form>
        )}
      </div>

      <ConfirmDialog
        open={!!deleteCandidate}
        title="Eliminar formato"
        message={
          deleteCandidate
            ? `Vas a enviar a papelera el formato ${deleteCandidate.nombre}. Seguirás pudiendo restaurarlo y la acción quedará auditada.`
            : ''
        }
        confirmLabel="Confirmar eliminación"
        tone="reversible"
        loadingLabel="Enviando..."
        loading={saving}
        onCancel={() => setDeleteCandidate(null)}
        onConfirm={remove}
      />
    </section>
  );
}
