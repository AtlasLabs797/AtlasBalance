using System.Diagnostics;
using System.Text.Json;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AtlasBalance.API.Middleware;

public static class IntegrationHttpContextItemKeys
{
    public const string CurrentIntegrationToken = "current_integration_token";
}

/// <summary>
/// V-02.06 (MED-29): expone la limpieza del rate-limit por token de la
/// ventana en memoria para que los endpoints administrativos (revocar,
/// rotar) invaliden los contadores del minuto actual y el anterior sin
/// tener que esperar al TTL de 2 minutos.
/// </summary>
public interface IIntegrationRateLimitCleaner
{
    void ClearRateLimitsForToken(Guid tokenId);
}

/// <summary>
/// V-02.06 (MED-29): implementacion que comparte <see cref="IMemoryCache"/>
/// con el middleware para invalidar los contadores de rate-limit asociados
/// al token revocado/rotado.
/// </summary>
public sealed class IntegrationRateLimitCleaner : IIntegrationRateLimitCleaner
{
    private readonly IMemoryCache _cache;
    private readonly IClock _clock;
    private readonly object _rateLimitLock = new();

    public IntegrationRateLimitCleaner(IMemoryCache cache, IClock clock)
    {
        _cache = cache;
        _clock = clock;
    }

    public void ClearRateLimitsForToken(Guid tokenId)
    {
        var now = _clock.UtcNow;
        var currentMinute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        var previousMinute = currentMinute.AddMinutes(-1);
        var currentKey = $"{tokenId:N}:{currentMinute:yyyyMMddHHmm}";
        var previousKey = $"{tokenId:N}:{previousMinute:yyyyMMddHHmm}";
        lock (_rateLimitLock)
        {
            _cache.Remove(currentKey);
            _cache.Remove(previousKey);
        }
    }
}

public sealed class IntegrationAuthMiddleware
{
    private const string RedactedMarker = "[REDACTED]";
    private const string IntegrationTokenPrefix = "sk_atlas_balance_";
    private const int DefaultInvalidAuthLimitPerMinute = 30;

    private static readonly HashSet<string> SensitiveQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token",
        "access_token",
        "refresh_token",
        "api_key",
        "apikey",
        "secret",
        "password",
        "passwd",
        "pwd",
        "authorization",
        "auth"
    };

    private static readonly string[] SensitiveQueryKeyFragments =
    [
        "token",
        "secret",
        "password",
        "passwd",
        "pwd",
        "apikey",
        "authorization",
        "auth",
        "bearer",
        "credential"
    ];

    private readonly RequestDelegate _next;
    private readonly IMemoryCache _cache;
    private readonly IClock _clock;
    private readonly ILogger<IntegrationAuthMiddleware>? _logger;
    private readonly object _rateLimitLock = new();
    private readonly object _invalidAuthRateLimitLock = new();
    private readonly object _rateLimitNotificationLock = new();
    private readonly int _invalidAuthLimitPerMinute;

    public IntegrationAuthMiddleware(
        RequestDelegate next,
        IMemoryCache cache,
        IClock clock,
        IConfiguration? configuration = null,
        ILogger<IntegrationAuthMiddleware>? logger = null)
    {
        _next = next;
        _cache = cache;
        _clock = clock;
        _logger = logger;
        _invalidAuthLimitPerMinute = Math.Max(
            1,
            configuration?.GetValue<int?>("IntegrationSecurity:InvalidAuthLimitPerMinute") ?? DefaultInvalidAuthLimitPerMinute);
    }

    public async Task InvokeAsync(HttpContext context, AppDbContext dbContext, IIntegrationTokenService integrationTokenService)
    {
        if (!context.Request.Path.StartsWithSegments("/api/integration/openclaw", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        var authHeader = context.Request.Headers.Authorization.ToString();
        var plainToken = ExtractBearerToken(authHeader);
        if (IsInvalidAuthRateLimited(context))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.Response.WriteAsJsonAsync(IntegrationApiResponses.Failure("RATE_LIMITED: Demasiados intentos con token invalido"));
            return;
        }

        var integrationToken = await integrationTokenService.ValidateActiveTokenAsync(plainToken, CancellationToken.None);
        if (integrationToken is null)
        {
            RecordInvalidAuthFailure(context);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(IntegrationApiResponses.Failure("UNAUTHORIZED: Token de integracion invalido o revocado"));
            return;
        }

        ClearInvalidAuthFailures(context);
        context.Items[IntegrationHttpContextItemKeys.CurrentIntegrationToken] = integrationToken;

        // S-22: el rate-limit se aplica ANTES del chequeo de scope. Con el orden
        // inverso, sondear rutas fuera de scope no consumia cuota y un token mal
        // configurado podia recorrer el prefijo /api/integration/openclaw sin
        // acercarse nunca al limite.
        var limit = await ResolveRateLimitAsync(dbContext, CancellationToken.None);
        if (!TryConsumeRateLimit(integrationToken.Id, limit))
        {
            await NotifyRateLimitOnceAsync(dbContext, integrationToken.Id, context, limit);
            await SaveIntegrationAuditSafeAsync(
                dbContext,
                integrationToken.Id,
                context,
                StatusCodes.Status429TooManyRequests,
                0,
                null,
                _clock.UtcNow);
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            // V-02.07: no revelar la cifra exacta del limite en la respuesta. El
            // valor real es configurable y queda en el log del servidor; anunciarlo
            // solo sirve para que un cliente abusivo ajuste su ritmo.
            await context.Response.WriteAsJsonAsync(IntegrationApiResponses.Failure("RATE_LIMITED: Demasiadas peticiones para este token. Reintenta mas tarde."));
            return;
        }

        if (!TokenAllowsEndpoint(integrationToken, context.Request.Path))
        {
            await SaveIntegrationAuditSafeAsync(
                dbContext,
                integrationToken.Id,
                context,
                StatusCodes.Status403Forbidden,
                0,
                null,
                _clock.UtcNow);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(IntegrationApiResponses.Failure("FORBIDDEN: El token no tiene scope para este endpoint"));
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        Exception? caught = null;

        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            caught = ex;
            throw;
        }
        finally
        {
            stopwatch.Stop();
            integrationToken.FechaUltimaUso = _clock.UtcNow;
            var remoteIp = context.Connection.RemoteIpAddress?.ToString();
            if (!string.IsNullOrWhiteSpace(remoteIp) &&
                !string.Equals(integrationToken.LastUsedIpAddress, remoteIp, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(integrationToken.LastUsedIpAddress))
                {
                    AddAdminNotification(
                        dbContext,
                        "integration_new_origin",
                        "Token Agent Harness usado desde un nuevo origen/IP.",
                        new
                        {
                            token_id = integrationToken.Id,
                            previous_ip = integrationToken.LastUsedIpAddress,
                            new_ip = remoteIp,
                            endpoint = context.Request.Path.Value
                        });
                }

                integrationToken.LastUsedIpAddress = remoteIp;
            }

            var statusCode = caught is null
                ? context.Response.StatusCode
                : StatusCodes.Status500InternalServerError;

            var parametros = context.Request.Query.Any()
                ? JsonSerializer.Serialize(context.Request.Query.ToDictionary(
                    x => x.Key,
                    x => RedactQueryValue(x.Key, x.Value.ToString())))
                : null;

            await SaveIntegrationAuditAsync(
                dbContext,
                integrationToken.Id,
                context,
                statusCode,
                (int)stopwatch.ElapsedMilliseconds,
                parametros,
                _clock.UtcNow);
        }
    }

    /// <summary>
    /// S-22: la auditoria de un rechazo (403/429) es best-effort. Si la BD falla,
    /// la respuesta tiene que seguir siendo 403/429 y no un 500 por no poder
    /// escribir el rastro.
    /// </summary>
    private async Task SaveIntegrationAuditSafeAsync(
        AppDbContext dbContext,
        Guid tokenId,
        HttpContext context,
        int statusCode,
        int elapsedMs,
        string? parametros,
        DateTime timestamp)
    {
        try
        {
            await SaveIntegrationAuditAsync(dbContext, tokenId, context, statusCode, elapsedMs, parametros, timestamp);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "No se pudo escribir la auditoria de integracion del token {TokenId}.", tokenId);
        }
    }

    /// <summary>
    /// S-22: notifica al admin UNA VEZ por token y ventana de rate-limit. Antes,
    /// cada peticion rechazada (429) creaba una fila en NOTIFICACIONES_ADMIN y
    /// un token abusivo inundaba el panel de notificaciones. La fila de auditoria
    /// se sigue escribiendo en cada rechazo (rastro append-only); lo que se
    /// limita es el aviso al administrador.
    /// </summary>
    private async Task NotifyRateLimitOnceAsync(AppDbContext dbContext, Guid tokenId, HttpContext context, int limit)
    {
        var key = BuildRateLimitNotificationKey(tokenId);
        lock (_rateLimitNotificationLock)
        {
            if (_cache.Get<bool>(key))
            {
                return;
            }

            _cache.Set(key, true, TimeSpan.FromMinutes(2));
        }

        try
        {
            AddAdminNotification(
                dbContext,
                "integration_rate_limit",
                "Token Agent Harness bloqueado por rate limit.",
                new { token_id = tokenId, endpoint = context.Request.Path.Value, limit });
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "No se pudo registrar la notificacion de rate limit del token {TokenId}.", tokenId);
            // Se descarta la notificacion pendiente: si se queda en el contexto,
            // el siguiente SaveChanges (el de la fila de auditoria) reintentaria
            // el INSERT y volveria a fallar.
            dbContext.NotificacionesAdmin.RemoveRange(
                dbContext.NotificacionesAdmin.Local.Where(x => x.Tipo == "integration_rate_limit"));
        }
    }

    private string BuildRateLimitNotificationKey(Guid tokenId)
    {
        var now = _clock.UtcNow;
        var currentMinute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        return $"integration_rate_limit_notified:{tokenId:N}:{currentMinute:yyyyMMddHHmm}";
    }

    private static async Task SaveIntegrationAuditAsync(
        AppDbContext dbContext,
        Guid tokenId,
        HttpContext context,
        int statusCode,
        int elapsedMs,
        string? parametros,
        DateTime timestamp)
    {
        dbContext.AuditoriaIntegraciones.Add(new AuditoriaIntegracion
        {
            Id = Guid.NewGuid(),
            TokenId = tokenId,
            Endpoint = context.Request.Path.Value ?? string.Empty,
            Metodo = context.Request.Method,
            Parametros = parametros,
            CodigoRespuesta = statusCode,
            Timestamp = timestamp,
            IpAddress = context.Connection.RemoteIpAddress,
            TiempoEjecucionMs = elapsedMs
        });

        await dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private static bool TokenAllowsEndpoint(IntegrationToken token, PathString path)
    {
        var scopes = ParseEndpointScopes(token.EndpointScopesJson);

        // SECURITY (C1): deny-by-default para tokens sin scopes asignados.
        // Un token recien creado o sin configuracion NO debe ser un wildcard.
        // Esto cierra el caso en el que una integracion comprometia podia
        // alcanzar cualquier endpoint /api/integration/openclaw/* sin
        // haberle concedido scopes explicitamente.
        if (scopes.Count == 0)
        {
            return false;
        }

        // Deny-by-default: si el path no resuelve a un segmento de endpoint conocido,
        // no hay forma de comprobar el scope del token, asi que se deniega en vez de
        // permitir. Esto cierra el hueco de una futura ruta bajo este prefijo cuyo
        // path ResolveEndpointScope no sepa parsear a un segmento no nulo.
        var endpoint = ResolveEndpointScope(path);
        return endpoint is not null && scopes.Contains(endpoint, StringComparer.OrdinalIgnoreCase);
    }

    private static string? ResolveEndpointScope(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        const string prefix = "/api/integration/openclaw/";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var tail = value[prefix.Length..].Trim('/');
        var firstSegment = tail.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(firstSegment))
        {
            return null;
        }

        var normalized = firstSegment.ToLowerInvariant();
        return normalized == "grafica-evolucion" ? "evolucion" : normalized;
    }

    private static IReadOnlyList<string> ParseEndpointScopes(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(rawJson) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static void AddAdminNotification(AppDbContext dbContext, string tipo, string mensaje, object details)
    {
        dbContext.NotificacionesAdmin.Add(new NotificacionAdmin
        {
            Id = Guid.NewGuid(),
            Tipo = tipo,
            Mensaje = mensaje,
            Fecha = DateTime.UtcNow,
            DetallesJson = JsonSerializer.Serialize(details)
        });
    }

    private static string? ExtractBearerToken(string authHeader)
    {
        if (string.IsNullOrWhiteSpace(authHeader))
        {
            return null;
        }

        const string prefix = "Bearer ";
        return authHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? authHeader[prefix.Length..].Trim()
            : null;
    }

    private static string RedactQueryValue(string key, string value)
    {
        return IsSensitiveQueryKey(key) || LooksSensitiveQueryValue(value)
            ? RedactedMarker
            : value;
    }

    private static bool IsSensitiveQueryKey(string key)
    {
        if (SensitiveQueryKeys.Contains(key))
        {
            return true;
        }

        var normalized = NormalizeQueryKey(key);
        return SensitiveQueryKeyFragments.Any(normalized.Contains);
    }

    private static string NormalizeQueryKey(string key)
    {
        return new string(key
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());
    }

    private static bool LooksSensitiveQueryValue(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith(IntegrationTokenPrefix, StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<int> ResolveRateLimitAsync(AppDbContext dbContext, CancellationToken cancellationToken)
    {
        const string cacheKey = "integration_rate_limit_per_minute";
        if (_cache.TryGetValue<int>(cacheKey, out var cached) && cached > 0)
        {
            return cached;
        }

        var limitRaw = await dbContext.Configuraciones
            .Where(x => x.Clave == "integration_rate_limit_per_minute")
            .Select(x => x.Valor)
            .FirstOrDefaultAsync(cancellationToken);

        var limit = int.TryParse(limitRaw, out var parsed) ? Math.Max(parsed, 1) : 100;
        _cache.Set(cacheKey, limit, TimeSpan.FromMinutes(5));
        return limit;
    }

    private bool TryConsumeRateLimit(Guid tokenId, int limit)
    {
        var now = _clock.UtcNow;
        var currentMinute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        var previousMinute = currentMinute.AddMinutes(-1);
        var currentKey = $"{tokenId:N}:{currentMinute:yyyyMMddHHmm}";
        var previousKey = $"{tokenId:N}:{previousMinute:yyyyMMddHHmm}";

        lock (_rateLimitLock)
        {
            var currentCount = _cache.Get<int>(currentKey);
            var previousCount = _cache.Get<int>(previousKey);
            var secondsIntoMinute = (now - currentMinute).TotalSeconds;
            var previousWeight = (60.0 - secondsIntoMinute) / 60.0;
            var estimate = currentCount + (int)Math.Ceiling(previousCount * previousWeight);

            if (estimate >= limit)
            {
                return false;
            }

            _cache.Set(currentKey, currentCount + 1, TimeSpan.FromMinutes(2));
            return true;
        }
    }

    private bool IsInvalidAuthRateLimited(HttpContext context)
    {
        var key = BuildInvalidAuthRateLimitKey(context);
        lock (_invalidAuthRateLimitLock)
        {
            return _cache.TryGetValue<int>(key, out var count) &&
                   count >= _invalidAuthLimitPerMinute;
        }
    }

    private void RecordInvalidAuthFailure(HttpContext context)
    {
        var key = BuildInvalidAuthRateLimitKey(context);
        lock (_invalidAuthRateLimitLock)
        {
            var count = _cache.Get<int>(key) + 1;
            _cache.Set(key, count, TimeSpan.FromMinutes(2));
        }
    }

    private void ClearInvalidAuthFailures(HttpContext context)
    {
        _cache.Remove(BuildInvalidAuthRateLimitKey(context));
    }

    private string BuildInvalidAuthRateLimitKey(HttpContext context)
    {
        var ipAddress = context.Connection.RemoteIpAddress?.ToString();
        var client = string.IsNullOrWhiteSpace(ipAddress) ? "unknown" : ipAddress;
        var now = _clock.UtcNow;
        var currentMinute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        return $"integration:invalid-auth:{client}:{currentMinute:yyyyMMddHHmm}";
    }
}
