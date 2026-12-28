import { FormEvent, useId, useState } from 'react';
import Modal from '@/components/common/Modal';
import { AppSelect } from '@/components/common/AppSelect';
import api from '@/services/api';
import type { IaConexion, IaProveedor } from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';

const PROVEEDOR_PERSONALIZADO = 'PERSONALIZADO';

interface ConectarProveedorModalProps {
  open: boolean;
  proveedores: IaProveedor[];
  onClose: () => void;
  onConectada: (conexion: IaConexion) => void;
}

export function ConectarProveedorModal({ open, proveedores, onClose, onConectada }: ConectarProveedorModalProps) {
  const [proveedor, setProveedor] = useState('');
  const [nombre, setNombre] = useState('');
  const [baseUrl, setBaseUrl] = useState('');
  const [apiKey, setApiKey] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);
  const formId = useId();
  const errorId = useId();

  const opcionesProveedor = proveedores
    .filter((item) => item.tipo_autenticacion === 'api_key')
    .map((item) => ({ value: item.id, label: item.nombre }));
  const proveedorElegido = proveedores.find((item) => item.id === proveedor);
  const requiereUrl = Boolean(proveedorElegido?.requiere_url);
  // En un servidor local compatible con OpenAI la clave puede ir vacia: se envia
  // "" y decide el backend.
  const claveOpcional = proveedor === PROVEEDOR_PERSONALIZADO;

  const limpiar = () => {
    setProveedor('');
    setNombre('');
    setBaseUrl('');
    setApiKey('');
    setFormError(null);
  };

  const closeModal = () => {
    limpiar();
    onClose();
  };

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setFormError(null);

    if (!proveedor) {
      setFormError('Elige un proveedor.');
      return;
    }
    if (requiereUrl && !baseUrl.trim()) {
      setFormError('Escribe la dirección base del proveedor.');
      return;
    }
    if (!claveOpcional && !apiKey.trim()) {
      setFormError('Pega la clave API del proveedor.');
      return;
    }

    try {
      setSubmitting(true);
      const { data } = await api.post<IaConexion>('/ia/conexiones', {
        proveedor,
        nombre: nombre.trim() || undefined,
        api_key: apiKey.trim(),
        base_url: requiereUrl ? baseUrl.trim() : undefined,
      });
      limpiar();
      onClose();
      onConectada(data);
    } catch (err) {
      setFormError(extractErrorMessage(err, 'No se pudo conectar con el proveedor. Revisa la clave y la dirección e inténtalo de nuevo.'));
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <Modal
      open={open}
      onClose={closeModal}
      titleId="conectar-proveedor-modal-title"
      title="Añadir clave API"
      descriptionId={formError ? errorId : undefined}
      busy={submitting}
      showCloseButton={false}
      footer={
        <>
          <button type="button" className="button-secondary" onClick={closeModal} disabled={submitting}>
            Cancelar
          </button>
          <button type="submit" form={formId} className="button-primary" disabled={submitting}>
            {submitting ? 'Conectando...' : 'Conectar y detectar modelos'}
          </button>
        </>
      }
    >
      <form id={formId} className="ia-conexion-form" onSubmit={submit}>
        {formError ? <p id={errorId} className="auth-error" role="alert">{formError}</p> : null}
        <div className="config-field-grid">
          <AppSelect
            label="Proveedor"
            value={proveedor}
            options={[{ value: '', label: 'Elige un proveedor' }, ...opcionesProveedor]}
            onChange={setProveedor}
          />
          <label className="config-field">
            <span>Nombre (opcional)</span>
            <input value={nombre} onChange={(event) => setNombre(event.target.value)} autoComplete="off" />
          </label>
          {requiereUrl ? (
            <label className="config-field">
              <span>Dirección base</span>
              <input
                value={baseUrl}
                onChange={(event) => setBaseUrl(event.target.value)}
                placeholder="https://api.ejemplo.com/v1/"
                autoComplete="off"
              />
              <span className="import-muted">Dirección compatible con OpenAI, por ejemplo https://api.ejemplo.com/v1/.</span>
            </label>
          ) : null}
          <label className="config-field">
            <span>Clave API{claveOpcional ? ' (opcional)' : ''}</span>
            <input
              type="password"
              value={apiKey}
              onChange={(event) => setApiKey(event.target.value)}
              autoComplete="off"
            />
          </label>
        </div>
        <p className="config-note config-note--warning">
          El contexto financiero se envía anonimizado a este proveedor; su conservación depende del contrato de tu cuenta. Solo OpenRouter permite exigir retención cero en cada consulta.
        </p>
      </form>
    </Modal>
  );
}
