import { FormEvent, useId, useState } from 'react';
import Modal from '@/components/common/Modal';
import api from '@/services/api';
import type { IaConexion } from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';

const PROVEEDOR_PERSONALIZADO = 'PERSONALIZADO';

interface ReautenticarClaveModalProps {
  open: boolean;
  conexion: IaConexion | null;
  onClose: () => void;
  onReautenticada: (conexion: IaConexion) => void;
}

export function ReautenticarClaveModal({ open, conexion, onClose, onReautenticada }: ReautenticarClaveModalProps) {
  const [apiKey, setApiKey] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);
  const formId = useId();
  const errorId = useId();

  // En un servidor local compatible con OpenAI la clave puede ir vacia.
  const claveOpcional = conexion?.proveedor === PROVEEDOR_PERSONALIZADO;

  const closeModal = () => {
    setApiKey('');
    setFormError(null);
    onClose();
  };

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setFormError(null);

    if (!conexion) {
      return;
    }
    if (!claveOpcional && !apiKey.trim()) {
      setFormError('Pega la clave API del proveedor.');
      return;
    }

    try {
      setSubmitting(true);
      const { data } = await api.post<IaConexion>(`/ia/conexiones/${conexion.id}/reautenticar`, {
        api_key: apiKey.trim(),
      });
      setApiKey('');
      setFormError(null);
      onClose();
      onReautenticada(data);
    } catch (err) {
      setFormError(extractErrorMessage(err, 'No se pudo volver a autenticar la conexión. Revisa la clave e inténtalo de nuevo.'));
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <Modal
      open={open}
      onClose={closeModal}
      titleId="reautenticar-clave-modal-title"
      title={`Volver a autenticar ${conexion?.nombre ?? ''}`.trim()}
      descriptionId={formError ? errorId : undefined}
      busy={submitting}
      showCloseButton={false}
      footer={
        <>
          <button type="button" className="button-secondary" onClick={closeModal} disabled={submitting}>
            Cancelar
          </button>
          <button type="submit" form={formId} className="button-primary" disabled={submitting}>
            {submitting ? 'Comprobando...' : 'Volver a autenticar'}
          </button>
        </>
      }
    >
      <form id={formId} onSubmit={submit}>
        {formError ? <p id={errorId} className="auth-error" role="alert">{formError}</p> : null}
        <label className="config-field">
          <span>Clave API{claveOpcional ? ' (opcional)' : ''}</span>
          <input
            type="password"
            value={apiKey}
            onChange={(event) => setApiKey(event.target.value)}
            autoComplete="off"
          />
        </label>
        <p className="config-note">
          La clave se guarda cifrada y no se vuelve a mostrar.
        </p>
      </form>
    </Modal>
  );
}
