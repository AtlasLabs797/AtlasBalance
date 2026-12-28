import { useEffect, useMemo, useRef, useState } from 'react';
import axios from 'axios';
import { AppSelect } from '@/components/common/AppSelect';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import Modal from '@/components/common/Modal';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { useConfirmDialog } from '@/hooks/useConfirmDialog';
import { useUnsavedChanges } from '@/hooks/useUnsavedChanges';
import api from '@/services/api';
import { extractErrorMessage } from '@/utils/errorMessage';
import {
  buildPermisosPayload,
  computeAlcance,
  computeCoherence,
  computeCuentasParaPermiso,
  computeTitularesParaPermiso,
  corregirTitularYPaisDesdeCuenta,
  cuentaDropdownPlaceholder,
  isPermisoRowBlank,
  mapPermisoApiRow,
  paisDropdownPlaceholder,
  titularDropdownPlaceholder,
  type PermisoApiRow,
  type PermisoFormRow,
} from '@/utils/permisosFormUtils';

export interface CatalogTitular {
  id: string;
  nombre: string;
}

export interface CatalogCuenta {
  id: string;
  nombre: string;
  titular_id: string;
  titular_nombre: string | null;
  pais_id: string | null;
  pais_nombre: string | null;
}

export interface CatalogPais {
  id: string;
  nombre: string;
  codigo_iso2: string | null;
}

interface UserFormState {
  email: string;
  nombre_completo: string;
  rol: 'ADMIN' | 'GERENTE' | 'EMPLEADO';
  activo: boolean;
  primer_login: boolean;
  puede_usar_ia: boolean;
  password: string;
  emails: string;
  permisos: PermisoFormRow[];
}

// Campo que la validacion local ha marcado como invalido (y al que mueve el foco).
type CampoInvalido = 'nombre_completo' | 'email' | 'password';

const ERROR_USUARIO_ID = 'usuarios-modal-error';

interface UsuarioDetalleResponse {
  usuario: {
    email: string;
    nombre_completo: string;
    rol: UserFormState['rol'];
    activo: boolean;
    primer_login: boolean;
    puede_usar_ia: boolean;
  };
  emails?: string[];
  permisos?: PermisoApiRow[];
}

interface UsuarioModalProps {
  open: boolean;
  editingId: string | null;
  titulares: CatalogTitular[];
  cuentas: CatalogCuenta[];
  paises: CatalogPais[];
  onClose: () => void;
  onSaved: () => Promise<void> | void;
}

const emptyPermiso = (): PermisoFormRow => ({
  key: crypto.randomUUID(),
  pais_id: '',
  titular_id: '',
  cuenta_id: '',
  puede_ver_cuentas: false,
  puede_agregar_lineas: false,
  puede_editar_lineas: false,
  puede_eliminar_lineas: false,
  puede_importar: false,
  puede_ver_dashboard: false,
  puede_revisar_lineas: false,
  puede_aprobar_importaciones: false,
  puede_conciliar: false,
  puede_cerrar_conciliacion: false,
  columnas_visibles: '',
  columnas_editables: '',
});

const emptyForm = (): UserFormState => ({
  email: '',
  nombre_completo: '',
  rol: 'EMPLEADO',
  activo: true,
  primer_login: true,
  puede_usar_ia: false,
  password: '',
  emails: '',
  permisos: [emptyPermiso()],
});

const getPermisoScopeLabel = (
  permiso: PermisoFormRow,
  paises: CatalogPais[],
  titulares: CatalogTitular[],
  cuentas: CatalogCuenta[]
) => {
  if (permiso.cuenta_id) {
    const cuenta = cuentas.find((item) => item.id === permiso.cuenta_id);
    if (cuenta) {
      return cuenta.titular_nombre
        ? `Cuenta: ${cuenta.nombre} (${cuenta.titular_nombre})`
        : `Cuenta: ${cuenta.nombre}`;
    }

    return 'Cuenta específica';
  }

  if (permiso.titular_id) {
    const titular = titulares.find((item) => item.id === permiso.titular_id);
    return titular ? `Titular: ${titular.nombre}` : 'Titular específico';
  }

  if (permiso.pais_id) {
    const pais = paises.find((item) => item.id === permiso.pais_id);
    return pais ? `País: ${pais.nombre}` : 'País específico';
  }

  return 'Permiso global';
};

const formatAlcance = (n: number): string => {
  if (n === 0) return 'Sin cuentas en este alcance';
  if (n === 1) return 'Afecta a 1 cuenta';
  return `Afecta a ${n} cuentas`;
};

interface PermisoScopeDto {
  pais_id: string | null;
  titular_id: string | null;
  cuenta_id: string | null;
}

interface RedundanciaDto {
  scope: PermisoScopeDto;
  cubierta_por: PermisoScopeDto;
}

// V-02.08: detecta el 409 con redundancias que envia el backend. Devuelve la
// lista de pares si la respuesta coincide con el formato { error, redundantes }.
function parseRedundanciasDedup(err: unknown): RedundanciaDto[] | null {
  if (!axios.isAxiosError(err)) return null;
  const data = err.response?.data;
  if (!data || typeof data !== 'object') return null;
  const payload = data as Record<string, unknown>;
  const redundantes = payload.redundantes;
  if (!Array.isArray(redundantes)) return null;
  if (redundantes.length === 0) return null;
  return redundantes as RedundanciaDto[];
}

function redundanciasToHumanMessage(redundancias: RedundanciaDto[]): string {
  const detalle = redundancias
    .map((r) => `[${scopeToTexto(r.scope)}] cubierta por [${scopeToTexto(r.cubierta_por)}]`)
    .join('; ');
  return `Hay permisos redundantes (${redundancias.length}): ${detalle}. Quita los más restrictivos o amplía los más generales.`;
}

function scopeToTexto(scope: PermisoScopeDto): string {
  const parts: string[] = [];
  parts.push(scope.pais_id ? `pais=${scope.pais_id.slice(0, 6)}…` : 'todos los países');
  parts.push(scope.titular_id ? `titular=${scope.titular_id.slice(0, 6)}…` : 'todos los titulares');
  parts.push(scope.cuenta_id ? `cuenta=${scope.cuenta_id.slice(0, 6)}…` : 'todas las cuentas');
  return parts.join(' / ');
}

const globalAccessPermiso = (): PermisoFormRow => ({
  ...emptyPermiso(),
  puede_ver_cuentas: true,
  puede_ver_dashboard: true,
});

export default function UsuarioModal({
  open,
  editingId,
  titulares,
  cuentas,
  paises,
  onClose,
  onSaved,
}: UsuarioModalProps) {
  const [form, setForm] = useState<UserFormState>(emptyForm);
  const [loading, setLoading] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [campoInvalido, setCampoInvalido] = useState<CampoInvalido | null>(null);
  const emailRef = useRef<HTMLInputElement>(null);
  const nombreRef = useRef<HTMLInputElement>(null);
  const passwordRef = useRef<HTMLInputElement>(null);
  // Snapshot del formulario base para detectar cambios sin guardar.
  const baselineRef = useRef<string | null>(null);
  const { confirm, dialogProps: discardDialogProps } = useConfirmDialog();
  const isDirty = open && baselineRef.current !== null && JSON.stringify(form) !== baselineRef.current;
  useUnsavedChanges(isDirty);

  const title = useMemo(
    () => (editingId ? 'Editar usuario' : 'Nuevo usuario'),
    [editingId]
  );

  useEffect(() => {
    if (!open) {
      setError(null);
      setLoading(false);
      setSubmitting(false);
      setCampoInvalido(null);
      return;
    }

    if (!editingId) {
      const fresh = emptyForm();
      setForm(fresh);
      baselineRef.current = JSON.stringify(fresh);
      setError(null);
      setCampoInvalido(null);
      return;
    }

    let cancelled = false;

    const loadUsuario = async () => {
      setLoading(true);
      setError(null);
      try {
        const { data } = await api.get<UsuarioDetalleResponse>(`/usuarios/${editingId}`, {
          params: { incluirEliminados: true },
        });

        if (cancelled) return;

        const mappedPermisos: PermisoFormRow[] = (data.permisos ?? []).map((permiso) =>
          mapPermisoApiRow(permiso, crypto.randomUUID())
        );

        const loadedForm: UserFormState = {
          email: data.usuario.email,
          nombre_completo: data.usuario.nombre_completo,
          rol: data.usuario.rol,
          activo: data.usuario.activo,
          primer_login: data.usuario.primer_login,
          puede_usar_ia: data.usuario.puede_usar_ia,
          password: '',
          emails: (data.emails ?? []).join('\n'),
          permisos: mappedPermisos.length > 0 ? mappedPermisos : [emptyPermiso()],
        };
        setForm(loadedForm);
        baselineRef.current = JSON.stringify(loadedForm);
      } catch (err) {
        if (!cancelled) {
          setError(extractErrorMessage(err, 'No se pudo cargar el usuario'));
        }
      } finally {
        if (!cancelled) {
          setLoading(false);
        }
      }
    };

    void loadUsuario();

    return () => {
      cancelled = true;
    };
  }, [editingId, open]);

  const parseEmails = (value: string): string[] =>
    value
      .split(/[\n,;]/)
      .map((item) => item.trim())
      .filter(Boolean);

  const updatePermiso = (key: string, patch: Partial<PermisoFormRow>) => {
    setForm((prev) => ({
      ...prev,
      permisos: prev.permisos.map((permiso) =>
        permiso.key === key ? { ...permiso, ...patch } : permiso
      ),
    }));
  };

  const addPermiso = () => {
    setForm((prev) => ({
      ...prev,
      permisos: [...prev.permisos, emptyPermiso()],
    }));
  };

  const grantAllAccounts = () => {
    setForm((prev) => {
      const globalIndex = prev.permisos.findIndex(
        (permiso) => !permiso.pais_id && !permiso.titular_id && !permiso.cuenta_id
      );

      if (globalIndex >= 0) {
        return {
          ...prev,
          permisos: prev.permisos.map((permiso, index) =>
            index === globalIndex
              ? { ...permiso, puede_ver_cuentas: true, puede_ver_dashboard: true }
              : permiso
          ),
        };
      }

      const hasOnlyBlankRow = prev.permisos.length === 1 && isPermisoRowBlank(prev.permisos[0]);

      return {
        ...prev,
        permisos: hasOnlyBlankRow
          ? [globalAccessPermiso()]
          : [globalAccessPermiso(), ...prev.permisos],
      };
    });
  };

  const removePermiso = (key: string) => {
    setForm((prev) => {
      const next = prev.permisos.filter((permiso) => permiso.key !== key);
      return {
        ...prev,
        permisos: next.length > 0 ? next : [emptyPermiso()],
      };
    });
  };

  const closeModal = async () => {
    if (submitting) return;
    if (isDirty) {
      const discard = await confirm({
        title: 'Descartar cambios',
        message: 'Tienes cambios sin guardar en este usuario. Si cierras, se perderán. ¿Descartar?',
        confirmLabel: 'Descartar cambios',
        tone: 'reversible',
        cancelLabel: 'Seguir editando',
      });
      if (!discard) {
        return;
      }
    }
    onClose();
  };

  const save = async () => {
    // Validacion local: se marca el campo culpable y se lleva el foco a el.
    if (!form.nombre_completo.trim()) {
      setCampoInvalido('nombre_completo');
      setError('Escribe el nombre y el email del usuario.');
      nombreRef.current?.focus();
      return;
    }

    if (!form.email.trim()) {
      setCampoInvalido('email');
      setError('Escribe el nombre y el email del usuario.');
      emailRef.current?.focus();
      return;
    }

    if (!editingId && form.password.length < 12) {
      setCampoInvalido('password');
      setError('La contraseña debe tener al menos 12 caracteres para crear el usuario.');
      passwordRef.current?.focus();
      return;
    }

    if (editingId && form.password.length > 0 && form.password.length < 12) {
      setCampoInvalido('password');
      setError('La contraseña debe tener al menos 12 caracteres para cambiarla.');
      passwordRef.current?.focus();
      return;
    }

    setCampoInvalido(null);
    setSubmitting(true);
    setError(null);

    const payload = {
      email: form.email.trim().toLowerCase(),
      nombre_completo: form.nombre_completo.trim(),
      rol: form.rol,
      activo: form.activo,
      primer_login: form.primer_login,
      puede_usar_ia: form.puede_usar_ia,
      password: form.password,
      password_nueva: form.password || undefined,
      emails: parseEmails(form.emails),
      permisos: buildPermisosPayload(form.permisos),
    };

    try {
      if (editingId) {
        await api.put(`/usuarios/${editingId}`, payload);
      } else {
        await api.post('/usuarios', payload);
      }

      await onSaved();
      onClose();
    } catch (err) {
      const dedup = parseRedundanciasDedup(err);
      if (dedup) {
        setError(redundanciasToHumanMessage(dedup));
      } else {
        setError(extractErrorMessage(err, 'No se pudo guardar el usuario. Revisa los datos y vuelve a intentarlo.'));
      }
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <>
      <Modal
        open={open}
        onClose={() => void closeModal()}
        titleId="usuarios-modal-title"
        title={title}
        subtitle="Datos base, emails de notificación y permisos granulares."
        variant="fullscreen-mobile"
        panelClassName="users-modal"
        headerClassName="users-modal-header"
        bareBody
        busy={submitting}
        closeButtonClassName="users-modal-close"
        closeLabel="Cerrar modal de usuario"
      >
        {loading ? (
          <div className="users-modal-loading">
            <PageSkeleton variant="inline" label="Cargando usuario..." />
          </div>
        ) : (
          <form
            className="users-modal-body"
            onSubmit={(event) => {
              event.preventDefault();
              void save();
            }}
          >
            {error && <p id={ERROR_USUARIO_ID} className="auth-error" role="alert">{error}</p>}

            <section className="users-modal-section">
              <h3>Identidad</h3>
              <div className="users-form-grid">
                <label>
                  <span>Email</span>
                  <input
                    ref={emailRef}
                    type="email"
                    autoCapitalize="none"
                    autoCorrect="off"
                    spellCheck={false}
                    placeholder="usuario@atlasbalance.local"
                    value={form.email}
                    aria-invalid={campoInvalido === 'email' ? true : undefined}
                    aria-describedby={campoInvalido === 'email' ? ERROR_USUARIO_ID : undefined}
                    onChange={(event) => {
                      const next = event.target.value;
                      setForm((prev) => ({ ...prev, email: next }));
                      if (next.trim()) {
                        setCampoInvalido((current) => (current === 'email' ? null : current));
                      }
                    }}
                  />
                </label>

                <label>
                  <span>Nombre completo</span>
                  <input
                    ref={nombreRef}
                    placeholder="Nombre y apellidos"
                    value={form.nombre_completo}
                    aria-invalid={campoInvalido === 'nombre_completo' ? true : undefined}
                    aria-describedby={campoInvalido === 'nombre_completo' ? ERROR_USUARIO_ID : undefined}
                    onChange={(event) => {
                      const next = event.target.value;
                      setForm((prev) => ({
                        ...prev,
                        nombre_completo: next,
                      }));
                      if (next.trim()) {
                        setCampoInvalido((current) => (current === 'nombre_completo' ? null : current));
                      }
                    }}
                  />
                </label>

                <AppSelect
                  label="Rol"
                  value={form.rol}
                  options={[
                    { value: 'ADMIN', label: 'ADMIN' },
                    { value: 'GERENTE', label: 'GERENTE' },
                    { value: 'EMPLEADO', label: 'EMPLEADO' },
                  ]}
                  onChange={(next) =>
                    setForm((prev) => ({
                      ...prev,
                      rol: next as UserFormState['rol'],
                    }))
                  }
                />

                <label>
                  <span>{editingId ? 'Nueva contraseña (opcional)' : 'Contraseña inicial'}</span>
                  <input
                    ref={passwordRef}
                    type="password"
                    placeholder={editingId ? 'Solo si la quieres cambiar' : 'Mínimo 12 caracteres'}
                    value={form.password}
                    aria-invalid={campoInvalido === 'password' ? true : undefined}
                    aria-describedby={campoInvalido === 'password' ? ERROR_USUARIO_ID : undefined}
                    onChange={(event) => {
                      const next = event.target.value;
                      setForm((prev) => ({ ...prev, password: next }));
                      if (next.length >= 12 || (editingId && next.length === 0)) {
                        setCampoInvalido((current) => (current === 'password' ? null : current));
                      }
                    }}
                  />
                </label>
              </div>

              <fieldset className="users-check-row">
                <legend className="sr-only">Opciones del usuario</legend>
                <label>
                  <input
                    type="checkbox"
                    className="users-check-input"
                    checked={form.activo}
                    onChange={(event) =>
                      setForm((prev) => ({ ...prev, activo: event.target.checked }))
                    }
                  />
                  Activo
                </label>
                <label>
                  <input
                    type="checkbox"
                    className="users-check-input"
                    checked={form.primer_login}
                    onChange={(event) =>
                      setForm((prev) => ({
                        ...prev,
                        primer_login: event.target.checked,
                      }))
                    }
                  />
                  Forzar cambio en primer acceso
                </label>
                <label>
                  <input
                    type="checkbox"
                    className="users-check-input"
                    checked={form.puede_usar_ia}
                    onChange={(event) =>
                      setForm((prev) => ({
                        ...prev,
                        puede_usar_ia: event.target.checked,
                      }))
                    }
                  />
                  Puede usar IA
                </label>
              </fieldset>
            </section>

            <section className="users-modal-section users-notifications-section">
              <h3>Emails de notificación</h3>
              <label className="users-notification-field">
                <span>Destinatarios</span>
                <textarea
                  aria-describedby="notification-emails-help"
                  rows={4}
                  placeholder={'alertas@atlasbalance.local\nsupervisor@atlasbalance.local'}
                  value={form.emails}
                  onChange={(event) =>
                    setForm((prev) => ({ ...prev, emails: event.target.value }))
                  }
                />
              </label>
              <p id="notification-emails-help" className="users-field-help">
                Uno por línea o separados por coma.
              </p>
            </section>

            <section className="users-modal-section">
              <div className="users-section-header">
                <div>
                  <h3>Permisos</h3>
                  <p>Usa acceso global para leer todas las cuentas sin regalar edición.</p>
                </div>
                <div className="users-section-actions">
                  <button
                    type="button"
                    className="button-warning"
                    onClick={grantAllAccounts}
                    aria-label="Conceder lectura global a todas las cuentas"
                  >
                    Conceder lectura global
                  </button>
                  <button type="button" className="button-primary" onClick={addPermiso}>
                    Añadir permiso
                  </button>
                </div>
              </div>

              <div className="users-permisos-list">
                {form.permisos.map((permiso, index) => {
                  const cuentasFiltradas = computeCuentasParaPermiso(permiso, cuentas);
                  const titularesFiltrados = computeTitularesParaPermiso(permiso, titulares, cuentas);
                  const coherence = computeCoherence(permiso, cuentas);
                  const alcance = computeAlcance(permiso, cuentas);
                  const alcanceLabel = formatAlcance(alcance);
                  const scopeLabel = getPermisoScopeLabel(permiso, paises, titulares, cuentas);
                  const correccion = coherence === 'partial'
                    ? corregirTitularYPaisDesdeCuenta(permiso, cuentas)
                    : null;

                  return (
                    <div key={permiso.key} className="permiso-row">
                      <div className="users-section-header permiso-row-header">
                        <div className="permiso-row-title">
                          <strong>Permiso #{index + 1}</strong>
                          <p className="permiso-scope">{scopeLabel}</p>
                          <p className="permiso-alcance" data-testid={`permiso-alcance-${index}`}>
                            {alcanceLabel}
                          </p>
                        </div>
                        <button
                          type="button"
                          className="remove-permiso button-danger"
                          onClick={() => removePermiso(permiso.key)}
                        >
                          Quitar
                        </button>
                      </div>

                      <div className="permiso-grid">
                        <AppSelect
                          label="País"
                          value={permiso.pais_id}
                          options={[
                            { value: '', label: paisDropdownPlaceholder },
                            ...paises.map((pais) => ({ value: pais.id, label: pais.nombre })),
                          ]}
                          onChange={(next) =>
                            updatePermiso(permiso.key, {
                              pais_id: next,
                              titular_id: '',
                              cuenta_id: '',
                            })
                          }
                        />

                        <AppSelect
                          label="Titular"
                          value={permiso.titular_id}
                          options={[
                            {
                              value: '',
                              label: titularDropdownPlaceholder(!!permiso.pais_id),
                            },
                            ...titularesFiltrados.map((titular) => ({ value: titular.id, label: titular.nombre })),
                          ]}
                          onChange={(next) =>
                            updatePermiso(permiso.key, {
                              titular_id: next,
                              cuenta_id: '',
                            })
                          }
                        />

                        <AppSelect
                          label="Cuenta"
                          value={permiso.cuenta_id}
                          options={[
                            { value: '', label: cuentaDropdownPlaceholder },
                            ...cuentasFiltradas.map((cuenta) => ({
                              value: cuenta.id,
                              label: `${cuenta.nombre}${cuenta.titular_nombre ? ` (${cuenta.titular_nombre})` : ''}`,
                            })),
                          ]}
                          onChange={(next) =>
                            updatePermiso(permiso.key, {
                              cuenta_id: next,
                            })
                          }
                        />

                        <label>
                          <span>Columnas visibles</span>
                          <input
                            placeholder="fecha, concepto, monto"
                            value={permiso.columnas_visibles}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                columnas_visibles: event.target.value,
                              })
                            }
                          />
                        </label>

                        <label>
                          <span>Columnas editables</span>
                          <input
                            placeholder="monto, nota"
                            value={permiso.columnas_editables}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                columnas_editables: event.target.value,
                              })
                            }
                          />
                        </label>
                      </div>

                      {coherence === 'partial' && (
                        <div className="permiso-coherence-warning" data-testid={`permiso-coherence-warning-${index}`}>
                          <p>
                            La cuenta seleccionada no coincide con el titular o el país elegidos.
                          </p>
                          <div className="permiso-coherence-actions">
                            <button
                              type="button"
                              className="button-secondary"
                              onClick={() =>
                                updatePermiso(permiso.key, {
                                  titular_id: '',
                                  pais_id: '',
                                  cuenta_id: permiso.cuenta_id,
                                })
                              }
                            >
                              Mantener solo la cuenta
                            </button>
                            <button
                              type="button"
                              className="button-secondary"
                              onClick={() =>
                                updatePermiso(permiso.key, {
                                  cuenta_id: '',
                                })
                              }
                            >
                              Mantener país y titular
                            </button>
                            {correccion && (
                              <button
                                type="button"
                                className="button-primary"
                                onClick={() =>
                                  updatePermiso(permiso.key, {
                                    titular_id: correccion.titular_id,
                                    pais_id: correccion.pais_id,
                                  })
                                }
                              >
                                Corregir a la realidad de la cuenta
                              </button>
                            )}
                          </div>
                        </div>
                      )}

                      {coherence === 'dangling' && (
                        <div className="permiso-coherence-error" data-testid={`permiso-coherence-error-${index}`}>
                          <p>
                            La cuenta indicada ya no existe. Quita esta fila o elige otra cuenta antes de guardar.
                          </p>
                        </div>
                      )}

                      <fieldset className="users-check-grid">
                        <legend className="sr-only">Permisos de {scopeLabel}</legend>
                        <label className="users-check-danger">
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_ver_cuentas}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_ver_cuentas: event.target.checked,
                              })
                            }
                          />
                          Ver cuentas
                        </label>
                        <label>
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_agregar_lineas}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_agregar_lineas: event.target.checked,
                              })
                            }
                          />
                          Añadir movimientos
                        </label>
                        <label>
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_editar_lineas}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_editar_lineas: event.target.checked,
                              })
                            }
                          />
                          Editar movimientos
                        </label>
                        <label>
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_eliminar_lineas}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_eliminar_lineas: event.target.checked,
                              })
                            }
                          />
                          Eliminar movimientos
                        </label>
                        <label>
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_importar}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_importar: event.target.checked,
                              })
                            }
                          />
                          Importar extractos
                        </label>
                        <label>
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_ver_dashboard}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_ver_dashboard: event.target.checked,
                              })
                            }
                          />
                          Ver dashboard
                        </label>
                        <label>
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_revisar_lineas}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_revisar_lineas: event.target.checked,
                              })
                            }
                          />
                          Revisar movimientos
                        </label>
                        <label>
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_aprobar_importaciones}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_aprobar_importaciones: event.target.checked,
                              })
                            }
                          />
                          Confirmar importaciones
                        </label>
                        <label>
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_conciliar}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_conciliar: event.target.checked,
                              })
                            }
                          />
                          Conciliar cuentas
                        </label>
                        <label>
                          <input
                            type="checkbox"
                            className="users-check-input"
                            checked={permiso.puede_cerrar_conciliacion}
                            onChange={(event) =>
                              updatePermiso(permiso.key, {
                                puede_cerrar_conciliacion: event.target.checked,
                              })
                            }
                          />
                          Cerrar conciliación
                        </label>
                      </fieldset>
                      {permiso.puede_importar !== permiso.puede_aprobar_importaciones && (
                        <p className="import-muted" role="status">
                          {permiso.puede_importar
                            ? 'Podrá preparar importaciones, pero otra persona tendrá que confirmarlas. Para que haga las dos cosas, marca también «Confirmar importaciones».'
                            : 'Podrá confirmar las importaciones que preparen otros, pero no crear las suyas.'}
                        </p>
                      )}
                      {(permiso.puede_importar || permiso.puede_aprobar_importaciones) && !permiso.puede_ver_cuentas && (
                        <p className="import-muted" role="status">
                          Para importar o confirmar necesita también «Ver cuentas» sobre esas cuentas, en esta fila o en otra.
                        </p>
                      )}
                    </div>
                  );
                })}
              </div>
            </section>

            <div className="users-form-actions users-form-actions--sticky">
              <button type="button" className="button-secondary" onClick={() => void closeModal()} disabled={submitting}>
                Cancelar
              </button>
              <button type="submit" className="button-primary" disabled={submitting}>
                {submitting ? 'Guardando...' : editingId ? 'Guardar cambios' : 'Crear usuario'}
              </button>
            </div>
          </form>
        )}
      </Modal>
      <ConfirmDialog {...discardDialogProps} />
    </>
  );
}
