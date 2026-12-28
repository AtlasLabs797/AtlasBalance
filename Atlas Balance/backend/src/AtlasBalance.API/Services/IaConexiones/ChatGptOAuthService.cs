using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AtlasBalance.API.Data;
using AtlasBalance.API.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AtlasBalance.API.Services.IaConexiones;

public sealed record ChatGptInicioResultado(string Url, DateTime ExpiraEn);

public sealed record ChatGptTokens(
    string ClientId,
    string Sub,
    string? Email,
    string AccessToken,
    string RefreshToken,
    string IdToken,
    DateTime ExpiraEn,
    Guid? ConexionId);

public interface IChatGptOAuthService
{
    Task<ChatGptInicioResultado> IniciarAsync(Guid usuarioId, IaConexion? reautenticar, CancellationToken ct);
    Task<ChatGptTokens> CompletarAsync(Guid usuarioId, string callbackUrl, CancellationToken ct);
    Task<ChatGptTokens> RefrescarAsync(IaConexion conexion, CancellationToken ct);
    Task<bool> RevocarAsync(IaConexion conexion, CancellationToken ct);
}

/// <summary>
/// Flujo oficial "Sign in with ChatGPT" para apps locales: PKCE + nonce, sin
/// secreto de cliente, con validacion del id_token contra el JWKS del emisor.
/// </summary>
public sealed class ChatGptOAuthService : IChatGptOAuthService
{
    private const string ClienteHttp = "openai-auth";
    private const string UrlAuthorize = "https://auth.openai.com/api/accounts/authorize";
    private const string RutaToken = "api/accounts/oauth/token";
    private const string RutaDescubrimiento = ".well-known/openid-configuration";
    private const string RedirectUri = "http://127.0.0.1:1455/auth/callback";
    private const string Resource = "https://api.openai.com/v1";
    private const string Scope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    private const string ScopePlan = "chatgpt.tokens.use.direct";
    private const string ClientIdDinamico = "dynamic_agent_client";
    private const string AgentNameHint = "Atlas Balance";
    private const string Issuer = "https://auth.openai.com";
    private const string ClaveHostId = "ia_oauth_host_id";
    private const string PrefijoIntento = "ia-oauth-intento:";
    private const string ClaveDescubrimiento = "ia-oauth-descubrimiento";
    private const string ClaveJwks = "ia-oauth-jwks";

    private static readonly TimeSpan DuracionIntento = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TtlDescubrimiento = TimeSpan.FromHours(1);

    private static readonly string[] AlgoritmosPermitidos =
        ["RS256", "RS384", "RS512", "ES256", "ES384", "PS256"];

    private static readonly string[] CodigosReautenticacion =
    [
        "invalid_grant",
        "invalid_refresh_token",
        "token_expired",
        "refresh_token_expired",
        "refresh_token_invalidated",
        "refresh_token_reused"
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ISecretProtector _secretProtector;
    private readonly AppDbContext _dbContext;
    private readonly ILogger<ChatGptOAuthService> _logger;

    public ChatGptOAuthService(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ISecretProtector secretProtector,
        AppDbContext dbContext,
        ILogger<ChatGptOAuthService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _secretProtector = secretProtector;
        _dbContext = dbContext;
        _logger = logger;
    }

    private sealed record IntentoOAuth(
        Guid UsuarioId,
        Guid? ConexionId,
        string? ClientIdEsperado,
        string Verifier,
        string Nonce);

    private sealed record Descubrimiento(string JwksUri, string? RevocationEndpoint);

    public async Task<ChatGptInicioResultado> IniciarAsync(
        Guid usuarioId,
        IaConexion? reautenticar,
        CancellationToken ct)
    {
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        string clientId;
        if (reautenticar is null)
        {
            clientId = ClientIdDinamico;
        }
        else
        {
            clientId = reautenticar.OauthClientId
                       ?? throw new IaConfigurationException("Esta conexion no tiene un cliente de ChatGPT asociado. Conecta una nueva.");
        }

        var hostId = await ObtenerHostIdAsync(ct);

        var parametros = new List<KeyValuePair<string, string>>
        {
            new("response_type", "code"),
            new("client_id", clientId),
            new("redirect_uri", RedirectUri),
            new("scope", Scope),
            new("resource", Resource),
            new("state", state),
            new("nonce", nonce),
            new("code_challenge", challenge),
            new("code_challenge_method", "S256"),
            new("ext_agent_host_id", hostId)
        };

        if (reautenticar is null)
        {
            parametros.Add(new KeyValuePair<string, string>("agent_name_hint", AgentNameHint));
        }
        else
        {
            var idToken = Desproteger(reautenticar.IdTokenProtegido);
            if (!string.IsNullOrWhiteSpace(idToken))
            {
                parametros.Add(new KeyValuePair<string, string>("id_token_hint", idToken));
            }

            if (!string.IsNullOrWhiteSpace(reautenticar.CuentaEmail))
            {
                parametros.Add(new KeyValuePair<string, string>("login_hint", reautenticar.CuentaEmail));
            }
        }

        var query = string.Join("&", parametros.Select(x => $"{x.Key}={Uri.EscapeDataString(x.Value)}"));
        var url = $"{UrlAuthorize}?{query}";

        _cache.Set(
            PrefijoIntento + state,
            new IntentoOAuth(usuarioId, reautenticar?.Id, reautenticar?.OauthClientId, verifier, nonce),
            DuracionIntento);

        // La URL lleva state y nonce: no se registra en logs.
        return new ChatGptInicioResultado(url, DateTime.UtcNow.Add(DuracionIntento));
    }

    public async Task<ChatGptTokens> CompletarAsync(Guid usuarioId, string callbackUrl, CancellationToken ct)
    {
        var (code, state, clientIdCallback, error) = ExtraerParametros(callbackUrl);

        // Un solo uso: el intento se consume aunque no sea del usuario que llama.
        IntentoOAuth? intento = null;
        if (!string.IsNullOrWhiteSpace(state) && _cache.TryGetValue(PrefijoIntento + state, out IntentoOAuth? almacenado))
        {
            intento = almacenado;
            _cache.Remove(PrefijoIntento + state);
        }

        if (intento is null || intento.UsuarioId != usuarioId)
        {
            throw new IaConfigurationException("El inicio de sesion ha caducado o ya se uso. Empieza de nuevo.");
        }

        if (string.Equals(error, "access_denied", StringComparison.Ordinal))
        {
            throw new IaConfigurationException("Has rechazado el permiso en ChatGPT.");
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            throw new IaConfigurationException("El inicio de sesion no devolvio un codigo de autorizacion. Empieza de nuevo.");
        }

        string clientId;
        if (intento.ConexionId is null)
        {
            if (string.IsNullOrWhiteSpace(clientIdCallback) ||
                string.Equals(clientIdCallback, ClientIdDinamico, StringComparison.Ordinal))
            {
                throw new IaConfigurationException("No se pudo identificar la aplicacion de ChatGPT. Empieza de nuevo.");
            }

            clientId = clientIdCallback!;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(clientIdCallback) &&
                !string.Equals(clientIdCallback, intento.ClientIdEsperado, StringComparison.Ordinal))
            {
                throw new IaConfigurationException("El inicio de sesion no corresponde a esta conexion. Empieza de nuevo.");
            }

            clientId = intento.ClientIdEsperado
                       ?? throw new IaConfigurationException("Esta conexion no tiene un cliente de ChatGPT asociado. Conecta una nueva.");
        }

        var formulario = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code!,
            ["code_verifier"] = intento.Verifier,
            ["redirect_uri"] = RedirectUri,
            ["resource"] = Resource
        };

        var (estado, cuerpo) = await EnviarFormularioAsync(RutaToken, formulario, ct);
        if (estado != HttpStatusCode.OK)
        {
            throw new IaProviderException("No se pudo completar el inicio de sesion con ChatGPT. Reintenta en unos segundos.");
        }

        var tokens = LeerTokens(cuerpo);
        if (tokens.Scope is null || !tokens.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(ScopePlan, StringComparer.Ordinal))
        {
            throw new IaConfigurationException("No has autorizado usar tu plan de ChatGPT. Repite el inicio de sesion y acepta ese permiso.");
        }

        if (string.IsNullOrWhiteSpace(tokens.IdToken))
        {
            throw new IaProviderException("ChatGPT no devolvio el token de identidad. Reintenta el inicio de sesion.");
        }

        var (sub, email) = await ValidarIdTokenAsync(tokens.IdToken!, clientId, intento.Nonce, ct);

        return new ChatGptTokens(
            clientId,
            sub,
            email,
            tokens.AccessToken,
            tokens.RefreshToken ?? string.Empty,
            tokens.IdToken!,
            DateTime.UtcNow.AddSeconds(tokens.ExpiresIn),
            intento.ConexionId);
    }

    public async Task<ChatGptTokens> RefrescarAsync(IaConexion conexion, CancellationToken ct)
    {
        var refreshToken = Desproteger(conexion.RefreshTokenProtegido);
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            throw new IaReautenticacionRequeridaException("La sesion de ChatGPT ya no es valida. Vuelve a iniciar sesion.");
        }

        var clientId = conexion.OauthClientId;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new IaReautenticacionRequeridaException("La sesion de ChatGPT ya no es valida. Vuelve a iniciar sesion.");
        }

        var formulario = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = clientId!,
            ["refresh_token"] = refreshToken,
            ["resource"] = Resource
        };

        var (estado, cuerpo) = await EnviarFormularioAsync(RutaToken, formulario, ct);
        if (estado != HttpStatusCode.OK)
        {
            var codigo = ExtraerCodigoError(cuerpo);
            if ((int)estado < 500 && codigo is not null && CodigosReautenticacion.Contains(codigo, StringComparer.Ordinal))
            {
                throw new IaReautenticacionRequeridaException("La sesion de ChatGPT ha caducado. Vuelve a iniciar sesion.");
            }

            // Fallo temporal: no se borran las credenciales.
            throw new IaProviderException("ChatGPT no pudo renovar la sesion. Reintenta en unos segundos.");
        }

        var tokens = LeerTokens(cuerpo);
        return new ChatGptTokens(
            clientId!,
            conexion.OauthSub ?? string.Empty,
            conexion.CuentaEmail,
            tokens.AccessToken,
            tokens.RefreshToken ?? refreshToken,
            tokens.IdToken ?? string.Empty,
            DateTime.UtcNow.AddSeconds(tokens.ExpiresIn),
            conexion.Id);
    }

    public async Task<bool> RevocarAsync(IaConexion conexion, CancellationToken ct)
    {
        try
        {
            var descubrimiento = await ObtenerDescubrimientoAsync(forzarRefresco: false, ct);
            if (string.IsNullOrWhiteSpace(descubrimiento.RevocationEndpoint))
            {
                return false;
            }

            var token = Desproteger(conexion.RefreshTokenProtegido);
            if (string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            var formulario = new Dictionary<string, string>
            {
                ["token"] = token,
                ["token_type_hint"] = "refresh_token",
                ["client_id"] = conexion.OauthClientId ?? string.Empty
            };

            var cliente = _httpClientFactory.CreateClient(ClienteHttp);

            // Un reintento ante red o 5xx: la revocacion no es idempotente del lado del admin.
            for (var intento = 0; intento < 2; intento++)
            {
                try
                {
                    using var peticion = new HttpRequestMessage(HttpMethod.Post, descubrimiento.RevocationEndpoint)
                    {
                        Content = new FormUrlEncodedContent(formulario)
                    };

                    using var respuesta = await cliente.SendAsync(peticion, ct);
                    if (respuesta.IsSuccessStatusCode)
                    {
                        return true;
                    }

                    if ((int)respuesta.StatusCode < 500 || intento == 1)
                    {
                        return false;
                    }
                }
                catch (HttpRequestException)
                {
                    if (intento == 1)
                    {
                        return false;
                    }
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (intento == 1)
                    {
                        return false;
                    }
                }
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("No se pudo revocar el acceso de ChatGPT ({Tipo}).", ex.GetType().Name);
            return false;
        }
    }

    private async Task<string> ObtenerHostIdAsync(CancellationToken ct)
    {
        var fila = await _dbContext.Configuraciones
            .FirstOrDefaultAsync(x => x.Clave == ClaveHostId, ct);

        if (fila is not null && !string.IsNullOrWhiteSpace(fila.Valor))
        {
            return fila.Valor;
        }

        var valor = $"urn:uuid:{Guid.NewGuid()}";
        if (fila is null)
        {
            _dbContext.Configuraciones.Add(new Configuracion
            {
                Clave = ClaveHostId,
                Valor = valor,
                Tipo = "string",
                Descripcion = "Identificador estable del host para el inicio de sesion con ChatGPT."
            });
        }
        else
        {
            fila.Valor = valor;
            fila.Tipo = "string";
        }

        await _dbContext.SaveChangesAsync(ct);
        return valor;
    }

    private async Task<(HttpStatusCode Estado, string Cuerpo)> EnviarFormularioAsync(
        string ruta,
        Dictionary<string, string> formulario,
        CancellationToken ct)
    {
        var cliente = _httpClientFactory.CreateClient(ClienteHttp);
        using var peticion = new HttpRequestMessage(HttpMethod.Post, ruta)
        {
            Content = new FormUrlEncodedContent(formulario)
        };
        peticion.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var respuesta = await EnviarAsync(cliente, peticion, ct);
        var cuerpo = await respuesta.Content.ReadAsStringAsync(ct);
        return (respuesta.StatusCode, cuerpo);
    }

    // Los fallos de red se traducen aqui: sin esto el controlador responderia 500.
    private static async Task<HttpResponseMessage> EnviarAsync(
        HttpClient cliente,
        HttpRequestMessage peticion,
        CancellationToken ct)
    {
        try
        {
            return await cliente.SendAsync(peticion, ct);
        }
        catch (HttpRequestException)
        {
            throw new IaProviderException("No se pudo conectar con ChatGPT. Reintenta en unos segundos.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IaProviderException("ChatGPT tardo demasiado en responder. Reintenta en unos segundos.");
        }
    }

    private static (string? Code, string? State, string? ClientId, string? Error) ExtraerParametros(string? callbackUrl)
    {
        var recortada = callbackUrl?.Trim() ?? string.Empty;
        if (recortada.Length == 0)
        {
            throw new IaConfigurationException("Pega la URL a la que te llevo el navegador.");
        }

        // Los navegadores ocultan "http://" y a veces se copia sin el.
        if (recortada.StartsWith("127.0.0.1:1455/", StringComparison.Ordinal))
        {
            recortada = "http://" + recortada;
        }

        string query;
        if (Uri.TryCreate(recortada, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme != Uri.UriSchemeHttp ||
                !string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                uri.Port != 1455 ||
                !string.Equals(uri.AbsolutePath, "/auth/callback", StringComparison.Ordinal))
            {
                throw new IaConfigurationException("La URL pegada no es la del inicio de sesion de ChatGPT.");
            }

            query = uri.Query;
        }
        else if (recortada.StartsWith('?'))
        {
            query = recortada;
        }
        else if (recortada.Contains('='))
        {
            query = "?" + recortada;
        }
        else
        {
            throw new IaConfigurationException("La URL pegada no es valida.");
        }

        var valores = QueryHelpers.ParseQuery(query);
        return (
            valores.TryGetValue("code", out var code) ? code.ToString() : null,
            valores.TryGetValue("state", out var state) ? state.ToString() : null,
            valores.TryGetValue("client_id", out var clientId) ? clientId.ToString() : null,
            valores.TryGetValue("error", out var error) ? error.ToString() : null);
    }

    private async Task<(string Sub, string? Email)> ValidarIdTokenAsync(
        string idToken,
        string clientId,
        string nonce,
        CancellationToken ct)
    {
        var claves = await ObtenerClavesAsync(forzarRefresco: false, ct);
        var resultado = await ValidarConClavesAsync(idToken, clientId, claves);

        if (!resultado.IsValid && resultado.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            // Clave rotada en OpenAI: se refresca el JWKS una vez.
            claves = await ObtenerClavesAsync(forzarRefresco: true, ct);
            resultado = await ValidarConClavesAsync(idToken, clientId, claves);
        }

        if (!resultado.IsValid)
        {
            throw new IaProviderException("No se pudo validar la identidad devuelta por ChatGPT.");
        }

        var claims = resultado.Claims;
        var nonceReal = claims.TryGetValue("nonce", out var valorNonce) ? valorNonce?.ToString() : null;
        if (!string.Equals(nonceReal, nonce, StringComparison.Ordinal))
        {
            throw new IaProviderException("No se pudo validar la identidad devuelta por ChatGPT.");
        }

        var sub = claims.TryGetValue("sub", out var valorSub) ? valorSub?.ToString() : null;
        if (string.IsNullOrWhiteSpace(sub))
        {
            throw new IaProviderException("ChatGPT no devolvio el identificador de la cuenta.");
        }

        var email = claims.TryGetValue("email", out var valorEmail) ? valorEmail?.ToString() : null;
        return (sub!, email);
    }

    private static Task<TokenValidationResult> ValidarConClavesAsync(
        string idToken,
        string clientId,
        IEnumerable<SecurityKey> claves)
    {
        var handler = new JsonWebTokenHandler();
        var parametros = new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = clientId,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            ClockSkew = TimeSpan.FromSeconds(60),
            IssuerSigningKeys = claves,
            ValidAlgorithms = AlgoritmosPermitidos
        };

        return handler.ValidateTokenAsync(idToken, parametros);
    }

    private async Task<IReadOnlyList<SecurityKey>> ObtenerClavesAsync(bool forzarRefresco, CancellationToken ct)
    {
        if (!forzarRefresco &&
            _cache.TryGetValue(ClaveJwks, out IReadOnlyList<SecurityKey>? cacheadas) &&
            cacheadas is not null)
        {
            return cacheadas;
        }

        var descubrimiento = await ObtenerDescubrimientoAsync(forzarRefresco, ct);
        var cliente = _httpClientFactory.CreateClient(ClienteHttp);
        using var peticion = new HttpRequestMessage(HttpMethod.Get, descubrimiento.JwksUri);
        using var respuesta = await EnviarAsync(cliente, peticion, ct);
        if (!respuesta.IsSuccessStatusCode)
        {
            throw new IaProviderException("No se pudieron descargar las claves de firma de ChatGPT.");
        }

        var cuerpo = await respuesta.Content.ReadAsStringAsync(ct);
        var claves = new JsonWebKeySet(cuerpo).GetSigningKeys().ToList();
        _cache.Set(ClaveJwks, (IReadOnlyList<SecurityKey>)claves, TtlDescubrimiento);
        return claves;
    }

    private async Task<Descubrimiento> ObtenerDescubrimientoAsync(bool forzarRefresco, CancellationToken ct)
    {
        if (!forzarRefresco &&
            _cache.TryGetValue(ClaveDescubrimiento, out Descubrimiento? cacheado) &&
            cacheado is not null)
        {
            return cacheado;
        }

        var cliente = _httpClientFactory.CreateClient(ClienteHttp);
        using var peticion = new HttpRequestMessage(HttpMethod.Get, RutaDescubrimiento);
        using var respuesta = await EnviarAsync(cliente, peticion, ct);
        if (!respuesta.IsSuccessStatusCode)
        {
            throw new IaProviderException("No se pudo consultar la configuracion de ChatGPT.");
        }

        var cuerpo = await respuesta.Content.ReadAsStringAsync(ct);
        using var documento = JsonDocument.Parse(cuerpo);
        var root = documento.RootElement;

        var jwksUri = root.TryGetProperty("jwks_uri", out var jwks) && jwks.ValueKind == JsonValueKind.String
            ? jwks.GetString()
            : null;

        if (!EsUrlOpenAi(jwksUri))
        {
            throw new IaProviderException("La configuracion de ChatGPT no expone un JWKS valido.");
        }

        string? revocacion = null;
        if (root.TryGetProperty("revocation_endpoint", out var endpoint) &&
            endpoint.ValueKind == JsonValueKind.String &&
            EsUrlOpenAi(endpoint.GetString()))
        {
            revocacion = endpoint.GetString();
        }

        var resultado = new Descubrimiento(jwksUri!, revocacion);
        _cache.Set(ClaveDescubrimiento, resultado, TtlDescubrimiento);
        return resultado;
    }

    private static bool EsUrlOpenAi(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("openai.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".openai.com", StringComparison.OrdinalIgnoreCase));

    private static (string AccessToken, string? RefreshToken, string? IdToken, int ExpiresIn, string? Scope) LeerTokens(string cuerpo)
    {
        JsonDocument documento;
        try
        {
            documento = JsonDocument.Parse(cuerpo);
        }
        catch (JsonException)
        {
            throw new IaProviderException("ChatGPT devolvio una respuesta que no se pudo procesar.");
        }

        using (documento)
        {
            var root = documento.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new IaProviderException("ChatGPT devolvio una respuesta que no se pudo procesar.");
            }

            var accessToken = ObtenerTexto(root, "access_token");
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new IaProviderException("ChatGPT no devolvio un token de acceso.");
            }

            var expiresIn = root.TryGetProperty("expires_in", out var expira) &&
                            expira.ValueKind == JsonValueKind.Number &&
                            expira.TryGetInt32(out var segundos)
                ? segundos
                : 3600;

            return (
                accessToken!,
                ObtenerTexto(root, "refresh_token"),
                ObtenerTexto(root, "id_token"),
                expiresIn,
                ObtenerTexto(root, "scope"));
        }
    }

    // El codigo puede venir en `error` (string) o en `error.code`.
    private static string? ExtraerCodigoError(string cuerpo)
    {
        JsonDocument documento;
        try
        {
            documento = JsonDocument.Parse(cuerpo);
        }
        catch (JsonException)
        {
            return null;
        }

        using (documento)
        {
            var root = documento.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error))
            {
                return null;
            }

            if (error.ValueKind == JsonValueKind.String)
            {
                return error.GetString()?.Trim();
            }

            return error.ValueKind == JsonValueKind.Object ? ObtenerTexto(error, "code") : null;
        }
    }

    private string? Desproteger(string? valor)
    {
        try
        {
            return _secretProtector.UnprotectFromStorage(valor);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string? ObtenerTexto(JsonElement elemento, string propiedad) =>
        elemento.ValueKind == JsonValueKind.Object &&
        elemento.TryGetProperty(propiedad, out var valor) &&
        valor.ValueKind == JsonValueKind.String
            ? valor.GetString()
            : null;

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
