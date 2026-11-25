using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Logging;

namespace AtlasBalance.API.Services;

public interface IWatchdogClientService
{
    Task<bool> SolicitarRestauracionAsync(string backupPath, Guid? solicitadoPorId, CancellationToken cancellationToken);
    Task<bool> SolicitarRestauracionAsync(string backupPath, Guid? solicitadoPorId, Guid operationId, CancellationToken cancellationToken) =>
        SolicitarRestauracionAsync(backupPath, solicitadoPorId, cancellationToken);
    Task<bool> SolicitarActualizacionAsync(string? sourcePath, string? targetPath, string? packageZipPath, CancellationToken cancellationToken);
    /// <summary>Como <see cref="SolicitarActualizacionAsync"/> pero con el motivo del rechazo (codigo + mensaje) cuando el Watchdog lo informa.</summary>
    async Task<WatchdogUpdateResult> SolicitarActualizacionDetalleAsync(string? sourcePath, string? targetPath, string? packageZipPath, CancellationToken cancellationToken)
    {
        var accepted = await SolicitarActualizacionAsync(sourcePath, targetPath, packageZipPath, cancellationToken);
        return accepted ? WatchdogUpdateResult.Ok : WatchdogUpdateResult.Rejected(null, null);
    }
    Task<WatchdogStateResponse> GetEstadoAsync(CancellationToken cancellationToken);
    Task<bool> EstaDisponibleAsync(CancellationToken cancellationToken);
    /// <summary>Preparacion para actualizar segun el Watchdog. Null si no responde o es una version antigua sin ese bloque (desconocido, no fallo).</summary>
    Task<WatchdogUpdateReadiness?> GetUpdateReadinessAsync(CancellationToken cancellationToken) =>
        Task.FromResult<WatchdogUpdateReadiness?>(null);
}

public sealed record WatchdogUpdateResult(bool Accepted, string? Code, string? Message)
{
    public static WatchdogUpdateResult Ok { get; } = new(true, null, null);

    public static WatchdogUpdateResult Rejected(string? code, string? message) => new(false, code, message);
}

/// <summary>Bloque <c>update_readiness</c> de GET /watchdog/estado. Los booleanos son nullable: ausente significa desconocido.</summary>
public sealed class WatchdogUpdateReadiness
{
    [System.Text.Json.Serialization.JsonPropertyName("ready")]
    public bool? Ready { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("signing_key_configured")]
    public bool? SigningKeyConfigured { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("signing_key_valid")]
    public bool? SigningKeyValid { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("signing_key_fingerprint")]
    public string? SigningKeyFingerprint { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("use_external_package_updater")]
    public bool? UseExternalPackageUpdater { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("problems")]
    public List<string>? Problems { get; set; }
}

public static class WatchdogUpdateMessages
{
    private const int MaxWatchdogMessageLength = 300;

    /// <summary>Mensaje para el admin segun el codigo del Watchdog; null si no hay nada util (Watchdog antiguo).</summary>
    public static string? Describe(string? code, string? watchdogMessage)
    {
        switch (code)
        {
            case "operation_in_progress":
                return "El Watchdog ya tiene una operacion en ejecucion. Espera a que termine e intentalo de nuevo.";
            case "signing_key_missing":
                return "El Watchdog no tiene configurada la clave publica de firma (UpdateSecurity:ReleaseSigningPublicKeyPem). Configurala en el appsettings del Watchdog y reinicia su servicio.";
            case "signing_key_invalid":
                return "La clave publica de firma del Watchdog (UpdateSecurity:ReleaseSigningPublicKeyPem) no es una clave RSA valida.";
            case "updater_mode_incompatible":
                return "La configuracion del actualizador del Watchdog no es compatible con esta instalacion (WatchdogSettings:UseExternalPackageUpdater).";
        }

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(watchdogMessage))
        {
            return null;
        }

        var text = watchdogMessage.Trim().Replace('\r', ' ').Replace('\n', ' ');
        if (text.Length > MaxWatchdogMessageLength)
        {
            text = text[..MaxWatchdogMessageLength];
        }

        return "El Watchdog rechazo la actualizacion: " + text;
    }

    public static (string? Code, string? Message) ParseErrorBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            string? Read(string name) =>
                doc.RootElement.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

            return (Read("code"), Read("error"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}

public sealed class WatchdogClientService : IWatchdogClientService
{
    private static readonly JsonSerializerOptions StateJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<WatchdogClientService> _logger;

    public WatchdogClientService(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<WatchdogClientService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public Task<bool> SolicitarRestauracionAsync(string backupPath, Guid? solicitadoPorId, CancellationToken cancellationToken) =>
        SolicitarRestauracionAsync(backupPath, solicitadoPorId, Guid.Empty, cancellationToken);

    public async Task<bool> SolicitarRestauracionAsync(string backupPath, Guid? solicitadoPorId, Guid operationId, CancellationToken cancellationToken)
    {
        var secret = _configuration["WatchdogSettings:SharedSecret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException("WatchdogSettings:SharedSecret no configurado");
        }

        var http = _httpClientFactory.CreateClient("watchdog-client");
        EnsureLocalWatchdogBaseAddress(http.BaseAddress);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/watchdog/restaurar-backup");
        request.Headers.Add("X-Watchdog-Secret", secret);
        request.Content = JsonContent.Create(new
        {
            backupPath,
            solicitadoPorId,
            operationId
        });

        var response = await http.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        _logger.LogWarning("Watchdog restore request failed with status code {StatusCode}", (int)response.StatusCode);
        return false;
    }

    public async Task<bool> SolicitarActualizacionAsync(string? sourcePath, string? targetPath, string? packageZipPath, CancellationToken cancellationToken) =>
        (await SolicitarActualizacionDetalleAsync(sourcePath, targetPath, packageZipPath, cancellationToken)).Accepted;

    public async Task<WatchdogUpdateResult> SolicitarActualizacionDetalleAsync(string? sourcePath, string? targetPath, string? packageZipPath, CancellationToken cancellationToken)
    {
        var secret = _configuration["WatchdogSettings:SharedSecret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException("WatchdogSettings:SharedSecret no configurado");
        }

        var http = _httpClientFactory.CreateClient("watchdog-client");
        EnsureLocalWatchdogBaseAddress(http.BaseAddress);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/watchdog/actualizar-app");
        request.Headers.Add("X-Watchdog-Secret", secret);
        request.Content = JsonContent.Create(new
        {
            sourcePath,
            targetPath,
            packageZipPath
        });

        var response = await http.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return WatchdogUpdateResult.Ok;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogWarning("Watchdog update request failed with status code {StatusCode}: {BodySafe}", (int)response.StatusCode, LogScrubber.Scrub(body));
        var (code, watchdogMessage) = WatchdogUpdateMessages.ParseErrorBody(body);
        return WatchdogUpdateResult.Rejected(code, WatchdogUpdateMessages.Describe(code, watchdogMessage));
    }

    public async Task<WatchdogUpdateReadiness?> GetUpdateReadinessAsync(CancellationToken cancellationToken)
    {
        var secret = _configuration["WatchdogSettings:SharedSecret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var http = _httpClientFactory.CreateClient("watchdog-client");
            EnsureLocalWatchdogBaseAddress(http.BaseAddress);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/watchdog/estado");
            request.Headers.Add("X-Watchdog-Secret", secret);
            using var response = await http.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("update_readiness", out var block) ||
                block.ValueKind != JsonValueKind.Object)
            {
                return null; // Watchdog antiguo: desconocido, no es un fallo.
            }

            return block.Deserialize<WatchdogUpdateReadiness>(StateJsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "No se pudo consultar la preparacion de actualizacion del Watchdog");
            return null;
        }
    }

    public async Task<WatchdogStateResponse> GetEstadoAsync(CancellationToken cancellationToken)
    {
        var stateFilePath = ResolveSafeStateFilePath();
        try
        {
            if (File.Exists(stateFilePath))
            {
                var json = await File.ReadAllTextAsync(stateFilePath, cancellationToken);
                var parsed = JsonSerializer.Deserialize<WatchdogStateResponse>(json, StateJsonOptions);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo leer watchdog state file");
        }

        try
        {
            var secret = _configuration["WatchdogSettings:SharedSecret"];
            var http = _httpClientFactory.CreateClient("watchdog-client");
            EnsureLocalWatchdogBaseAddress(http.BaseAddress);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/watchdog/estado");
            if (!string.IsNullOrWhiteSpace(secret))
            {
                request.Headers.Add("X-Watchdog-Secret", secret);
            }

            var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                var parsed = JsonSerializer.Deserialize<WatchdogStateResponse>(body, StateJsonOptions);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "No se pudo consultar estado de watchdog por HTTP");
        }

        return new WatchdogStateResponse
        {
            Estado = "IDLE",
            Operacion = null,
            Mensaje = "Sin actividad",
            UpdatedAt = DateTime.UtcNow
        };
    }

    public async Task<bool> EstaDisponibleAsync(CancellationToken cancellationToken)
    {
        var secret = _configuration["WatchdogSettings:SharedSecret"];
        if (string.IsNullOrWhiteSpace(secret))
        {
            return false;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var http = _httpClientFactory.CreateClient("watchdog-client");
            EnsureLocalWatchdogBaseAddress(http.BaseAddress);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/watchdog/estado");
            request.Headers.Add("X-Watchdog-Secret", secret);
            using var response = await http.SendAsync(request, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Watchdog no disponible para preflight");
            return false;
        }
    }

    private static void EnsureLocalWatchdogBaseAddress(Uri? baseAddress)
    {
        if (baseAddress is null ||
            baseAddress.Scheme is not ("http" or "https") ||
            !IsLoopbackHost(baseAddress.Host))
        {
            throw new InvalidOperationException("Watchdog client rejected a non-local BaseAddress.");
        }
    }

    private static bool IsLoopbackHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    /// <summary>
    /// V-02-05 (HIGH-8): protege contra path traversal en WatchdogSettings:StateFilePath.
    /// El API expone el contenido de este archivo al cliente admin, por lo que un valor
    /// arbitrario permitia leer ficheros del sistema (p.ej. C:\Windows\System32\drivers\etc\hosts).
    /// El path configurado debe caer dentro de uno de los directorios base de la aplicacion.
    /// </summary>
    private string ResolveSafeStateFilePath()
    {
        var configured = _configuration["WatchdogSettings:StateFilePath"] ?? "watchdog-state.json";
        var baseDirectories = GetAllowedBaseDirectories();
        var candidate = ResolveAndValidate(configured, baseDirectories);
        if (candidate is null)
        {
            var fallback = Path.Combine(AppContext.BaseDirectory, "watchdog-state.json");
            _logger.LogWarning(
                "WatchdogSettings:StateFilePath='{Configured}' cae fuera de los directorios permitidos. Usando fallback '{Fallback}'.",
                configured,
                fallback);
            return fallback;
        }
        return candidate;
    }

    private string[] GetAllowedBaseDirectories()
    {
        var list = new List<string>
        {
            AppContext.BaseDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AtlasBalance"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AtlasBalance")
        };
        return list
            .Select(p => SafeFullPath(p))
            .Where(p => p is not null)
            .Select(p => p!.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray()!;
    }

    private static string? SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private string? ResolveAndValidate(string configured, string[] allowedBases)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.IsPathRooted(configured)
                ? Path.GetFullPath(configured)
                : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configured));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WatchdogSettings:StateFilePath invalido: '{Configured}'", configured);
            return null;
        }

        var normalizedFull = full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var baseDir in allowedBases)
        {
            if (normalizedFull.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
            {
                return full;
            }
        }

        return null;
    }
}
