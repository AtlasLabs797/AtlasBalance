using AtlasBalance.API.Data;
using AtlasBalance.API.Logging;
using AtlasBalance.API.Models;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace AtlasBalance.API.Services;

public interface IEmailService
{
    Task SendSaldoBajoAlertAsync(
        IReadOnlyList<string> recipients,
        string titularNombre,
        string cuentaNombre,
        Guid cuentaId,
        string divisa,
        decimal saldoActual,
        decimal saldoMinimo,
        string? conceptoUltimoMovimiento,
        CancellationToken cancellationToken);
    Task SendPlazoFijoVencimientoAsync(
        IReadOnlyList<string> recipients,
        string titularNombre,
        string cuentaNombre,
        Guid cuentaId,
        DateOnly fechaVencimiento,
        EstadoPlazoFijo estado,
        CancellationToken cancellationToken);
    Task SendTestEmailAsync(string recipient, CancellationToken cancellationToken);

    /// <summary>
    /// V-02.07: aviso de una alerta de seguridad disparada. Formato generico a
    /// proposito: las reglas viven en SecurityAlertService, no aqui.
    /// </summary>
    Task SendSecurityAlertAsync(
        IReadOnlyList<string> recipients,
        string regla,
        string severidad,
        string resumen,
        IReadOnlyList<string> detalles,
        CancellationToken cancellationToken);

    /// <summary>
    /// Aviso al titular de que su cuenta se ha bloqueado por intentos fallidos.
    /// Sin enlaces a proposito: no hay flujo de reset por correo y un enlace en
    /// un aviso de seguridad es justo lo que usaria un phishing.
    /// </summary>
    Task SendAccountLockedAsync(
        IReadOnlyList<string> recipients,
        DateTime lockedAtUtc,
        int lockMinutes,
        string? ipSummary,
        CancellationToken cancellationToken);
}

public sealed class EmailService : IEmailService
{
    private readonly AppDbContext _dbContext;
    private readonly ILogger<EmailService> _logger;
    private readonly ISecretProtector _secretProtector;

    public EmailService(AppDbContext dbContext, ILogger<EmailService> logger, ISecretProtector secretProtector)
    {
        _dbContext = dbContext;
        _logger = logger;
        _secretProtector = secretProtector;
    }

    public async Task SendSaldoBajoAlertAsync(
        IReadOnlyList<string> recipients,
        string titularNombre,
        string cuentaNombre,
        Guid cuentaId,
        string divisa,
        decimal saldoActual,
        decimal saldoMinimo,
        string? conceptoUltimoMovimiento,
        CancellationToken cancellationToken)
    {
        if (recipients.Count == 0)
        {
            return;
        }

        var smtp = await LoadSmtpConfigAsync("smtp_host no configurado para alerta de saldo bajo.", cancellationToken);
        var appBaseUrl = (await GetConfigValueAsync("app_base_url", cancellationToken))?.TrimEnd('/')
            ?? "https://localhost:5000";

        // V-02-05 (MED-5): validar smtpFrom contra CRLF y otros caracteres que
        // permitirian header injection. MailKit lo sanea, pero el contrato del
        // operador es "solo una direccion de email".
        ValidateEmailAddress(smtp.From, "smtp_from");

        var cuentaUrl = EscapeHtml($"{appBaseUrl}/cuentas/{cuentaId}");

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(smtp.From));
        foreach (var recipient in recipients)
        {
            message.To.Add(MailboxAddress.Parse(recipient));
        }

        message.Subject = $"[Atlas Balance] Saldo bajo en {cuentaNombre}";
        message.Body = new BodyBuilder
        {
            HtmlBody =
                $"<h2>Alerta de saldo bajo</h2>" +
                $"<p><strong>Titular:</strong> {EscapeHtml(titularNombre)}</p>" +
                $"<p><strong>Cuenta:</strong> {EscapeHtml(cuentaNombre)}</p>" +
                $"<p><strong>Saldo actual:</strong> {saldoActual:N2} {EscapeHtml(divisa)}</p>" +
                $"<p><strong>Saldo mínimo:</strong> {saldoMinimo:N2} {EscapeHtml(divisa)}</p>" +
                $"<p><strong>Último concepto:</strong> {EscapeHtml(conceptoUltimoMovimiento ?? "Sin concepto")}</p>" +
                $"<p><a href=\"{cuentaUrl}\">Abrir cuenta</a></p>"
        }.ToMessageBody();

        await SendMessageAsync(message, smtp.Host, smtp.Port, smtp.User, smtp.Password, smtp.TlsMode, cancellationToken);
    }

    public async Task SendPlazoFijoVencimientoAsync(
        IReadOnlyList<string> recipients,
        string titularNombre,
        string cuentaNombre,
        Guid cuentaId,
        DateOnly fechaVencimiento,
        EstadoPlazoFijo estado,
        CancellationToken cancellationToken)
    {
        if (recipients.Count == 0)
        {
            return;
        }

        var smtp = await LoadSmtpConfigAsync("smtp_host no configurado para alerta de plazo fijo.", cancellationToken);
        var appBaseUrl = (await GetConfigValueAsync("app_base_url", cancellationToken))?.TrimEnd('/')
            ?? "https://localhost:5000";

        var estadoTexto = estado == EstadoPlazoFijo.VENCIDO ? "vencido" : "próximo a vencer";

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(smtp.From));
        foreach (var recipient in recipients)
        {
            message.To.Add(MailboxAddress.Parse(recipient));
        }

        message.Subject = $"[Atlas Balance] Plazo fijo {estadoTexto}: {cuentaNombre}";
        message.Body = new BodyBuilder
        {
            HtmlBody = BuildPlazoFijoVencimientoHtml(titularNombre, cuentaNombre, cuentaId, fechaVencimiento, estado, appBaseUrl)
        }.ToMessageBody();

        await SendMessageAsync(message, smtp.Host, smtp.Port, smtp.User, smtp.Password, smtp.TlsMode, cancellationToken);
    }

    /// <summary>
    /// Cuerpo del aviso de plazo fijo. El digest de PlazoFijoService agrupa
    /// varios plazos en un solo correo y no tiene una cuenta ni una fecha
    /// unicas: llega con <see cref="Guid.Empty"/> y
    /// <see cref="DateOnly.MinValue"/>. En ese caso se omite la linea de
    /// vencimiento y el enlace lleva al listado de cuentas, en vez de a una
    /// ficha inexistente.
    /// </summary>
    internal static string BuildPlazoFijoVencimientoHtml(
        string titularNombre,
        string cuentaNombre,
        Guid cuentaId,
        DateOnly fechaVencimiento,
        EstadoPlazoFijo estado,
        string appBaseUrl)
    {
        var estadoTexto = estado == EstadoPlazoFijo.VENCIDO ? "vencido" : "próximo a vencer";
        var esDigest = cuentaId == Guid.Empty;
        var enlaceUrl = EscapeHtml(esDigest ? $"{appBaseUrl}/cuentas" : $"{appBaseUrl}/cuentas/{cuentaId}");
        var enlaceTexto = esDigest ? "Ver cuentas" : "Abrir cuenta";
        var vencimiento = fechaVencimiento == DateOnly.MinValue
            ? string.Empty
            : $"<p><strong>Vencimiento:</strong> {fechaVencimiento:dd/MM/yyyy}</p>";

        return
            $"<h2>Plazo fijo {EscapeHtml(estadoTexto)}</h2>" +
            $"<p><strong>Titular:</strong> {EscapeHtml(titularNombre)}</p>" +
            $"<p><strong>Cuenta:</strong> {EscapeHtml(cuentaNombre)}</p>" +
            vencimiento +
            $"<p><a href=\"{enlaceUrl}\">{enlaceTexto}</a></p>";
    }

    public async Task SendTestEmailAsync(string recipient, CancellationToken cancellationToken)
    {
        var smtp = await LoadSmtpConfigAsync("smtp_host no configurado.", cancellationToken);

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(smtp.From));
        message.To.Add(MailboxAddress.Parse(recipient));
        message.Subject = "[Atlas Balance] Correo de prueba SMTP";
        message.Body = new BodyBuilder
        {
            HtmlBody = $"<p>SMTP configurado correctamente.</p><p>Fecha UTC: {DateTime.UtcNow:O}</p>"
        }.ToMessageBody();

        await SendMessageAsync(message, smtp.Host, smtp.Port, smtp.User, smtp.Password, smtp.TlsMode, cancellationToken);
    }

    public async Task SendSecurityAlertAsync(
        IReadOnlyList<string> recipients,
        string regla,
        string severidad,
        string resumen,
        IReadOnlyList<string> detalles,
        CancellationToken cancellationToken)
    {
        if (recipients.Count == 0)
        {
            return;
        }

        var smtp = await LoadSmtpConfigAsync("smtp_host no configurado para alertas de seguridad.", cancellationToken);
        ValidateEmailAddress(smtp.From, "smtp_from");

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(smtp.From));
        foreach (var recipient in recipients)
        {
            message.To.Add(MailboxAddress.Parse(recipient));
        }

        // El asunto lleva la severidad delante para que las reglas de bandeja
        // del operador puedan filtrar sin abrir el correo.
        message.Subject = $"[Atlas Balance] [{severidad}] Alerta de seguridad: {regla}";

        var listaDetalles = detalles.Count == 0
            ? string.Empty
            : "<ul>" + string.Concat(detalles.Select(d => $"<li>{EscapeHtml(d)}</li>")) + "</ul>";

        message.Body = new BodyBuilder
        {
            HtmlBody =
                $"<h2>Alerta de seguridad</h2>" +
                $"<p><strong>Regla:</strong> {EscapeHtml(regla)}</p>" +
                $"<p><strong>Severidad:</strong> {EscapeHtml(severidad)}</p>" +
                $"<p><strong>Resumen:</strong> {EscapeHtml(resumen)}</p>" +
                listaDetalles +
                $"<p>Detectada a las {DateTime.UtcNow:O} UTC. Revisa Auditoría en la aplicación.</p>"
        }.ToMessageBody();

        await SendMessageAsync(message, smtp.Host, smtp.Port, smtp.User, smtp.Password, smtp.TlsMode, cancellationToken);
    }

    public async Task SendAccountLockedAsync(
        IReadOnlyList<string> recipients,
        DateTime lockedAtUtc,
        int lockMinutes,
        string? ipSummary,
        CancellationToken cancellationToken)
    {
        if (recipients.Count == 0)
        {
            return;
        }

        var smtp = await LoadSmtpConfigAsync("smtp_host no configurado para aviso de bloqueo de cuenta.", cancellationToken);
        ValidateEmailAddress(smtp.From, "smtp_from");

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(smtp.From));
        foreach (var recipient in recipients)
        {
            message.To.Add(MailboxAddress.Parse(recipient));
        }

        message.Subject = "[Atlas Balance] Tu cuenta se ha bloqueado temporalmente";
        message.Body = new BodyBuilder
        {
            HtmlBody = BuildAccountLockedHtml(lockedAtUtc, lockMinutes, ipSummary)
        }.ToMessageBody();

        await SendMessageAsync(message, smtp.Host, smtp.Port, smtp.User, smtp.Password, smtp.TlsMode, cancellationToken);
    }

    internal static string BuildAccountLockedHtml(DateTime lockedAtUtc, int lockMinutes, string? ipSummary)
    {
        var utc = DateTime.SpecifyKind(lockedAtUtc, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.Local);
        var ipTexto = string.IsNullOrWhiteSpace(ipSummary) ? "desconocida" : ipSummary;

        return
            "<h2>Cuenta bloqueada temporalmente</h2>" +
            "<p>Tu cuenta se ha bloqueado por demasiados intentos fallidos de acceso.</p>" +
            $"<p><strong>Hora (UTC):</strong> {utc:dd/MM/yyyy HH:mm:ss}</p>" +
            $"<p><strong>Hora (servidor):</strong> {local:dd/MM/yyyy HH:mm:ss}</p>" +
            $"<p><strong>IP del último intento:</strong> {EscapeHtml(ipTexto)}</p>" +
            $"<p>El bloqueo se levanta solo a los {lockMinutes} minutos.</p>" +
            "<p>Si no fuiste tú, avisa al administrador.</p>";
    }

    private async Task<string?> GetConfigValueAsync(string key, CancellationToken cancellationToken)
    {
        return await _dbContext.Configuraciones
            .Where(x => x.Clave == key)
            .Select(x => x.Valor)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private readonly record struct SmtpConfig(string Host, int Port, string? User, string? Password, string From, string TlsMode);

    private async Task<SmtpConfig> LoadSmtpConfigAsync(string missingHostMessage, CancellationToken cancellationToken)
    {
        var smtpHost = await GetConfigValueAsync("smtp_host", cancellationToken);
        if (string.IsNullOrWhiteSpace(smtpHost))
        {
            throw new InvalidOperationException(missingHostMessage);
        }

        var smtpPortRaw = await GetConfigValueAsync("smtp_port", cancellationToken) ?? "587";
        var smtpUser = await GetConfigValueAsync("smtp_user", cancellationToken);
        var smtpPassword = _secretProtector.UnprotectFromStorage(await GetConfigValueAsync("smtp_password", cancellationToken));
        var smtpFrom = await GetConfigValueAsync("smtp_from", cancellationToken);
        if (string.IsNullOrWhiteSpace(smtpFrom))
        {
            smtpFrom = "noreply@atlasbalance.local";
        }

        // S-17: el modo TLS es explicito y configurable (required | auto | none).
        // Si no esta configurado, "required" (ver ResolverSecureSocketOptions).
        var smtpTlsMode = await GetConfigValueAsync("smtp_tls_mode", cancellationToken);

        var smtpPort = int.TryParse(smtpPortRaw, out var parsedPort) ? parsedPort : 587;
        return new SmtpConfig(smtpHost, smtpPort, smtpUser, smtpPassword, smtpFrom, smtpTlsMode ?? string.Empty);
    }

    /// <summary>
    /// S-17: decide como se cifra el canal SMTP segun el puerto, el modo
    /// configurado (clave smtp_tls_mode) y si hay credenciales.
    /// - 465: SMTPS, TLS implicito, siempre (el modo no aplica).
    /// - required: STARTTLS obligatorio; si el servidor no lo ofrece, el envio falla.
    /// - auto (valor que tienen las instalaciones antiguas): con credenciales,
    ///   STARTTLS obligatorio (nunca se autentica en claro); sin credenciales,
    ///   STARTTLS si el servidor lo ofrece y, si no, sin cifrar (se avisa en el log).
    /// - none: sin cifrar, pedido explicito del operador (hay relays que no
    ///   admiten TLS).
    /// Un modo desconocido o ausente cae en "required": un valor mal escrito
    /// no puede abrir el canal en claro por accidente.
    /// </summary>
    internal static SecureSocketOptions ResolverSecureSocketOptions(int smtpPort, string? tlsMode, bool hasCredentials)
    {
        if (smtpPort == 465)
        {
            return SecureSocketOptions.SslOnConnect;
        }

        return ModoTlsEfectivo(tlsMode) switch
        {
            "none" => SecureSocketOptions.None,
            "auto" when !hasCredentials => SecureSocketOptions.StartTlsWhenAvailable,
            _ => SecureSocketOptions.StartTls
        };
    }

    private static string ModoTlsEfectivo(string? tlsMode)
    {
        var modo = tlsMode?.Trim().ToLowerInvariant();
        return modo is "required" or "auto" or "none" ? modo : "required";
    }

    private async Task SendMessageAsync(
        MimeMessage message,
        string smtpHost,
        int smtpPort,
        string? smtpUser,
        string? smtpPassword,
        string? tlsMode,
        CancellationToken cancellationToken)
    {
        using var client = new SmtpClient();
        // V-02-05 (LOW-BE-6): timeout duro de 15s para SMTP. Sin esto, un servidor
        // SMTP caido puede dejar el handler colgado indefinidamente.
        client.Timeout = 15_000;
        var userName = smtpUser?.Trim();
        var hasCredentials = !string.IsNullOrWhiteSpace(userName);
        // S-17: el modo TLS configurado manda; "auto" con credenciales exige
        // STARTTLS para no autenticar ni enviar en claro.
        var secureSocketOptions = ResolverSecureSocketOptions(smtpPort, tlsMode, hasCredentials);

        await client.ConnectAsync(smtpHost, smtpPort, secureSocketOptions, cancellationToken);
        if (hasCredentials)
        {
            await client.AuthenticateAsync(userName!, smtpPassword ?? string.Empty, cancellationToken);
        }

        // S-17: si el mensaje sale sin cifrar, se avisa en el log del servidor.
        // Solo modo, puerto y host: nunca la contrasena ni el cuerpo.
        if (!EsConexionCifrada(secureSocketOptions, client))
        {
            _logger.LogWarning(
                "SMTP: mensaje enviado SIN cifrar. host={HostSafe} puerto={Port} modo_tls={TlsMode}",
                LogScrubber.Scrub(smtpHost),
                smtpPort,
                ModoTlsEfectivo(tlsMode));
        }

        await client.SendAsync(message, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    /// <summary>
    /// S-17: el servidor anuncia en su EHLO si admite STARTTLS. Con
    /// StartTls/StartTlsWhenAvailable, si no lo anuncia, la conexion queda en
    /// claro. Con SslOnConnect (465) el canal siempre va cifrado.
    /// </summary>
    private static bool EsConexionCifrada(SecureSocketOptions secureSocketOptions, SmtpClient client)
    {
        if (secureSocketOptions == SecureSocketOptions.SslOnConnect)
        {
            return true;
        }

        if (secureSocketOptions == SecureSocketOptions.None)
        {
            return false;
        }

        return client.Capabilities.HasFlag(SmtpCapabilities.StartTLS);
    }

    private static string EscapeHtml(string value)
    {
        return System.Net.WebUtility.HtmlEncode(value);
    }

    // V-02-05 (MED-5): valida que la direccion de email no contenga CRLF ni
    // caracteres que permitirian header injection aunque MailKit sanea. Limita
    // a formato "local@dominio" sin display-name.
    private static readonly System.Text.RegularExpressions.Regex EmailAddressRegex =
        new(@"^[^<>:\r\n\t\x00-\x1F\x7F]+@[A-Za-z0-9._-]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static void ValidateEmailAddressPublic(string value, string configKey) => ValidateEmailAddress(value, configKey);

    private static void ValidateEmailAddress(string value, string configKey)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{configKey} no puede estar vacio.");
        }
        if (value.Contains('\r') || value.Contains('\n') || value.Contains(':') || value.Contains('<') || value.Contains('>'))
        {
            throw new InvalidOperationException($"{configKey} contiene caracteres no permitidos (CRLF, ':', '<', '>'). Use solo una direccion de email valida.");
        }
        if (!EmailAddressRegex.IsMatch(value.Trim()))
        {
            throw new InvalidOperationException($"{configKey} no tiene formato de direccion de email valido.");
        }
    }
}
