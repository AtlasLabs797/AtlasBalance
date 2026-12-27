import { useCallback, useEffect, useState } from 'react';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import { EmptyState } from '@/components/common/EmptyState';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { ConectarChatGptModal } from '@/components/ia/ConectarChatGptModal';
import { ConectarProveedorModal } from '@/components/ia/ConectarProveedorModal';
import { IaConexionCard } from '@/components/ia/IaConexionCard';
import { ReautenticarClaveModal } from '@/components/ia/ReautenticarClaveModal';
import api from '@/services/api';
import type { IaConexion, IaConexionesResponse, IaProveedor } from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';

interface IaConexionesPanelProps {
  /** Se llama tras cualquier cambio en las conexiones para refrescar el estado de IA. */
  onConexionesCambiadas?: () => void;
}

export function IaConexionesPanel({ onConexionesCambiadas }: IaConexionesPanelProps) {
  const [conexiones, setConexiones] = useState<IaConexion[]>([]);
  const [proveedores, setProveedores] = useState<IaProveedor[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [errorCarga, setErrorCarga] = useState<string | null>(null);
  const [feedback, setFeedback] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [showProveedorModal, setShowProveedorModal] = useState(false);
  const [chatGptConexionId, setChatGptConexionId] = useState<string | undefined>(undefined);
  const [showChatGptModal, setShowChatGptModal] = useState(false);
  const [reautenticarConexion, setReautenticarConexion] = useState<IaConexion | null>(null);
  const [eliminarConexion, setEliminarConexion] = useState<IaConexion | null>(null);

  const cargar = useCallback(async () => {
    setLoading(true);
    setErrorCarga(null);
    try {
      const { data } = await api.get<IaConexionesResponse>('/ia/conexiones');
      setConexiones(data.conexiones ?? []);
      setProveedores(data.proveedores ?? []);
    } catch (err) {
      setErrorCarga(extractErrorMessage(err, 'Revisa la conexión con el servidor e inténtalo de nuevo.'));
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void cargar();
  }, [cargar]);

  const reemplazar = (conexion: IaConexion) => {
    setConexiones((prev) => prev.map((item) => (item.id === conexion.id ? conexion : item)));
  };

  const ejecutar = async (accion: () => Promise<void>) => {
    setBusy(true);
    setError(null);
    setFeedback(null);
    try {
      await accion();
      onConexionesCambiadas?.();
    } catch (err) {
      setError(extractErrorMessage(err, 'No se pudo completar la operación con la conexión. Inténtalo de nuevo.'));
    } finally {
      setBusy(false);
    }
  };

  const activar = (id: string) =>
    ejecutar(async () => {
      const { data: activada } = await api.post<IaConexion>(`/ia/conexiones/${id}/activar`);
      // V-03.04: como mucho hay una conexion activa en toda la aplicacion, sea
      // del tipo que sea: al activar una, todas las demas dejan de estarlo.
      setConexiones((prev) =>
        prev.map((item) => (item.id === activada.id ? activada : { ...item, activa: false })),
      );
      setFeedback('Conexión en uso.');
    });

  const desactivar = (id: string) =>
    ejecutar(async () => {
      const { data } = await api.post<IaConexion>(`/ia/conexiones/${id}/desactivar`);
      reemplazar(data);
      setFeedback('La conexión ha dejado de usarse.');
    });

  const actualizarModelos = (id: string) =>
    ejecutar(async () => {
      const { data } = await api.post<IaConexion>(`/ia/conexiones/${id}/modelos`);
      reemplazar(data);
      setFeedback(`Modelos actualizados: ${data.modelos?.length ?? 0} detectados.`);
    });

  const eliminar = async () => {
    const objetivo = eliminarConexion;
    if (!objetivo) {
      return;
    }

    await ejecutar(async () => {
      const { data } = await api.delete<{ aviso?: string }>(`/ia/conexiones/${objetivo.id}`);
      setConexiones((prev) => prev.filter((item) => item.id !== objetivo.id));
      setFeedback(data?.aviso ? `Conexión eliminada. ${data.aviso}` : 'Conexión eliminada.');
    });
    setEliminarConexion(null);
  };

  const abrirReautenticacion = (conexion: IaConexion) => {
    if (conexion.tipo_autenticacion === 'oauth') {
      setChatGptConexionId(conexion.id);
      setShowChatGptModal(true);
      return;
    }
    setReautenticarConexion(conexion);
  };

  const conectarProveedor = (conexion: IaConexion) => {
    setConexiones((prev) => [...prev, conexion]);
    setFeedback(`Conexión creada: se detectaron ${conexion.modelos?.length ?? 0} modelos.`);
    onConexionesCambiadas?.();
  };

  const completarChatGpt = (conexion: IaConexion) => {
    setConexiones((prev) =>
      prev.some((item) => item.id === conexion.id) ? prev.map((item) => (item.id === conexion.id ? conexion : item)) : [...prev, conexion],
    );
    setFeedback('ChatGPT conectado.');
    onConexionesCambiadas?.();
  };

  const reautenticada = (conexion: IaConexion) => {
    reemplazar(conexion);
    setFeedback('Conexión autenticada de nuevo.');
    onConexionesCambiadas?.();
  };

  return (
    <section className="config-card" aria-labelledby="ia-conexiones-titulo">
      <header className="config-card-headline">
        <h2 id="ia-conexiones-titulo">Conexiones de IA</h2>
        <p className="config-subtitle">Lo que conectes aquí lo usa toda la aplicación. El modelo y el esfuerzo se eligen en la caja del chat. Las claves se guardan cifradas y no se vuelven a mostrar.</p>
      </header>

      <div className="import-actions">
        <button
          type="button"
          className="button-secondary"
          onClick={() => {
            setChatGptConexionId(undefined);
            setShowChatGptModal(true);
          }}
        >
          Continuar con ChatGPT
        </button>
        <button type="button" className="button-primary" disabled={loading || errorCarga !== null} onClick={() => setShowProveedorModal(true)}>
          Añadir clave API
        </button>
      </div>

      {feedback ? <p className="config-feedback" role="status">{feedback}</p> : null}
      {error ? <p className="auth-error" role="alert">{error}</p> : null}

      {loading ? <PageSkeleton variant="inline" label="Cargando conexiones de IA..." /> : null}

      {!loading && errorCarga ? (
        <EmptyState
          variant="error"
          title="No se pudieron cargar las conexiones de IA."
          subtitle={errorCarga}
          primaryAction={
            <button type="button" className="button-secondary" onClick={() => void cargar()}>
              Reintentar
            </button>
          }
        />
      ) : null}

      {!loading && !errorCarga && conexiones.length === 0 ? (
        <EmptyState
          title="Todavía no hay conexiones de IA."
          subtitle="Continúa con ChatGPT o añade una clave API para que el asistente pueda responder."
        />
      ) : null}

      {!loading && conexiones.length > 0 ? (
        <div className="ia-conexiones-grid">
          {conexiones.map((conexion) => (
            <IaConexionCard
              key={conexion.id}
              conexion={conexion}
              busy={busy}
              onActivar={activar}
              onDesactivar={desactivar}
              onActualizarModelos={actualizarModelos}
              onReautenticar={abrirReautenticacion}
              onEliminar={setEliminarConexion}
            />
          ))}
        </div>
      ) : null}

      <ConectarProveedorModal
        open={showProveedorModal}
        proveedores={proveedores}
        onClose={() => setShowProveedorModal(false)}
        onConectada={conectarProveedor}
      />

      <ConectarChatGptModal
        open={showChatGptModal}
        conexionId={chatGptConexionId}
        onClose={() => setShowChatGptModal(false)}
        onConectada={completarChatGpt}
      />

      <ReautenticarClaveModal
        open={reautenticarConexion !== null}
        conexion={reautenticarConexion}
        onClose={() => setReautenticarConexion(null)}
        onReautenticada={reautenticada}
      />

      <ConfirmDialog
        open={eliminarConexion !== null}
        title="Eliminar conexión"
        message={
          eliminarConexion
            ? `Se eliminará la conexión "${eliminarConexion.nombre}" y su clave.${eliminarConexion.activa ? ' Es la que está en uso: el asistente se quedará sin conexión hasta que actives otra.' : ''}`
            : ''
        }
        confirmLabel="Eliminar conexión"
        tone="irreversible"
        loadingLabel="Eliminando..."
        loading={busy}
        onCancel={() => setEliminarConexion(null)}
        onConfirm={eliminar}
      />
    </section>
  );
}
