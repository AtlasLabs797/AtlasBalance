using System;
using System.Text;
using System.Text.RegularExpressions;

namespace AtlasBalance.API.Logging;

internal static class LogScrubber
{
    private const int MaxLength = 256;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    public static string? Scrub(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var sanitized = RedactSecrets(NeutralizeControlChars(value));

        return sanitized.Length > MaxLength ? sanitized[..MaxLength] : sanitized;
    }

    /// <summary>
    /// V-03.04: redaccion por FORMA de credencial (Bearer, claves de proveedor,
    /// JWT) y de los parametros OAuth de una URL. No depende de la palabra clave
    /// vecina, que es lo que falla cuando el valor no va pegado a ella.
    /// </summary>
    public static string RedactSecrets(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        try
        {
            var redacted = Regex.Replace(
                value,
                @"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]+",
                "Bearer [REDACTED]",
                RegexOptions.CultureInvariant,
                RegexTimeout);

            redacted = Regex.Replace(
                redacted,
                @"\b(?:sk-ant-|sk-proj-|sk-or-v1-|sk-|gsk_|xai-|AIza)[A-Za-z0-9_-]{8,}",
                "[REDACTED]",
                RegexOptions.CultureInvariant,
                RegexTimeout);

            // JWT: tres bloques base64url separados por puntos.
            redacted = Regex.Replace(
                redacted,
                @"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]*)?",
                "[REDACTED]",
                RegexOptions.CultureInvariant,
                RegexTimeout);

            // Parametros OAuth de una URL: el valor puede ser un code o un token.
            redacted = Regex.Replace(
                redacted,
                @"(?i)\b(code|state|id_token_hint|access_token|refresh_token)=[^&\s""']+",
                "$1=[REDACTED]",
                RegexOptions.CultureInvariant,
                RegexTimeout);

            return redacted;
        }
        catch (RegexMatchTimeoutException)
        {
            // Fallo cerrado: si la redaccion expira no se devuelve el valor original.
            return "[REDACTED: timeout de redaccion]";
        }
    }

    /// <summary>
    /// V-03.03: sustituye por espacio los saltos de linea, los tabuladores y
    /// cualquier otro caracter de control (ESC, NUL, DEL...) para que ningun
    /// valor externo pueda forjar lineas en el log. No trunca: el truncado lo
    /// aplica cada llamante (Scrub a 256, RedactPii a su propio maxLength).
    /// </summary>
    private static string NeutralizeControlChars(string value)
    {
        // ReplaceLineEndings primero: trata CRLF como un unico salto, asi que
        // un CRLF se convierte en un solo espacio y no en dos.
        var neutralized = value
            .ReplaceLineEndings(" ")
            .Replace("\t", " ");

        var builder = new StringBuilder(neutralized.Length);
        foreach (var character in neutralized)
        {
            builder.Append(char.IsControl(character) ? ' ' : character);
        }

        return builder.ToString();
    }

    // V-02-07: redaccion de PII (email/IBAN) para logs de aplicacion. maxLength
    // permite alinear el tope de longitud con el que ya aplica el llamante (por
    // ejemplo los topes de stack de telemetria), sin duplicar los regex de
    // deteccion. Por defecto sigue siendo 256.
    // V-03.03: RedactPii tambien neutraliza saltos de linea y caracteres de
    // control (via NeutralizeControlChars) para que ningun llamante reintroduzca
    // log forging al registrar texto de cliente. La neutralizacion se aplica
    // ANTES del truncado y no usa el tope de 256 de Scrub.
    public static string? RedactPii(string? value, int maxLength = MaxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        if (maxLength <= 0)
        {
            maxLength = MaxLength;
        }

        try
        {
            // Email: conserva la primera letra del local-part y el dominio
            // entero (util para diagnostico, no identifica a la persona).
            var redacted = Regex.Replace(
                value,
                @"\b([A-Za-z0-9])[A-Za-z0-9._%+-]*@([A-Za-z0-9.-]+\.[A-Za-z]{2,})\b",
                match => $"{match.Groups[1].Value}***@{match.Groups[2].Value}",
                RegexOptions.CultureInvariant,
                RegexTimeout);

            // Mismos tres patrones que AtlasAiService.RedactIbanLike: se
            // reutilizan tal cual para no mantener dos criterios de deteccion
            // de IBAN distintos en el repo.
            redacted = Regex.Replace(
                redacted,
                @"\bES\d{22}\b",
                "ES****[IBAN redactado]",
                RegexOptions.CultureInvariant,
                RegexTimeout);
            redacted = Regex.Replace(
                redacted,
                @"\bES\d{2}[\s]?\d{4}[\s]?\d{4}[\s]?\d{4}[\s]?\d{4}[\s]?\d{4}\b",
                "ES****[IBAN redactado]",
                RegexOptions.CultureInvariant,
                RegexTimeout);
            redacted = Regex.Replace(
                redacted,
                @"\b[A-Z]{2}\d{2}[A-Z]{4}[\dA-Z]{14,30}\b",
                "[IBAN redactado]",
                RegexOptions.CultureInvariant,
                RegexTimeout);

            // V-03.03: se neutraliza antes de truncar para que el recorte no
            // deje una secuencia de control a medias ni reintroduzca saltos.
            redacted = NeutralizeControlChars(redacted);

            return redacted.Length > maxLength ? redacted[..maxLength] : redacted;
        }
        catch (RegexMatchTimeoutException)
        {
            // Fallo cerrado: si la redaccion expira por timeout no se devuelve
            // el valor original (puede contener PII), sino una constante fija
            // que no filtra datos personales.
            return "[REDACTED: timeout de redaccion]";
        }
    }
}
