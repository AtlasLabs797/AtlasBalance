// Mirror of DB schema + API response types

type RolUsuario = 'ADMIN' | 'GERENTE' | 'EMPLEADO';
export type TipoTitular = 'EMPRESA' | 'AUTONOMO' | 'PARTICULAR';
export type TipoCuenta = 'NORMAL' | 'EFECTIVO' | 'PLAZO_FIJO';
type EstadoPlazoFijo = 'ACTIVO' | 'PROXIMO_VENCER' | 'VENCIDO' | 'RENOVADO' | 'CANCELADO';
type FuenteTipoCambio = 'API' | 'MANUAL';
type EstadoBackup = 'PENDING' | 'SUCCESS' | 'FAILED';
type TipoBackup = 'AUTO' | 'MANUAL';
export type BackupFrequency = 'HOURLY' | 'DAILY' | 'WEEKLY' | 'MONTHLY';
export type BackupDestination = 'LOCAL' | 'LOCAL_Y_GOOGLE_DRIVE';

export interface Usuario {
  id: string;
  email: string;
  nombre_completo: string;
  rol: RolUsuario;
  activo: boolean;
  primer_login: boolean;
  puede_usar_ia: boolean;
  mfa_enabled: boolean;
  mfa_required: boolean;
  fecha_creacion: string;
  fecha_ultima_login: string | null;
}

export interface Titular {
  id: string;
  nombre: string;
  tipo: TipoTitular;
  notas: string | null;
  fecha_creacion: string;
}

export interface Cuenta {
  id: string;
  titular_id: string;
  titular?: Titular;
  nombre: string;
  numero_cuenta: string | null;
  iban: string | null;
  banco_nombre: string | null;
  divisa: string;
  formato_id: string | null;
  pais_id: string | null;
  pais_nombre: string | null;
  es_efectivo: boolean;
  tipo_cuenta: TipoCuenta;
  titular_tipo?: TipoTitular;
  plazo_fijo?: PlazoFijo | null;
  activa: boolean;
  notas: string | null;
  fecha_creacion: string;
  // Computed fields from API
  saldo_actual?: number;
  ingresos_mes?: number;
  egresos_mes?: number;
}

interface PlazoFijo {
  id: string;
  cuenta_id: string;
  cuenta_referencia_id: string | null;
  cuenta_referencia_nombre: string | null;
  fecha_inicio: string;
  fecha_vencimiento: string;
  interes_previsto: number | null;
  renovable: boolean;
  estado: EstadoPlazoFijo;
  fecha_ultima_notificacion: string | null;
  fecha_renovacion: string | null;
  notas: string | null;
}

export interface Extracto {
  id: string;
  cuenta_id: string;
  fecha: string;
  concepto: string | null;
  comentarios: string | null;
  monto: number;
  saldo: number;
  fila_numero: number;
  checked: boolean;
  checked_at: string | null;
  checked_by_id: string | null;
  flagged: boolean;
  flagged_nota: string | null;
  flagged_at: string | null;
  flagged_by_id: string | null;
  columnas_extra?: Record<string, string>;
  desglose_count?: number;
  desglose_total?: number;
  desglose_estado?: DesgloseEstado;
  fecha_creacion: string;
  fecha_modificacion?: string | null;
  deleted_at?: string | null;
  cuenta_nombre?: string;
  banco_nombre?: string | null;
  titular_id?: string;
  titular_nombre?: string;
  pais_id?: string | null;
  divisa?: string;
}

// Payload de edicion de una celda de extracto (lo usan ExtractosPage y
// CuentaDetailPage).
export interface UpdateExtractoPayload {
  fecha?: string;
  concepto?: string;
  comentarios?: string;
  monto?: number;
  saldo?: number;
  columnas_extra?: Record<string, string>;
}

type DesgloseEstado = 'sin_desglose' | 'cuadrado' | 'descuadrado';

interface ExtractoDesglose {
  id: string;
  extracto_id: string;
  orden: number;
  tercero_nombre: string;
  importe: number;
  notas: string | null;
  fecha_creacion: string;
  fecha_modificacion: string | null;
}

export interface ExtractoDesgloseResumen {
  extracto_id: string;
  extracto_monto: number;
  count: number;
  total: number;
  diferencia: number;
  estado: DesgloseEstado;
  version: string;
  lineas: ExtractoDesglose[];
}

export interface CuentaResumenKpi {
  cuenta_id: string;
  cuenta_nombre: string;
  iban: string | null;
  banco_nombre: string | null;
  divisa: string;
  pais_id: string | null;
  pais_nombre: string | null;
  titular_id: string;
  titular_nombre: string;
  es_efectivo: boolean;
  tipo_cuenta: TipoCuenta;
  plazo_fijo: PlazoFijo | null;
  notas: string | null;
  saldo_actual: number;
  ingresos_mes: number;
  egresos_mes: number;
  ultima_actualizacion: string | null;
}

export interface TitularConCuentas {
  titular_id: string;
  titular_nombre: string;
  cuentas: CuentaResumenKpi[];
}

export interface AuditCellEntry {
  id: string;
  tipo_accion: string;
  celda_referencia: string | null;
  columna_nombre: string | null;
  valor_anterior?: string | null;
  valor_nuevo?: string | null;
  timestamp: string;
  usuario_id: string | null;
}

type TipoMontoImportacion = 'una_columna' | 'dos_columnas' | 'tres_columnas';

export interface PermisoUsuario {
  id: string;
  usuario_id: string;
  cuenta_id: string | null;
  titular_id: string | null;
  pais_id: string | null;
  puede_ver_cuentas: boolean;
  puede_agregar_lineas: boolean;
  puede_editar_lineas: boolean;
  puede_eliminar_lineas: boolean;
  puede_importar: boolean;
  puede_ver_dashboard: boolean;
  puede_revisar_lineas: boolean;
  puede_aprobar_importaciones: boolean;
  puede_conciliar: boolean;
  puede_cerrar_conciliacion: boolean;
  columnas_visibles: string[] | null;
  columnas_editables: string[] | null;
}

export interface Auditoria {
  id: string;
  usuario_id: string | null;
  tipo_accion: string;
  entidad_tipo: string | null;
  entidad_id: string | null;
  celda_referencia: string | null;
  columna_nombre: string | null;
  valor_anterior?: string | null;
  valor_nuevo?: string | null;
  timestamp: string;
  ip_address: string | null;
  detalles_json: Record<string, unknown> | null;
}

export interface AuditoriaListItem {
  id: string;
  timestamp: string;
  usuario_id: string | null;
  usuario_nombre: string | null;
  tipo_accion: string;
  entidad_tipo: string | null;
  entidad_id: string | null;
  cuenta_id: string | null;
  cuenta_nombre: string | null;
  titular_id: string | null;
  titular_nombre: string | null;
  celda_referencia: string | null;
  columna_nombre: string | null;
  valor_anterior?: string | null;
  valor_nuevo?: string | null;
  ip_address: string | null;
  detalles_json: string | null;
}

interface AuditoriaFiltroUsuario {
  id: string;
  nombre: string;
}

interface AuditoriaFiltroCuenta {
  id: string;
  nombre: string;
  titular_id: string;
  titular_nombre: string;
}

export interface AuditoriaFiltros {
  usuarios: AuditoriaFiltroUsuario[];
  cuentas: AuditoriaFiltroCuenta[];
  tipos_accion: string[];
}

export interface DivisaActiva {
  codigo: string;
  nombre: string | null;
  simbolo: string | null;
  activa: boolean;
  es_base: boolean;
}

export interface TipoCambio {
  id: string;
  divisa_origen: string;
  divisa_destino: string;
  tasa: number;
  fecha_actualizacion: string;
  fuente: FuenteTipoCambio;
}

export interface Pais {
  id: string;
  nombre: string;
  codigo_iso2: string | null;
  activo: boolean;
  fecha_creacion: string;
  fecha_modificacion: string | null;
  deleted_at: string | null;
}

export interface ConfiguracionSistema {
  smtp: {
    host: string;
    port: number;
    user: string;
    password: string;
    from: string;
  };
  general: {
    app_base_url: string;
    app_update_check_url: string;
    app_update_auto_enabled: boolean;
    app_update_auto_hour_utc: number;
    app_update_auto_last_checked_utc: string;
    app_update_auto_last_started_utc: string;
    app_update_auto_last_result: string;
    mfa_remember_device_enabled: boolean;
    mfa_remember_device_days: number;
    require_mfa_for_non_admin_users: boolean;
    backup_path: string;
    export_path: string;
  };
  exchange: {
    api_key: string;
    api_key_configurada: boolean;
  };
  dashboard: {
    color_ingresos: string;
    color_egresos: string;
    color_saldo: string;
  };
  revision: {
    comisiones_importe_minimo: number;
    saldo_bajo_cooldown_horas: number;
  };
  ia: {
    habilitada: boolean;
    usuario_puede_usar: boolean;
    configurada: boolean;
    mensaje_estado: string;
    // P2 V-03.01: opt-in explicito del admin para permitir modelos gratuitos de
    // OpenRouter, que no garantizan retencion cero de datos financieros.
    permite_retencion_datos: boolean;
    requests_por_minuto: number;
    requests_por_hora: number;
    requests_por_dia: number;
    requests_globales_por_dia: number;
    presupuesto_mensual_eur: number;
    presupuesto_mensual_usuario_eur: number;
    presupuesto_total_eur: number;
    coste_mes_estimado_eur: number;
    coste_mes_usuario_estimado_eur: number;
    coste_total_estimado_eur: number;
    requests_mes_usuario: number;
    tokens_entrada_mes_usuario: number;
    tokens_salida_mes_usuario: number;
    porcentaje_aviso_presupuesto: number;
    input_cost_per_million_tokens_eur: number;
    output_cost_per_million_tokens_eur: number;
    max_input_tokens: number;
    max_output_tokens: number;
    max_context_rows: number;
  };
}

export type RevisionEstadoComision = 'PENDIENTE' | 'DEVUELTA' | 'DESCARTADA';
export type RevisionEstadoSeguro = 'PENDIENTE' | 'CORRECTO' | 'DESCARTADA';

export interface RevisionComisionItem {
  extracto_id: string;
  cuenta_id: string;
  titular_id: string;
  pais_id: string | null;
  titular: string;
  cuenta: string;
  fecha: string;
  monto: number;
  concepto: string;
  estado_devolucion: RevisionEstadoComision;
  devolucion_extracto_id: string | null;
  devolucion_fecha: string | null;
  divisa: string;
}

export interface VerificarDevolucionResponse {
  encontrada: boolean;
  message: string;
  devolucion_extracto_id: string | null;
  devolucion_fecha: string | null;
}

export interface RevisionSeguroItem {
  extracto_id: string;
  cuenta_id: string;
  titular_id: string;
  pais_id: string | null;
  titular: string;
  cuenta: string;
  fecha: string;
  importe: number;
  concepto: string;
  estado: RevisionEstadoSeguro;
  divisa: string;
}

// V-03.04: la configuracion de IA es general para toda la aplicacion (como
// mucho una conexion activa). El modelo y el esfuerzo se eligen en la caja del
// chat, entre todos los modelos detectados de la conexion activa.
export interface IaConfigModelo {
  id: string;
  nombre: string;
  niveles_pensamiento: string[];
  nivel_predeterminado?: string | null;
  gratuito: boolean;
}

export interface IaConfig {
  // V-03.04: el proveedor y el modelo salen de la conexion activa. Cadena
  // vacia si no hay ninguna.
  provider: string;
  // Modelo inicial heredado de la conexion activa (cadena vacia si no hay).
  model: string;
  // Nombre de la conexion activa y si usa un plan de ChatGPT.
  conexion_nombre?: string;
  usa_plan_chatgpt: boolean;
  habilitada: boolean;
  usuario_puede_usar: boolean;
  configurada: boolean;
  mensaje_estado: string;
  // P2 V-03.01: opt-in explicito del admin para permitir modelos gratuitos de
  // OpenRouter, que no garantizan retencion cero de datos financieros.
  permite_retencion_datos: boolean;
  // Modelos detectados de la conexion activa (lista vacia si no hay).
  modelos: IaConfigModelo[];
  requests_por_minuto?: number;
  requests_por_hora?: number;
  requests_por_dia?: number;
  requests_globales_por_dia?: number;
  presupuesto_mensual_eur?: number;
  presupuesto_mensual_usuario_eur: number;
  presupuesto_total_eur?: number;
  coste_mes_estimado_eur?: number;
  coste_mes_usuario_estimado_eur: number;
  coste_total_estimado_eur?: number;
  requests_mes_usuario: number;
  tokens_entrada_mes_usuario: number;
  tokens_salida_mes_usuario: number;
  porcentaje_aviso_presupuesto?: number;
  input_cost_per_million_tokens_eur?: number;
  output_cost_per_million_tokens_eur?: number;
  max_input_tokens?: number;
  max_output_tokens?: number;
  max_context_rows?: number;
}

export interface IaChatResponse {
  respuesta: string;
  provider: string;
  model: string;
  movimientos_analizados: number;
  tokens_entrada_estimados: number;
  tokens_salida_estimados: number;
  coste_estimado_eur: number;
  aviso_presupuesto: boolean;
  aviso: string | null;
  origen: 'local' | 'proveedor';
  opciones_aclaracion: { etiqueta: string; valor: string }[] | null;
  // V-02.09 (Fase UI): modo de pensamiento aplicado por el backend (puede
  // diferir del que pidio el usuario si el provider no lo soporta).
  thinking_mode_aplicado?: string | null;
}

// V-03.04: conexiones de IA. La credencial nunca viaja al frontend.
export type IaConexionEstado = 'conectada' | 'requiere_reautenticacion' | 'error';
export type IaOrigenNiveles = 'proveedor' | 'referencia' | 'desconocido';

export interface IaConexionModelo {
  id: string;
  nombre: string | null;
  context_length?: number | null;
  niveles_pensamiento: string[];
  nivel_predeterminado?: string | null;
  origen_niveles: IaOrigenNiveles | string;
}

export interface IaConexion {
  id: string;
  nombre: string;
  proveedor: string;
  proveedor_nombre: string;
  tipo_autenticacion: 'api_key' | 'oauth';
  base_url?: string | null;
  estado: IaConexionEstado;
  ultimo_error?: string | null;
  cuenta_email?: string | null;
  // V-03.04: no hay conexiones personales ni modelo por conexion: la conexion
  // activa es unica para toda la aplicacion y el modelo se elige en el chat.
  activa: boolean;
  modelos: IaConexionModelo[];
  modelos_actualizados_en?: string | null;
  fecha_creacion: string;
}

export interface IaProveedor {
  id: string;
  nombre: string;
  tipo_autenticacion: 'api_key' | 'oauth';
  requiere_url: boolean;
}

export interface IaConexionesResponse {
  conexiones: IaConexion[];
  proveedores: IaProveedor[];
}

export interface IaChatGptInicioResponse {
  url: string;
  expira_en: string;
}

export interface BackupItem {
  id: string;
  fecha_creacion: string;
  ruta_archivo: string;
  tamanio_bytes: number | null;
  estado: EstadoBackup;
  tipo: TipoBackup;
  iniciado_por_id: string | null;
  iniciado_por_nombre: string | null;
  notas: string | null;
  destino: BackupDestination | string;
  cloud_provider: string | null;
  cloud_estado: string | null;
  cloud_uploaded_at: string | null;
  cloud_file_id: string | null;
  cloud_file_name: string | null;
  cloud_error_message: string | null;
}

interface GoogleDriveBackupConfig {
  client_id: string;
  client_secret_configured: boolean;
  connected: boolean;
  account_email: string | null;
  folder_id: string | null;
  last_validated_at: string | null;
  last_error: string | null;
  encryption_key_configured: boolean;
}

export interface BackupConfig {
  auto_enabled: boolean;
  frequency: BackupFrequency | string;
  time_utc: string;
  day_of_week: number;
  day_of_month: number;
  interval_hours: number;
  destination: BackupDestination | string;
  last_started_utc: string;
  last_result: string;
  google_drive: GoogleDriveBackupConfig;
}

export interface SaveBackupConfigRequest {
  auto_enabled: boolean;
  frequency: BackupFrequency | string;
  time_utc: string;
  day_of_week: number;
  day_of_month: number;
  interval_hours: number;
  destination: BackupDestination | string;
  google_drive_client_id: string;
  google_drive_client_secret: string;
  google_drive_folder_id: string;
}

export interface GoogleDriveLinkStart {
  session_id: string;
  user_code: string;
  verification_url: string;
  expires_at: string;
  interval_seconds: number;
}

export interface GoogleDriveLinkStatus {
  estado: 'PENDING' | 'CONNECTED' | 'FAILED' | 'EXPIRED' | string;
  message: string | null;
  account_email: string | null;
  poll_after_seconds: number;
}

export interface GoogleDriveBackupFile {
  file_id: string;
  name: string;
  size_bytes: number | null;
  created_time: string | null;
}

export interface ExportacionItem {
  id: string;
  cuenta_id: string;
  cuenta_nombre: string;
  titular_nombre: string;
  fecha_exportacion: string;
  ruta_archivo: string | null;
  tamanio_bytes: number | null;
  estado: EstadoBackup;
  tipo: TipoBackup;
  iniciado_por_id: string | null;
  iniciado_por_nombre: string | null;
}

export interface WatchdogState {
  estado: 'IDLE' | 'RUNNING' | 'SUCCESS' | 'FAILED' | string;
  operacion: string | null;
  mensaje: string | null;
  updated_at: string | null;
}

export interface VersionDisponibleResponse {
  version_actual: string;
  version_disponible: string | null;
  actualizacion_disponible: boolean;
  instalable: boolean;
  bloqueos: string[];
  asset_zip_nombre: string | null;
  asset_zip_detectado: boolean;
  firma_detectada: boolean;
  digest_presente: boolean;
  clave_publica_configurada: boolean;
  watchdog_disponible: boolean;
  mensaje: string | null;
}

interface IntegrationPermissionItem {
  id: string;
  titular_id: string | null;
  cuenta_id: string | null;
  pais_id: string | null;
  acceso_tipo: string;
}

export interface IntegrationTokenListItem {
  id: string;
  nombre: string;
  descripcion: string | null;
  tipo: string;
  estado: string;
  permiso_lectura: boolean;
  permiso_escritura: boolean;
  fecha_creacion: string;
  fecha_expiracion: string | null;
  fecha_ultima_uso: string | null;
  fecha_revocacion: string | null;
  rotated_from_token_id: string | null;
  scopes: string[];
  // V-03.04: true = el agente ve seudonimos; false = nombres reales de
  // titulares y cuentas. El IBAN y el numero de cuenta no se envian nunca.
  anonimizar_nombres: boolean;
  last_used_ip_address: string | null;
  usuario_creador_id: string;
  deleted_at: string | null;
}

interface IntegrationTokenDetail {
  token: IntegrationTokenListItem;
  permisos: IntegrationPermissionItem[];
}

export interface CreateIntegrationTokenResponse {
  token: IntegrationTokenDetail;
  token_plano: string;
  advertencias: string[];
}

export interface IntegrationTokenMetrics {
  total_requests: number;
  porcentaje_exito: number;
  tiempo_promedio_ms: number;
}

export interface IntegrationAuditItem {
  id: string;
  token_id: string;
  token_nombre: string | null;
  endpoint: string;
  metodo: string;
  codigo_respuesta: number | null;
  timestamp: string;
  tiempo_ejecucion_ms: number | null;
  ip_address: string | null;
}

export interface PaginatedResponse<T> {
  data: T[];
  total: number;
  page: number;
  page_size: number;
  total_pages: number;
  columnas_disponibles?: string[] | null;
}

export interface LoginResponse {
  csrf_token: string;
  usuario?: Usuario;
  permisos?: PermisoUsuario[];
  mfa_required?: boolean;
  mfa_setup_required?: boolean;
  mfa_challenge_id?: string;
  mfa_secret?: string | null;
  mfa_otp_auth_uri?: string | null;
  mfa_remember_device_allowed?: boolean;
  mfa_remember_device_days?: number;
}

export interface DashboardConcentracionBanco {
  banco_nombre: string;
  saldo_convertido: number;
  porcentaje: number;
}

export interface DashboardPrincipal {
  divisa_principal: string;
  saldos_por_divisa: Record<string, number>;
  total_convertido: number;
  divisas_sin_tipo_cambio: string[];
  ingresos_mes: number;
  egresos_mes: number;
  plazos_fijos: DashboardPlazosFijosResumen;
  saldos_por_titular: DashboardSaldoTitular[];
  saldos_por_cuenta: DashboardSaldoCuenta[];
  saldos_por_pais: DashboardSaldoPais[];
  concentracion_bancos: DashboardConcentracionBanco[];
  chart_colors: DashboardChartColors;
}

interface DashboardPlazosFijosResumen {
  monto_total_convertido: number;
  intereses_previstos_convertidos: number;
  dias_hasta_proximo_vencimiento: number | null;
  proximo_vencimiento: string | null;
  total_cuentas: number;
}

export interface DashboardTitular {
  titular_id: string;
  titular_nombre: string;
  divisa_principal: string;
  saldos_por_divisa: Record<string, number>;
  ingresos_mes: number;
  egresos_mes: number;
  total_convertido: number;
  divisas_sin_tipo_cambio: string[];
  saldos_por_cuenta: DashboardSaldoCuenta[];
  saldos_por_pais: DashboardSaldoPais[];
  chart_colors: DashboardChartColors;
}

export interface DashboardPuntoEvolucion {
  fecha: string;
  ingresos: number;
  egresos: number;
  neto: number;
  saldo: number;
}

export type PeriodoDashboard = '1m' | '3m' | '6m' | '9m' | '12m' | '18m' | '24m';

export interface DashboardEvolucion {
  periodo: PeriodoDashboard;
  granularidad: 'diaria' | 'semanal';
  divisa_principal: string;
  saldo_inicio_periodo: number;
  disponible_inicio_periodo: number;
  inmovilizado_inicio_periodo: number;
  ingresos_anterior: number;
  egresos_anterior: number;
  puntos: DashboardPuntoEvolucion[];
  // Divisas que el backend deja fuera del total convertido por no tener tipo
  // de cambio. Opcional: el servidor puede no enviarlo.
  divisas_sin_tipo_cambio?: string[];
}

export interface DashboardChartColors {
  ingresos: string;
  egresos: string;
  saldo: string;
}

export interface DashboardSaldoTitular {
  titular_id: string;
  titular_nombre: string;
  tipo_titular: TipoTitular;
  saldos_por_divisa: Record<string, number>;
  total_convertido: number;
  saldo_inmovilizado_convertido: number;
  saldo_disponible_convertido: number;
}

interface DashboardSaldoCuenta {
  cuenta_id: string;
  cuenta_nombre: string;
  titular_id: string;
  titular_nombre: string;
  pais_id: string | null;
  pais_nombre: string | null;
  banco_nombre?: string | null;
  divisa: string;
  es_efectivo: boolean;
  tipo_cuenta: TipoCuenta;
  saldo_actual: number;
  saldo_convertido: number;
}

interface DashboardSaldoPais {
  pais_id: string | null;
  pais_nombre: string;
  saldos_por_divisa: Record<string, number>;
  total_convertido: number;
  total_cuentas: number;
}

export interface DashboardSaldoDivisa {
  divisa: string;
  saldo: number;
  saldo_convertido: number;
  saldo_disponible: number;
  saldo_inmovilizado: number;
  saldo_total: number;
  saldo_total_convertido: number;
}

export interface DashboardSaldosDivisa {
  divisa_principal: string;
  divisas: DashboardSaldoDivisa[];
  total_convertido: number;
  divisas_sin_tipo_cambio: string[];
}

export interface ImportValidationResult {
  filas_ok: number;
  filas_error: number;
  separador_detectado: string;
  // Avisos del fichero entero (por ejemplo, el orden de las filas pegadas).
  advertencias: string[];
  // Indices de las filas que ya estan en la cuenta y se omitiran al importar.
  indices_duplicados: number[];
  filas: ImportRowResult[];
  errores: {
    fila_indice: number;
    mensajes: string[];
  }[];
}

interface ImportRowResult {
  indice: number;
  valida: boolean;
  datos: Record<string, string | null>;
  errores: string[];
  advertencias: string[];
}

interface ImportMapExtraColumn {
  nombre: string;
  indice: number;
}

export interface ImportMapColumns {
  tipo_monto?: TipoMontoImportacion;
  fecha: number;
  concepto: number;
  monto?: number | null;
  ingreso?: number | null;
  egreso?: number | null;
  saldo: number;
  columnas_extra: ImportMapExtraColumn[];
}

export interface ImportCuentaContexto {
  id: string;
  nombre: string;
  titular_nombre: string;
  divisa: string;
  pais_id: string | null;
  es_efectivo: boolean;
  tipo_cuenta: TipoCuenta;
  formato_id: string | null;
  formato_predefinido: ImportMapColumns | null;
  puede_importar: boolean;
  puede_aprobar_importaciones: boolean;
}

export interface ImportContextoResponse {
  cuentas: ImportCuentaContexto[];
}

export interface ImportConfirmResult {
  filas_procesadas: number;
  filas_importadas: number;
  filas_duplicadas: number;
  filas_con_error: number;
  errores: {
    fila_indice: number;
    mensajes: string[];
  }[];
  advertencias: string[];
}

export interface ImportacionLote {
  id: string;
  cuenta_id: string;
  cuenta_nombre: string | null;
  usuario_creador_id: string;
  tipo_origen: 'PEGADO' | 'ARCHIVO' | string;
  nombre_archivo: string | null;
  tamanio_bytes: number;
  sha256: string;
  separador: string;
  lote_hash: string;
  estado: string;
  filas_total: number;
  filas_validas: number;
  filas_error: number;
  filas_advertencia: number;
  advertencias_aceptadas: boolean;
  fecha_creacion: string;
  fecha_confirmacion: string | null;
  confirmado_por_id: string | null;
  fecha_reversion: string | null;
  revertido_por_id: string | null;
  // V-02.06 (HIGH-1, bloqueante): el backend devuelve estos campos cuando
  // el lote fue creado con una `divisa_esperada` distinta de la divisa
  // de la cuenta. El frontend debe mostrar una aceptacion explicita antes
  // de poder confirmar el lote.
  divisa_mismatch: boolean;
  divisa_cuenta: string;
  divisa_esperada: string | null;
}

export interface ImportacionLoteDetalle {
  lote: ImportacionLote;
  mapeo: ImportMapColumns;
  validacion: ImportValidationResult;
}

export interface MovimientoEsperado {
  id: string;
  cuenta_id: string;
  cuenta_nombre: string | null;
  fecha_esperada: string;
  monto: number;
  divisa: string;
  referencia: string | null;
  concepto: string | null;
  estado: string;
  origen: string;
  usuario_creacion_id: string | null;
  fecha_creacion: string;
}

interface ExtractoConciliacion {
  id: string;
  fecha: string;
  concepto: string | null;
  monto: number;
  saldo: number;
  fila_numero: number;
}

export interface Conciliacion {
  id: string;
  cuenta_id: string;
  cuenta_nombre: string | null;
  movimiento_esperado_id: string;
  extracto_id: string | null;
  estado: string;
  score: number;
  regla: string;
  diferencia_dias: number;
  referencia_normalizada: string | null;
  concepto_normalizado: string | null;
  observacion: string | null;
  fecha_creacion: string;
  fecha_confirmacion: string | null;
  fecha_resolucion: string | null;
  movimiento_esperado: MovimientoEsperado | null;
  extracto: ExtractoConciliacion | null;
}

export interface ImportPlazoFijoMovimientoResult {
  extracto_id: string;
  fila_numero: number;
  monto: number;
  saldo_anterior: number;
  saldo_actual: number;
}

// V-03.02 (LOTE 6, seccion 8.1): dispositivo MFA de confianza. El backend lo
// serializa en snake_case (AuthDtos.TrustedMfaDeviceResponse).
export interface TrustedMfaDevice {
  id: string;
  created_at: string;
  expires_at: string;
  last_used_at: string | null;
  revoked_at: string | null;
  user_agent_summary: string | null;
  ip_address_summary: string | null;
  current: boolean;
}
