import { FormEvent, useId, useState } from 'react';
import Modal from '@/components/common/Modal';
import api from '@/services/api';
import type { CreateIntegrationTokenResponse } from '@/types';
import { TokenPermissionsEditor, type TokenPermisoDraft } from '@/components/integraciones/TokenPermissionsEditor';
import { extractErrorMessage } from '@/utils/errorMessage';

// Scopes marcados por defecto al abrir el modal. `auditoria` NO viene marcado:
// sus respuestas contienen importes y saldos, asi que el backend lo saco de los
// defaults y hay que concederlo a proposito.
const SCOPES_POR_DEFECTO = ['titulares', 'saldos', 'extractos', 'evolucion', 'alertas'] as const;

// V-02.07: `resolver-nombres` se ofrece pero NO viene marcado. Deshace la
// pseudonimizacion de nombres (re-identificacion), asi que se concede solo si el
// admin lo marca a proposito. Mismo criterio que `KnownOpenClawScopes` vs
// `DefaultOpenClawScopes` en IntegracionesController.
const SCOPES_CONOCIDOS = [...SCOPES_POR_DEFECTO, 'auditoria', 'resolver-nombres'] as const;

// Texto que el backend exige para confirmar un token sin expiracion.
const TEXTO_CONFIRMACION_SIN_EXPIRACION = 'NO_EXPIRAR';

interface CatalogoPermisos {
  paises: Array<{ id: string; nombre: string }>;
  titulares: Array<{ id: string; nombre: string }>;
  cuentas: Array<{ id: string; nombre: string; titular_id: string; pais_id: string | null }>;
}

interface CreateTokenModalProps {
  open: boolean;
  busy: boolean;
  catalogos: CatalogoPermisos;
  onClose: () => void;
  onCreated: (tokenPlano: string) => void;
  onError: (message: string | null) => void;
}

export function CreateTokenModal({ open, busy, catalogos, onClose, onCreated, onError }: CreateTokenModalProps) {
  const [submitting, setSubmitting] = useState(false);
  const [tokenNombre, setTokenNombre] = useState('');
  const [tokenDescripcion, setTokenDescripcion] = useState('');
  const [tokenLectura, setTokenLectura] = useState(true);
  const [tokenEscritura, setTokenEscritura] = useState(false);
  const [tokenExpiracion, setTokenExpiracion] = useState('');
  const [sinExpiracion, setSinExpiracion] = useState(false);
  const [sinExpiracionTexto, setSinExpiracionTexto] = useState('');
  const [anonimizarNombres, setAnonimizarNombres] = useState(true);
  const [tokenScopes, setTokenScopes] = useState<string[]>([...SCOPES_POR_DEFECTO]);
  const [tokenPermisos, setTokenPermisos] = useState<TokenPermisoDraft[]>([]);
  const [formError, setFormError] = useState<string | null>(null);
  const formErrorId = useId();
  const formId = useId();

  const closeModal = () => {
    setFormError(null);
    onClose();
  };

  if (!open) {
    return null;
  }

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setFormError(null);
    onError(null);

    if (!tokenNombre.trim()) {
      setFormError('Escribe un nombre para el token.');
      return;
    }

    // El backend exige el texto de confirmacion ademas de la marca: sin el,
    // un token sin expiracion siempre se rechazaba con 400.
    if (sinExpiracion && sinExpiracionTexto.trim() !== TEXTO_CONFIRMACION_SIN_EXPIRACION) {
      setFormError(`Escribe ${TEXTO_CONFIRMACION_SIN_EXPIRACION} para confirmar que el token no caduca.`);
      return;
    }

    if (!tokenLectura && !tokenEscritura) {
      setFormError('Activa al menos lectura o escritura para el token.');
      return;
    }

    if (tokenPermisos.length === 0) {
      setFormError('Añade al menos un permiso de alcance para el token.');
      return;
    }

    if (!tokenLectura && tokenPermisos.some((permiso) => permiso.acceso_tipo === 'lectura')) {
      setFormError('El token no permite lectura, pero has definido alcances de lectura.');
      return;
    }

    if (!tokenEscritura && tokenPermisos.some((permiso) => permiso.acceso_tipo === 'escritura')) {
      setFormError('El token no permite escritura, pero has definido alcances de escritura.');
      return;
    }

    // La fecha elegida en el date picker es local (YYYY-MM-DD). La convertimos al
    // fin de ese dia en hora LOCAL y luego a UTC, para que la expiracion caiga en
    // el dia correcto del usuario (antes se forzaba 23:59:59Z, desplazando el
    // vencimiento a traves de la frontera de dia segun la zona horaria).
    const buildExpiracionIso = (): string | null => {
      if (sinExpiracion || !tokenExpiracion) {
        return null;
      }
      const [year, month, day] = tokenExpiracion.split('-').map(Number);
      if (!year || !month || !day) {
        return null;
      }
      return new Date(year, month - 1, day, 23, 59, 59, 999).toISOString();
    };

    try {
      setSubmitting(true);
      const { data } = await api.post<CreateIntegrationTokenResponse>('/integraciones/tokens', {
        nombre: tokenNombre.trim(),
        descripcion: tokenDescripcion.trim() || null,
        permiso_lectura: tokenLectura,
        permiso_escritura: tokenEscritura,
        fecha_expiracion: buildExpiracionIso(),
        sin_expiracion_confirmada: sinExpiracion,
        sin_expiracion_texto_confirmacion: sinExpiracion ? TEXTO_CONFIRMACION_SIN_EXPIRACION : undefined,
        anonimizar_nombres: anonimizarNombres,
        // Con la anonimizacion desactivada el scope `resolver-nombres` no se
        // ofrece ni se envia.
        scopes: anonimizarNombres ? tokenScopes : tokenScopes.filter((scope) => scope !== 'resolver-nombres'),
        permisos: tokenPermisos,
      });
      setTokenNombre('');
      setTokenDescripcion('');
      setTokenLectura(true);
      setTokenEscritura(false);
      setTokenExpiracion('');
      setSinExpiracion(false);
      setSinExpiracionTexto('');
      setAnonimizarNombres(true);
      setTokenScopes([...SCOPES_POR_DEFECTO]);
      setTokenPermisos([]);
      closeModal();
      onCreated(data.token_plano);
    } catch (err) {
      setFormError(extractErrorMessage(err, 'No se pudo crear token.'));
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <Modal
      open={open}
      onClose={closeModal}
      titleId="create-token-modal-title"
      title="Crear token Agent Harness"
      descriptionId={formError ? formErrorId : undefined}
      size="lg"
      busy={busy || submitting}
      showCloseButton={false}
      footer={
        <>
          <button type="button" className="button-secondary" onClick={closeModal} disabled={busy || submitting}>Cancelar</button>
          <button type="submit" form={formId} className="button-primary" disabled={busy || submitting}>{submitting ? 'Creando...' : 'Crear token'}</button>
        </>
      }
    >
      <form id={formId} onSubmit={submit}>
        {formError ? <p id={formErrorId} className="auth-error" role="alert">{formError}</p> : null}
        <div className="config-grid-3">
          <label>
            Nombre
            <input value={tokenNombre} onChange={(event) => setTokenNombre(event.target.value)} />
          </label>
          <label>
            Descripción
            <input value={tokenDescripcion} onChange={(event) => setTokenDescripcion(event.target.value)} />
          </label>
          <span aria-hidden="true" />
        </div>
        <fieldset className="users-check-row">
          <legend className="sr-only">Permisos generales del token</legend>
          <label><input type="checkbox" checked={tokenLectura} onChange={(event) => setTokenLectura(event.target.checked)} /> Lectura</label>
          <label><input type="checkbox" checked={tokenEscritura} onChange={(event) => setTokenEscritura(event.target.checked)} /> Escritura</label>
        </fieldset>
        <p className="import-muted">
          La integración Agent Harness es de solo lectura por ahora: los endpoints disponibles
          solo consultan datos. El permiso de escritura no habilita ninguna operación todavía.
        </p>
        <div className="config-grid-3">
          <label>
            Expira el
            <input
              type="date"
              value={tokenExpiracion}
              disabled={sinExpiracion}
              onChange={(event) => setTokenExpiracion(event.target.value)}
            />
          </label>
          <label className="config-check">
            <input
              type="checkbox"
              checked={sinExpiracion}
              onChange={(event) => setSinExpiracion(event.target.checked)}
            />
            Sin expiración
          </label>
          <p className="import-muted">Si no eliges fecha, la API usa 90 días.</p>
        </div>
        {sinExpiracion ? (
          <label>
            Escribe NO_EXPIRAR para confirmar
            <input
              value={sinExpiracionTexto}
              onChange={(event) => setSinExpiracionTexto(event.target.value)}
              autoComplete="off"
            />
          </label>
        ) : null}
        <label className="config-check">
          <input
            type="checkbox"
            checked={anonimizarNombres}
            onChange={(event) => setAnonimizarNombres(event.target.checked)}
          />
          Anonimizar nombres de titulares y cuentas
        </label>
        <p className="import-muted">
          Activado, el agente ve seudónimos como CUENTA-1a2b3c4d. Desactivado, recibe los nombres reales. El IBAN y el número de cuenta no se envían nunca.
        </p>
        <fieldset className="config-token-scopes">
          <legend>Scopes Agent Harness</legend>
          {SCOPES_CONOCIDOS.filter((scope) => anonimizarNombres || scope !== 'resolver-nombres').map((scope) => (
            <label key={scope}>
              <input
                type="checkbox"
                checked={tokenScopes.includes(scope)}
                onChange={(event) => {
                  setTokenScopes((current) =>
                    event.target.checked
                      ? [...new Set([...current, scope])]
                      : current.filter((item) => item !== scope));
                }}
              />
              {scope}
            </label>
          ))}
        </fieldset>
        <TokenPermissionsEditor permisos={tokenPermisos} onChange={setTokenPermisos} catalogos={catalogos} />
      </form>
    </Modal>
  );
}
