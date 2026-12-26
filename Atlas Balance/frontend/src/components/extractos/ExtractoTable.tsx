import { useEffect, useMemo, useRef, useState } from 'react';
import type { CSSProperties, KeyboardEvent as ReactKeyboardEvent } from 'react';
import { useVirtualizer } from '@tanstack/react-virtual';
import { useId } from 'react';
import { ArrowDown, ArrowUp, Columns3, FilterX, History, Plus, Search } from 'lucide-react';
import { AppSelect } from '@/components/common/AppSelect';
import { DatePickerField } from '@/components/common/DatePickerField';
import { EmptyState } from '@/components/common/EmptyState';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { SignedAmount } from '@/components/common/SignedAmount';
import EditableCell from '@/components/extractos/EditableCell';
import { BASE_COLUMNS } from '@/components/extractos/extractoColumns';
import { useDebouncedValue } from '@/hooks/useDebouncedValue';
import { useUiStore } from '@/stores/uiStore';
import type { Extracto } from '@/types';
import { createCanEditCellCache } from '@/utils/canEditCellCache';
import { densityRowHeight, isCoarsePointer, type Density } from '@/utils/density';
import { formatCurrency, formatDate, getAmountTone, parseEuropeanNumber } from '@/utils/formatters';
import { hoy } from '@/utils/hoy';
import { borradorNotaAlertaVigente, crearBorradorNotaAlerta, notaAlertaCambiada, type BorradorNotaAlerta } from '@/utils/notaAlerta';

export interface InsertExtractoDraftPayload {
  cuenta_id: string;
  insert_before_fila_numero: number;
  fecha: string;
  concepto: string;
  comentarios: string;
  monto: number;
  saldo: number;
  columnas_extra: Record<string, string>;
}

interface InsertRowDraft {
  afterRowId: string;
  anchorFilaNumero: number;
  insertBeforeFilaNumero: number;
  cuentaId: string;
  cuentaNombre?: string;
  fecha: string;
  concepto: string;
  comentarios: string;
  monto: string;
  saldo: string;
  columnas_extra: Record<string, string>;
}

interface ExtractoTableProps {
  rows: Extracto[];
  loading: boolean;
  sortBy: string;
  sortDir: 'asc' | 'desc';
  visibleColumns: string[] | null;
  columnOrder: string[] | null;
  columnPreferencesSaving?: boolean;
  excludedColumns?: string[];
  availableExtraColumns: string[];
  onSort: (field: string) => void;
  onToggleColumn: (column: string, availableColumns: string[]) => void;
  onShowAllColumns: (availableColumns: string[]) => void;
  onReorderColumns: (columns: string[]) => void;
  selectedRowIds?: Set<string>;
  onSelectRow?: (rowId: string, selected: boolean) => void;
  onSelectAllRows?: (rowIds: string[], selected: boolean) => void;
  onFilteredRowsChange?: (rowIds: string[]) => void;
  onSaveCell: (row: Extracto, column: string, value: string) => Promise<void>;
  onToggleCheck: (row: Extracto, checked: boolean) => Promise<void>;
  onToggleFlag: (row: Extracto, flagged: boolean, nota?: string) => Promise<void>;
  onInsertRow: (anchorRow: Extracto, payload: InsertExtractoDraftPayload) => Promise<void>;
  onOpenAudit: (row: Extracto, column: string) => void;
  onOpenDesglose: (row: Extracto) => void;
  canAddRow: (row: Extracto) => boolean;
  canEditCell: (row: Extracto, column: string) => boolean;
  inlineInsertEnabled: boolean;
  onClearFilters: () => void;
  hasExternalFilters: boolean;
}

const AMOUNT_COLUMNS = new Set(['monto', 'saldo']);
const SORTABLE_COLUMNS = new Set<string>(['fila_numero', 'fecha', 'concepto', 'comentarios', 'monto', 'saldo', 'fecha_creacion']);
const DEFAULT_FOCUSED_CELL = { rowIndex: 0, colIndex: 0 };
// La columna de seleccion vive fuera de activeColumns: su indice en la rejilla
// es -1 y solo existe cuando la tabla permite seleccionar filas.
const SELECTION_COL_INDEX = -1;

export default function ExtractoTable({
  rows,
  loading,
  sortBy,
  sortDir,
  visibleColumns,
  columnOrder,
  columnPreferencesSaving = false,
  excludedColumns,
  availableExtraColumns,
  onSort,
  onToggleColumn,
  onShowAllColumns,
  onReorderColumns,
  selectedRowIds,
  onSelectRow,
  onSelectAllRows,
  onFilteredRowsChange,
  onSaveCell,
  onToggleCheck,
  onToggleFlag,
  onInsertRow,
  onOpenAudit,
  onOpenDesglose,
  canAddRow,
  canEditCell,
  inlineInsertEnabled,
  onClearFilters,
  hasExternalFilters
}: ExtractoTableProps) {
  const [filters, setFilters] = useState<Record<string, string>>({});
  // F-NEW-11 (V-02-03): debounce del input para no re-virtualizar
  // 200 filas en cada pulsacion. 250 ms es suficiente para escritura
  // natural y mantiene la sensacion de respuesta inmediata.
  const debouncedFilters = useDebouncedValue(filters, 250);
  // Borrador de la nota de alerta por fila: solo existe mientras se edita.
  const [flagNotes, setFlagNotes] = useState<Record<string, BorradorNotaAlerta>>({});
  const [showColumns, setShowColumns] = useState(false);
  const [focusedCell, setFocusedCell] = useState(DEFAULT_FOCUSED_CELL);
  const [insertDraft, setInsertDraft] = useState<InsertRowDraft | null>(null);
  const [insertSaving, setInsertSaving] = useState(false);
  const [insertError, setInsertError] = useState<string | null>(null);
  const parentRef = useRef<HTMLDivElement | null>(null);
  const topScrollRef = useRef<HTMLDivElement | null>(null);
  const cellRefs = useRef<Map<string, HTMLDivElement>>(new Map());
  const filtersId = useId();
  const columnsId = useId();

  const extraColumns = useMemo(() => {
    const set = new Set<string>();
    availableExtraColumns.forEach((column) => {
      const trimmed = column.trim();
      if (trimmed) {
        set.add(trimmed);
      }
    });
    rows.forEach((row) => Object.keys(row.columnas_extra ?? {}).forEach((key) => set.add(key)));
    return [...set]
      .filter((column) => !BASE_COLUMNS.includes(column as (typeof BASE_COLUMNS)[number]))
      .sort((a, b) => a.localeCompare(b));
  }, [availableExtraColumns, rows]);

  const allColumns = useMemo(() => {
    const available = [...BASE_COLUMNS, ...extraColumns].filter((column) => !excludedColumns?.includes(column));
    const set = new Set(available);
    return [...(columnOrder ?? []).filter((column) => set.delete(column)), ...available.filter((column) => set.has(column))];
  }, [extraColumns, excludedColumns, columnOrder]);
  const activeColumns = useMemo(() => {
    if (!visibleColumns) {
      return allColumns;
    }
    const selected = new Set(visibleColumns);
    const known = new Set(columnOrder ?? BASE_COLUMNS);
    const next = allColumns.filter((col) => selected.has(col) || !known.has(col));
    return next.length > 0 ? next : allColumns;
  }, [allColumns, visibleColumns, columnOrder]);

  const filteredRows = useMemo(() => {
    return rows.filter((row) => {
      return activeColumns.every((column) => {
        const term = (debouncedFilters[column] ?? '').trim().toLowerCase();
        return matchesColumnFilter(row, column, term);
      });
    });
  }, [rows, debouncedFilters, activeColumns]);

  // R-5: los permisos se evaluaban tres veces por celda y en cada render (un
  // cambio de foco re-renderiza la tabla entera). La cache se invalida sola
  // cuando cambia la funcion de permisos o el objeto fila.
  const canEditCellCached = useMemo(() => createCanEditCellCache(canEditCell), [canEditCell]);

  useEffect(() => {
    onFilteredRowsChange?.(filteredRows.map((row) => row.id));
  }, [filteredRows, onFilteredRowsChange]);

  // El borrador de la nota solo vive mientras se edita: si el servidor cambia
  // la nota (nuestro guardado u otro usuario), se descarta para no pisarla en
  // silencio. Si el guardado falla el servidor no cambia y lo escrito se queda.
  useEffect(() => {
    setFlagNotes((prev) => {
      let cambios = false;
      const next = { ...prev };
      for (const [rowId, borrador] of Object.entries(prev)) {
        const fila = rows.find((row) => row.id === rowId);
        if (fila && !borradorNotaAlertaVigente(borrador, fila.flagged_nota)) {
          delete next[rowId];
          cambios = true;
        }
      }
      return cambios ? next : prev;
    });
  }, [rows]);

  const focusedRow = filteredRows[focusedCell.rowIndex];
  const focusedColumn = activeColumns[focusedCell.colIndex];
  const focusedCellValue =
    focusedRow && focusedColumn ? getDisplayCellValue(focusedRow, focusedColumn) : '';

  const density = useUiStore((state) => state.density);
  const setDensity = useUiStore((state) => state.setDensity);
  // Alto de fila: 44 comodo / 36 compacto (44 en puntero grueso). Debe coincidir
  // con --sheet-row-height de extractos.css.
  const rowHeight = densityRowHeight(density, isCoarsePointer());
  const headerOffset = 80;
  const rowVirtualizer = useVirtualizer({
    count: filteredRows.length,
    getScrollElement: () => parentRef.current,
    estimateSize: (index) => {
      const baseSize = rowHeight;
      return insertDraft?.afterRowId === filteredRows[index]?.id ? baseSize + 214 : baseSize;
    },
    overscan: 15,
    scrollMargin: 0,
    scrollPaddingStart: headerOffset,
    getItemKey: (index) => filteredRows[index]?.id ?? index
  });

  useEffect(() => {
    rowVirtualizer.measure();
  }, [insertDraft?.afterRowId, rowHeight, rowVirtualizer]);

  const selectable = Boolean(onSelectRow && onSelectAllRows && selectedRowIds);

  useEffect(() => {
    setFocusedCell((current) => ({
      rowIndex: clampNumber(current.rowIndex, 0, Math.max(filteredRows.length - 1, 0)),
      colIndex: clampNumber(current.colIndex, selectable ? SELECTION_COL_INDEX : 0, Math.max(activeColumns.length - 1, 0)),
    }));
  }, [activeColumns.length, filteredRows.length, selectable]);

  useEffect(() => {
    if (insertDraft && (!inlineInsertEnabled || !rows.some((row) => row.id === insertDraft.afterRowId && canAddRow(row)))) {
      setInsertDraft(null);
      setInsertError(null);
    }
  }, [canAddRow, inlineInsertEnabled, insertDraft, rows]);

  const gridTemplateColumns = `${selectable ? '48px ' : ''}${activeColumns.length > 0 ? activeColumns.map(getColumnTrack).join(' ') : '1fr'}`;
  const sheetWidth = activeColumns.reduce((total, column) => total + getColumnWidth(column), selectable ? 48 : 0);
  const sheetRootStyle = {
    '--extracto-sheet-width': `${sheetWidth}px`,
  } as CSSProperties;
  const sheetGridStyle = {
    gridTemplateColumns
  } as CSSProperties;

  const focusGridCell = (rowIndex: number, colIndex: number) => {
    if (filteredRows.length === 0 || activeColumns.length === 0) {
      return;
    }

    const nextCell = {
      rowIndex: clampNumber(rowIndex, 0, filteredRows.length - 1),
      colIndex: clampNumber(colIndex, selectable ? SELECTION_COL_INDEX : 0, activeColumns.length - 1),
    };

    setFocusedCell(nextCell);
    rowVirtualizer.scrollToIndex(nextCell.rowIndex, { align: 'auto' });

    window.requestAnimationFrame(() => {
      cellRefs.current.get(getCellKey(nextCell.rowIndex, nextCell.colIndex))?.focus({ preventScroll: true });
    });
  };

  const openInsertDraftBelow = (row: Extracto) => {
    setInsertDraft({
      afterRowId: row.id,
      anchorFilaNumero: row.fila_numero,
      insertBeforeFilaNumero: row.fila_numero,
      cuentaId: row.cuenta_id,
      cuentaNombre: row.cuenta_nombre,
      fecha: row.fecha ?? hoy(),
      concepto: '',
      comentarios: '',
      monto: '0',
      saldo: String(row.saldo ?? 0),
      columnas_extra: Object.fromEntries(extraColumns.map((column) => [column, ''])),
    });
    setInsertError(null);
  };

  const updateInsertDraft = (patch: Partial<InsertRowDraft>) => {
    setInsertDraft((current) => (current ? { ...current, ...patch } : current));
  };

  const updateInsertDraftExtra = (column: string, value: string) => {
    setInsertDraft((current) =>
      current
        ? {
            ...current,
            columnas_extra: { ...current.columnas_extra, [column]: value },
          }
        : current,
    );
  };

  const submitInsertDraft = async (anchorRow: Extracto) => {
    if (!insertDraft || insertSaving) {
      return;
    }

    const monto = parseEuropeanNumber(insertDraft.monto);
    const saldo = parseEuropeanNumber(insertDraft.saldo);
    if (!insertDraft.fecha || monto === null || saldo === null) {
      setInsertError('Completa una fecha válida y usa formato 1.234,56 en Importe y Saldo.');
      return;
    }

    setInsertSaving(true);
    setInsertError(null);
    try {
      await onInsertRow(anchorRow, {
        cuenta_id: insertDraft.cuentaId,
        insert_before_fila_numero: insertDraft.insertBeforeFilaNumero,
        fecha: insertDraft.fecha,
        concepto: insertDraft.concepto,
        comentarios: insertDraft.comentarios,
        monto,
        saldo,
        columnas_extra: insertDraft.columnas_extra,
      });
      setInsertDraft(null);
    } catch (err) {
      setInsertError(err instanceof Error ? err.message : 'No se pudo insertar la fila.');
    } finally {
      setInsertSaving(false);
    }
  };

  const handleGridCellKeyDown = (
    event: ReactKeyboardEvent<HTMLDivElement>,
    rowIndex: number,
    colIndex: number,
  ) => {
    if (isInteractiveTarget(event.target)) {
      return;
    }

    const pageSize = Math.max(
      1,
      Math.floor((parentRef.current?.clientHeight ?? 420) / rowHeight),
    );

    switch (event.key) {
      case 'ArrowLeft':
        event.preventDefault();
        focusGridCell(rowIndex, colIndex - 1);
        break;
      case 'ArrowRight':
        event.preventDefault();
        focusGridCell(rowIndex, colIndex + 1);
        break;
      case 'ArrowUp':
        event.preventDefault();
        focusGridCell(rowIndex - 1, colIndex);
        break;
      case 'ArrowDown':
        event.preventDefault();
        focusGridCell(rowIndex + 1, colIndex);
        break;
      case 'Home':
        event.preventDefault();
        focusGridCell(event.ctrlKey ? 0 : rowIndex, 0);
        break;
      case 'End':
        event.preventDefault();
        focusGridCell(event.ctrlKey ? filteredRows.length - 1 : rowIndex, activeColumns.length - 1);
        break;
      case 'PageUp':
        event.preventDefault();
        focusGridCell(rowIndex - pageSize, colIndex);
        break;
      case 'PageDown':
        event.preventDefault();
        focusGridCell(rowIndex + pageSize, colIndex);
        break;
      case 'Enter':
      case 'F2': {
        event.preventDefault();
        const cell = cellRefs.current.get(getCellKey(rowIndex, colIndex));
        const editButton = cell?.querySelector<HTMLButtonElement>('.cell-edit-button:not(:disabled)');
        if (editButton) {
          editButton.click();
          return;
        }

        cell
          ?.querySelector<HTMLElement>('input:not(:disabled), select:not(:disabled), textarea:not(:disabled), button:not(.cell-audit-button):not(:disabled)')
          ?.focus();
        break;
      }
      default:
        break;
    }
  };

  return (
    <section
      className="extracto-table-section extracto-table-section--compact"
      aria-label="Extractos de la página actual en formato tabla editable"
    >
      <div className="extracto-table-toolbar">
        <div>
          <strong>Movimientos</strong>
        </div>
        <div className="extracto-cell-preview" role="status" aria-live="polite">
          <span className="extracto-cell-preview-label">Celda seleccionada</span>
          {focusedRow && focusedColumn ? (
            <span className="extracto-cell-preview-value" title={focusedCellValue || 'Sin contenido'}>
              <strong>{getColumnLabel(focusedColumn)}</strong>
              <span>{focusedCellValue || '—'}</span>
            </span>
          ) : (
            <span className="extracto-cell-preview-empty">Selecciona una celda para verla completa</span>
          )}
        </div>
        <div className="extracto-table-actions">
          <DensityToggle density={density} onChange={setDensity} />
          <button
            type="button"
            className="extracto-clear-filters"
            onClick={() => {
              setFilters({});
              onClearFilters();
            }}
            disabled={!hasExternalFilters && !Object.values(filters).some(Boolean)}
          >
            <FilterX aria-hidden="true" size={14} strokeWidth={1.8} />
            Borrar filtros
          </button>
          <button
            type="button"
            className="extracto-columns-button"
            onClick={() => setShowColumns((current) => !current)}
            aria-expanded={showColumns}
            aria-controls={columnsId}
          >
            <Columns3 aria-hidden="true" size={14} strokeWidth={1.8} />
            Columnas
          </button>
        </div>
      </div>

      {showColumns ? (
        <div id={columnsId} className="column-visibility-panel" role="group" aria-label="Columnas visibles">
          <div className="column-visibility-panel-actions" aria-label="Acciones de columnas">
            <button
              type="button"
              onClick={() => onShowAllColumns(allColumns)}
              disabled={columnPreferencesSaving || activeColumns.length === allColumns.length}
            >
              Mostrar todas
            </button>
          </div>
          {allColumns.map((column, index) => {
            const checked = visibleColumns ? activeColumns.includes(column) : true;
            const isLastVisibleColumn = checked && activeColumns.length <= 1 && activeColumns.includes(column);

            return (
              <div key={column} className="column-visibility-item">
              <label title={isLastVisibleColumn ? 'Debe quedar al menos una columna visible.' : undefined}>
                <input
                  type="checkbox"
                  checked={checked}
                  disabled={columnPreferencesSaving || isLastVisibleColumn}
                  onChange={() => onToggleColumn(column, allColumns)}
                />
                {getColumnLabel(column)}
              </label>
              <button type="button" aria-label={`Subir ${getColumnLabel(column)}`} disabled={columnPreferencesSaving || index === 0} onClick={() => {
                const next = [...allColumns];
                [next[index - 1], next[index]] = [next[index], next[index - 1]];
                onReorderColumns(next);
              }}>↑</button>
              <button type="button" aria-label={`Bajar ${getColumnLabel(column)}`} disabled={columnPreferencesSaving || index === allColumns.length - 1} onClick={() => {
                const next = [...allColumns];
                [next[index], next[index + 1]] = [next[index + 1], next[index]];
                onReorderColumns(next);
              }}>↓</button>
              </div>
            );
          })}
        </div>
      ) : null}

      <div
        ref={topScrollRef}
        className="extracto-top-scroll"
        role="region"
        aria-label="Desplazamiento horizontal superior de extractos"
        tabIndex={0}
        onScroll={(event) => {
          if (parentRef.current) parentRef.current.scrollLeft = event.currentTarget.scrollLeft;
        }}
      >
        <div style={{ width: sheetWidth, height: 1 }} />
      </div>
      <div
        ref={parentRef}
        className="extracto-table-viewport"
        onScroll={(event) => {
          if (topScrollRef.current) topScrollRef.current.scrollLeft = event.currentTarget.scrollLeft;
        }}
        style={sheetRootStyle}
        role="grid"
        aria-label="Extractos de la página actual en formato hoja editable"
        aria-rowcount={filteredRows.length + 2}
        aria-colcount={activeColumns.length + (selectable ? 1 : 0)}
      >
        <div id={filtersId} className="extracto-table-head" role="rowgroup">
          <div className="extracto-table-head-row" style={sheetGridStyle} role="row" aria-rowindex={1}>
            {selectable ? <div className="cell head" role="columnheader" aria-colindex={1}><input type="checkbox" aria-label="Seleccionar movimientos filtrados de esta página" checked={filteredRows.length > 0 && filteredRows.every((row) => selectedRowIds!.has(row.id))} onChange={(event) => onSelectAllRows!(filteredRows.map((row) => row.id), event.target.checked)} /></div> : null}
            {activeColumns.map((column, columnIndex) => {
              const isSortable = SORTABLE_COLUMNS.has(column);
              return (
                <div
                  key={column}
                  className={`cell head ${getColumnClassName(column)}`}
                  role="columnheader"
                  aria-colindex={columnIndex + 1 + (selectable ? 1 : 0)}
                  aria-sort={isSortable ? (sortBy === column ? (sortDir === 'asc' ? 'ascending' : 'descending') : 'none') : undefined}
                >
                  {isSortable ? (
                    <button type="button" onClick={() => onSort(column)}>
                      <span>{getColumnLabel(column)}</span>
                      {sortBy === column ? (
                        <small>
                          {/* El sentido lo anuncia aria-sort en la cabecera. */}
                          {sortDir === 'asc' ? <ArrowUp aria-hidden="true" size={12} strokeWidth={2} /> : <ArrowDown aria-hidden="true" size={12} strokeWidth={2} />}
                        </small>
                      ) : null}
                    </button>
                  ) : (
                    <span className="extracto-column-label" title="Esta columna no admite ordenación global.">
                      {getColumnLabel(column)}
                    </span>
                  )}
                </div>
              );
            })}
          </div>
          <div className="extracto-table-filter-row" style={sheetGridStyle} role="row" aria-rowindex={2}>
            {selectable ? <div className="cell filter" role="columnheader" aria-colindex={1} /> : null}
            {activeColumns.map((column, columnIndex) => (
              <div
                key={`filter-${column}`}
                className={`cell filter ${getColumnClassName(column)}`}
                role="columnheader"
                aria-colindex={columnIndex + 1 + (selectable ? 1 : 0)}
              >
                {renderFilterControl(column, filters[column] ?? '', (value) => setFilters((prev) => ({ ...prev, [column]: value })))}
              </div>
            ))}
          </div>
        </div>

        <div className="extracto-table-body" role="rowgroup">
          {loading ? (
            <div className="extracto-empty">
              <PageSkeleton rows={5} variant="table" />
            </div>
          ) : filteredRows.length === 0 ? (
            <div className="extracto-empty">
              <EmptyState
                title="No hay movimientos en esta página con estos filtros"
                subtitle="Ajusta los filtros de columna o cambia de página para revisar más movimientos."
              />
            </div>
          ) : (
            <div
              className="extracto-table-spacer"
              role="presentation"
              style={{
                height: `${rowVirtualizer.getTotalSize()}px`
              } as CSSProperties}
            >
              {rowVirtualizer.getVirtualItems().map((virtualRow) => {
                const row = filteredRows[virtualRow.index];
                const rowCanAdd = inlineInsertEnabled && canAddRow(row);
                const isSelectionFocused =
                  focusedCell.rowIndex === virtualRow.index && focusedCell.colIndex === SELECTION_COL_INDEX;
                return (
                  <div
                    key={row.id}
                    ref={rowVirtualizer.measureElement}
                    data-index={virtualRow.index}
                    className={`extracto-virtual-item ${insertDraft?.afterRowId === row.id ? 'extracto-virtual-item--insert-open' : ''}`}
                    style={{
                      transform: `translateY(${virtualRow.start}px)`
                    }}
                  >
                    <div
                      className={`extracto-row ${row.flagged ? 'flagged' : ''}`}
                      style={{ gridTemplateColumns }}
                      role="row"
                      aria-rowindex={virtualRow.index + 3}
                    >
                    {selectable ? (
                      // La celda de seleccion entra en el tabIndex roving de la
                      // rejilla (como la columna "Revisada"): solo es parada de
                      // Tab la fila que tiene el foco, y el checkbox se alcanza
                      // con Tab desde la celda o con Enter/F2.
                      <div
                        className="cell"
                        role="gridcell"
                        aria-colindex={1}
                        aria-selected={isSelectionFocused}
                        tabIndex={isSelectionFocused ? 0 : -1}
                        ref={(node) => {
                          const cellKey = getCellKey(virtualRow.index, SELECTION_COL_INDEX);
                          if (node) {
                            cellRefs.current.set(cellKey, node);
                          } else {
                            cellRefs.current.delete(cellKey);
                          }
                        }}
                        onClick={(event) => {
                          setFocusedCell({ rowIndex: virtualRow.index, colIndex: SELECTION_COL_INDEX });
                          if (event.target === event.currentTarget) {
                            event.currentTarget.focus();
                          }
                        }}
                        onFocus={() => {
                          setFocusedCell({ rowIndex: virtualRow.index, colIndex: SELECTION_COL_INDEX });
                        }}
                        onKeyDown={(event) => handleGridCellKeyDown(event, virtualRow.index, SELECTION_COL_INDEX)}
                      >
                        <input
                          type="checkbox"
                          tabIndex={isSelectionFocused ? 0 : -1}
                          aria-label={`Seleccionar movimiento ${row.fila_numero}`}
                          checked={selectedRowIds!.has(row.id)}
                          onChange={(event) => onSelectRow!(row.id, event.target.checked)}
                        />
                      </div>
                    ) : null}
                    {activeColumns.map((column, columnIndex) => {
                      const isFocusedCell =
                        focusedCell.rowIndex === virtualRow.index && focusedCell.colIndex === columnIndex;
                      const cellKey = getCellKey(virtualRow.index, columnIndex);

                      return (
                      <div
                        key={`${row.id}-${column}`}
                        ref={(node) => {
                          if (node) {
                            cellRefs.current.set(cellKey, node);
                          } else {
                            cellRefs.current.delete(cellKey);
                          }
                        }}
                        className={`cell ${getColumnClassName(column)}`}
                        role="gridcell"
                        aria-colindex={columnIndex + 1 + (selectable ? 1 : 0)}
                        aria-selected={isFocusedCell}
                        tabIndex={isFocusedCell ? 0 : -1}
                        onClick={(event) => {
                          setFocusedCell({ rowIndex: virtualRow.index, colIndex: columnIndex });
                          if (event.target === event.currentTarget) {
                            event.currentTarget.focus();
                          }
                        }}
                        onFocus={() => {
                          setFocusedCell({ rowIndex: virtualRow.index, colIndex: columnIndex });
                        }}
                        onKeyDown={(event) => handleGridCellKeyDown(event, virtualRow.index, columnIndex)}
                        onContextMenu={(e) => {
                          e.preventDefault();
                          onOpenAudit(row, column);
                        }}
                      >
                        {renderCell({
                          row,
                          column,
                          canEdit: canEditCellCached(row, column),
                          canEditFlag: canEditCellCached(row, 'flagged'),
                          canEditFlagNote: canEditCellCached(row, 'flagged_nota'),
                          amountClassName: getAmountClassName(row, column),
                          note: flagNotes[row.id]?.valor ?? row.flagged_nota ?? '',
                          onNoteChange: (next) =>
                            setFlagNotes((prev) => ({
                              ...prev,
                              [row.id]: crearBorradorNotaAlerta(row.flagged_nota, next, prev[row.id]?.base),
                            })),
                          onNoteDiscard: () =>
                            setFlagNotes((prev) => {
                              if (!(row.id in prev)) {
                                return prev;
                              }
                              const next = { ...prev };
                              delete next[row.id];
                              return next;
                            }),
                          onSaveCell,
                          onToggleCheck,
                          onToggleFlag,
                          onOpenDesglose,
                          isActive: isFocusedCell
                        })}
                        {column === 'checked' ? (
                          <button
                            type="button"
                            className="cell-audit-button"
                            tabIndex={isFocusedCell ? 0 : -1}
                            onClick={() => onOpenAudit(row, 'fila_numero')}
                            aria-label={`Ver auditoría de la fila ${row.fila_numero}`}
                            title="Ver historial"
                          >
                            <History aria-hidden="true" size={14} strokeWidth={1.8} />
                          </button>
                        ) : null}
                        {column === 'checked' && rowCanAdd ? (
                          <button
                            type="button"
                            className="extracto-row-insert-trigger"
                            disabled={insertSaving}
                            tabIndex={isFocusedCell ? 0 : -1}
                            aria-label={`Insertar fila debajo de ${row.fila_numero}`}
                            title={`Insertar fila debajo de ${row.fila_numero}`}
                            onClick={(event) => {
                              event.stopPropagation();
                              openInsertDraftBelow(row);
                            }}
                          >
                            <Plus size={14} aria-hidden="true" />
                          </button>
                        ) : null}
                      </div>
                      );
                    })}
                    </div>
                    {insertDraft?.afterRowId === row.id ? (
                      <form
                        className="extracto-insert-form"
                        role="presentation"
                        onSubmit={(event) => {
                          event.preventDefault();
                          void submitInsertDraft(row);
                        }}
                      >
                        <div className="extracto-insert-grid">
                          <DatePickerField
                            label="Fecha"
                            ariaLabel="Fecha de la nueva fila"
                            value={insertDraft.fecha}
                            onChange={(value) => updateInsertDraft({ fecha: value })}
                          />
                          <label className="add-row-field">
                            <span>Concepto</span>
                            <input
                              value={insertDraft.concepto}
                              onChange={(event) => updateInsertDraft({ concepto: event.target.value })}
                            />
                          </label>
                          <label className="add-row-field">
                            <span>Comentarios</span>
                            <input
                              value={insertDraft.comentarios}
                              onChange={(event) => updateInsertDraft({ comentarios: event.target.value })}
                            />
                          </label>
                          <label className="add-row-field">
                            <span>Importe</span>
                            <input
                              inputMode="decimal"
                              value={insertDraft.monto}
                              onChange={(event) => updateInsertDraft({ monto: event.target.value })}
                            />
                          </label>
                          <label className="add-row-field">
                            <span>Saldo</span>
                            <input
                              inputMode="decimal"
                              value={insertDraft.saldo}
                              onChange={(event) => updateInsertDraft({ saldo: event.target.value })}
                            />
                          </label>
                          {extraColumns.map((column) => (
                            <label className="add-row-field" key={column}>
                              <span>{column}</span>
                              <input
                                value={insertDraft.columnas_extra[column] ?? ''}
                                onChange={(event) => updateInsertDraftExtra(column, event.target.value)}
                              />
                            </label>
                          ))}
                        </div>
                        {insertError ? <p className="auth-error" role="alert">{insertError}</p> : null}
                        <div className="extracto-insert-actions">
                          <span className="dashboard-subtitle">
                            Nueva fila debajo de Fila {insertDraft.anchorFilaNumero}
                            {insertDraft.cuentaNombre ? ` - ${insertDraft.cuentaNombre}` : ''}
                          </span>
                          <button
                            type="button"
                            disabled={insertSaving}
                            onClick={() => {
                              setInsertDraft(null);
                              setInsertError(null);
                            }}
                          >
                            Cancelar
                          </button>
                          <button
                            type="submit"
                            disabled={insertSaving || !insertDraft.fecha || insertDraft.monto === '' || insertDraft.saldo === ''}
                          >
                            {insertSaving ? 'Guardando...' : 'Guardar fila'}
                          </button>
                        </div>
                      </form>
                    ) : null}
                  </div>
                );
              })}
            </div>
          )}
        </div>
      </div>

      <div className="extracto-table-footer">
        <span>{filteredRows.length.toLocaleString('es-ES')} de {rows.length.toLocaleString('es-ES')} filas</span>
        <span>{activeColumns.length.toLocaleString('es-ES')} de {allColumns.length.toLocaleString('es-ES')} columnas</span>
      </div>
    </section>
  );
}

function getCellKey(rowIndex: number, colIndex: number): string {
  return `${rowIndex}:${colIndex}`;
}

function clampNumber(value: number, min: number, max: number): number {
  if (max < min) {
    return min;
  }

  return Math.min(Math.max(value, min), max);
}

function isInteractiveTarget(target: EventTarget | null): boolean {
  return target instanceof HTMLElement && Boolean(target.closest('button, input, select, textarea, a, [contenteditable="true"]'));
}

function renderCell({
  row,
  column,
  canEdit,
  canEditFlag,
  canEditFlagNote,
  amountClassName,
  note,
  onNoteChange,
  onNoteDiscard,
  onSaveCell,
  onToggleCheck,
  onToggleFlag,
  onOpenDesglose,
  isActive
}: {
  row: Extracto;
  column: string;
  canEdit: boolean;
  canEditFlag: boolean;
  canEditFlagNote: boolean;
  amountClassName: string;
  note: string;
  onNoteChange: (next: string) => void;
  onNoteDiscard: () => void;
  onSaveCell: (row: Extracto, column: string, value: string) => Promise<void>;
  onToggleCheck: (row: Extracto, checked: boolean) => Promise<void>;
  onToggleFlag: (row: Extracto, flagged: boolean, nota?: string) => Promise<void>;
  onOpenDesglose: (row: Extracto) => void;
  isActive: boolean;
}) {
  if (column === 'fila_numero') return <span>{row.fila_numero}</span>;
  if (column === 'checked') {
    return (
      <input
        type="checkbox"
        checked={row.checked}
        disabled={!canEdit}
        tabIndex={isActive ? 0 : -1}
        aria-label={`Marcar fila ${row.fila_numero} como revisada`}
        onChange={(e) => void onToggleCheck(row, e.target.checked)}
      />
    );
  }
  if (column === 'flagged') {
    return (
      <div className="flag-cell">
        <input
          type="checkbox"
          checked={row.flagged}
          disabled={!canEditFlag}
          tabIndex={isActive ? 0 : -1}
          aria-label={`Marcar fila ${row.fila_numero} con alerta`}
          onChange={(e) => {
            const nextFlagged = e.target.checked;
            if (!nextFlagged) {
              // Al quitar la alerta no hay nada escrito que conservar: se
              // descarta el borrador y manda la nota del servidor.
              onNoteDiscard();
              void onToggleFlag(row, false, undefined);
              return;
            }

            void onToggleFlag(row, true, note);
          }}
        />
        <input
          value={note}
          placeholder={row.flagged ? 'Nota de alerta' : undefined}
          disabled={!canEditFlagNote || !row.flagged}
          tabIndex={isActive ? 0 : -1}
          aria-label={`Nota de alerta para fila ${row.fila_numero}`}
          onChange={(e) => onNoteChange(e.target.value)}
          onBlur={() => {
            if (canEditFlagNote && row.flagged && notaAlertaCambiada(row.flagged_nota, note)) {
              void onToggleFlag(row, row.flagged, note);
            }
          }}
        />
      </div>
    );
  }
  if (column === 'desglose') {
    const count = row.desglose_count ?? 0;
    const estado = row.desglose_estado ?? 'sin_desglose';
    const label = estado === 'cuadrado' ? 'OK' : estado === 'descuadrado' ? 'Desc.' : 'Sin';
    return (
      <button
        type="button"
        className={`desglose-cell-button desglose-cell-button--${estado}`}
        tabIndex={isActive ? 0 : -1}
        title="Abrir desglose del extracto"
        aria-label={`Abrir desglose de fila ${row.fila_numero}`}
        onClick={() => onOpenDesglose(row)}
      >
        <span>{label}</span>
        <small>{count} lin.</small>
      </button>
    );
  }

  const amountValue = column === 'monto' ? row.monto : column === 'saldo' ? row.saldo : null;
  const displayValue = amountValue === null
    ? getDisplayCellValue(row, column)
    : (
      <SignedAmount value={amountValue}>
        {getDisplayCellValue(row, column)}
      </SignedAmount>
    );

  return (
    <EditableCell
      value={getCellValue(row, column)}
      editable={canEdit}
      displayValue={displayValue}
      displayClassName={amountClassName}
      tabIndex={-1}
      onSave={(value) => onSaveCell(row, column, value)}
    />
  );
}

function getDisplayCellValue(row: Extracto, column: string): string {
  if (column === 'fecha' && row.fecha) {
    return formatDate(row.fecha);
  }

  if (column === 'monto') {
    return formatCurrency(row.monto, row.divisa ?? 'EUR');
  }

  if (column === 'saldo') {
    return formatCurrency(row.saldo, row.divisa ?? 'EUR');
  }

  return getCellValue(row, column);
}

function getCellValue(row: Extracto, column: string): string {
  switch (column) {
    case 'fila_numero':
      return String(row.fila_numero);
    case 'checked':
      return row.checked ? 'si revisada' : 'no pendiente';
    case 'flagged':
      return row.flagged ? `si alerta ${row.flagged_nota ?? ''}` : 'no';
    case 'fecha':
      return row.fecha ?? '';
    case 'concepto':
      return row.concepto ?? '';
    case 'comentarios':
      return row.comentarios ?? '';
    case 'desglose':
      return `${row.desglose_estado ?? 'sin_desglose'} ${row.desglose_count ?? 0} ${row.desglose_total ?? 0}`;
    case 'monto':
      return String(row.monto ?? '');
    case 'saldo':
      return String(row.saldo ?? '');
    case 'cuenta_nombre':
      return row.cuenta_nombre ?? '';
    case 'banco_nombre':
      return row.banco_nombre ?? '';
    case 'titular_nombre':
      return row.titular_nombre ?? '';
    case 'divisa':
      return row.divisa ?? '';
    default:
      return row.columnas_extra?.[column] ?? '';
  }
}

function getFilterValue(row: Extracto, column: string): string {
  if (column === 'checked' || column === 'flagged' || column === 'fila_numero') {
    return getCellValue(row, column);
  }

  return `${getCellValue(row, column)} ${getDisplayCellValue(row, column)}`;
}

function matchesColumnFilter(row: Extracto, column: string, term: string): boolean {
  if (!term) return true;

  if (column === 'fecha') {
    const rawDate = (row.fecha ?? '').slice(0, 10);
    const displayDate = getDisplayCellValue(row, column).toLowerCase();
    return rawDate === term || displayDate === term;
  }

  if (column === 'checked') {
    return (row.checked ? 'si' : 'no') === term;
  }

  if (column === 'flagged') {
    return (row.flagged ? 'si' : 'no') === term;
  }

  const value = getFilterValue(row, column);
  return value.toLowerCase().includes(term);
}

function renderFilterControl(column: string, value: string, onChange: (value: string) => void) {
  if (column === 'fecha') {
    return (
      <DatePickerField
        value={value}
        ariaLabel={`Filtrar por ${getColumnLabel(column)}`}
        placeholder="Todas"
        allowClear
        onChange={onChange}
      />
    );
  }

  if (column === 'checked' || column === 'flagged') {
    return (
      <AppSelect
        className="extracto-filter-select"
        ariaLabel={`Filtrar por ${getColumnLabel(column)}`}
        value={value}
        options={[
          { value: '', label: 'Todos' },
          { value: 'si', label: 'Sí' },
          { value: 'no', label: 'No' },
        ]}
        onChange={onChange}
      />
    );
  }

  return (
    <label className="extracto-filter-search">
      <Search aria-hidden="true" size={13} strokeWidth={1.8} />
      <input
        aria-label={`Filtrar por ${getColumnLabel(column)}`}
        placeholder="Filtrar"
        value={value}
        onChange={(event) => onChange(event.target.value)}
      />
    </label>
  );
}

function getAmountClassName(row: Extracto, column: string): string {
  if (!AMOUNT_COLUMNS.has(column)) {
    return '';
  }

  const amount = column === 'monto' ? row.monto : row.saldo;
  return `signed-amount--${getAmountTone(amount)}`;
}

function getColumnTrack(column: string): string {
  return `${getColumnWidth(column)}px`;
}

function getColumnWidth(column: string): number {
  if (column === 'cuenta_nombre') return 216;
  if (column === 'banco_nombre') return 160;
  if (column === 'titular_nombre') return 196;
  if (column === 'divisa') return 92;
  if (column === 'checked') return 144;
  if (column === 'flagged') return 176;
  if (column === 'desglose') return 128;
  if (column === 'fecha') return 124;
  if (column === 'concepto') return 420;
  if (column === 'comentarios') return 316;
  if (AMOUNT_COLUMNS.has(column)) return 164;
  return 176;
}

function getColumnClassName(column: string): string {
  const classes = [`cell--${column.replace(/[^a-z0-9_-]/gi, '-').toLowerCase()}`];
  if (AMOUNT_COLUMNS.has(column)) {
    classes.push('cell--amount');
  }

  return classes.join(' ');
}

function getColumnLabel(column: string): string {
  switch (column) {
    case 'cuenta_nombre':
      return 'Cuenta';
    case 'banco_nombre':
      return 'Banco';
    case 'titular_nombre':
      return 'Titular';
    case 'divisa':
      return 'Divisa';
    case 'checked':
      return 'Revisada';
    case 'flagged':
      return 'Alerta';
    case 'desglose':
      return 'Desglose';
    case 'fecha':
      return 'Fecha';
    case 'concepto':
      return 'Concepto';
    case 'comentarios':
      return 'Comentarios';
    case 'monto':
      return 'Importe';
    case 'saldo':
      return 'Saldo';
    default:
      return column.replace(/_/g, ' ');
  }
}

const DENSITY_OPTIONS: ReadonlyArray<{ value: Density; label: string }> = [
  { value: 'comodo', label: 'Cómodo' },
  { value: 'compacto', label: 'Compacto' },
];

function DensityToggle({
  density,
  onChange,
}: {
  density: Density;
  onChange: (density: Density) => void;
}) {
  const select = (event: ReactKeyboardEvent<HTMLButtonElement>, index: number, step: number) => {
    event.preventDefault();
    const next = DENSITY_OPTIONS[(index + step + DENSITY_OPTIONS.length) % DENSITY_OPTIONS.length];
    onChange(next.value);
    const group = event.currentTarget.parentElement;
    requestAnimationFrame(() => {
      group?.querySelector<HTMLButtonElement>(`[data-density-option="${next.value}"]`)?.focus();
    });
  };

  return (
    <div
      className="extractos-mode-toggle extracto-density-toggle"
      role="radiogroup"
      aria-label="Densidad de la tabla"
    >
      {DENSITY_OPTIONS.map((option, index) => (
        <button
          key={option.value}
          type="button"
          role="radio"
          data-density-option={option.value}
          aria-checked={density === option.value}
          tabIndex={density === option.value ? 0 : -1}
          className={density === option.value ? 'active' : ''}
          onClick={() => onChange(option.value)}
          onKeyDown={(event) => {
            if (event.key === 'ArrowRight' || event.key === 'ArrowDown') {
              select(event, index, 1);
            } else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') {
              select(event, index, -1);
            }
          }}
        >
          {option.label}
        </button>
      ))}
    </div>
  );
}
