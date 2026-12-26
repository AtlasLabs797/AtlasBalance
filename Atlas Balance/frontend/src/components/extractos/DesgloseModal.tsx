import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Plus, Trash2 } from 'lucide-react';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import Modal from '@/components/common/Modal';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { useConfirmDialog } from '@/hooks/useConfirmDialog';
import type { Extracto, ExtractoDesgloseResumen } from '@/types';
import { formatCurrency, parseEuropeanNumber } from '@/utils/formatters';

interface DesgloseModalProps {
  open: boolean;
  row: Extracto | null;
  data: ExtractoDesgloseResumen | null;
  loading: boolean;
  saving: boolean;
  error: string | null;
  canEdit: boolean;
  onClose: () => void;
  onSave: (lineas: DesgloseDraftPayload[], version: string) => Promise<void>;
}

export interface DesgloseDraftPayload {
  id?: string;
  tercero_nombre: string;
  importe: number;
  notas?: string | null;
}

interface DesgloseDraftLine {
  id?: string;
  tercero_nombre: string;
  importe: string;
  notas: string;
}

// Campo de una linea que la validacion local ha marcado como invalido.
interface CampoInvalido {
  index: number;
  campo: 'tercero_nombre' | 'importe';
}

const ERROR_DESGLOSE_ID = 'desglose-modal-error';
const fieldKey = (index: number, campo: CampoInvalido['campo']) => `${index}:${campo}`;

function serializeDraft(lines: DesgloseDraftLine[]) {
  return JSON.stringify(lines.map((line) => ({
    id: line.id ?? null,
    tercero_nombre: line.tercero_nombre,
    importe: line.importe,
    notas: line.notas,
  })));
}

export default function DesgloseModal({
  open,
  row,
  data,
  loading,
  saving,
  error,
  canEdit,
  onClose,
  onSave
}: DesgloseModalProps) {
  const { confirm, dialogProps: discardDialogProps } = useConfirmDialog();
  const [draft, setDraft] = useState<DesgloseDraftLine[]>([]);
  const [initialDraftSignature, setInitialDraftSignature] = useState('[]');
  const [localError, setLocalError] = useState<string | null>(null);
  const [campoInvalido, setCampoInvalido] = useState<CampoInvalido | null>(null);
  const fieldRefs = useRef<Map<string, HTMLInputElement>>(new Map());

  useEffect(() => {
    if (!open) {
      setDraft([]);
      setInitialDraftSignature('[]');
      setLocalError(null);
      setCampoInvalido(null);
      return;
    }

    const nextDraft = data?.lineas.map((line) => ({
        id: line.id,
        tercero_nombre: line.tercero_nombre,
        importe: String(line.importe),
        notas: line.notas ?? '',
      })) ?? [];
    setDraft(nextDraft);
    setInitialDraftSignature(serializeDraft(nextDraft));
    setLocalError(null);
    setCampoInvalido(null);
  }, [data, open]);

  const draftTotal = useMemo(
    () => draft.reduce((sum, line) => sum + (parseEuropeanNumber(line.importe) ?? 0), 0),
    [draft],
  );
  const extractoMonto = row?.monto ?? data?.extracto_monto ?? 0;
  const diferencia = extractoMonto - draftTotal;
  const estado = draft.length === 0 ? 'sin_desglose' : Math.round(draftTotal * 10000) === Math.round(extractoMonto * 10000) ? 'cuadrado' : 'descuadrado';
  const isDirty = canEdit && serializeDraft(draft) !== initialDraftSignature;

  const requestClose = useCallback(async () => {
    if (saving) return;
    if (isDirty) {
      const discard = await confirm({
        title: 'Cerrar desglose',
        message: 'Hay cambios sin guardar en el desglose. Si cierras ahora, se perderán.',
        confirmLabel: 'Cerrar sin guardar',
        tone: 'reversible',
        cancelLabel: 'Seguir editando',
      });
      if (!discard) return;
    }

    onClose();
  }, [confirm, isDirty, onClose, saving]);

  if (!open || !row) {
    return null;
  }

  const addLine = () => {
    setDraft((current) => [...current, { tercero_nombre: '', importe: '', notas: '' }]);
  };

  const updateLine = (index: number, patch: Partial<DesgloseDraftLine>) => {
    setDraft((current) => current.map((line, i) => (i === index ? { ...line, ...patch } : line)));
    // La marca del campo cae en cuanto el valor vuelve a ser valido.
    setCampoInvalido((current) => {
      if (!current || current.index !== index) {
        return current;
      }
      if (current.campo === 'tercero_nombre') {
        return patch.tercero_nombre !== undefined && patch.tercero_nombre.trim() ? null : current;
      }
      if (patch.importe === undefined) {
        return current;
      }
      const importe = parseEuropeanNumber(patch.importe);
      return importe !== null && importe !== 0 ? null : current;
    });
  };

  const removeLine = (index: number) => {
    setDraft((current) => current.filter((_, i) => i !== index));
    // Al quitar una linea las siguientes cambian de indice: la marca dejaria de
    // apuntar a su campo.
    setCampoInvalido((current) => (current && current.index >= index ? null : current));
  };

  const save = async () => {
    if (!data?.version) {
      setLocalError('Recarga el desglose antes de guardar.');
      return;
    }

    const payload: DesgloseDraftPayload[] = [];
    for (let index = 0; index < draft.length; index += 1) {
      const line = draft[index];
      const terceroNombre = line.tercero_nombre.trim();
      if (!terceroNombre) {
        setCampoInvalido({ index, campo: 'tercero_nombre' });
        setLocalError(`La línea ${index + 1} necesita nombre.`);
        fieldRefs.current.get(fieldKey(index, 'tercero_nombre'))?.focus();
        return;
      }

      const importe = parseEuropeanNumber(line.importe);
      if (importe === null || importe === 0) {
        setCampoInvalido({ index, campo: 'importe' });
        setLocalError(`La línea ${index + 1} necesita un importe distinto de cero.`);
        fieldRefs.current.get(fieldKey(index, 'importe'))?.focus();
        return;
      }

      payload.push({
        id: line.id,
        tercero_nombre: terceroNombre,
        importe,
        notas: line.notas.trim() || null,
      });
    }

    setCampoInvalido(null);
    setLocalError(null);
    await onSave(payload, data.version);
  };

  return (
    <>
      <Modal
        open={open}
        onClose={() => void requestClose()}
        titleId="desglose-modal-title"
        title="Desglose del extracto"
        subtitle={`${row.fecha} - ${row.concepto || 'Sin concepto'}`}
        closeLabel="Cerrar desglose"
        size="lg"
        busy={saving}
        footer={
          <>
            <button type="button" className="modal-panel__footer-start" onClick={addLine} disabled={!canEdit || saving || loading}>
              <Plus size={16} aria-hidden="true" />
              Añadir línea
            </button>
            <button type="button" onClick={() => void requestClose()} disabled={saving}>Cancelar</button>
            <button type="button" className="primary" onClick={() => void save()} disabled={!canEdit || saving || loading}>
              {saving ? 'Guardando...' : 'Guardar'}
            </button>
          </>
        }
      >
        <section className={`desglose-summary desglose-summary--${estado}`}>
          <span>Extracto: <strong>{formatCurrency(extractoMonto, row.divisa ?? 'EUR')}</strong></span>
          <span>Desglose: <strong>{formatCurrency(draftTotal, row.divisa ?? 'EUR')}</strong></span>
          <span>Diferencia: <strong>{formatCurrency(diferencia, row.divisa ?? 'EUR')}</strong></span>
        </section>

        {loading ? (
          <PageSkeleton variant="table" rows={3} columns={4} label="Cargando desglose..." />
        ) : (
          <>
            {(error || localError) ? <p id={ERROR_DESGLOSE_ID} className="auth-error" role="alert">{localError ?? error}</p> : null}
            <div className="desglose-lines" role="table" aria-label="Líneas del desglose">
              <div className="desglose-line desglose-line--head" role="row">
                <span role="columnheader">Persona</span>
                <span role="columnheader">Importe</span>
                <span role="columnheader">Notas</span>
                <span role="columnheader">Acción</span>
              </div>
              {draft.length === 0 ? (
                <p className="desglose-empty">Sin líneas de desglose.</p>
              ) : (
                draft.map((line, index) => (
                  <div className="desglose-line" role="row" key={line.id ?? `new-${index}`}>
                    <label className="desglose-field">
                      <span>Persona</span>
                      <input
                        ref={(node) => {
                          if (node) fieldRefs.current.set(fieldKey(index, 'tercero_nombre'), node);
                          else fieldRefs.current.delete(fieldKey(index, 'tercero_nombre'));
                        }}
                        value={line.tercero_nombre}
                        disabled={!canEdit || saving}
                        aria-label={`Persona de la línea ${index + 1}`}
                        aria-invalid={campoInvalido?.index === index && campoInvalido.campo === 'tercero_nombre' ? true : undefined}
                        aria-describedby={campoInvalido?.index === index && campoInvalido.campo === 'tercero_nombre' ? ERROR_DESGLOSE_ID : undefined}
                        placeholder="Persona"
                        onChange={(event) => updateLine(index, { tercero_nombre: event.target.value })}
                      />
                    </label>
                    <label className="desglose-field">
                      <span>Importe</span>
                      <input
                        ref={(node) => {
                          if (node) fieldRefs.current.set(fieldKey(index, 'importe'), node);
                          else fieldRefs.current.delete(fieldKey(index, 'importe'));
                        }}
                        value={line.importe}
                        disabled={!canEdit || saving}
                        aria-label={`Importe de la línea ${index + 1}`}
                        aria-invalid={campoInvalido?.index === index && campoInvalido.campo === 'importe' ? true : undefined}
                        aria-describedby={campoInvalido?.index === index && campoInvalido.campo === 'importe' ? ERROR_DESGLOSE_ID : undefined}
                        placeholder="Importe"
                        inputMode="decimal"
                        onChange={(event) => updateLine(index, { importe: event.target.value })}
                      />
                    </label>
                    <label className="desglose-field">
                      <span>Notas</span>
                      <input
                        value={line.notas}
                        disabled={!canEdit || saving}
                        aria-label={`Notas de la línea ${index + 1}`}
                        placeholder="Notas"
                        onChange={(event) => updateLine(index, { notas: event.target.value })}
                      />
                    </label>
                    <button
                      type="button"
                      className="desglose-icon-button"
                      disabled={!canEdit || saving}
                      title="Eliminar línea"
                      aria-label={`Eliminar línea ${index + 1}`}
                      onClick={() => removeLine(index)}
                    >
                      <Trash2 size={16} aria-hidden="true" />
                    </button>
                  </div>
                ))
              )}
            </div>
          </>
        )}
      </Modal>
      <ConfirmDialog {...discardDialogProps} />
    </>
  );
}
