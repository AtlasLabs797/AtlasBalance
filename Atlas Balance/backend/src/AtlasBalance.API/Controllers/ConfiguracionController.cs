using System.Security.Claims;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using AtlasBalance.API.Authorization;
using AtlasBalance.API.Data;
using AtlasBalance.API.Constants;
using AtlasBalance.API.Logging;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AtlasBalance.API.Controllers;

[ApiController]
[Authorize(Roles = "ADMIN")]
[Route("api/configuracion")]
public sealed class ConfiguracionController : ControllerBase
{
    private readonly AppDbContext _dbContext;
    private readonly IEmailService _emailService;
    private readonly IAuditService _auditService;
    private readonly ILogger<ConfiguracionController> _logger;
    private readonly ISecretProtector _secretProtector;
    private readonly SmtpTestRateLimit _smtpTestRateLimit;
    private readonly IAtlasAiService _atlasAiService;
    private readonly IUserAccessService _userAccessService;

    public ConfiguracionController(
        AppDbContext dbContext,
        IEmailService emailService,
        IAuditService auditService,
        ILogger<ConfiguracionController> logger,
        ISecretProtector secretProtector,
        SmtpTestRateLimit smtpTestRateLimit,
        IAtlasAiService atlasAiService,
        IUserAccessService userAccessService)
    {
        _dbContext = dbContext;
        _emailService = emailService;
        _auditService = auditService;
        _logger = logger;
        _secretProtector = secretProtector;
        _smtpTestRateLimit = smtpTestRateLimit;
        _atlasAiService = atlasAiService;
        _userAccessService = userAccessService;
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        var config = await LoadConfigMapAsync(cancellationToken);
        // V-03.04: el bloque de IA sale del servicio (conexion efectiva del admin).
        var scope = await _userAccessService.GetScopeAsync(User, cancellationToken);

        return Ok(new ConfiguracionSistemaResponse
        {
            Smtp = new SmtpConfigResponse
            {
                Host = GetValue(config, "smtp_host"),
                Port = ParseInt(GetValue(config, "smtp_port"), 587),
                User = GetValue(config, "smtp_user"),
                From = GetValue(config, "smtp_from"),
                // S-17: modo TLS explicito. "required" si no esta configurado.
                TlsMode = GetValue(config, "smtp_tls_mode", "required")
            },
            General = new GeneralConfigResponse
            {
                AppBaseUrl = GetValue(config, "app_base_url"),
                AppUpdateCheckUrl = GetValue(config, "app_update_check_url", ConfigurationDefaults.UpdateCheckUrl),
                AppUpdateAutoEnabled = ParseBool(GetValue(config, "app_update_auto_enabled"), fallback: false),
                AppUpdateAutoHourUtc = Math.Clamp(ParseInt(GetValue(config, "app_update_auto_hour_utc"), 3), 0, 23),
                AppUpdateAutoLastCheckedUtc = GetValue(config, "app_update_auto_last_checked_utc"),
                AppUpdateAutoLastStartedUtc = GetValue(config, "app_update_auto_last_started_utc"),
                AppUpdateAutoLastResult = GetValue(config, "app_update_auto_last_result"),
                MfaRememberDeviceEnabled = ParseBool(GetValue(config, SecurityConfigurationDefaults.MfaRememberDeviceEnabledKey), fallback: false),
                MfaRememberDeviceDays = SecurityConfigurationDefaults.MfaRememberDeviceDays,
                RequireMfaForNonAdminUsers = ParseBool(GetValue(config, SecurityConfigurationDefaults.MfaRequireForNonAdminUsersKey), fallback: true),
                BackupPath = GetValue(config, "backup_path"),
                ExportPath = GetValue(config, "export_path")
            },
            Exchange = new ExchangeRateConfigResponse
            {
                ApiKeyConfigurada = !string.IsNullOrWhiteSpace(GetValue(config, "exchange_rate_api_key"))
            },
            Dashboard = new DashboardConfigResponse
            {
                ColorIngresos = GetValue(config, "dashboard_color_ingresos", "#43B430"),
                ColorEgresos = GetValue(config, "dashboard_color_egresos", "#FF4757"),
                ColorSaldo = GetValue(config, "dashboard_color_saldo", "#7B7B7B")
            },
            Revision = new RevisionConfigResponse
            {
                ComisionesImporteMinimo = ParseDecimal(GetValue(config, "revision_comisiones_importe_minimo"), 1m),
                SaldoBajoCooldownHoras = ParseInt(GetValue(config, "alerta_saldo_cooldown_horas"), 24)
            },
            Ia = await _atlasAiService.GetConfigAsync(scope, cancellationToken)
        });
    }

    [HttpPut]
    public async Task<IActionResult> Update([FromBody] UpdateConfiguracionRequest request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new { error = "La solicitud esta incompleta o no tiene el formato esperado." });
        }

        if (request.Smtp is null || request.General is null || request.Dashboard is null)
        {
            return BadRequest(new { error = "Faltan datos obligatorios de configuracion." });
        }

        if (HasNullTextFields(request))
        {
            return BadRequest(new { error = "Los campos de texto de configuracion no pueden ser null." });
        }

        if (request.Smtp.Port <= 0 || request.Smtp.Port > 65535)
        {
            return BadRequest(new { error = "Puerto SMTP inválido." });
        }

        // S-17: el modo TLS solo admite required | auto | none. Vacio o ausente
        // significa "no especificado": no se toca el valor guardado.
        if (!string.IsNullOrWhiteSpace(request.Smtp.TlsMode) && !IsValidSmtpTlsMode(request.Smtp.TlsMode))
        {
            return BadRequest(new { error = "Modo TLS SMTP inválido. Valores admitidos: required, auto, none." });
        }

        if (!string.IsNullOrWhiteSpace(request.General.AppBaseUrl) && !IsValidAppBaseUrl(request.General.AppBaseUrl))
        {
            return BadRequest(new { error = "La URL base debe ser absoluta y usar http o https." });
        }

        if (!ConfigurationDefaults.TryNormalizeUpdateCheckUrl(request.General.AppUpdateCheckUrl, out var updateCheckUrl))
        {
            return BadRequest(new { error = "La URL de actualizaciones debe apuntar al repositorio oficial de Atlas Balance en GitHub por HTTPS." });
        }

        if (request.General.AppUpdateAutoHourUtc is < 0 or > 23)
        {
            return BadRequest(new { error = "La hora UTC de actualizacion automatica debe estar entre 0 y 23." });
        }

        if (!IsSafeAbsoluteDirectory(request.General.BackupPath))
        {
            return BadRequest(new { error = "La ruta de backups debe ser local y absoluta (por ejemplo C:\\atlas-balance\\backups). No se admiten rutas de red ni traversal." });
        }

        if (!IsSafeAbsoluteDirectory(request.General.ExportPath))
        {
            return BadRequest(new { error = "La ruta de exportaciones debe ser local y absoluta (por ejemplo C:\\atlas-balance\\exports). No se admiten rutas de red ni traversal." });
        }

        if (request.Revision is not null && request.Revision.ComisionesImporteMinimo < 0)
        {
            return BadRequest(new { error = "El importe minimo de comisiones no puede ser negativo." });
        }

        if (request.Revision is not null && request.Revision.SaldoBajoCooldownHoras < 1)
        {
            return BadRequest(new { error = "La ventana antiduplicados de saldo bajo debe ser de al menos 1 hora." });
        }

        var config = await _dbContext.Configuraciones.ToListAsync(cancellationToken);
        var before = config.ToDictionary(x => x.Clave, x => x.Valor, StringComparer.OrdinalIgnoreCase);
        var aiRequest = request.Ia ?? new UpdateIaConfigRequest();

        // V-03.04: proveedor, modelo y claves ya no se guardan aqui. Desactivar la
        // retencion no bloquea nada: los gratuitos dejan de ser elegibles en el chat.
        var aiValidationError = ValidateIaGovernance(aiRequest);
        if (aiValidationError is not null)
        {
            return BadRequest(new { error = aiValidationError });
        }

        var userId = User.GetUserIdOrNull();
        var now = DateTime.UtcNow;

        Upsert(config, "smtp_host", request.Smtp.Host.Trim(), userId, now);
        Upsert(config, "smtp_port", request.Smtp.Port.ToString(), userId, now);
        Upsert(config, "smtp_user", request.Smtp.User.Trim(), userId, now);
        if (!string.IsNullOrWhiteSpace(request.Smtp.Password))
        {
            // Upsert() ya cifra los valores de claves sensibles (IsSensitiveConfigKey) antes
            // de guardarlos: pasar aqui el valor en claro evita un doble cifrado que dejaria
            // el secreto indescifrable para EmailService (que solo desencripta una vez).
            Upsert(config, "smtp_password", request.Smtp.Password, userId, now);
        }
        Upsert(config, "smtp_from", request.Smtp.From.Trim(), userId, now);
        // S-17: solo se guarda si viene informado, para que un cliente que
        // todavia no conoce el campo no resetee el modo elegido.
        if (!string.IsNullOrWhiteSpace(request.Smtp.TlsMode))
        {
            Upsert(config, "smtp_tls_mode", request.Smtp.TlsMode.Trim().ToLowerInvariant(), userId, now);
        }

        Upsert(config, "app_base_url", request.General.AppBaseUrl.Trim(), userId, now);
        Upsert(config, "app_update_check_url", updateCheckUrl, userId, now);
        Upsert(config, "app_update_auto_enabled", request.General.AppUpdateAutoEnabled ? "true" : "false", userId, now);
        Upsert(config, "app_update_auto_hour_utc", request.General.AppUpdateAutoHourUtc.ToString(CultureInfo.InvariantCulture), userId, now);
        var previousRequireMfaForNonAdminUsers = ParseBool(
            config.FirstOrDefault(x => x.Clave == SecurityConfigurationDefaults.MfaRequireForNonAdminUsersKey)?.Valor ?? string.Empty,
            fallback: true);
        Upsert(config, SecurityConfigurationDefaults.MfaRememberDeviceEnabledKey, request.General.MfaRememberDeviceEnabled ? "true" : "false", userId, now);
        Upsert(config, SecurityConfigurationDefaults.MfaRequireForNonAdminUsersKey, request.General.RequireMfaForNonAdminUsers ? "true" : "false", userId, now);
        Upsert(config, "backup_path", request.General.BackupPath.Trim(), userId, now);
        Upsert(config, "export_path", request.General.ExportPath.Trim(), userId, now);
        var exchangeApiKey = request.Exchange?.ApiKey;
        if (!string.IsNullOrWhiteSpace(exchangeApiKey))
        {
            Upsert(config, "exchange_rate_api_key", exchangeApiKey, userId, now);
        }

        Upsert(config, "dashboard_color_ingresos", request.Dashboard.ColorIngresos.Trim(), userId, now);
        Upsert(config, "dashboard_color_egresos", request.Dashboard.ColorEgresos.Trim(), userId, now);
        Upsert(config, "dashboard_color_saldo", request.Dashboard.ColorSaldo.Trim(), userId, now);
        Upsert(config, "revision_comisiones_importe_minimo", (request.Revision?.ComisionesImporteMinimo ?? 1m).ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "alerta_saldo_cooldown_horas", Math.Clamp(request.Revision?.SaldoBajoCooldownHoras ?? 24, 1, 720).ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_enabled", aiRequest.Habilitada ? "true" : "false", userId, now);
        Upsert(config, "ai_allow_data_retention", aiRequest.PermiteRetencionDatos ? "true" : "false", userId, now);
        Upsert(config, "ai_requests_per_minute", aiRequest.RequestsPorMinuto.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_requests_per_hour", aiRequest.RequestsPorHora.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_requests_per_day", aiRequest.RequestsPorDia.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_global_requests_per_day", aiRequest.RequestsGlobalesPorDia.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_monthly_budget_eur", aiRequest.PresupuestoMensualEur.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_user_monthly_budget_eur", aiRequest.PresupuestoMensualUsuarioEur.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_total_budget_eur", aiRequest.PresupuestoTotalEur.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_budget_warning_percent", aiRequest.PorcentajeAvisoPresupuesto.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_input_cost_per_1m_tokens_eur", aiRequest.InputCostPerMillionTokensEur.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_output_cost_per_1m_tokens_eur", aiRequest.OutputCostPerMillionTokensEur.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_max_input_tokens", aiRequest.MaxInputTokens.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_max_output_tokens", aiRequest.MaxOutputTokens.ToString(CultureInfo.InvariantCulture), userId, now);
        Upsert(config, "ai_max_context_rows", aiRequest.MaxContextRows.ToString(CultureInfo.InvariantCulture), userId, now);

        await _dbContext.SaveChangesAsync(cancellationToken);

        var after = config.ToDictionary(x => x.Clave, x => x.Valor, StringComparer.OrdinalIgnoreCase);
        await _auditService.LogAsync(
            userId,
            AuditActions.UpdateConfiguracion,
            "CONFIGURACION",
            null,
            HttpContext,
            JsonSerializer.Serialize(new
            {
                before = RedactSensitiveConfig(before),
                after = RedactSensitiveConfig(after)
            }),
            cancellationToken);

        // V-02.06: ademas de la auditoria generica, registramos un evento
        // semantico cuando el interruptor de politica MFA cambia para que un
        // operador pueda auditarlo sin parsear el diff completo.
        var newRequireMfaForNonAdminUsers = ParseBool(
            after.GetValueOrDefault(SecurityConfigurationDefaults.MfaRequireForNonAdminUsersKey) ?? string.Empty,
            fallback: true);
        if (previousRequireMfaForNonAdminUsers != newRequireMfaForNonAdminUsers)
        {
            await _auditService.LogAsync(
                userId,
                AuditActions.MfaPolicyUpdated,
                "CONFIGURACION",
                null,
                HttpContext,
                JsonSerializer.Serialize(new
                {
                    clave = SecurityConfigurationDefaults.MfaRequireForNonAdminUsersKey,
                    antes = previousRequireMfaForNonAdminUsers,
                    despues = newRequireMfaForNonAdminUsers,
                    nota = "Los administradores siguen obligados a usar MFA independientemente de este interruptor."
                }),
                cancellationToken);
        }

        return Ok(new { message = "Configuración actualizada" });
    }

    [HttpPost("smtp/test")]
    public async Task<IActionResult> SendTestEmail([FromBody] SendTestEmailRequest request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new { error = "La solicitud esta incompleta o no tiene el formato esperado." });
        }

        // V-02-05 (MED-4): rate limit 5/min/usuario para evitar que un admin autenticado
        // abuse del endpoint como relay SMTP.
        var userId = User.GetUserIdOrNull();
        if (!await _smtpTestRateLimit.TryAcquireAsync(userId, cancellationToken))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Demasiadas pruebas SMTP. Espere 1 minuto." });
        }

        var config = await LoadConfigMapAsync(cancellationToken);
        var target = request.To?.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            target = GetValue(config, "smtp_from");
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return BadRequest(new { error = "Debe indicar un destinatario para el correo de prueba." });
        }

        // V-02-05 (MED-5): validar target contra CRLF antes de enviar.
        EmailService.ValidateEmailAddressPublic(target, "to");

        try
        {
            await _emailService.SendTestEmailAsync(target, cancellationToken);
            await _auditService.LogAsync(
                User.GetUserIdOrNull(),
                AuditActions.TestSmtp,
                "CONFIGURACION",
                null,
                HttpContext,
                JsonSerializer.Serialize(new { to = target }),
                cancellationToken);
            return Ok(new { message = "Correo de prueba enviado." });
        }
        catch (Exception ex)
        {
            var safeTargetForLog = LogScrubber.RedactPii(SanitizeForLog(target));

            _logger.LogError(ex, "Fallo al enviar email de prueba SMTP a {Target}", safeTargetForLog);
            return BadRequest(new { error = "No se pudo enviar el correo de prueba. Revisa la configuracion SMTP o avisa al administrador." });
        }
    }

    private static string SanitizeForLog(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "(empty)";
        }

        var sanitized = new string(value
            .Replace("\r", " ")
            .Replace("\n", " ")
            .Replace("\t", " ")
            .Where(c => !char.IsControl(c))
            .ToArray())
            .Trim();

        return string.IsNullOrEmpty(sanitized) ? "(empty)" : sanitized;
    }

    private async Task<Dictionary<string, string>> LoadConfigMapAsync(CancellationToken cancellationToken)
    {
        return await _dbContext.Configuraciones
            .ToDictionaryAsync(x => x.Clave, x => x.Valor, StringComparer.OrdinalIgnoreCase, cancellationToken);
    }

    private void Upsert(
        ICollection<AtlasBalance.API.Models.Configuracion> existing,
        string key,
        string value,
        Guid? userId,
        DateTime now)
    {
        var esSecreto = IsSensitiveConfigKey(key);
        var storedValue = esSecreto ? _secretProtector.ProtectForStorage(value) : value;
        var item = existing.FirstOrDefault(x => x.Clave.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            var created = new AtlasBalance.API.Models.Configuracion
            {
                Clave = key,
                Valor = storedValue,
                EsSecreto = esSecreto,
                FechaModificacion = now,
                UsuarioModificacionId = userId
            };
            _dbContext.Configuraciones.Add(created);
            existing.Add(created);
            return;
        }

        item.Valor = storedValue;
        item.EsSecreto = esSecreto;
        item.FechaModificacion = now;
        item.UsuarioModificacionId = userId;
    }

    private static bool IsValidSmtpTlsMode(string value)
    {
        var modo = value.Trim().ToLowerInvariant();
        return modo is "required" or "auto" or "none";
    }

    private static string GetValue(IReadOnlyDictionary<string, string> map, string key, string defaultValue = "")
    {
        return map.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : defaultValue;
    }

    private static int ParseInt(string value, int fallback)
    {
        return int.TryParse(value, out var parsed) ? parsed : fallback;
    }

    private static decimal ParseDecimal(string value, decimal fallback)
    {
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    private static bool ParseBool(string value, bool fallback = false)
    {
        return bool.TryParse(value, out var parsed) ? parsed : fallback;
    }


    private static string? ValidateIaGovernance(UpdateIaConfigRequest request)
    {
        if (request.RequestsPorMinuto < 0 || request.RequestsPorHora < 0 || request.RequestsPorDia < 0 || request.RequestsGlobalesPorDia < 0)
        {
            return "Los limites de requests de IA no pueden ser negativos.";
        }

        if (request.RequestsPorMinuto > 1000 || request.RequestsPorHora > 10000 || request.RequestsPorDia > 100000 || request.RequestsGlobalesPorDia > 100000)
        {
            return "Los limites de requests de IA son demasiado altos.";
        }

        if (request.PresupuestoMensualEur < 0 || request.PresupuestoMensualUsuarioEur < 0 || request.PresupuestoTotalEur < 0)
        {
            return "Los presupuestos de IA no pueden ser negativos.";
        }

        if (request.PorcentajeAvisoPresupuesto < 1 || request.PorcentajeAvisoPresupuesto > 100)
        {
            return "El aviso de presupuesto de IA debe estar entre 1 y 100.";
        }

        if (request.InputCostPerMillionTokensEur < 0 || request.OutputCostPerMillionTokensEur < 0)
        {
            return "Los costes estimados por token no pueden ser negativos.";
        }

        if (request.MaxInputTokens is < 1000 or > 1000000)
        {
            return "El limite de tokens de entrada debe estar entre 1000 y 1000000.";
        }

        if (request.MaxOutputTokens is < 64 or > 4000)
        {
            return "El limite de tokens de salida debe estar entre 64 y 4000.";
        }

        if (request.MaxContextRows is < 0 or > 500)
        {
            return "El limite de movimientos enviados a IA debe estar entre 0 y 500.";
        }

        return null;
    }

    private static bool IsValidAppBaseUrl(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
               uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeAbsoluteDirectory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        // V-02.07: rechazar rutas de red (UNC). Path.IsPathRooted("\\\\host\\share")
        // devuelve true, asi que sin este filtro un ADMIN podia apuntar backup_path a
        // un recurso SMB externo y sacar de la red el volcado completo de la BD.
        if (IsUncPath(trimmed))
        {
            return false;
        }

        if (!LooksLikeWindowsRootedPath(trimmed))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(trimmed);
            return !string.IsNullOrWhiteSpace(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool LooksLikeWindowsRootedPath(string value)
    {
        return value.Length >= 3 &&
               char.IsLetter(value[0]) &&
               value[1] == ':' &&
               (value[2] == '\\' || value[2] == '/');
    }

    private static bool IsUncPath(string value)
    {
        return value.StartsWith(@"\\", StringComparison.Ordinal) ||
               value.StartsWith("//", StringComparison.Ordinal);
    }

    private static bool HasNullTextFields(UpdateConfiguracionRequest request)
    {
        if (request.Smtp.Host is null ||
            request.Smtp.User is null ||
            request.Smtp.Password is null ||
            request.Smtp.From is null ||
            request.General.AppBaseUrl is null ||
            request.General.AppUpdateCheckUrl is null ||
            request.General.BackupPath is null ||
            request.General.ExportPath is null ||
            request.Dashboard.ColorIngresos is null ||
            request.Dashboard.ColorEgresos is null ||
            request.Dashboard.ColorSaldo is null)
        {
            return true;
        }

        return request.Exchange is not null && request.Exchange.ApiKey is null;
    }

    private static Dictionary<string, string> RedactSensitiveConfig(IReadOnlyDictionary<string, string> source)
    {
        return source.ToDictionary(
            pair => pair.Key,
            pair => IsSensitiveConfigKey(pair.Key)
                ? (string.IsNullOrEmpty(pair.Value) ? string.Empty : "[REDACTED]")
                : pair.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsSensitiveConfigKey(string key)
    {
        var normalized = key.Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant();
        return normalized.Contains("password", StringComparison.Ordinal) ||
               normalized.Contains("api_key", StringComparison.Ordinal) ||
               normalized.Contains("token", StringComparison.Ordinal) ||
               normalized.Contains("secret", StringComparison.Ordinal) ||
               normalized.Contains("credential", StringComparison.Ordinal) ||
               normalized.Contains("authorization", StringComparison.Ordinal) ||
               normalized.Contains("bearer", StringComparison.Ordinal);
    }

}
