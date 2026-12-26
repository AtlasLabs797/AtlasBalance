using System.Security.Claims;
using System.Text.Json;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AtlasBalance.API.Data;

/// <summary>
/// Captura INSERT/UPDATE/DELETE en entidades financieras criticas y los registra
/// en AUDITORIAS dentro de la MISMA transaccion que el SaveChanges del caller.
/// Si el SaveChanges falla, las auditorias se descartan automaticamente con EF Core.
///
/// Cobertura: solo entidades criticas para no inflar AUDITORIAS con ruido. Eventos
/// de seguridad sin cambio de entidad (login, logout, etc.) siguen yendo por
/// IAuditService.LogAsync.
/// </summary>
public sealed class AuditSaveChangesInterceptor : SaveChangesInterceptor
{
    private const int MaxDetallesBytes = 32 * 1024;
    private static readonly HashSet<Type> EntidadesAuditables = new()
    {
        typeof(Usuario),
        typeof(UsuarioEmail),
        typeof(RefreshToken),
        typeof(MfaTrustedDevice),
        typeof(Pais),
        typeof(Titular),
        typeof(Cuenta),
        typeof(PlazoFijo),
        typeof(FormatoImportacion),
        typeof(Extracto),
        typeof(ExtractoColumnaExtra),
        typeof(ExtractoDesglose),
        typeof(RevisionExtractoEstado),
        typeof(PermisoUsuario),
        typeof(PreferenciaUsuarioCuenta),
        typeof(AlertaSaldo),
        typeof(AlertaDestinatario),
        typeof(IaUsoUsuario),
        typeof(IntegrationToken),
        typeof(IntegrationPermission),
        typeof(MovimientoEsperado),
        typeof(Conciliacion),
        typeof(Configuracion),
        typeof(Backup),
        typeof(BackupCloudConnection),
        typeof(BackupCloudCopy),
        typeof(Exportacion),
        typeof(TipoCambio),
        typeof(DivisaActiva),
    };

    private static readonly HashSet<string> ColumnasSecretas = new(StringComparer.OrdinalIgnoreCase)
    {
        "PasswordHash", "MfaSecret", "TokenHash", "RefreshToken", "EndpointScopesJson"
    };

    // V-02.06 (PR F1): claves de Configuracion que SIEMPRE deben excluirse
    // del detalle de auditoria, aunque el caller haya guardado el valor en
    // claro o no haya marcado EsSecreto. Mantener sincronizado con la lista
    // de secretos de Program.ProtectExistingConfigurationSecrets.
    private static readonly HashSet<string> ClavesConfigSecretas = new(StringComparer.OrdinalIgnoreCase)
    {
        "smtp_password",
        "exchange_rate_api_key",
        "openrouter_api_key",
        "openai_api_key",
        "minimax_api_key",
        "google_drive_oauth_client_secret",
        "backup_cloud_encryption_key",
        "github_update_token",
        "jwt_signing_key",
        "rls_context_secret",
        "watchdog_shared_secret"
    };

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<AuditSaveChangesInterceptor> _logger;
    private readonly IAuditSigner _auditSigner;
    private readonly AsyncLocal<Guid?> _usuarioIdOverride;
    private readonly AsyncLocal<string?> _ipOverride;

    public AuditSaveChangesInterceptor(
        IHttpContextAccessor httpContextAccessor,
        ILogger<AuditSaveChangesInterceptor> logger,
        IAuditSigner auditSigner)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
        _auditSigner = auditSigner;
        _usuarioIdOverride = new AsyncLocal<Guid?>();
        _ipOverride = new AsyncLocal<string?>();
    }

    /// <summary>
    /// Permite al caller fijar el usuario/IP para la operacion actual. Lo usan
    /// los procesos sin HttpContext (jobs, seeds) cuando quieren atribuir la
    /// accion. Si no se fija, se toma del HttpContext.User en cada SaveChanges.
    /// </summary>
    public void SetContextoAuditoria(Guid? usuarioId, string? ipAddress)
    {
        _usuarioIdOverride.Value = usuarioId;
        _ipOverride.Value = ipAddress;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        CapturarCambios(eventData);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        CapturarCambios(eventData);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        // EF Core hace rollback automatico; las auditorias capturadas se descartan
        // con la transaccion. Nada que limpiar aqui.
        base.SaveChangesFailed(eventData);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    private void CapturarCambios(DbContextEventData eventData)
    {
        if (eventData.Context is not AppDbContext dbContext)
        {
            return;
        }

        // V-02.06 (PR F1): UsuarioId se deriva de la identidad de la peticion
        // cuando no hay override explicito. Antes, este interceptor no leia
        // claims y siempre escribia UsuarioId = null, lo que dejaba la
        // auditoria automatica sin atribucion cuando SetContextoAuditoria no
        // era llamado.
        var httpContext = _httpContextAccessor.HttpContext;

        // Las rutas anonimas de autenticacion ya registran eventos de seguridad
        // explicitos mediante AuditService, que inserta sin RETURNING para no
        // exigir la policy SELECT de AUDITORIAS. Si tambien generasemos aqui la
        // auditoria automatica, EF agruparia un INSERT ... RETURNING en el mismo
        // SaveChanges de USUARIOS/REFRESH_TOKENS y PostgreSQL lo rechazaria por
        // RLS antes de completar el login o la verificacion MFA.
        if (AuditService.IsUnauthenticatedAuthFlow(httpContext))
        {
            return;
        }

        Guid? usuarioId = _usuarioIdOverride.Value;
        if (usuarioId is null && httpContext?.User?.Identity?.IsAuthenticated == true)
        {
            var raw = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
                      ?? httpContext.User.FindFirstValue("sub");
            if (Guid.TryParse(raw, out var parsed))
            {
                usuarioId = parsed;
            }
        }

        string? ip = _ipOverride.Value ?? httpContext?.Connection.RemoteIpAddress?.ToString();
        // V-02.07: mismo truncado a microsegundos que AuditService. Postgres
        // guarda timestamptz con esa resolucion y la firma HMAC cubre el campo,
        // asi que firmar los 100 ns de DateTime.UtcNow invalidaria la firma en
        // cuanto la fila se releyese.
        var timestamp = AuditSigner.TruncarAMicrosegundos(DateTime.UtcNow);
        var contexto = AuditRequestContext.Resolver(httpContext);

        var entries = dbContext.ChangeTracker.Entries()
            .Where(e => EntidadesAuditables.Contains(e.Entity.GetType()))
            .Where(e => e.State == EntityState.Added || e.State == EntityState.Modified || e.State == EntityState.Deleted)
            .Where(e => !EsSoloUsoDeTokenIntegracion(e))
            .ToList();

        if (entries.Count == 0)
        {
            return;
        }

        foreach (var entry in entries)
        {
            try
            {
                var auditoria = ConstruirAuditoria(entry, usuarioId, ip, timestamp, contexto);
                if (auditoria is null)
                {
                    continue;
                }
                dbContext.Auditorias.Add(auditoria);
            }
            catch (Exception ex)
            {
                // El interceptor NO debe romper el SaveChanges del negocio. Si falla la
                // construccion de la auditoria, logueamos y seguimos.
                _logger.LogWarning(ex, "No se pudo construir auditoria para {Entity} {State}", entry.Entity.GetType().Name, entry.State);
            }
        }
    }

    // Cada peticion de integracion actualiza la fecha y la IP de ultimo uso del token.
    // Ese uso ya queda en AUDITORIA_INTEGRACIONES, y en contexto de integracion la RLS
    // de AUDITORIAS rechaza el INSERT (42501), lo que tumbaba la peticion entera.
    internal static bool EsSoloUsoDeTokenIntegracion(EntityEntry entry) =>
        entry.Entity is IntegrationToken &&
        entry.State == EntityState.Modified &&
        entry.Properties.Where(p => p.IsModified).All(p =>
            p.Metadata.Name is nameof(IntegrationToken.FechaUltimaUso) or nameof(IntegrationToken.LastUsedIpAddress));

    private Auditoria? ConstruirAuditoria(EntityEntry entry, Guid? usuarioId, string? ip, DateTime timestamp, AuditRequestInfo contexto)
    {
        var tipoAccion = entry.State switch
        {
            EntityState.Added => "INSERT",
            EntityState.Modified => "UPDATE",
            EntityState.Deleted => "DELETE",
            _ => null
        };

        if (tipoAccion is null)
        {
            return null;
        }

        var entityName = entry.Entity.GetType().Name;
        var entidadId = TryGetId(entry);

        var redactConfigValor = ShouldRedactConfiguracionValor(entry.OriginalValues) ||
                                ShouldRedactConfiguracionValor(entry.CurrentValues);
        var maskCuentaPii = entry.Entity is Cuenta;
        var oldValues = entry.State == EntityState.Added ? null : CapturarValores(entry.OriginalValues, redactConfigValor, maskCuentaPii);
        var newValues = entry.State == EntityState.Deleted ? null : CapturarValores(entry.CurrentValues, redactConfigValor, maskCuentaPii);

        // El IBAN va enmascarado en el detalle; si cambia se deja una marca para
        // no perder el hecho del cambio sin revelar el valor.
        if (maskCuentaPii && entry.State == EntityState.Modified && newValues is not null &&
            !string.Equals(entry.OriginalValues[nameof(Cuenta.Iban)] as string, entry.CurrentValues[nameof(Cuenta.Iban)] as string, StringComparison.Ordinal))
        {
            newValues["IbanCambiado"] = true;
        }

        var detalles = new
        {
            entity = entityName,
            state = tipoAccion,
            old = oldValues,
            @new = newValues
        };

        var detallesJson = Truncar(JsonSerializer.Serialize(detalles));

        var auditoria = new Auditoria
        {
            Id = Guid.NewGuid(),
            UsuarioId = usuarioId,
            TipoAccion = $"entity_{tipoAccion.ToLowerInvariant()}_{entityName}",
            EntidadTipo = entityName,
            EntidadId = entidadId,
            Timestamp = timestamp,
            IpAddress = ParseIp(ip),
            UserAgent = contexto.UserAgent,
            SessionId = contexto.SessionId,
            Origen = contexto.Origen,
            DetallesJson = detallesJson
        };

        auditoria.Firma = _auditSigner.Firmar(auditoria);
        return auditoria;
    }

    private static Guid? TryGetId(EntityEntry entry)
    {
        // Las PK son Guid (salvo lookup tables como CONFIGURACION/DIVISAS_ACTIVAS).
        var idProp = entry.Properties.FirstOrDefault(p => p.Metadata.IsPrimaryKey());
        if (idProp is null)
        {
            return null;
        }
        return idProp.CurrentValue is Guid g ? g : null;
    }

    private static Dictionary<string, object?> CapturarValores(PropertyValues values, bool redactConfigValor, bool maskCuentaPii = false)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var name in values.Properties.Select(p => p.Name))
        {
            if (maskCuentaPii && (name == nameof(Cuenta.Iban) || name == nameof(Cuenta.NumeroCuenta)))
            {
                var masked = name == nameof(Cuenta.Iban)
                    ? PiiMasking.MaskIban(values[name] as string)
                    : PiiMasking.MaskNumeroCuenta(values[name] as string);
                if (!string.IsNullOrEmpty(masked))
                {
                    dict[name] = masked;
                }
                continue;
            }
            if (ColumnasSecretas.Contains(name))
            {
                dict[name] = "[REDACTED]";
                continue;
            }
            // V-02.06 (PR F1): Configuracion.Valor debe ocultarse cuando la fila
            // es secreta o su Clave esta clasificada como sensible. Antes, el
            // interceptor serializaba el valor real en DetallesJson de
            // AUDITORIAS, dejando secretos originales/cifrados en la tabla de
            // auditoria. Tambien redacta Clave para no filtrar el nombre del
            // secreto (util en claro cuando Clave no es politica).
            if (redactConfigValor && name.Equals("Valor", StringComparison.OrdinalIgnoreCase))
            {
                dict[name] = "[REDACTED]";
                continue;
            }
            var v = values[name];
            if (v is null)
            {
                continue;
            }
            if (v is DateTime dt && dt.Kind == DateTimeKind.Unspecified)
            {
                continue;
            }
            if (v is string s && string.IsNullOrEmpty(s))
            {
                continue;
            }
            if (v is DateOnly || v is TimeOnly || v is Guid || v is int || v is long || v is decimal || v is double || v is bool || v is Enum)
            {
                dict[name] = v;
                continue;
            }
            // Para strings no vacios y otros tipos serializables
            dict[name] = v;
        }
        return dict;
    }

    private static bool ShouldRedactConfiguracionValor(PropertyValues values)
    {
        if (!values.Properties.Any(p => p.Name.Equals("Valor", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (values.Properties.Any(p => p.Name.Equals("EsSecreto", StringComparison.OrdinalIgnoreCase)))
        {
            var esSecreto = values["EsSecreto"];
            if (esSecreto is bool b && b)
            {
                return true;
            }
        }

        if (values.Properties.Any(p => p.Name.Equals("Clave", StringComparison.OrdinalIgnoreCase)))
        {
            var clave = values["Clave"] as string;
            if (!string.IsNullOrEmpty(clave) && ClavesConfigSecretas.Contains(clave))
            {
                return true;
            }
        }

        return false;
    }

    private static string Truncar(string s)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(s) <= MaxDetallesBytes)
        {
            return s;
        }
        return s[..Math.Min(s.Length, MaxDetallesBytes - 64)] + $"... [+{MaxDetallesBytes} bytes truncados]";
    }

    private static System.Net.IPAddress? ParseIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            return null;
        }
        return System.Net.IPAddress.TryParse(ip, out var parsed) ? parsed : null;
    }
}
