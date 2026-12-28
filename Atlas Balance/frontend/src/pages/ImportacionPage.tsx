import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react';
import type { KeyboardEvent } from 'react';
import { Link, useSearchParams } from 'react-router';
import { AppSelect } from '@/components/common/AppSelect';
import ConfirmDialog from '@/components/common/ConfirmDialog';
import { DatePickerField } from '@/components/common/DatePickerField';
import { EmptyState } from '@/components/common/EmptyState';
import { PageSkeleton } from '@/components/common/PageSkeleton';
import { Pagination } from '@/components/common/Pagination';
import { LotesPendientes } from '@/components/importacion/LotesPendientes';
import { SignedAmount } from '@/components/common/SignedAmount';
import { useConfirmDialog } from '@/hooks/useConfirmDialog';
import { useInvalidateAfterMutation } from '@/hooks/queries/useInvalidateAfterMutation';
import { useUnsavedChanges } from '@/hooks/useUnsavedChanges';
import api from '@/services/api';
import { useAuthStore } from '@/stores/authStore';
import { usePaisScopeStore } from '@/stores/paisScopeStore';
import { usePermisosStore } from '@/stores/permisosStore';
import { useUiStore } from '@/stores/uiStore';
import { IMPORTACION_COMPLETADA_EVENT } from '@/utils/appEvents';
import { hoy } from '@/utils/hoy';
import {
  contarFilasAImportar,
  detectSeparator,
  ETIQUETA_YA_IMPORTADA,
  getApiErrorMessage,
  getNonEmptySampleLines,
  getValidationRowClassName,
  getValidationStatusLabel,
  splitLine,
} from '@/utils/importacion';
import {
  buildConfirmImportacionLoteRequest,
  buildCreateImportacionLoteRequest,
} from '@/utils/importacionRequest';
import { puedeRevertirLote, textoConfirmacionRevertir } from '@/utils/revertirLote';
import { sanitizeInternalPath } from '@/utils/safeRoute';
import type {
  ImportConfirmResult,
  ImportContextoResponse,
  ImportCuentaContexto,
  ImportacionLote,
  ImportacionLoteDetalle,
  ImportMapColumns,
  ImportPlazoFijoMovimientoResult,
  ImportValidationResult,
  PaginatedResponse,
} from '@/types';
import { formatCurrency, parseEuropeanNumber } from '@/utils/formatters';
import '@/styles/layout/routes/importacion.css';

const EFFECTIVO_MARKER = '\u2022 Efectivo';
const EMPTY_MARKER = '\u2014';
const PLAZO_FIJO_MARKER = '\u2022 Plazo fijo';
const DEFAULT_RETURN_TO = '/dashboard';
const PREVIEW_ROW_LIMIT = 3;
const SEPARATOR_SAMPLE_LIMIT = 5;
const VALIDATION_PAGE_SIZE = 200;

type ImportStep = 1 | 2;
type ImportTab = 'nueva' | 'pendientes' | 'historial' | 'lote';

const importTabs: Array<{ key: ImportTab; label: string }> = [
  { key: 'nueva', label: 'Nueva' },
  { key: 'pendientes', label: 'Pendientes' },
  { key: 'historial', label: 'Historial' },
  { key: 'lote', label: 'Lote' },
];
type PlazoFijoMovimiento = 'INGRESO' | 'EGRESO';

export default function ImportacionPage() {
  const [searchParams, setSearchParams] = useSearchParams();
  const preselectedCuentaId = searchParams.get('cuentaId');
  const autoCloseOnSuccess = searchParams.get('autoClose') === '1';
  const isEmbedded = searchParams.get('embedded') === '1';
  // V-02.07 (#17): sanitizeInternalPath cierra el open redirect del CVE
  // GHSA-wrjc-x8rr-h8h6 aunque react-router-dom volviese a fallar.
  const returnTo = sanitizeInternalPath(searchParams.get('returnTo'), DEFAULT_RETURN_TO);
  const usuario = useAuthStore((state) => state.usuario);
  const selectedPaisId = usePaisScopeStore((state) => state.selectedPaisId);
  const invalidate = useInvalidateAfterMutation();
  // V-03.02 (LOTE 6, S-3): revertir un lote borra masivamente los extractos
  // del lote, asi que el backend exige `puede_eliminar_lineas` en la cuenta.
  const canDeleteInCuenta = usePermisosStore((state) => state.canDeleteInCuenta);
  const addToast = useUiStore((state) => state.addToast);
  const rawDataId = useId();
  const [step, setStep] = useState<ImportStep>(1);
  const [activeTab, setActiveTab] = useState<ImportTab>('nueva');
  const [contexto, setContexto] = useState<ImportCuentaContexto[]>([]);
  const [loadingContext, setLoadingContext] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [success, setSuccess] = useState<string | null>(null);

  const [cuentaId, setCuentaId] = useState('');
  const [rawData, setRawData] = useState('');
  const [separator, setSeparator] = useState<'tab' | 'comma' | 'semicolon'>('tab');
  const [validacion, setValidacion] = useState<ImportValidationResult | null>(null);
  const [currentLote, setCurrentLote] = useState<ImportacionLote | null>(null);
  const [lotes, setLotes] = useState<ImportacionLote[]>([]);
  const [loadingLotes, setLoadingLotes] = useState(false);
  const [acceptWarnings, setAcceptWarnings] = useState(false);
  // V-02.06 (HIGH-1, bloqueante): aceptacion explicita de que se quiere
  // importar un archivo cuya divisa declarada no coincide con la divisa
  // de la cuenta. Sin esto el backend rechaza con 400.
  const [forceConfirmDivisaMismatch, setForceConfirmDivisaMismatch] = useState(false);
  // V-02.06 (HIGH-1, bug 18): el POST de creacion de lote debe enviar la
  // `divisa_esperada` declarada por el operador. Antes se omitia y el
  // backend asumia la divisa de la cuenta, perdiendo la validacion contra
  // pegados accidentales de otra divisa.
  const [divisaEsperada, setDivisaEsperada] = useState('');
  const [divisasDisponibles, setDivisasDisponibles] = useState<string[]>([]);
  const [selectedRows, setSelectedRows] = useState<number[]>([]);
  const [validationPage, setValidationPage] = useState(1);
  const [confirmResult, setConfirmResult] = useState<ImportConfirmResult | null>(null);
  const [submitting, setSubmitting] = useState(false);
  const [revertingLoteId, setRevertingLoteId] = useState<string | null>(null);
  const submittingRef = useRef(false);
  const plazoFijoSubmittingRef = useRef(false);
  const createIdempotencyKeyRef = useRef(crypto.randomUUID());
  const confirmIdempotencyKeyRef = useRef(crypto.randomUUID());
  const { confirm, dialogProps: confirmDialogProps } = useConfirmDialog();
  const [closeAttempted, setCloseAttempted] = useState(false);
  const [plazoTipoMovimiento, setPlazoTipoMovimiento] = useState<PlazoFijoMovimiento>('INGRESO');
  const [plazoMonto, setPlazoMonto] = useState('');
  const [plazoFecha, setPlazoFecha] = useState(() => hoy());
  const [plazoConcepto, setPlazoConcepto] = useState('');

  useEffect(() => {
    let mounted = true;
    const load = async () => {
      setLoadingContext(true);
      setError(null);
      setStep(1);
      setValidacion(null);
      setConfirmResult(null);
      setSelectedRows([]);
      try {
        const { data } = await api.get<ImportContextoResponse>('/importacion/contexto', {
          params: { paisId: selectedPaisId || undefined },
        });
        if (!mounted) {
          return;
        }

        const cuentas = data.cuentas ?? [];
        setContexto(cuentas);
        const requestedCuenta = preselectedCuentaId
          ? cuentas.find((cuenta) => cuenta.id === preselectedCuentaId)
          : null;
        const initialCuenta = requestedCuenta ?? cuentas.find((cuenta) => cuenta.puede_importar) ?? cuentas[0];
        // «Nueva» necesita una cuenta en la que se pueda importar. Quien solo
        // confirma entra por «Pendientes»; si ya esta en «Historial», no se mueve
        // (elegir otra cuenta alli tambien pasa por esta carga).
        const hayConfirmables = cuentas.some((cuenta) => cuenta.puede_aprobar_importaciones);
        if (initialCuenta && !initialCuenta.puede_importar) {
          setActiveTab((actual) => (actual === 'historial' ? actual : 'pendientes'));
        } else if (!hayConfirmables) {
          setActiveTab((actual) => (actual === 'pendientes' ? 'nueva' : actual));
        }
        if (initialCuenta) {
          setCuentaId(initialCuenta.id);
          setDivisaEsperada(initialCuenta.divisa);
          // F-10: al recargar el contexto cambia la cuenta objetivo del POST de
          // creacion, asi que la clave de idempotencia de creacion debe cambiar.
          // Si no, el backend responde 409 ("la clave ya se uso con otro
          // contenido") porque la clave ya identifica a un lote de otra cuenta.
          createIdempotencyKeyRef.current = crypto.randomUUID();
        }

        // V-02.06 (HIGH-1, bug 18): cargar la lista de monedas activas para
        // alimentar el selector `Divisa de los importes`. Si el endpoint no
        // existe o falla, se cae a las divisas presentes en las cuentas
        // cargadas para no bloquear al operador.
        try {
          const { data: monedasResp } = await api.get<{ codigos?: string[] }>('/cuentas/divisas-activas');
          const payload: { codigo?: string }[] | undefined = (() => {
            if (!monedasResp || typeof monedasResp !== 'object') return undefined;
            if ('data' in monedasResp && Array.isArray(monedasResp.data)) return monedasResp.data;
            if ('codigos' in monedasResp && Array.isArray(monedasResp.codigos)) {
              return monedasResp.codigos.map((codigo) => ({ codigo }));
            }
            return undefined;
          })();
          const codigos = payload
            ?.map((entry) => entry.codigo)
            .filter((codigo): codigo is string => typeof codigo === 'string' && codigo.length > 0)
            ?? [];
          if (codigos.length > 0) {
            setDivisasDisponibles(codigos);
          } else {
            throw new Error('endpoint sin monedas');
          }
        } catch {
          const fallback = Array.from(
            new Set(
              cuentas
                .map((cuenta) => cuenta.divisa)
                .filter((codigo): codigo is string => typeof codigo === 'string' && codigo.length > 0)
            )
          );
          if (fallback.length === 0) {
            fallback.push('EUR', 'USD', 'GBP', 'ARS');
          }
          setDivisasDisponibles(fallback);
        }
      } catch (err: unknown) {
        if (!mounted) {
          return;
        }

        setError(getApiErrorMessage(err, 'No se pudo cargar el contexto de importación. Revisa la conexión con el servidor e inténtalo de nuevo.'));
      } finally {
        if (mounted) {
          setLoadingContext(false);
        }
      }
    };

    void load();
    return () => {
      mounted = false;
    };
  }, [preselectedCuentaId, selectedPaisId]);

  // V-02.08: guard anti-carrera; sin el, alternar cuentas rapido podia dejar
  // lotes de la cuenta anterior en el historial.
  const lotesRequestIdRef = useRef(0);

  const loadLotes = useCallback(async (targetCuentaId = cuentaId) => {
    if (!targetCuentaId) {
      setLotes([]);
      return;
    }

    const requestId = ++lotesRequestIdRef.current;
    setLoadingLotes(true);
    try {
      const { data } = await api.get<PaginatedResponse<ImportacionLote>>('/importacion/lotes', {
        params: { cuentaId: targetCuentaId, page: 1, pageSize: 20 },
      });
      if (requestId !== lotesRequestIdRef.current) return;
      setLotes(data.data ?? []);
    } catch (err: unknown) {
      if (requestId !== lotesRequestIdRef.current) return;
      setError(getApiErrorMessage(err, 'No se pudo cargar el historial de lotes. Revisa la conexión con el servidor e inténtalo de nuevo.'));
      // Sin esto, si falla la carga del historico al cambiar de cuenta, los
      // lotes de la cuenta anterior siguen visibles y se pueden abrir bajo el
      // cuentaId ya actualizado.
      setLotes([]);
    } finally {
      if (requestId === lotesRequestIdRef.current) {
        setLoadingLotes(false);
      }
    }
  }, [cuentaId]);

  useEffect(() => {
    if (!cuentaId) {
      setLotes([]);
      return;
    }

    // Vacia los lotes de la cuenta anterior al iniciar la carga de la nueva:
    // si la peticion falla, el catch de loadLotes ya limpia, pero mientras
    // esta en vuelo no deben verse ni poder abrirse lotes de otra cuenta.
    setLotes([]);
    void loadLotes(cuentaId);
  }, [cuentaId, loadLotes]);

  const selectedCuenta = useMemo(
    () => contexto.find((cuenta) => cuenta.id === cuentaId) ?? null,
    [contexto, cuentaId]
  );
  // V-03.02 (LOTE 6, S-3): el boton "Revertir" solo se muestra si el usuario
  // puede eliminar lineas en la cuenta del lote. El contexto de importacion no
  // devuelve el titular, asi que se pasa como desconocido (undefined): el
  // backend sigue siendo quien autoriza y devuelve el 403 si no puede.
  const puedeEliminarEnCuenta = useMemo(
    () => (cuentaId ? canDeleteInCuenta(cuentaId, undefined, selectedCuenta?.pais_id ?? null) : false),
    [canDeleteInCuenta, cuentaId, selectedCuenta]
  );
  // V-03.04: preparar (`puede_importar`) y confirmar (`puede_aprobar_importaciones`)
  // son permisos independientes; el backend los calcula por cuenta.
  const cuentasImportables = useMemo(() => contexto.filter((cuenta) => cuenta.puede_importar), [contexto]);
  const puedeImportar = selectedCuenta?.puede_importar === true;
  const puedeConfirmar = selectedCuenta?.puede_aprobar_importaciones === true;
  const isPlazoFijo = selectedCuenta?.tipo_cuenta === 'PLAZO_FIJO';

  const selectedMapeo = useMemo<ImportMapColumns | null>(() => {
    if (!selectedCuenta?.formato_predefinido) {
      return null;
    }

    const tipoMonto = selectedCuenta.formato_predefinido.tipo_monto ?? 'una_columna';
    return {
      ...selectedCuenta.formato_predefinido,
      tipo_monto: tipoMonto,
      columnas_extra: selectedCuenta.formato_predefinido.columnas_extra ?? [],
    };
  }, [selectedCuenta]);

  const hasRequiredMapeo = useMemo(() => {
    if (!selectedMapeo) {
      return false;
    }

    if (selectedMapeo.tipo_monto === 'dos_columnas') {
      return selectedMapeo.ingreso !== null && selectedMapeo.ingreso !== undefined
        && selectedMapeo.egreso !== null && selectedMapeo.egreso !== undefined;
    }

    if (selectedMapeo.tipo_monto === 'tres_columnas') {
      return selectedMapeo.ingreso !== null && selectedMapeo.ingreso !== undefined
        && selectedMapeo.egreso !== null && selectedMapeo.egreso !== undefined
        && selectedMapeo.monto !== null && selectedMapeo.monto !== undefined;
    }

    return selectedMapeo.monto !== null && selectedMapeo.monto !== undefined;
  }, [selectedMapeo]);

  const previewRows = useMemo(() => {
    const lines = getNonEmptySampleLines(rawData, PREVIEW_ROW_LIMIT);
    return lines.map((line) => splitLine(line, separator));
  }, [rawData, separator]);

  const canValidate = Boolean(puedeImportar && !isPlazoFijo && cuentaId && rawData.trim().length > 0 && selectedMapeo && hasRequiredMapeo);
  const plazoMontoNumber = useMemo(() => parseEuropeanNumber(plazoMonto), [plazoMonto]);
  const canSubmitPlazoFijo = Boolean(isPlazoFijo && cuentaId && plazoFecha && plazoMontoNumber !== null && plazoMontoNumber > 0);
  const selectedRowsSet = useMemo(() => new Set(selectedRows), [selectedRows]);
  // H4 (Fase 3 del plan de duplicados): indices de las filas que ya estan en la
  // cuenta. El backend las omite al importar.
  const indicesDuplicados = useMemo(() => validacion?.indices_duplicados ?? [], [validacion]);
  const selectedValidRowsCount = useMemo(
    () => contarFilasAImportar(selectedRows, indicesDuplicados),
    [selectedRows, indicesDuplicados],
  );
  const validationWarningsCount = useMemo(
    () => validacion?.filas.reduce((total, row) => total + (row.advertencias.length > 0 ? 1 : 0), 0) ?? 0,
    [validacion],
  );
  const selectedWarningRowsCount = useMemo(
    () => validacion?.filas.reduce(
      (total, row) => total + (selectedRowsSet.has(row.indice) && row.advertencias.length > 0 ? 1 : 0),
      0,
    ) ?? 0,
    [selectedRowsSet, validacion],
  );
  const validationTotalPages = validacion
    ? Math.max(1, Math.ceil(validacion.filas.length / VALIDATION_PAGE_SIZE))
    : 1;
  const validationPageRows = useMemo(() => {
    if (!validacion) {
      return [];
    }

    const safePage = Math.min(Math.max(validationPage, 1), validationTotalPages);
    const startIndex = (safePage - 1) * VALIDATION_PAGE_SIZE;
    return validacion.filas.slice(startIndex, startIndex + VALIDATION_PAGE_SIZE);
  }, [validacion, validationPage, validationTotalPages]);
  const validationPageStart = validacion && validacion.filas.length > 0
    ? (Math.min(Math.max(validationPage, 1), validationTotalPages) - 1) * VALIDATION_PAGE_SIZE + 1
    : 0;
  const validationPageEnd = validacion
    ? Math.min(validationPageStart + validationPageRows.length - 1, validacion.filas.length)
    : 0;
  const loteEsPropio = puedeImportar && currentLote?.usuario_creador_id === usuario?.id;
  const canManageFormatos = usuario?.rol === 'ADMIN';
  const importAlreadyConfirmed = confirmResult !== null;
  // Aviso al refrescar/cerrar el navegador con datos pegados sin confirmar.
  // Quien no puede confirmar termina al guardar el lote: ya no hay nada que perder.
  const loteEntregado = currentLote !== null && !puedeConfirmar;
  useUnsavedChanges(rawData.trim().length > 0 && !importAlreadyConfirmed && !loteEntregado);

  useEffect(() => {
    if (!autoCloseOnSuccess || !importAlreadyConfirmed || !cuentaId) {
      return;
    }

    const payload = {
      type: IMPORTACION_COMPLETADA_EVENT,
      cuentaId,
    };

    if (isEmbedded && window.parent && window.parent !== window) {
      window.parent.postMessage(payload, window.location.origin);
      return;
    }

    if (window.opener && !window.opener.closed) {
      window.opener.postMessage(payload, window.location.origin);
    }

    setCloseAttempted(true);
    const closeTimer = window.setTimeout(() => {
      window.close();
    }, 1000);

    return () => {
      window.clearTimeout(closeTimer);
    };
  }, [autoCloseOnSuccess, cuentaId, importAlreadyConfirmed, isEmbedded]);

  const resetValidationState = () => {
    // Una edicion crea una operacion distinta. Conservamos la clave solo
    // para reintentar exactamente la misma peticion tras un timeout.
    createIdempotencyKeyRef.current = crypto.randomUUID();
    confirmIdempotencyKeyRef.current = crypto.randomUUID();
    setValidacion(null);
    setCurrentLote(null);
    setAcceptWarnings(false);
    setForceConfirmDivisaMismatch(false);
    setSelectedRows([]);
    setValidationPage(1);
    setConfirmResult(null);
    setSuccess(null);
  };

  const setCuenta = (nextId: string) => {
    setCuentaId(nextId);
    const nextCuenta = contexto.find((cuenta) => cuenta.id === nextId);
    if (nextCuenta) {
      setDivisaEsperada(nextCuenta.divisa);
    } else {
      setDivisaEsperada('');
    }
    resetValidationState();
    setStep(1);
    const nextParams = new URLSearchParams(searchParams);
    nextParams.set('cuentaId', nextId);
    setSearchParams(nextParams, { replace: true });
  };

  const validateImport = async () => {
    if (!cuentaId) {
      setError('Selecciona una cuenta antes de validar.');
      return;
    }

    if (!rawData.trim()) {
      setError('Pega los datos que quieres validar.');
      return;
    }

    if (!selectedMapeo) {
      setError('La cuenta seleccionada no tiene un formato de importación activo. Asígnalo en Cuentas antes de importar.');
      return;
    }

    if (!hasRequiredMapeo) {
      setError('El formato de importación no tiene las columnas de importe requeridas. Revísalo en Formatos.');
      return;
    }

    setSubmitting(true);
    setError(null);
    setSuccess(null);
    setConfirmResult(null);

    try {
      const request = buildCreateImportacionLoteRequest({
        cuentaId,
        rawData,
        separator,
        mapeo: selectedMapeo,
        divisaEsperada,
        divisaCuenta: selectedCuenta?.divisa,
        idempotencyKey: createIdempotencyKeyRef.current,
      });
      const { data } = await api.post<ImportacionLoteDetalle>(request.url, request.body, request.config);

      // F-10: la clave de idempotencia de la confirmacion es por lote. Al
      // validar cambia el lote al que se aplica, asi que se regenera.
      confirmIdempotencyKeyRef.current = crypto.randomUUID();
      setCurrentLote(data.lote);
      setValidacion(data.validacion);
      setSelectedRows(data.validacion.filas.filter((row) => row.valida && row.advertencias.length === 0).map((row) => row.indice));
      setAcceptWarnings(false);
      setForceConfirmDivisaMismatch(false);
      setValidationPage(1);
      setActiveTab('lote');
      setStep(2);
      await loadLotes(cuentaId);
      // Crear lote solo escribe en IMPORTACION_LOTES (no en EXTRACTOS); los
      // catalogos y el historial cambian, los agregados no. Invalidamos el
      // catalogo para que la cuenta aparezca ya en el selector.
      await invalidate('importacionLoteCrear');
    } catch (err: unknown) {
      setError(getApiErrorMessage(err, 'No se pudo validar la importación. Revisa los datos pegados y el formato de importación de la cuenta e inténtalo de nuevo.'));
    } finally {
      setSubmitting(false);
    }
  };

  const abrirLote = async (lote: ImportacionLote) => {
    setSubmitting(true);
    setError(null);
    setSuccess(null);
    try {
      const { data } = await api.get<ImportacionLoteDetalle>(`/importacion/lotes/${lote.id}`);
      // V-02.08: un lote cerrado (confirmado/revertido) o fallido no es
      // reconfirmable; antes se abria editable y solo el backend lo
      // rechazaba con un error generico.
      const estadoLote = (data.lote?.estado ?? lote.estado ?? '').toLowerCase();
      if (estadoLote === 'confirmado' || estadoLote === 'revertido' || estadoLote === 'descartado' || estadoLote === 'error') {
        setError(`El lote está ${estadoLote} y no se puede confirmar de nuevo.`);
        return;
      }
      // Desde «Pendientes» el lote puede ser de otra cuenta que la elegida.
      if (data.lote.cuenta_id !== cuentaId) {
        setCuentaId(data.lote.cuenta_id);
        setDivisaEsperada(data.lote.divisa_cuenta);
        createIdempotencyKeyRef.current = crypto.randomUUID();
      }
      // F-10: la clave de idempotencia de la confirmacion es por lote. Al abrir
      // otro lote se regenera, para que cada confirmacion use la clave de su
      // propio lote.
      confirmIdempotencyKeyRef.current = crypto.randomUUID();
      setCurrentLote(data.lote);
      setValidacion(data.validacion);
      setSelectedRows(data.validacion.filas.filter((row) => row.valida && row.advertencias.length === 0).map((row) => row.indice));
      setValidationPage(1);
      setAcceptWarnings(false);
      setForceConfirmDivisaMismatch(false);
      setConfirmResult(null);
      setStep(2);
      setActiveTab('lote');
    } catch (err: unknown) {
      setError(getApiErrorMessage(err, 'No se pudo abrir el lote. Recarga el historial de lotes e inténtalo de nuevo.'));
    } finally {
      setSubmitting(false);
    }
  };

  const confirmImport = async () => {
    if (!validacion || !currentLote || importAlreadyConfirmed || submittingRef.current) {
      return;
    }

    if (selectedWarningRowsCount > 0 && !acceptWarnings) {
      setError('Hay filas seleccionadas con avisos. Marca la aceptación explícita para confirmarlas.');
      return;
    }

    // V-02.06 (HIGH-1, bloqueante): si el backend marco el lote con
    // `divisa_mismatch`, exigimos aceptacion explicita via checkbox
    // antes de enviar `force_confirm_divisa_mismatch: true`.
    if (currentLote.divisa_mismatch && !forceConfirmDivisaMismatch) {
      setError(
        `La divisa declarada (${currentLote.divisa_esperada ?? '?'}) no coincide con la divisa de la cuenta (${currentLote.divisa_cuenta}). Marca la confirmación explícita para importar de todas formas.`,
      );
      return;
    }

    const confirmed = await confirm({
      title: 'Confirmar importación',
      message: `Se importarán ${selectedValidRowsCount} ${selectedValidRowsCount === 1 ? 'fila' : 'filas'} a la cuenta seleccionada. Esta acción escribe movimientos en el extracto. ¿Continuar?`,
      confirmLabel: 'Importar filas',
      tone: 'normal',
    });
    if (!confirmed) {
      return;
    }

    submittingRef.current = true;
    setSubmitting(true);
    setError(null);
    setSuccess(null);

    try {
      const request = buildConfirmImportacionLoteRequest({
        loteId: currentLote.id,
        filasAImportar: selectedRows,
        aceptaAdvertencias: acceptWarnings,
        forceConfirmDivisaMismatch,
        idempotencyKey: confirmIdempotencyKeyRef.current,
      });
      const { data } = await api.post<ImportConfirmResult>(request.url, request.body, request.config);

      setConfirmResult(data);
      setSuccess(`Importación completada: ${data.filas_importadas} filas importadas.`);
      await loadLotes(cuentaId);
      // Confirmar un lote inserta EXTRACTOS y dispara EvaluateSaldoPostAsync.
      // Invalida las familias afectadas para que Dashboard, CuentaDetail,
      // Alertas, Revision y Conciliacion re-consulten en cualquier tab
      // abierta. El listener postMessage sigue cubriendo CuentaDetailPage
      // cuando la importacion se hace desde el modal embebido.
      await Promise.all([
        invalidate('importarConfirmar'),
        invalidate('revision'),
        invalidate('conciliacion'),
      ]);
    } catch (err: unknown) {
      setError(getApiErrorMessage(err, 'No se pudo confirmar la importación. Revisa las filas seleccionadas e inténtalo de nuevo.'));
    } finally {
      submittingRef.current = false;
      setSubmitting(false);
    }
  };

  // V-03.02 (LOTE 6, seccion 8.1): revertir un lote confirmado. El backend
  // borra (soft delete) los extractos del lote, deja las conciliaciones de
  // esos extractos en estado 'excepcion' y marca el lote como revertido.
  const revertirLote = async (lote: ImportacionLote) => {
    const confirmed = await confirm({
      title: 'Revertir lote de importación',
      message: textoConfirmacionRevertir(lote),
      confirmLabel: 'Revertir lote',
      tone: 'reversible',
    });
    if (!confirmed) {
      return;
    }

    setRevertingLoteId(lote.id);
    setError(null);

    try {
      // El cuerpo respeta ImportacionLoteRevertirRequest: el motivo es
      // opcional y el backend lo guarda en la auditoria de la reversion.
      await api.post(`/importacion/lotes/${lote.id}/revertir`, { motivo: null });
      addToast({
        type: 'success',
        message: 'Lote revertido. Los extractos de esa importación se han borrado y ya puedes volver a importar.',
      });
      await loadLotes(cuentaId);
      // La reversion borra extractos y deja conciliaciones en 'excepcion':
      // invalidamos las familias afectadas para que Extractos, Revision y
      // Conciliacion re-consulten en cualquier tab abierta.
      await Promise.all([
        invalidate('importarRevertir'),
        invalidate('revision'),
        invalidate('conciliacion'),
      ]);
    } catch (err: unknown) {
      // El 403 ("No tienes permisos para eliminar lineas en esta cuenta") y el
      // 409 ("El lote esta en estado 'x' y no se puede revertir") se muestran
      // tal cual, sin inventar texto.
      addToast({
        type: 'error',
        message: getApiErrorMessage(err, 'No se pudo revertir el lote de importación. Comprueba que el lote está confirmado y que puedes eliminar líneas en la cuenta, e inténtalo de nuevo.'),
      });
    } finally {
      setRevertingLoteId(null);
    }
  };

  // Retira de pendientes un lote sin confirmar. No toca movimientos.
  const descartarLote = async (lote: ImportacionLote): Promise<boolean> => {
    const confirmed = await confirm({
      title: 'Descartar importación',
      message: `La importación preparada para ${lote.cuenta_nombre ?? 'la cuenta'} dejará de estar pendiente y no se podrá confirmar. No se borra ningún movimiento de la cuenta. Para importar esos datos habrá que pegarlos otra vez.`,
      confirmLabel: 'Descartar',
      tone: 'reversible',
    });
    if (!confirmed) {
      return false;
    }

    setSubmitting(true);
    setError(null);
    setSuccess(null);
    try {
      await api.post(`/importacion/lotes/${lote.id}/descartar`);
      addToast({ type: 'success', message: 'Importación descartada.' });
      if (currentLote?.id === lote.id) {
        // Conserva los datos pegados y renueva las claves de idempotencia: con la
        // misma clave, volver a validar devolveria el lote descartado.
        resetValidationState();
        setStep(1);
      }
      await loadLotes(cuentaId);
      return true;
    } catch (err: unknown) {
      addToast({
        type: 'error',
        message: getApiErrorMessage(err, 'No se pudo descartar la importación. Recarga la página e inténtalo de nuevo.'),
      });
      return false;
    } finally {
      setSubmitting(false);
    }
  };

  const startNextImport = () => {
    setRawData('');
    setSeparator('tab');
    setValidacion(null);
    setCurrentLote(null);
    setAcceptWarnings(false);
    setForceConfirmDivisaMismatch(false);
    setSelectedRows([]);
    setValidationPage(1);
    setConfirmResult(null);
    setSuccess(null);
    setError(null);
    setStep(1);
    setActiveTab('nueva');
    createIdempotencyKeyRef.current = crypto.randomUUID();
    confirmIdempotencyKeyRef.current = crypto.randomUUID();
    // V-02.06 (HIGH-1, bug 18): al iniciar una nueva importacion se
    // reinicia el selector de divisa a la divisa de la cuenta actual.
    setDivisaEsperada(selectedCuenta?.divisa ?? '');
  };

  const submitPlazoFijoMovimiento = async () => {
    if (!selectedCuenta || !isPlazoFijo) {
      return;
    }

    // V-02.08: guard sincrono anti doble-click. Era el unico flujo de escritura
    // de la pagina sin idempotency key ni ref; dos clics rapidos creaban dos
    // movimientos.
    if (plazoFijoSubmittingRef.current) {
      return;
    }
    plazoFijoSubmittingRef.current = true;

    const monto = plazoMontoNumber;
    if (monto === null || monto <= 0) {
      setError('Introduce un monto mayor que cero (por ejemplo, 100,00).');
      plazoFijoSubmittingRef.current = false;
      return;
    }

    setSubmitting(true);
    setError(null);
    setSuccess(null);
    setConfirmResult(null);

    try {
      const { data } = await api.post<ImportPlazoFijoMovimientoResult>('/importacion/plazo-fijo/movimiento', {
        cuenta_id: cuentaId,
        tipo_movimiento: plazoTipoMovimiento,
        fecha: plazoFecha,
        monto,
        concepto: plazoConcepto,
      });

      setSuccess(
        `Movimiento registrado. Saldo actual: ${formatCurrency(data.saldo_actual, selectedCuenta.divisa)}.`
      );
      setPlazoMonto('');
      setPlazoConcepto('');

      const payload = {
        type: IMPORTACION_COMPLETADA_EVENT,
        cuentaId,
      };
      if (isEmbedded && window.parent && window.parent !== window) {
        window.parent.postMessage(payload, window.location.origin);
      } else if (window.opener && !window.opener.closed) {
        window.opener.postMessage(payload, window.location.origin);
      }
      // El movimiento de plazo fijo inserta un extracto y recalcula el
      // saldo: invalida extractos, dashboard, alertas, revision y
      // conciliacion. Asi cualquier tab abierta ve los datos nuevos
      // en lugar del cache stale.
      await invalidate('extractoCreate');
    } catch (err: unknown) {
      setError(getApiErrorMessage(err, 'No se pudo registrar el movimiento del plazo fijo. Revisa el monto y la fecha e inténtalo de nuevo.'));
    } finally {
      setSubmitting(false);
      plazoFijoSubmittingRef.current = false;
    }
  };

  if (loadingContext) {
    return (
      <section className="import-page page">
        <PageSkeleton label="Cargando configuración de importación..." />
      </section>
    );
  }

  if (error && contexto.length === 0) {
    return (
      <section className="import-page page">
        <header className="import-header page-header page-header--stacked">
          <h1 className="page-header__title">Importación de extractos</h1>
        </header>
        <EmptyState
          headingLevel="h2"
          variant="error"
          title="No se pudo cargar la importación."
          subtitle={error}
          primaryAction={<button type="button" onClick={() => window.location.reload()}>Reintentar</button>}
        />
      </section>
    );
  }

  if (contexto.length === 0) {
    return (
      <section className="import-page page">
        <header className="import-header page-header page-header--stacked">
          <h1 className="page-header__title">Importación de extractos</h1>
          <p className="page-header__subtitle">
            No tienes cuentas en las que puedas importar o confirmar importaciones. Un administrador puede activarlo en Usuarios: hace falta «Ver cuentas» junto con «Importar extractos» o «Confirmar importaciones».
          </p>
        </header>
        {canManageFormatos && (
          <div className="import-actions">
            <Link to="/formatos-importacion">Gestionar formatos de importación</Link>
          </div>
        )}
      </section>
    );
  }

  // Pestanas navegables: se omite 'lote' mientras no haya lote cargado (boton deshabilitado)
  const visibleImportTabs = importTabs.filter((item) =>
    (item.key !== 'nueva' || cuentasImportables.length > 0) &&
    (item.key !== 'pendientes' || contexto.some((cuenta) => cuenta.puede_aprobar_importaciones)));
  const enabledImportTabs = visibleImportTabs.filter((item) => item.key !== 'lote' || currentLote);

  const selectTab = (key: ImportTab) => {
    // «Nueva» solo trabaja con cuentas en las que se puede importar.
    if (key === 'nueva' && !puedeImportar) {
      setCuenta(cuentasImportables[0].id);
    }
    setActiveTab(key);
  };

  const handleImportTabKeyDown = (event: KeyboardEvent<HTMLButtonElement>, key: ImportTab) => {
    const currentIndex = enabledImportTabs.findIndex((item) => item.key === key);
    if (currentIndex < 0) {
      return;
    }

    const moveTo = (nextIndex: number) => {
      const nextTab = enabledImportTabs[(nextIndex + enabledImportTabs.length) % enabledImportTabs.length].key;
      event.preventDefault();
      selectTab(nextTab);
      window.setTimeout(() => document.getElementById(`import-tab-${nextTab}`)?.focus(), 0);
    };

    if (event.key === 'ArrowRight' || event.key === 'ArrowDown') {
      moveTo(currentIndex + 1);
    } else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') {
      moveTo(currentIndex - 1);
    } else if (event.key === 'Home') {
      moveTo(0);
    } else if (event.key === 'End') {
      moveTo(enabledImportTabs.length - 1);
    }
  };

  return (
    <section className="import-page page">
      <header className="import-header page-header page-header--stacked">
        <h1 className="page-header__title">Importación de extractos</h1>
        <p className="page-header__subtitle">Las cuentas normales y de efectivo usan formato de importación. Las de plazo fijo solo permiten añadir o sacar dinero.</p>
        {canManageFormatos && (
          <div className="import-actions">
            <Link to="/formatos-importacion">Gestionar formatos de importación</Link>
          </div>
        )}
      </header>

      <div className="import-tabs" role="tablist" aria-label="Secciones de importación">
        {visibleImportTabs.map(({ key, label }) => {
          const isActive = activeTab === key;
          return (
            <button
              key={key}
              id={`import-tab-${key}`}
              type="button"
              role="tab"
              aria-selected={isActive}
              className={isActive ? 'active' : ''}
              tabIndex={isActive ? 0 : -1}
              disabled={key === 'lote' && !currentLote}
              onClick={() => selectTab(key)}
              onKeyDown={(event) => handleImportTabKeyDown(event, key)}
            >
              {label}
            </button>
          );
        })}
      </div>

      {(activeTab === 'nueva' || activeTab === 'lote') && puedeImportar && (
      <ol className="import-steps">
        <li className={step === 1 ? 'active' : ''}>1. Pegar</li>
        <li className={step === 2 ? 'active' : ''}>{puedeConfirmar ? '2. Validar y confirmar' : '2. Validar'}</li>
      </ol>
      )}

      {error && <p className="auth-error" role="alert">{error}</p>}
      {success && <p className="import-success" role="status">{success}</p>}
      {autoCloseOnSuccess && importAlreadyConfirmed && !isEmbedded && (
        <p className="import-muted" role="status">Importación confirmada. Esta pestaña se cerrará automáticamente.</p>
      )}
      {autoCloseOnSuccess && importAlreadyConfirmed && !isEmbedded && closeAttempted && (
        <p className="import-muted">
          Si no se cierra sola, vuelve a <Link to={returnTo}>la cuenta</Link> y cierra esta pestaña manualmente.
        </p>
      )}

      {activeTab === 'pendientes' ? (
        <div className="import-card">
          <LotesPendientes
            key={selectedPaisId ?? 'todos'}
            paisId={selectedPaisId}
            abriendo={submitting}
            onAbrir={(lote) => void abrirLote(lote)}
            onDescartar={descartarLote}
          />
        </div>
      ) : activeTab === 'historial' ? (
        <div className="import-card">
          <AppSelect
            label="Cuenta"
            value={cuentaId}
            options={contexto.map((cuenta) => ({
              value: cuenta.id,
              label: `${cuenta.titular_nombre} / ${cuenta.nombre} (${cuenta.divisa})`,
            }))}
            onChange={setCuenta}
          />
          <div className="import-history-header">
            <h2>Historial de lotes</h2>
            <button type="button" className="button-secondary" onClick={() => void loadLotes()}>
              {loadingLotes ? 'Actualizando...' : 'Actualizar'}
            </button>
          </div>
          {lotes.length === 0 ? (
            loadingLotes ? (
              <PageSkeleton variant="table" rows={3} columns={7} label="Cargando lotes..." />
            ) : (
              <p className="import-muted">No hay lotes para esta cuenta.</p>
            )
          ) : (
            <div className="import-validation-table-wrap">
              <table className="import-validation-table import-history-table">
                <caption className="sr-only">Historial de lotes</caption>
                <thead>
                  <tr>
                    <th scope="col">Fecha</th>
                    <th scope="col">Cuenta</th>
                    <th scope="col">Origen</th>
                    <th scope="col">Estado</th>
                    <th scope="col">Filas</th>
                    <th scope="col">SHA-256</th>
                    <th scope="col">Acción</th>
                  </tr>
                </thead>
                <tbody>
                  {lotes.map((lote) => (
                    <tr key={lote.id}>
                      <td>{new Date(lote.fecha_creacion).toLocaleString()}</td>
                      <td>{lote.cuenta_nombre ?? EMPTY_MARKER}</td>
                      <td>{lote.tipo_origen}{lote.nombre_archivo ? ` / ${lote.nombre_archivo}` : ''}</td>
                      <td>
                        <span
                          className={
                            lote.estado.toLowerCase() === 'confirmado'
                              ? 'users-badge users-badge--ok'
                              : lote.estado.toLowerCase() === 'error'
                                ? 'users-badge users-badge--danger'
                                : 'users-badge'
                          }
                        >
                          {lote.estado}
                        </span>
                      </td>
                      <td>{lote.filas_validas}/{lote.filas_total}</td>
                      <td><code title={lote.sha256}>{lote.sha256.slice(0, 8)}</code></td>
                      <td>
                        <div className="users-row-actions">
                        <button
                          type="button"
                          className="button-secondary"
                          disabled={submitting}
                          onClick={() => void abrirLote(lote)}
                        >
                          Abrir
                        </button>
                        {/* V-03.02 (LOTE 6, S-3): solo un lote confirmado es
                            reversible y hace falta `puede_eliminar_lineas` en la
                            cuenta. Si falta el permiso, el boton no se muestra
                            (el backend ya lo deniega con 403). */}
                        {puedeRevertirLote(lote, puedeEliminarEnCuenta) ? (
                          <button
                            type="button"
                            className="button-danger"
                            onClick={() => void revertirLote(lote)}
                            disabled={revertingLoteId !== null}
                            aria-label={`Revertir el lote del ${new Date(lote.fecha_creacion).toLocaleString()}`}
                          >
                            {revertingLoteId === lote.id ? 'Revirtiendo...' : 'Revertir'}
                          </button>
                        ) : null}
                        </div>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      ) : (
      <div className="import-card">
        {step === 1 && (
          <>
            <AppSelect
              label="Cuenta destino"
              value={cuentaId}
              options={cuentasImportables.map((cuenta) => ({
                value: cuenta.id,
                label: `${cuenta.titular_nombre} / ${cuenta.nombre} (${cuenta.divisa}) ${cuenta.tipo_cuenta === 'PLAZO_FIJO' ? PLAZO_FIJO_MARKER : cuenta.es_efectivo ? EFFECTIVO_MARKER : ''}`,
              }))}
              onChange={setCuenta}
            />

            {isPlazoFijo ? (
              <>
                <p className="import-muted">
                  Esta cuenta es de plazo fijo: registra solo entradas o salidas de dinero, sin CSV, Excel ni formato de banco.
                </p>

                <div className="import-plazo-grid">
                  <AppSelect
                    label="Movimiento"
                    value={plazoTipoMovimiento}
                    options={[
                      { value: 'INGRESO', label: 'Añadir dinero' },
                      { value: 'EGRESO', label: 'Sacar dinero' },
                    ]}
                    onChange={(next) => setPlazoTipoMovimiento(next as PlazoFijoMovimiento)}
                  />

                  <div className="date-field">
                    <span>Fecha</span>
                    <DatePickerField
                      ariaLabel="Fecha del movimiento"
                      value={plazoFecha}
                      onChange={setPlazoFecha}
                    />
                  </div>

                  <label>
                    Monto
                    <input
                      inputMode="decimal"
                      value={plazoMonto}
                      onChange={(event) => setPlazoMonto(event.target.value)}
                      placeholder="0,00"
                    />
                  </label>
                </div>

                <label>
                  Concepto
                  <input
                    type="text"
                    value={plazoConcepto}
                    onChange={(event) => setPlazoConcepto(event.target.value)}
                    placeholder={plazoTipoMovimiento === 'INGRESO' ? 'Entrada plazo fijo' : 'Salida plazo fijo'}
                  />
                </label>

                <div className="import-actions">
                  <button
                    type="button"
                    className="button-primary"
                    disabled={!canSubmitPlazoFijo || submitting}
                    onClick={() => void submitPlazoFijoMovimiento()}
                  >
                    {submitting ? 'Guardando...' : 'Registrar movimiento'}
                  </button>
                </div>
              </>
            ) : (
              <>
            <p className={selectedMapeo ? 'import-muted' : 'auth-error'} role={selectedMapeo ? 'status' : 'alert'}>
              {selectedMapeo
                ? `Formato automático aplicado: ${selectedMapeo.tipo_monto === 'tres_columnas' ? 'ingreso/egreso + monto de control' : selectedMapeo.tipo_monto === 'dos_columnas' ? 'ingreso/egreso separados' : 'monto firmado'} (${selectedMapeo.columnas_extra.length} columnas extra).`
                : 'Esta cuenta no tiene formato de importación activo. Asígnalo en la ficha de cuenta antes de importar.'}
            </p>

            <AppSelect
              label="Separador detectado/seleccionado"
              value={separator}
              options={[
                { value: 'tab', label: 'Tabulador' },
                { value: 'comma', label: 'Coma' },
                { value: 'semicolon', label: 'Punto y coma' },
              ]}
              onChange={(next) => {
                setSeparator(next as 'tab' | 'comma' | 'semicolon');
                resetValidationState();
              }}
            />

            <AppSelect
              label="Divisa de los importes"
              value={divisaEsperada || selectedCuenta?.divisa || ''}
              options={divisasDisponibles.map((codigo) => ({
                value: codigo,
                label: `${codigo}${selectedCuenta?.divisa === codigo ? ' (divisa de la cuenta)' : ''}`,
              }))}
              onChange={(next) => {
                setDivisaEsperada(next);
                resetValidationState();
              }}
            />

            <label htmlFor={rawDataId}>Datos (pegar desde Excel/CSV)</label>
            <textarea
              id={rawDataId}
              rows={10}
              value={rawData}
              onChange={(e) => {
                const nextRaw = e.target.value;
                setRawData(nextRaw);
                const lines = getNonEmptySampleLines(nextRaw, SEPARATOR_SAMPLE_LIMIT);
                if (lines.length > 0) {
                  setSeparator(detectSeparator(lines));
                }
                resetValidationState();
              }}
              placeholder={
                selectedMapeo?.tipo_monto === 'tres_columnas'
                  ? 'Ejemplo:\n01/04/2026\tVenta factura 123\t1200,50\t\t1200,50\t3000,25\n02/04/2026\tPago proveedor\t\t250,00\t250,00\t2750,25'
                  : selectedMapeo?.tipo_monto === 'dos_columnas'
                    ? 'Ejemplo:\n01/04/2026\tVenta factura 123\t1200,50\t\t3000,25\n02/04/2026\tPago proveedor\t\t250,00\t2750,25'
                  : 'Ejemplo:\n01/04/2026\tVenta factura 123\t1200,50\t3000,25'
              }
            />

            <h2>Vista previa (primeras 3 filas)</h2>
            <div className="import-preview-grid">
              {previewRows.length === 0 ? (
                <p className="import-muted">Aún no hay datos pegados.</p>
              ) : (
                <table>
                  <caption className="sr-only">Vista previa de los datos pegados</caption>
                  <tbody>
                    {previewRows.map((row, index) => (
                      <tr key={`preview-${index}`}>
                        {row.map((cell, idx) => (
                          <td key={`preview-${index}-${idx}`}>{cell}</td>
                        ))}
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>

            <div className="import-actions">
              <button type="button" className="button-primary" disabled={!canValidate || submitting} onClick={() => void validateImport()}>
                {submitting ? 'Validando...' : 'Validar datos'}
              </button>
            </div>
              </>
            )}
          </>
        )}

        {step === 2 && validacion && (
          <>
            <h2>{puedeConfirmar ? 'Validar y confirmar' : 'Lote validado'}</h2>
            {!puedeConfirmar && validacion.filas_ok === 0 && (
              <p className="auth-error" role="alert">Ninguna fila es válida. Corrige los datos y vuelve a validarlos.</p>
            )}
            {!puedeConfirmar && validacion.filas_ok > 0 && (
              <p className="import-success" role="status">
                Lote guardado. Los movimientos aún no están en la cuenta: falta que lo confirme alguien con el permiso «Confirmar importaciones». Lo encontrará en Importación, pestaña «Pendientes».
              </p>
            )}
            <div className="import-result-box import-validation-summary" role="status">
              <div>
                <strong>{validacion.filas_ok}</strong>
                <span>Filas válidas</span>
              </div>
              <div>
                <strong>{validacion.filas_error}</strong>
                <span>Errores bloqueantes</span>
              </div>
              <div>
                <strong>{validationWarningsCount}</strong>
                <span>Avisos</span>
              </div>
              <div>
                <strong>{selectedValidRowsCount}</strong>
                <span>Seleccionadas</span>
              </div>
            </div>
            <p className="import-muted">
              Cuenta: {selectedCuenta ? `${selectedCuenta.titular_nombre} / ${selectedCuenta.nombre}` : EMPTY_MARKER}. Separador: {validacion.separador_detectado}.
            </p>
            {validacion.advertencias?.length > 0 && (
              <div className="import-warning-accept" role="alert">
                {validacion.advertencias.map((aviso) => (
                  <p key={aviso} className="auth-error" style={{ margin: '0 0 var(--space-2) 0' }}>
                    {aviso}
                  </p>
                ))}
              </div>
            )}
            {currentLote && (
              <p className="import-muted">
                Lote: <code>{currentLote.lote_hash.slice(0, 12)}</code> · SHA-256 <code>{currentLote.sha256.slice(0, 12)}</code> · {currentLote.estado}
              </p>
            )}

            <div className="import-validation-table-wrap">
              <table className="import-validation-table">
                <caption className="sr-only">Validación de movimientos</caption>
                <thead>
                  <tr>
                    <th scope="col">Importar</th>
                    <th scope="col">Fila</th>
                    <th scope="col">Estado</th>
                    <th scope="col">Fecha</th>
                    <th scope="col">Concepto</th>
                    {(selectedMapeo?.tipo_monto === 'dos_columnas' || selectedMapeo?.tipo_monto === 'tres_columnas') && <th scope="col">Ingreso</th>}
                    {(selectedMapeo?.tipo_monto === 'dos_columnas' || selectedMapeo?.tipo_monto === 'tres_columnas') && <th scope="col">Egreso</th>}
                    {selectedMapeo?.tipo_monto === 'tres_columnas' && <th scope="col">Monto banco</th>}
                    <th scope="col">Monto</th>
                    <th scope="col">Saldo</th>
                    <th scope="col">Errores / avisos</th>
                  </tr>
                </thead>
                <tbody>
                  {validationPageRows.map((row) => {
                    const estado = getValidationStatusLabel(row, indicesDuplicados);

                    return (
                      <tr
                        key={`valid-${row.indice}`}
                        className={getValidationRowClassName(row, indicesDuplicados)}
                      >
                        <td>
                          {row.valida ? (
                            <input
                              type="checkbox"
                              aria-label={`Importar fila ${row.indice}`}
                              disabled={importAlreadyConfirmed || !puedeConfirmar}
                              checked={selectedRowsSet.has(row.indice)}
                              onChange={(e) => {
                                setSelectedRows((prev) => {
                                  if (e.target.checked) {
                                    const next = new Set(prev);
                                    next.add(row.indice);
                                    return [...next];
                                  }

                                  return prev.filter((value) => value !== row.indice);
                                });
                              }}
                            />
                          ) : EMPTY_MARKER}
                        </td>
                        <td>{row.indice}</td>
                        <td>
                          {estado === ETIQUETA_YA_IMPORTADA ? (
                            <span className="pill">{estado}</span>
                          ) : (
                            estado
                          )}
                        </td>
                        <td>{row.datos.fecha ?? ''}</td>
                        <td>{row.datos.concepto ?? ''}</td>
                        {(selectedMapeo?.tipo_monto === 'dos_columnas' || selectedMapeo?.tipo_monto === 'tres_columnas') && <td>{row.datos.ingreso ?? ''}</td>}
                        {(selectedMapeo?.tipo_monto === 'dos_columnas' || selectedMapeo?.tipo_monto === 'tres_columnas') && <td>{row.datos.egreso ?? ''}</td>}
                        {selectedMapeo?.tipo_monto === 'tres_columnas' && <td>{row.datos.monto_banco ?? ''}</td>}
                        <td>
                          {row.datos.monto !== null && row.datos.monto !== undefined && row.datos.monto !== '' ? (
                            <SignedAmount value={row.datos.monto}>{String(row.datos.monto)}</SignedAmount>
                          ) : (
                            ''
                          )}
                        </td>
                        <td>
                          {row.datos.saldo !== null && row.datos.saldo !== undefined && row.datos.saldo !== '' ? (
                            <SignedAmount value={row.datos.saldo}>{String(row.datos.saldo)}</SignedAmount>
                          ) : (
                            ''
                          )}
                        </td>
                        <td>{[...row.errores, ...row.advertencias].join(' | ')}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>

            {validacion.filas.length > VALIDATION_PAGE_SIZE && (
              <Pagination
                label={<>Filas {validationPageStart}-{validationPageEnd} / {validacion.filas.length}</>}
                onPrev={() => setValidationPage((page) => Math.max(1, page - 1))}
                onNext={() => setValidationPage((page) => Math.min(validationTotalPages, page + 1))}
                prevDisabled={validationPage <= 1}
                nextDisabled={validationPage >= validationTotalPages}
              />
            )}

            {puedeConfirmar && selectedWarningRowsCount > 0 && !importAlreadyConfirmed && (
              <label className="import-warning-accept">
                <input
                  type="checkbox"
                  checked={acceptWarnings}
                  onChange={(event) => setAcceptWarnings(event.target.checked)}
                />
                Acepto importar {selectedWarningRowsCount} fila{selectedWarningRowsCount === 1 ? '' : 's'} con avisos.
              </label>
            )}

            {currentLote?.divisa_mismatch === true && !importAlreadyConfirmed && (
              <div className="import-warning-accept" role="alert">
                <p className="auth-error" style={{ margin: '0 0 var(--space-2) 0' }}>
                  Aviso de divisa: la cuenta destino opera en{' '}
                  <strong>{currentLote.divisa_cuenta}</strong> pero declaraste pegar datos en{' '}
                  <strong>{currentLote.divisa_esperada ?? '?'}</strong>. Si confirmas, los importes quedarán registrados con tu declaración.
                </p>
                {puedeConfirmar && <label style={{ display: 'block', marginTop: 'var(--space-1)' }}>
                  <input
                    type="checkbox"
                    checked={forceConfirmDivisaMismatch}
                    onChange={(event) => setForceConfirmDivisaMismatch(event.target.checked)}
                  />
                  Confirmo que quiero importar este archivo en {currentLote.divisa_esperada ?? '?'} aunque la cuenta sea {currentLote.divisa_cuenta}.
                </label>}
              </div>
            )}

            {confirmResult && (
              <div className="import-result-box">
                <p>Procesadas: {confirmResult.filas_procesadas}</p>
                <p>Importadas: {confirmResult.filas_importadas}</p>
                <p>Duplicadas: {confirmResult.filas_duplicadas}</p>
                <p>Con error: {confirmResult.filas_con_error}</p>
                {confirmResult.advertencias.length > 0 && (
                  <p>{confirmResult.advertencias.join(' ')}</p>
                )}
              </div>
            )}

            {importAlreadyConfirmed && (
              <p className="import-muted">
                Esta importación ya fue confirmada.{puedeImportar ? ' Inicia una nueva para evitar duplicados.' : ''}
              </p>
            )}

            <div className="import-actions">
              {!importAlreadyConfirmed && puedeImportar && (
                <button type="button" className="button-secondary" onClick={() => setStep(1)}>Atrás</button>
              )}
              {!importAlreadyConfirmed && puedeConfirmar && (
                <button
                  type="button"
                  className="button-primary"
                  onClick={() => void confirmImport()}
                  disabled={submitting || selectedValidRowsCount === 0}
                >
                  {submitting ? 'Importando...' : 'Confirmar importación'}
                </button>
              )}
              {!importAlreadyConfirmed && currentLote && (puedeConfirmar || loteEsPropio) && (
                <button
                  type="button"
                  className="button-secondary"
                  disabled={submitting}
                  onClick={async () => {
                    if (await descartarLote(currentLote)) {
                      setActiveTab(loteEsPropio ? 'nueva' : 'pendientes');
                    }
                  }}
                >
                  Descartar
                </button>
              )}
              {puedeImportar ? (
                <button type="button" className="button-secondary" onClick={startNextImport}>Nueva importación</button>
              ) : (
                <button type="button" className="button-secondary" onClick={() => selectTab('pendientes')}>Volver a pendientes</button>
              )}
            </div>
          </>
        )}

        {step === 2 && !validacion && (
          <>
            <p className="import-muted">Primero valida los datos pegados.</p>
            <div className="import-actions">
              <button type="button" onClick={() => setStep(1)}>Volver</button>
            </div>
          </>
        )}
      </div>
      )}
      <ConfirmDialog {...confirmDialogProps} />
    </section>
  );
}
