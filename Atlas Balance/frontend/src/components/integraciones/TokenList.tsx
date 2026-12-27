import { useEffect, useState } from 'react';
import { EmptyState } from '@/components/common/EmptyState';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import api from '@/services/api';
import type { IntegrationTokenListItem, IntegrationTokenMetrics } from '@/types';
import { extractErrorMessage } from '@/utils/errorMessage';
import { formatDateTime, formatNumber, formatPercent } from '@/utils/formatters';

type TokenMetricState =
  | { status: 'loading' }
  | { status: 'error' }
  | { status: 'ready'; data: IntegrationTokenMetrics };

const tokenEstadoLabels: Record<string, string> = {
  activo: 'Activo',
  revocado: 'Revocado',
};

function formatTokenEstado(value: string) {
  return tokenEstadoLabels[value.toLowerCase()] ?? value;
}

interface TokenListProps {
  tokens: IntegrationTokenListItem[];
  busy: boolean;
  onRevocar: (id: string) => Promise<void>;
  onRotar: (id: string) => Promise<void>;
  onEliminar: (id: string) => Promise<void>;
  /** Recarga la lista tras cambiar la anonimizacion de un token. */
  onRecargar: () => Promise<void>;
}

export function TokenList({ tokens, busy, onRevocar, onRotar, onEliminar, onRecargar }: TokenListProps) {
  const [metrics, setMetrics] = useState<Record<string, TokenMetricState>>({});
  const [confirmTarget, setConfirmTarget] = useState<{ token: IntegrationTokenListItem; action: 'revocar' | 'eliminar' } | null>(null);
  const [nombresTarget, setNombresTarget] = useState<IntegrationTokenListItem | null>(null);
  const [anonimizacionError, setAnonimizacionError] = useState<string | null>(null);
  const [anonimizandoId, setAnonimizandoId] = useState<string | null>(null);

  const cambiarAnonimizacion = async (token: IntegrationTokenListItem, anonimizar: boolean) => {
    setAnonimizacionError(null);
    setAnonimizandoId(token.id);
    try {
      await api.put(`/integraciones/tokens/${token.id}/anonimizacion`, { anonimizar_nombres: anonimizar });
      await onRecargar();
    } catch (err) {
      setAnonimizacionError(extractErrorMessage(err, 'No se pudo cambiar la anonimización del token. Inténtalo de nuevo.'));
    } finally {
      setAnonimizandoId(null);
    }
  };

  useEffect(() => {
    let active = true;
    const load = async () => {
      if (tokens.length === 0) {
        setMetrics({});
        return;
      }

      setMetrics(Object.fromEntries(tokens.map((token) => [token.id, { status: 'loading' } satisfies TokenMetricState])));

      const entries = await Promise.all(
        tokens.map(async (token) => {
          try {
            const { data } = await api.get<IntegrationTokenMetrics>(`/integraciones/tokens/${token.id}/metricas`);
            return [token.id, { status: 'ready', data } satisfies TokenMetricState] as const;
          } catch {
            return [token.id, { status: 'error' } satisfies TokenMetricState] as const;
          }
        })
      );

      if (!active) {
        return;
      }

      setMetrics(Object.fromEntries(entries));
    };

    void load();
    return () => {
      active = false;
    };
  }, [tokens]);

  if (tokens.length === 0) {
    return (
      <EmptyState
        title="Aún no hay tokens de integración."
        subtitle="Crea un token para que Agent Harness acceda solo a los alcances permitidos."
      />
    );
  }

  return (
    <>
    <div className="users-table-scroll" role="region" tabIndex={0} aria-label="Tabla de tokens de integración">
      <table>
        <caption className="sr-only">Tokens de integración</caption>
        <thead>
          <tr>
            <th scope="col">Nombre</th>
            <th scope="col">Estado</th>
            <th scope="col">Expira</th>
            <th scope="col">Último uso</th>
            <th scope="col">Scopes</th>
            <th scope="col">Nombres</th>
            <th scope="col">Peticiones</th>
            <th scope="col">Éxito</th>
            <th scope="col">Tiempo medio (ms)</th>
            <th scope="col">Acciones</th>
          </tr>
        </thead>
        <tbody>
          {tokens.map((token) => {
            const metricState: TokenMetricState = metrics[token.id] ?? { status: 'loading' };
            const metricsUnavailable = metricState.status === 'error';
            return (
              <tr key={token.id}>
                <td>
                  <strong>{token.nombre}</strong>
                  <div className="import-muted">{token.descripcion || 'Sin descripción'}</div>
                </td>
                <td>{formatTokenEstado(token.estado)}</td>
                <td>{token.fecha_expiracion ? formatDateTime(token.fecha_expiracion) : 'Sin expiración'}</td>
                <td>
                  {token.fecha_ultima_uso ? formatDateTime(token.fecha_ultima_uso) : 'Sin uso'}
                  {token.last_used_ip_address ? <div className="import-muted">{token.last_used_ip_address}</div> : null}
                </td>
                <td>{token.scopes.length > 0 ? token.scopes.join(', ') : 'Legacy'}</td>
                <td>
                  <div>{token.anonimizar_nombres ? 'Anonimizados' : 'Reales'}</div>
                  <div className="users-row-actions">
                    <button
                      type="button"
                      className="button-secondary"
                      disabled={busy || anonimizandoId === token.id || token.estado === 'revocado'}
                      aria-label={
                        token.anonimizar_nombres
                          ? `Mostrar nombres reales del token ${token.nombre}`
                          : `Anonimizar nombres del token ${token.nombre}`
                      }
                      onClick={() => {
                        if (token.anonimizar_nombres) {
                          setNombresTarget(token);
                          return;
                        }
                        void cambiarAnonimizacion(token, true);
                      }}
                    >
                      {token.anonimizar_nombres ? 'Mostrar reales' : 'Anonimizar'}
                    </button>
                  </div>
                </td>
                <td>{metricState.status === 'ready' ? metricState.data.total_requests : metricsUnavailable ? 'No disponible' : 'Cargando'}</td>
                <td>{metricState.status === 'ready' ? formatPercent(metricState.data.porcentaje_exito, 2) : metricsUnavailable ? 'No disponible' : 'Cargando'}</td>
                <td>{metricState.status === 'ready' ? formatNumber(metricState.data.tiempo_promedio_ms) : metricsUnavailable ? 'No disponible' : 'Cargando'}</td>
                <td className="users-row-actions">
                  <button
                    type="button"
                    className="button-secondary"
                    onClick={() => void onRotar(token.id)}
                    disabled={busy || token.estado === 'revocado'}
                    aria-label={`Rotar token ${token.nombre}`}
                  >
                    Rotar
                  </button>
                  <button
                    type="button"
                    className="button-danger"
                    onClick={() => setConfirmTarget({ token, action: 'revocar' })}
                    disabled={busy || token.estado === 'revocado'}
                    aria-label={`Revocar token ${token.nombre}`}
                  >
                    Revocar
                  </button>
                  <button
                    type="button"
                    className="button-danger"
                    onClick={() => setConfirmTarget({ token, action: 'eliminar' })}
                    disabled={busy}
                    aria-label={`Eliminar token ${token.nombre}`}
                  >
                    Eliminar
                  </button>
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
    <ConfirmDialog
      open={confirmTarget !== null}
      title={confirmTarget?.action === 'revocar' ? 'Revocar token' : 'Eliminar token'}
      message={
        confirmTarget
          ? confirmTarget.action === 'revocar'
            ? `El token "${confirmTarget.token.nombre}" dejará de aceptar nuevas llamadas.`
            : `El token "${confirmTarget.token.nombre}" se moverá a papelera y no podrá usarse.`
          : ''
      }
      confirmLabel={confirmTarget?.action === 'revocar' ? 'Revocar token' : 'Eliminar token'}
      tone="irreversible"
      loadingLabel={confirmTarget?.action === 'revocar' ? 'Revocando...' : 'Eliminando...'}
      loading={busy}
      onCancel={() => setConfirmTarget(null)}
      onConfirm={async () => {
        if (!confirmTarget) return;
        const target = confirmTarget;
        if (target.action === 'revocar') {
          await onRevocar(target.token.id);
        } else {
          await onEliminar(target.token.id);
        }
        setConfirmTarget(null);
      }}
    />
    {anonimizacionError ? <p className="auth-error" role="alert">{anonimizacionError}</p> : null}
    <ConfirmDialog
      open={nombresTarget !== null}
      title="Mostrar nombres reales"
      message={
        nombresTarget
          ? `El token "${nombresTarget.nombre}" recibirá los nombres reales de titulares y cuentas en lugar de seudónimos. El IBAN y el número de cuenta no se envían nunca.`
          : ''
      }
      confirmLabel="Mostrar nombres reales"
      tone="reversible"
      loadingLabel="Cambiando..."
      loading={anonimizandoId !== null}
      onCancel={() => setNombresTarget(null)}
      onConfirm={async () => {
        const target = nombresTarget;
        setNombresTarget(null);
        if (!target) return;
        await cambiarAnonimizacion(target, false);
      }}
    />
    </>
  );
}
