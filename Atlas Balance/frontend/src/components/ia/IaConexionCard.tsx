import { useId, useState } from 'react';
import type { IaConexion } from '@/types';
import { filtrarModelos, nivelesAdmitidos } from '@/utils/aiModels';
import { etiquetaEstadoConexion, etiquetaNivelPensamiento } from '@/utils/iaConexiones';
import { formatDateTime } from '@/utils/formatters';

// A partir de este numero de modelos la lista del desplegable lleva buscador.
const MODEL_SEARCH_THRESHOLD = 8;

interface IaConexionCardProps {
  conexion: IaConexion;
  busy: boolean;
  onActivar: (id: string) => Promise<void>;
  onDesactivar: (id: string) => Promise<void>;
  onActualizarModelos: (id: string) => Promise<void>;
  onReautenticar: (conexion: IaConexion) => void;
  onEliminar: (conexion: IaConexion) => void;
}

export function IaConexionCard({
  conexion,
  busy,
  onActivar,
  onDesactivar,
  onActualizarModelos,
  onReautenticar,
  onEliminar,
}: IaConexionCardProps) {
  const [busqueda, setBusqueda] = useState('');
  const buscadorId = useId();

  const modelos = conexion.modelos ?? [];
  const modelosFiltrados = filtrarModelos(modelos, busqueda);
  // V-03.04: la conexion activa es unica para toda la aplicacion y la usan
  // todos los usuarios con acceso a la IA.
  const esChatGpt = conexion.tipo_autenticacion === 'oauth';

  return (
    <article className="ia-conexion-card">
      <header className="ia-conexion-card__head">
        <div>
          <h3>{conexion.nombre}</h3>
          <p className="import-muted">{conexion.proveedor_nombre}</p>
        </div>
        <p
          className={`ia-conexion-estado ia-conexion-estado--${conexion.estado}`}
          role="status"
        >
          {etiquetaEstadoConexion(conexion.estado)}
        </p>
      </header>

      <div className="ia-conexion-tags">
        {conexion.activa ? <span className="ia-conexion-tag ia-conexion-tag--uso">En uso</span> : null}
      </div>

      {esChatGpt ? (
        <p className="config-note">
          Todos los usuarios con acceso a la IA consumirán este plan de ChatGPT. Las condiciones de OpenAI no permiten que otras personas usen tu cuenta: si sois varios, conecta una clave API.{' '}
          <a href="https://chatgpt.com/settings/usage" target="_blank" rel="noopener noreferrer">Gestionar uso</a>.
        </p>
      ) : null}

      {conexion.cuenta_email ? <p className="import-muted">Cuenta: {conexion.cuenta_email}</p> : null}
      {conexion.ultimo_error ? <p className="auth-error" role="alert">{conexion.ultimo_error}</p> : null}

      <p className="import-muted">
        Modelos detectados: {modelos.length}
        {conexion.modelos_actualizados_en ? ` · última detección: ${formatDateTime(conexion.modelos_actualizados_en)}` : ' · sin detección todavía'}
      </p>

      <details className="ia-conexion-modelos">
        <summary>Ver modelos y niveles de pensamiento</summary>
        <div className="ia-conexion-modelos-body">
          {modelos.length > MODEL_SEARCH_THRESHOLD ? (
            <label className="config-field" htmlFor={buscadorId}>
              <span className="sr-only">Buscar modelo</span>
              <input
                id={buscadorId}
                value={busqueda}
                onChange={(event) => setBusqueda(event.target.value)}
                placeholder="Busca por nombre o identificador"
                autoComplete="off"
                spellCheck={false}
              />
            </label>
          ) : null}
          {modelos.length === 0 ? (
            <p className="import-muted">Sin modelos detectados todavía.</p>
          ) : modelosFiltrados.length === 0 ? (
            <p className="import-muted">Sin resultados</p>
          ) : (
            <ul className="ia-conexion-modelos-lista">
              {modelosFiltrados.map((modelo) => (
                <li key={modelo.id}>
                  <span className="ia-conexion-modelo-nombre">{modelo.nombre?.trim() || modelo.id}</span>
                  {modelo.id !== (modelo.nombre?.trim() || modelo.id) ? (
                    <span className="ia-conexion-modelo-id">{modelo.id}</span>
                  ) : null}
                  <span className="ia-conexion-modelo-niveles">
                    {nivelesAdmitidos(modelo).length > 1
                      ? nivelesAdmitidos(modelo).slice(1).map((nivel) => etiquetaNivelPensamiento(nivel)).join(', ')
                      : 'Solo automático'}
                  </span>
                </li>
              ))}
            </ul>
          )}
        </div>
      </details>

      <div className="ia-conexion-actions">
        <button
          type="button"
          className="button-secondary"
          disabled={busy}
          aria-label={`${conexion.activa ? 'Dejar de usar' : 'Usar esta conexión'} ${conexion.nombre}`}
          onClick={() => void (conexion.activa ? onDesactivar(conexion.id) : onActivar(conexion.id))}
        >
          {conexion.activa ? 'Dejar de usar' : 'Usar esta conexión'}
        </button>
        <button
          type="button"
          className="button-secondary"
          disabled={busy}
          aria-label={`Actualizar modelos de ${conexion.nombre}`}
          onClick={() => void onActualizarModelos(conexion.id)}
        >
          Actualizar modelos
        </button>
        <button
          type="button"
          className="button-secondary"
          disabled={busy}
          aria-label={`Volver a autenticar ${conexion.nombre}`}
          onClick={() => onReautenticar(conexion)}
        >
          Volver a autenticar
        </button>
        <button
          type="button"
          className="button-danger"
          disabled={busy}
          aria-label={`Eliminar conexión ${conexion.nombre}`}
          onClick={() => onEliminar(conexion)}
        >
          Eliminar
        </button>
      </div>
    </article>
  );
}
