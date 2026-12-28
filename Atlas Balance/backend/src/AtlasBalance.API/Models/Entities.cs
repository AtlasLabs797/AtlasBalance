namespace AtlasBalance.API.Models;

public interface ISoftDelete
{
    DateTime? DeletedAt { get; set; }
    Guid? DeletedById { get; set; }
}

public class Usuario : ISoftDelete
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string NombreCompleto { get; set; } = string.Empty;
    public RolUsuario Rol { get; set; }
    public bool Activo { get; set; } = true;
    public bool PrimerLogin { get; set; } = true;
    public bool PuedeUsarIa { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? FechaUltimaLogin { get; set; }
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime? PasswordChangedAt { get; set; }
    public int FailedLoginAttempts { get; set; }
    public DateTime? LockedUntil { get; set; }
    public bool MfaEnabled { get; set; }
    public string? MfaSecret { get; set; }
    public DateTime? MfaEnabledAt { get; set; }
    public long? MfaLastAcceptedStep { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class UsuarioEmail
{
    public Guid Id { get; set; }
    public Guid UsuarioId { get; set; }
    public string Email { get; set; } = string.Empty;
    public bool EsPrincipal { get; set; }
}

public class RefreshToken
{
    public Guid Id { get; set; }
    public Guid UsuarioId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public string SecurityStamp { get; set; } = string.Empty;
    public DateTime ExpiraEn { get; set; }
    public DateTime CreadoEn { get; set; } = DateTime.UtcNow;
    public DateTime? MfaVerifiedAt { get; set; }
    public DateTime? RevocadoEn { get; set; }
    public string? ReemplazadoPor { get; set; }
    public System.Net.IPAddress? IpAddress { get; set; }

    // V-02.07: identificador de la sesion de login. Se genera en el login y se
    // COPIA en cada rotacion del refresh token, asi que sigue siendo el mismo
    // durante toda la sesion aunque el access token caduque cada hora. Viaja al
    // JWT como claim `sid` y de ahi a AUDITORIAS.session_id.
    public string? SessionId { get; set; }

    // S-13: ancla de la sesion. Se fija al abrir la sesion y se hereda en cada
    // rotacion del refresh token, para que la vida maxima de la sesion no se
    // reinicie eternamente al rotar el token. Los tokens previos a esta columna
    // la tienen a null y no caducan por edad.
    public DateTime? SesionIniEn { get; set; }

    public Usuario? Usuario { get; set; }
}

public class MfaTrustedDevice : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid UsuarioId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public string SecurityStamp { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public string? UserAgentSummary { get; set; }
    public string? IpAddressSummary { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
    public Usuario? Usuario { get; set; }
}

public class Pais : ISoftDelete
{
    public Guid Id { get; set; }
    public string Nombre { get; set; } = string.Empty;
    public string? CodigoIso2 { get; set; }
    public bool Activo { get; set; } = true;
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? FechaModificacion { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class Titular : ISoftDelete
{
    public Guid Id { get; set; }
    public string Nombre { get; set; } = string.Empty;
    public TipoTitular Tipo { get; set; }
    // V-02-07: fuera de la superficie de API por minimizacion de datos. Sin uso funcional; pendiente decidir su borrado definitivo.
    public string? Identificacion { get; set; }
    // V-02-07: fuera de la superficie de API por minimizacion de datos. Sin uso funcional; pendiente decidir su borrado definitivo.
    public string? ContactoEmail { get; set; }
    // V-02-07: fuera de la superficie de API por minimizacion de datos. Sin uso funcional; pendiente decidir su borrado definitivo.
    public string? ContactoTelefono { get; set; }
    public string? Notas { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class Cuenta : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid TitularId { get; set; }
    public Titular? Titular { get; set; }
    public string Nombre { get; set; } = string.Empty;
    public string? NumeroCuenta { get; set; }
    public string? Iban { get; set; }
    public string? BancoNombre { get; set; }
    public string Divisa { get; set; } = "EUR";
    public Guid? FormatoId { get; set; }
    public Guid? PaisId { get; set; }
    public Pais? Pais { get; set; }
    public TipoCuenta TipoCuenta { get; set; } = TipoCuenta.NORMAL;
    public bool EsEfectivo { get; set; }
    public bool Activa { get; set; } = true;
    public string? Notas { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class PlazoFijo : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid CuentaId { get; set; }
    public Cuenta? Cuenta { get; set; }
    public Guid? CuentaReferenciaId { get; set; }
    public Cuenta? CuentaReferencia { get; set; }
    public DateOnly FechaInicio { get; set; }
    public DateOnly FechaVencimiento { get; set; }
    public decimal? InteresPrevisto { get; set; }
    public bool Renovable { get; set; }
    public EstadoPlazoFijo Estado { get; set; } = EstadoPlazoFijo.ACTIVO;
    public DateOnly? FechaUltimaNotificacion { get; set; }
    public DateOnly? FechaRenovacion { get; set; }
    public string? Notas { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? FechaModificacion { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class FormatoImportacion : ISoftDelete
{
    public Guid Id { get; set; }
    public string Nombre { get; set; } = string.Empty;
    public string? BancoNombre { get; set; }
    public string? Divisa { get; set; }
    public string MapeoJson { get; set; } = "{}";
    public Guid? UsuarioCreadorId { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public bool Activo { get; set; } = true;
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class Extracto : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid CuentaId { get; set; }
    public DateOnly Fecha { get; set; }
    public string? Concepto { get; set; }
    public string? Comentarios { get; set; }
    public decimal Monto { get; set; }
    public decimal Saldo { get; set; }
    public int FilaNumero { get; set; }
    public string? ImportacionFingerprint { get; set; }
    public string? ImportacionLoteHash { get; set; }
    public Guid? ImportacionLoteId { get; set; }
    public int? ImportacionFilaOrigen { get; set; }
    public DateTime? FechaImportacion { get; set; }
    public bool Checked { get; set; }
    public DateTime? CheckedAt { get; set; }
    public Guid? CheckedById { get; set; }
    public bool Flagged { get; set; }
    public string? FlaggedNota { get; set; }
    public DateTime? FlaggedAt { get; set; }
    public Guid? FlaggedById { get; set; }
    public Guid? UsuarioCreacionId { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public Guid? UsuarioModificacionId { get; set; }
    public DateTime? FechaModificacion { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class ImportacionLote
{
    public Guid Id { get; set; }
    public Guid CuentaId { get; set; }
    public Guid UsuarioCreadorId { get; set; }
    public string TipoOrigen { get; set; } = "PEGADO";
    public string? NombreArchivo { get; set; }
    public long TamanioBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string Separador { get; set; } = string.Empty;
    public string MapeoJson { get; set; } = "{}";
    public string ResumenJson { get; set; } = "{}";
    public string ContenidoOriginal { get; set; } = string.Empty;
    public string LoteHash { get; set; } = string.Empty;
    public string? IdempotencyKey { get; set; }
    public string? ConfirmacionIdempotencyKey { get; set; }
    public string? ConfirmacionResponseJson { get; set; }
    public string Estado { get; set; } = "validado";
    public int FilasTotal { get; set; }
    public int FilasValidas { get; set; }
    public int FilasError { get; set; }
    public int FilasAdvertencia { get; set; }
    public bool AdvertenciasAceptadas { get; set; }
    public string? Notas { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? FechaConfirmacion { get; set; }
    public Guid? ConfirmadoPorId { get; set; }
    public DateTime? FechaReversion { get; set; }
    public Guid? RevertidoPorId { get; set; }
}

public class ImportacionLoteFila : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid LoteId { get; set; }
    public int Indice { get; set; }
    public bool Valida { get; set; }
    public bool SeleccionadaDefault { get; set; }
    public string Estado { get; set; } = "validada";
    public string DatosJson { get; set; } = "{}";
    public string ErroresJson { get; set; } = "[]";
    public string AdvertenciasJson { get; set; } = "[]";
    public string? Fingerprint { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class ExtractoColumnaExtra : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid ExtractoId { get; set; }
    public string NombreColumna { get; set; } = string.Empty;
    public string? Valor { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class ExtractoDesglose : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid ExtractoId { get; set; }
    public int Orden { get; set; }
    public string TerceroNombre { get; set; } = string.Empty;
    public decimal Importe { get; set; }
    public string? Notas { get; set; }
    public Guid? UsuarioCreacionId { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public Guid? UsuarioModificacionId { get; set; }
    public DateTime? FechaModificacion { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class RevisionExtractoEstado : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid ExtractoId { get; set; }
    // V-02.08: extracto positivo (bonificacion) emparejado como devolucion de
    // una comision. Null = sin devolucion asociada.
    public Guid? ExtractoDevolucionId { get; set; }
    public string Tipo { get; set; } = string.Empty;
    public string Estado { get; set; } = string.Empty;
    public DateTime FechaModificacion { get; set; } = DateTime.UtcNow;
    public Guid? UsuarioModificacionId { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class PermisoUsuario
{
    public Guid Id { get; set; }
    public Guid UsuarioId { get; set; }
    public Guid? CuentaId { get; set; }
    public Guid? TitularId { get; set; }
    public Guid? PaisId { get; set; }
    public bool PuedeVerCuentas { get; set; }
    public bool PuedeAgregarLineas { get; set; }
    public bool PuedeEditarLineas { get; set; }
    public bool PuedeEliminarLineas { get; set; }
    public bool PuedeImportar { get; set; }
    public bool PuedeVerDashboard { get; set; }
    public bool PuedeRevisarLineas { get; set; }
    public bool PuedeAprobarImportaciones { get; set; }
    public bool PuedeConciliar { get; set; }
    public bool PuedeCerrarConciliacion { get; set; }
}

public class PreferenciaUsuarioCuenta
{
    public Guid Id { get; set; }
    public Guid UsuarioId { get; set; }
    public Guid? PaisId { get; set; }
    public Guid? TitularId { get; set; }
    public Guid? CuentaId { get; set; }
    public string? ColumnasVisibles { get; set; }
    public string? OrdenColumnas { get; set; }
    public string? ColumnasEditables { get; set; }
    // S-2: whitelist que fija el ADMIN. Es una restriccion, no una preferencia:
    // el usuario solo puede estrechar su propia vista, nunca ampliarla.
    // Se separa de ColumnasVisibles (que es la preferencia del usuario) para
    // que el PUT del usuario no pueda pisar la regla del administrador.
    public string? ColumnasVisiblesAdmin { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class AlertaSaldo
{
    public Guid Id { get; set; }
    public Guid? CuentaId { get; set; }
    public TipoTitular? TipoTitular { get; set; }
    public decimal SaldoMinimo { get; set; }
    public bool Activa { get; set; } = true;
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? FechaUltimaAlerta { get; set; }
}

public class AlertaDestinatario
{
    public Guid Id { get; set; }
    public Guid AlertaId { get; set; }
    public Guid UsuarioId { get; set; }
}

public class Auditoria
{
    public Guid Id { get; set; }

    // V-02.07: bigserial generado por Postgres. Es lo que permite detectar
    // borrados en una tabla append-only: un hueco en la secuencia significa
    // que alguien elimino filas. No se usa como PK para no romper las FKs ni
    // el resto del codigo que ya indexa por Id.
    public long Secuencia { get; set; }

    public Guid? UsuarioId { get; set; }
    public string TipoAccion { get; set; } = string.Empty;
    public string? EntidadTipo { get; set; }
    public Guid? EntidadId { get; set; }
    public string? CeldaReferencia { get; set; }
    public string? ColumnaNombre { get; set; }
    public string? ValorAnterior { get; set; }
    public string? ValorNuevo { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public System.Net.IPAddress? IpAddress { get; set; }

    // V-02.07: el User-Agent ya llegaba a AuthService en el login y se
    // descartaba. Se resume (ver AuditRequestContext) para no guardar la
    // cadena entera, que es larga y no aporta nada de valor forense extra.
    public string? UserAgent { get; set; }

    // V-02.07: identificador de sesion de login, estable entre rotaciones del
    // access token (ver RefreshToken.SessionId). Permite agrupar toda la
    // actividad de una sesion sin exponer ningun token.
    public string? SessionId { get; set; }

    // V-02.07: UI | API | JOB | SISTEMA (ver AuditOrigenes). Distingue si la
    // accion entro por el navegador (JWT en cookie + CSRF) o directamente por
    // la API de integracion (bearer token).
    public string Origen { get; set; } = AtlasBalance.API.Constants.AuditOrigenes.Desconocido;

    // V-02.07: HMAC-SHA256 del contenido de la fila (ver AuditSigner). Detecta
    // modificacion o insercion de filas por quien tenga acceso a la BD pero no
    // a la clave de firma.
    public string? Firma { get; set; }

    public string? DetallesJson { get; set; }
}

// V-02.06 (MED-22): ISoftDelete explicito para alinear con las demas
// entidades que persisten uso/contadores historicos. Aplica el filtro
// global del AppDbContext (DeletedAt IS NULL) y permite conservar el
// mes cerrado cuando un usuario se desactiva/borra.
public class IaUsoUsuario : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid UsuarioId { get; set; }
    public Usuario? Usuario { get; set; }
    public string MonthKey { get; set; } = string.Empty;
    public int Requests { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal CosteEstimadoEur { get; set; }
    public DateTime FechaUltimoUsoUtc { get; set; }
    public DateTime FechaModificacion { get; set; } = DateTime.UtcNow;
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class IntegrationToken : ISoftDelete
{
    public Guid Id { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public string Nombre { get; set; } = string.Empty;
    public string? Descripcion { get; set; }
    public string Tipo { get; set; } = "openclaw";
    public EstadoTokenIntegracion Estado { get; set; } = EstadoTokenIntegracion.Activo;
    public bool PermisoLectura { get; set; } = true;
    public bool PermisoEscritura { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? FechaExpiracion { get; set; }
    public DateTime? FechaUltimaUso { get; set; }
    public DateTime? FechaRevocacion { get; set; }
    public Guid? RotatedFromTokenId { get; set; }
    public string EndpointScopesJson { get; set; } = "[]";
    public string? LastUsedIpAddress { get; set; }
    // V-03.04: si es false, la integracion recibe los nombres reales de titulares y cuentas.
    public bool AnonimizarNombres { get; set; } = true;
    public Guid UsuarioCreadorId { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

// V-03.04: credencial de un proveedor de IA. Sin soft delete a proposito: borrar
// una conexion tiene que destruir sus secretos, no esconderlos.
public class IaConexion
{
    public Guid Id { get; set; }
    public string Nombre { get; set; } = string.Empty;
    public string Proveedor { get; set; } = string.Empty;
    // Solo para el proveedor PERSONALIZADO; el resto usa la URL del catalogo.
    public string? BaseUrl { get; set; }
    // Clave API o access token OAuth, siempre protegido con ISecretProtector.
    public string CredencialProtegida { get; set; } = string.Empty;
    public string? RefreshTokenProtegido { get; set; }
    public string? IdTokenProtegido { get; set; }
    public DateTime? TokenExpiraEn { get; set; }
    public string? OauthClientId { get; set; }
    public string? OauthSub { get; set; }
    public string? CuentaEmail { get; set; }
    public EstadoIaConexion Estado { get; set; } = EstadoIaConexion.Conectada;
    public string? UltimoError { get; set; }
    // Como mucho hay una activa, y la usa toda la aplicacion.
    public bool Activa { get; set; }
    // Modelo que traia la configuracion anterior a V-03.04. El chat lo propone
    // hasta que el usuario elige otro; las conexiones nuevas no tienen.
    public string? Modelo { get; set; }
    public string ModelosJson { get; set; } = "[]";
    public DateTime? ModelosActualizadosEn { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? FechaModificacion { get; set; }
    public Guid? CreadoPorId { get; set; }
}

public enum EstadoIaConexion
{
    Conectada,
    RequiereReautenticacion,
    Error
}

public class IntegrationPermission
{
    public Guid Id { get; set; }
    public Guid TokenId { get; set; }
    public Guid? TitularId { get; set; }
    public Guid? CuentaId { get; set; }
    public Guid? PaisId { get; set; }
    public string AccesoTipo { get; set; } = "lectura";
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
}

public class AuditoriaIntegracion
{
    public Guid Id { get; set; }
    public Guid TokenId { get; set; }
    public string Endpoint { get; set; } = string.Empty;
    public string Metodo { get; set; } = string.Empty;
    public string? Parametros { get; set; }
    public int? CodigoRespuesta { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public System.Net.IPAddress? IpAddress { get; set; }
    public int? TiempoEjecucionMs { get; set; }
}

public class TipoCambio
{
    public Guid Id { get; set; }
    public string DivisaOrigen { get; set; } = string.Empty;
    public string DivisaDestino { get; set; } = string.Empty;
    public decimal Tasa { get; set; }
    public DateTime FechaActualizacion { get; set; } = DateTime.UtcNow;
    public FuenteTipoCambio Fuente { get; set; }
}

public class MovimientoEsperado : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid CuentaId { get; set; }
    public DateOnly FechaEsperada { get; set; }
    public decimal Monto { get; set; }
    public string Divisa { get; set; } = string.Empty;
    public string? Referencia { get; set; }
    public string? Concepto { get; set; }
    public string Estado { get; set; } = "pendiente";
    public string Origen { get; set; } = "manual";
    public Guid? UsuarioCreacionId { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public Guid? UsuarioModificacionId { get; set; }
    public DateTime? FechaModificacion { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class Conciliacion : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid CuentaId { get; set; }
    public Guid MovimientoEsperadoId { get; set; }
    public Guid? ExtractoId { get; set; }
    public string Estado { get; set; } = "sugerida";
    public int Score { get; set; }
    public string Regla { get; set; } = "deterministica-v1";
    public int DiferenciaDias { get; set; }
    public string? ReferenciaNormalizada { get; set; }
    public string? ConceptoNormalizado { get; set; }
    public Guid? UsuarioSugerenciaId { get; set; }
    public DateTime FechaSugerencia { get; set; } = DateTime.UtcNow;
    public Guid? UsuarioConfirmacionId { get; set; }
    public DateTime? FechaConfirmacion { get; set; }
    public Guid? UsuarioResolucionId { get; set; }
    public DateTime? FechaResolucion { get; set; }
    public string? Observacion { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? FechaModificacion { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class DivisaActiva
{
    public string Codigo { get; set; } = string.Empty;
    public string? Nombre { get; set; }
    public string? Simbolo { get; set; }
    public bool Activa { get; set; } = true;
    public bool EsBase { get; set; }
}

public class Configuracion
{
    public string Clave { get; set; } = string.Empty;
    public string Valor { get; set; } = string.Empty;
    public string? Tipo { get; set; }
    public string? Descripcion { get; set; }
    public DateTime? FechaModificacion { get; set; }
    public Guid? UsuarioModificacionId { get; set; }
    public bool EsSecreto { get; set; }
}

public class Backup : ISoftDelete
{
    public Guid Id { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public string RutaArchivo { get; set; } = string.Empty;
    public long? TamanioBytes { get; set; }
    public EstadoProceso Estado { get; set; }
    public TipoProceso Tipo { get; set; }
    public Guid? IniciadoPorId { get; set; }
    public string? Notas { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class BackupOperation : ISoftDelete
{
    public Guid Id { get; set; }
    public string Tipo { get; set; } = string.Empty;
    public string Estado { get; set; } = "PENDING";
    public Guid? UsuarioId { get; set; }
    public Guid? BackupId { get; set; }
    public string? Parametro { get; set; }
    public string? ResultadoJson { get; set; }
    public string? Error { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? FechaInicio { get; set; }
    public DateTime? FechaFin { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class BackupCloudConnection : ISoftDelete
{
    public Guid Id { get; set; }
    public string Provider { get; set; } = "GOOGLE_DRIVE";
    public string Estado { get; set; } = "CONNECTED";
    public string? AccountEmail { get; set; }
    public string Scope { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime ConnectedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastValidatedAt { get; set; }
    public string? LastError { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class BackupCloudCopy : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid BackupId { get; set; }
    public Backup? Backup { get; set; }
    public Guid? ConnectionId { get; set; }
    public BackupCloudConnection? Connection { get; set; }
    public string Provider { get; set; } = "GOOGLE_DRIVE";
    public string Estado { get; set; } = "PENDING";
    public string? RemoteFileId { get; set; }
    public string? RemoteFileName { get; set; }
    public long? RemoteSizeBytes { get; set; }
    public string? ChecksumSha256 { get; set; }
    public DateTime FechaCreacion { get; set; } = DateTime.UtcNow;
    public DateTime? UploadedAt { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class Exportacion : ISoftDelete
{
    public Guid Id { get; set; }
    public Guid CuentaId { get; set; }
    public DateTime FechaExportacion { get; set; } = DateTime.UtcNow;
    public string? RutaArchivo { get; set; }
    public long? TamanioBytes { get; set; }
    public EstadoProceso Estado { get; set; }
    public TipoProceso Tipo { get; set; }
    public Guid? IniciadoPorId { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedById { get; set; }
}

public class NotificacionAdmin
{
    public Guid Id { get; set; }
    public string? Tipo { get; set; }
    public string? Mensaje { get; set; }
    public bool Leida { get; set; }
    public DateTime Fecha { get; set; } = DateTime.UtcNow;
    public string? DetallesJson { get; set; }
}
