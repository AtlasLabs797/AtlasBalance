using System.Net;
using System.Net.Sockets;

namespace AtlasBalance.API.Services.IaConexiones;

public enum IaProtocolo
{
    ChatCompletions,
    Responses,
    AnthropicMessages
}

public sealed record IaProveedor(
    string Id,
    string Nombre,
    IaProtocolo Protocolo,
    string? UrlBase,
    string? HttpClientName,
    string? PrefijoReferencia);

public static class IaProveedores
{
    // Cliente sin BaseAddress: la URL la pone el admin (PERSONALIZADO) o la tabla.
    public const string ClienteGenerico = "ia-generico";

    private static readonly IaProveedor[] Tabla =
    [
        new("CHATGPT", "ChatGPT", IaProtocolo.Responses, "https://api.openai.com/v1/", "openai", "openai"),
        new("OPENAI", "OpenAI", IaProtocolo.ChatCompletions, "https://api.openai.com/v1/", "openai", "openai"),
        new("OPENROUTER", "OpenRouter", IaProtocolo.ChatCompletions, "https://openrouter.ai/api/v1/", "openrouter", null),
        new("MINIMAX", "MiniMax", IaProtocolo.ChatCompletions, "https://api.minimax.io/v1/", "minimax", "minimax"),
        new("ANTHROPIC", "Anthropic", IaProtocolo.AnthropicMessages, "https://api.anthropic.com/v1/", ClienteGenerico, "anthropic"),
        new("GOOGLE", "Google Gemini", IaProtocolo.ChatCompletions, "https://generativelanguage.googleapis.com/v1beta/openai/", ClienteGenerico, "google"),
        new("MISTRAL", "Mistral", IaProtocolo.ChatCompletions, "https://api.mistral.ai/v1/", ClienteGenerico, "mistralai"),
        new("DEEPSEEK", "DeepSeek", IaProtocolo.ChatCompletions, "https://api.deepseek.com/v1/", ClienteGenerico, "deepseek"),
        new("GROQ", "Groq", IaProtocolo.ChatCompletions, "https://api.groq.com/openai/v1/", ClienteGenerico, null),
        new("XAI", "xAI", IaProtocolo.ChatCompletions, "https://api.x.ai/v1/", ClienteGenerico, "x-ai"),
        new("PERSONALIZADO", "Otro (compatible con OpenAI)", IaProtocolo.ChatCompletions, null, ClienteGenerico, null)
    ];

    public static IReadOnlyList<IaProveedor> Todos => Tabla;

    public static IaProveedor? Buscar(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var normalizado = id.Trim().ToUpperInvariant();
        return Tabla.FirstOrDefault(x => string.Equals(x.Id, normalizado, StringComparison.Ordinal));
    }

    /// <summary>
    /// Los clientes con nombre propio ya tienen BaseAddress, asi que la ruta va
    /// relativa; el generico necesita una URI absoluta desde la URL base.
    /// </summary>
    public static Uri CrearUri(IaProveedor proveedor, string? baseUrl, string ruta)
    {
        if (proveedor.HttpClientName is not null && proveedor.HttpClientName != ClienteGenerico)
        {
            return new Uri(ruta, UriKind.Relative);
        }

        var baseEfectiva = string.IsNullOrWhiteSpace(baseUrl) ? proveedor.UrlBase : baseUrl;
        if (string.IsNullOrWhiteSpace(baseEfectiva))
        {
            throw new IaConfigurationException("Este proveedor necesita una URL base.");
        }

        var uriBase = baseEfectiva.EndsWith('/') ? baseEfectiva : baseEfectiva + "/";
        return new Uri(new Uri(uriBase, UriKind.Absolute), ruta);
    }

    /// <summary>
    /// Normaliza la URL base de un proveedor PERSONALIZADO: absoluta, sin
    /// credenciales, sin query ni fragmento, con barra final. http solo se
    /// admite contra localhost, loopback o una IP privada.
    /// </summary>
    public static string ValidarBaseUrl(string? url)
    {
        var recortada = url?.Trim() ?? string.Empty;
        if (recortada.Length == 0 || recortada.Length > 512)
        {
            throw new IaConfigurationException("La URL base debe tener entre 1 y 512 caracteres.");
        }

        if (!Uri.TryCreate(recortada, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new IaConfigurationException("La URL base debe ser una URL absoluta http o https.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new IaConfigurationException("La URL base no puede incluir usuario ni contrasena.");
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new IaConfigurationException("La URL base no puede incluir parametros ni fragmentos.");
        }

        var host = uri.Host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var ip) &&
            (EsEnlaceLocal(ip) || EsCualquiera(ip) || (ip.IsIPv4MappedToIPv6 && EsEnlaceLocal(ip.MapToIPv4()))))
        {
            throw new IaConfigurationException("La URL base no puede apuntar a una direccion reservada.");
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !EsHostPermitidoEnHttp(host))
        {
            throw new IaConfigurationException("Solo se permite http contra localhost o una IP privada. Usa https para el resto.");
        }

        var ruta = uri.AbsolutePath.TrimEnd('/');
        foreach (var sufijo in new[] { "/chat/completions", "/models" })
        {
            if (ruta.EndsWith(sufijo, StringComparison.OrdinalIgnoreCase))
            {
                ruta = ruta[..^sufijo.Length];
                break;
            }
        }

        if (ruta.Length == 0)
        {
            ruta = "/";
        }
        else if (!ruta.EndsWith('/'))
        {
            ruta += "/";
        }

        return uri.GetLeftPart(UriPartial.Authority) + ruta;
    }

    private static bool EsHostPermitidoEnHttp(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var ip))
        {
            return false;
        }

        return IPAddress.IsLoopback(ip) || EsPrivada(ip);
    }

    private static bool EsPrivada(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168);
        }

        // fc00::/7 (unique local)
        return ip.AddressFamily == AddressFamily.InterNetworkV6 && (bytes[0] & 0xFE) == 0xFC;
    }

    private static bool EsEnlaceLocal(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 169 && bytes[1] == 254;
        }

        // fe80::/10
        return ip.AddressFamily == AddressFamily.InterNetworkV6 &&
               bytes[0] == 0xFE &&
               (bytes[1] & 0xC0) == 0x80;
    }

    private static bool EsCualquiera(IPAddress ip) =>
        ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any);
}
