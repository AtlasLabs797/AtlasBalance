import { FormEvent, useId, useState } from 'react';
import Modal from '@/components/common/Modal';
import api from '@/services/api';
import type { IaChatGptInicioResponse, IaConexion } from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';

interface ConectarChatGptModalProps {
  open: boolean;
  /** Id de la conexion que se vuelve a autenticar; vacio para una nueva. */
  conexionId?: string;
  onClose: () => void;
  onConectada: (conexion: IaConexion) => void;
}

export function ConectarChatGptModal({ open, conexionId, onClose, onConectada }: ConectarChatGptModalProps) {
  const [callbackUrl, setCallbackUrl] = useState('');
  const [urlManual, setUrlManual] = useState<string | null>(null);
  const [iniciando, setIniciando] = useState(false);
  const [completando, setCompletando] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);
  const formId = useId();
  const errorId = useId();

  // La direccion pegada no se guarda en ningun store ni almacenamiento: vive
  // solo en este estado local y se limpia al cerrar.
  const limpiar = () => {
    setCallbackUrl('');
    setUrlManual(null);
    setFormError(null);
  };

  const closeModal = () => {
    limpiar();
    onClose();
  };

  const abrirChatGpt = async () => {
    setFormError(null);
    setUrlManual(null);
    // La ventana se abre en el propio clic para que el navegador no la bloquee;
    // la URL llega despues de la peticion.
    const ventana = window.open('', '_blank');
    if (ventana) {
      ventana.opener = null;
    }

    try {
      setIniciando(true);
      const { data } = await api.post<IaChatGptInicioResponse>('/ia/conexiones/chatgpt/iniciar', conexionId ? { conexion_id: conexionId } : {});
      if (ventana) {
        ventana.location.href = data.url;
      } else {
        setUrlManual(data.url);
      }
    } catch (err) {
      ventana?.close();
      setFormError(extractErrorMessage(err, 'No se pudo iniciar la conexión con ChatGPT. Inténtalo de nuevo.'));
    } finally {
      setIniciando(false);
    }
  };

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setFormError(null);

    if (!callbackUrl.trim()) {
      setFormError('Pega la dirección completa de la pestaña que se abrió.');
      return;
    }

    try {
      setCompletando(true);
      const { data } = await api.post<IaConexion>('/ia/conexiones/chatgpt/completar', {
        callback_url: callbackUrl.trim(),
      });
      limpiar();
      onClose();
      onConectada(data);
    } catch (err) {
      setFormError(extractErrorMessage(err, 'No se pudo completar la conexión con ChatGPT. Vuelve a abrir ChatGPT y pega la dirección nueva.'));
    } finally {
      setCompletando(false);
    }
  };

  return (
    <Modal
      open={open}
      onClose={closeModal}
      titleId="conectar-chatgpt-modal-title"
      title={conexionId ? 'Volver a autenticar ChatGPT' : 'Continuar con ChatGPT'}
      descriptionId={formError ? errorId : undefined}
      busy={iniciando || completando}
      showCloseButton={false}
      footer={
        <>
          <button type="button" className="button-secondary" onClick={closeModal} disabled={iniciando || completando}>
            Cancelar
          </button>
          <button type="submit" form={formId} className="button-primary" disabled={iniciando || completando}>
            {completando ? 'Completando...' : 'Completar conexión'}
          </button>
        </>
      }
    >
      <form id={formId} className="ia-conexion-form" onSubmit={submit}>
        {formError ? <p id={errorId} className="auth-error" role="alert">{formError}</p> : null}
        <ol className="ia-conexion-pasos">
          <li>
            <button type="button" className="button-secondary" onClick={() => void abrirChatGpt()} disabled={iniciando || completando}>
              {iniciando ? 'Abriendo ChatGPT...' : 'Abrir ChatGPT'}
            </button>
            {urlManual ? (
              <p>
                El navegador ha bloqueado la pestaña nueva.{' '}
                <a href={urlManual} target="_blank" rel="noopener noreferrer">Abre ChatGPT en una pestaña</a>.
              </p>
            ) : null}
          </li>
          <li>
            <p>
              Al aceptar, el navegador intentará abrir una página que empieza por http://127.0.0.1:1455 y dirá que no se puede conectar. Es lo esperado: copia la dirección completa de esa pestaña y pégala aquí.
            </p>
          </li>
          <li>
            <label className="config-field">
              <span>Dirección de la pestaña</span>
              <input
                value={callbackUrl}
                onChange={(event) => setCallbackUrl(event.target.value)}
                autoComplete="off"
                spellCheck={false}
                placeholder="http://127.0.0.1:1455/auth/callback?code=..."
              />
            </label>
          </li>
        </ol>
        <p className="config-note">
          Todos los usuarios con acceso a la IA consumirán este plan de ChatGPT. Las condiciones de OpenAI no permiten que otras personas usen tu cuenta: si sois varios, conecta una clave API. El contexto financiero se envía anonimizado a OpenAI.
        </p>
      </form>
    </Modal>
  );
}
