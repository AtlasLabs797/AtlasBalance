using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AtlasBalance.API.Data;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaConexiones;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AtlasBalance.API.Tests;

public class ChatGptOAuthServiceTests
{
    private const string ClientIdApp = "app_123";
    private const string UrlJwks = "https://auth.openai.com/.well-known/jwks.json";
    private const string UrlRevocar = "https://auth.openai.com/oauth/revoke";
    private const string ScopeCompleto = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";

    private sealed class OpenAiFalso : IDisposable
    {
        private readonly RSA _rsa = RSA.Create(2048);
        private readonly RSA _rsaAjena = RSA.Create(2048);

        public OpenAiFalso()
        {
            Clave = new RsaSecurityKey(_rsa) { KeyId = "test-key" };
            ClaveAjena = new RsaSecurityKey(_rsaAjena) { KeyId = "test-key" };
            Handler = new CapturingHandler(Responder);
        }

        public RsaSecurityKey Clave { get; }
        public RsaSecurityKey ClaveAjena { get; }
        public CapturingHandler Handler { get; }
        public List<string> Formularios { get; } = new();
        public string? Nonce { get; set; }
        public string? Audiencia { get; set; }
        public bool FirmaAjena { get; set; }
        public string Scope { get; set; } = ScopeCompleto;
        public HttpStatusCode EstadoToken { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode EstadoRevocacion { get; set; } = HttpStatusCode.OK;
        public int PeticionesRevocacion { get; private set; }

        private HttpResponseMessage Responder(HttpRequestMessage request)
        {
            var url = request.RequestUri!.ToString();

            if (url.Contains(".well-known/openid-configuration", StringComparison.Ordinal))
            {
                return Json($$"""{"jwks_uri":"{{UrlJwks}}","revocation_endpoint":"{{UrlRevocar}}"}""");
            }

            if (url == UrlJwks)
            {
                return Json(Jwks(_rsa));
            }

            if (url.Contains("api/accounts/oauth/token", StringComparison.Ordinal))
            {
                var cuerpo = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Formularios.Add(cuerpo);

                if (EstadoToken != HttpStatusCode.OK)
                {
                    return Json("""{"error":"invalid_grant"}""", EstadoToken);
                }

                return Json(JsonSerializer.Serialize(new
                {
                    access_token = "access-nuevo",
                    refresh_token = "refresh-nuevo",
                    id_token = CrearIdToken(),
                    token_type = "Bearer",
                    expires_in = 3600,
                    scope = Scope
                }));
            }

            if (url.Contains("oauth/revoke", StringComparison.Ordinal))
            {
                PeticionesRevocacion++;
                return new HttpResponseMessage(EstadoRevocacion);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        public string CrearIdToken() =>
            new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "https://auth.openai.com",
                Audience = Audiencia ?? ClientIdApp,
                Expires = DateTime.UtcNow.AddMinutes(10),
                SigningCredentials = new SigningCredentials(
                    FirmaAjena ? ClaveAjena : Clave,
                    SecurityAlgorithms.RsaSha256),
                Claims = new Dictionary<string, object>
                {
                    ["sub"] = "usuario-chatgpt",
                    ["email"] = "admin@atlasbalance.local",
                    ["nonce"] = Nonce ?? "nonce-desconocido"
                }
            });

        private static string Jwks(RSA rsa)
        {
            var parametros = rsa.ExportParameters(false);
            return JsonSerializer.Serialize(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA",
                        use = "sig",
                        kid = "test-key",
                        alg = "RS256",
                        n = Base64UrlEncoder.Encode(parametros.Modulus!),
                        e = Base64UrlEncoder.Encode(parametros.Exponent!)
                    }
                }
            });
        }

        public void Dispose()
        {
            _rsa.Dispose();
            _rsaAjena.Dispose();
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    private sealed class AuthHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public AuthHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name) =>
            new(_handler, disposeHandler: false) { BaseAddress = new Uri("https://auth.openai.com/") };
    }

    private static HttpResponseMessage Json(string contenido, HttpStatusCode estado = HttpStatusCode.OK) =>
        new(estado) { Content = new StringContent(contenido, Encoding.UTF8, "application/json") };

    private static AppDbContext BuildDbContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static ChatGptOAuthService BuildSut(OpenAiFalso openAi, AppDbContext db) =>
        new(
            new AuthHttpClientFactory(openAi.Handler),
            new MemoryCache(new MemoryCacheOptions()),
            new PlainTextSecretProtector(),
            db,
            NullLogger<ChatGptOAuthService>.Instance);

    private static Dictionary<string, string> Parametros(string url) =>
        QueryHelpers.ParseQuery(new Uri(url).Query)
            .ToDictionary(x => x.Key, x => x.Value.ToString(), StringComparer.Ordinal);

    private static string Callback(string state, string? clientId = ClientIdApp) =>
        $"http://127.0.0.1:1455/auth/callback?code=codigo-abc&state={Uri.EscapeDataString(state)}" +
        (clientId is null ? string.Empty : $"&client_id={clientId}");

    [Fact]
    public async Task IniciarAsync_Alta_Nueva_Envia_PKCE_Scope_Y_Host_Id()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);

        inicio.Url.Should().StartWith("https://auth.openai.com/api/accounts/authorize?");
        inicio.ExpiraEn.Should().BeAfter(DateTime.UtcNow);

        var parametros = Parametros(inicio.Url);
        parametros["client_id"].Should().Be("dynamic_agent_client");
        parametros["agent_name_hint"].Should().Be("Atlas Balance");
        parametros["response_type"].Should().Be("code");
        parametros["redirect_uri"].Should().Be("http://127.0.0.1:1455/auth/callback");
        parametros["resource"].Should().Be("https://api.openai.com/v1");
        parametros["scope"].Should().Be(ScopeCompleto);
        parametros["code_challenge_method"].Should().Be("S256");
        parametros["ext_agent_host_id"].Should().StartWith("urn:uuid:");
        parametros.Should().ContainKey("state");
        parametros.Should().ContainKey("nonce");

        // El host id se guarda una sola vez y es estable.
        var hostId = await db.Configuraciones.SingleAsync(x => x.Clave == "ia_oauth_host_id");
        hostId.Tipo.Should().Be("string");

        var segundo = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        Parametros(segundo.Url)["ext_agent_host_id"].Should().Be(hostId.Valor);
        (await db.Configuraciones.CountAsync(x => x.Clave == "ia_oauth_host_id")).Should().Be(1);
    }

    [Fact]
    public async Task CompletarAsync_Valida_Id_Token_Y_Devuelve_Las_Credenciales()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = parametros["nonce"];

        var tokens = await sut.CompletarAsync(usuarioId, Callback(parametros["state"]), CancellationToken.None);

        tokens.ClientId.Should().Be(ClientIdApp);
        tokens.Sub.Should().Be("usuario-chatgpt");
        tokens.Email.Should().Be("admin@atlasbalance.local");
        tokens.AccessToken.Should().Be("access-nuevo");
        tokens.RefreshToken.Should().Be("refresh-nuevo");
        tokens.ConexionId.Should().BeNull();
        tokens.ExpiraEn.Should().BeAfter(DateTime.UtcNow);

        // PKCE: el verificador enviado produce el challenge del inicio de sesion.
        var formulario = QueryHelpers.ParseQuery("?" + openAi.Formularios.Single())
            .ToDictionary(x => x.Key, x => x.Value.ToString(), StringComparer.Ordinal);
        formulario["grant_type"].Should().Be("authorization_code");
        formulario["code"].Should().Be("codigo-abc");
        formulario["client_id"].Should().Be(ClientIdApp);
        formulario["redirect_uri"].Should().Be("http://127.0.0.1:1455/auth/callback");
        formulario["resource"].Should().Be("https://api.openai.com/v1");
        formulario.Should().NotContainKey("client_secret");
        Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(formulario["code_verifier"])))
            .Should().Be(parametros["code_challenge"]);
    }

    [Fact]
    public async Task CompletarAsync_Admite_La_Direccion_Copiada_Sin_Http()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();
        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = parametros["nonce"];

        var tokens = await sut.CompletarAsync(
            usuarioId,
            Callback(parametros["state"])["http://".Length..],
            CancellationToken.None);

        tokens.ClientId.Should().Be(ClientIdApp);
    }

    [Fact]
    public async Task CompletarAsync_Con_Nonce_Malo_Falla()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = "otro-nonce";

        var act = () => sut.CompletarAsync(usuarioId, Callback(parametros["state"]), CancellationToken.None);

        await act.Should().ThrowAsync<IaProviderException>();
    }

    [Fact]
    public async Task CompletarAsync_Con_Audiencia_Mala_Falla()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = parametros["nonce"];
        openAi.Audiencia = "otra-app";

        var act = () => sut.CompletarAsync(usuarioId, Callback(parametros["state"]), CancellationToken.None);

        await act.Should().ThrowAsync<IaProviderException>();
    }

    [Fact]
    public async Task CompletarAsync_Con_Firma_Mala_Falla()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = parametros["nonce"];
        openAi.FirmaAjena = true;

        var act = () => sut.CompletarAsync(usuarioId, Callback(parametros["state"]), CancellationToken.None);

        await act.Should().ThrowAsync<IaProviderException>();
    }

    [Fact]
    public async Task CompletarAsync_Con_State_De_Otro_Usuario_Falla()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);

        var inicio = await sut.IniciarAsync(Guid.NewGuid(), null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);

        var act = () => sut.CompletarAsync(Guid.NewGuid(), Callback(parametros["state"]), CancellationToken.None);

        await act.Should().ThrowAsync<IaConfigurationException>()
            .WithMessage("El inicio de sesion ha caducado o ya se uso. Empieza de nuevo.");
    }

    [Fact]
    public async Task CompletarAsync_No_Permite_Reutilizar_El_State()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = parametros["nonce"];

        await sut.CompletarAsync(usuarioId, Callback(parametros["state"]), CancellationToken.None);

        var act = () => sut.CompletarAsync(usuarioId, Callback(parametros["state"]), CancellationToken.None);

        await act.Should().ThrowAsync<IaConfigurationException>()
            .WithMessage("El inicio de sesion ha caducado o ya se uso. Empieza de nuevo.");
    }

    [Fact]
    public async Task CompletarAsync_Sin_Permiso_Del_Plan_Falla()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso { Scope = "openid profile email offline_access" };
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = parametros["nonce"];

        var act = () => sut.CompletarAsync(usuarioId, Callback(parametros["state"]), CancellationToken.None);

        await act.Should().ThrowAsync<IaConfigurationException>()
            .WithMessage("No has autorizado usar tu plan de ChatGPT. Repite el inicio de sesion y acepta ese permiso.");
    }

    [Fact]
    public async Task CompletarAsync_Alta_Exige_Un_Client_Id_Distinto_Del_Dinamico()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = parametros["nonce"];

        var act = () => sut.CompletarAsync(usuarioId, Callback(parametros["state"], "dynamic_agent_client"), CancellationToken.None);

        await act.Should().ThrowAsync<IaConfigurationException>();
    }

    [Fact]
    public async Task CompletarAsync_Reautenticacion_Rechaza_Un_Client_Id_Distinto()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var conexion = new IaConexion
        {
            Id = Guid.NewGuid(),
            Nombre = "ChatGPT",
            Proveedor = "CHATGPT",
            OauthClientId = ClientIdApp,
            OauthSub = "usuario-chatgpt",
            CuentaEmail = "admin@atlasbalance.local",
            CredencialProtegida = "access",
            RefreshTokenProtegido = "refresh",
            IdTokenProtegido = "id-token",
            ModelosJson = "[]"
        };

        var inicio = await sut.IniciarAsync(usuarioId, conexion, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = parametros["nonce"];

        var parametrosInicio = Parametros(inicio.Url);
        parametrosInicio["client_id"].Should().Be(ClientIdApp);
        parametrosInicio.Should().NotContainKey("agent_name_hint");
        parametrosInicio["id_token_hint"].Should().Be("id-token");
        parametrosInicio["login_hint"].Should().Be("admin@atlasbalance.local");

        var act = () => sut.CompletarAsync(usuarioId, Callback(parametros["state"], "otra-app"), CancellationToken.None);

        await act.Should().ThrowAsync<IaConfigurationException>();
    }

    [Fact]
    public async Task CompletarAsync_Rechaza_Una_Url_Que_No_Es_La_De_Callback()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);

        var act = () => sut.CompletarAsync(Guid.NewGuid(), "https://evil.example.com/auth/callback?code=x&state=y", CancellationToken.None);

        await act.Should().ThrowAsync<IaConfigurationException>();
    }

    [Fact]
    public async Task CompletarAsync_Acepta_Solo_La_Query()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);
        openAi.Nonce = parametros["nonce"];

        var tokens = await sut.CompletarAsync(
            usuarioId,
            $"?code=codigo-abc&state={Uri.EscapeDataString(parametros["state"])}&client_id={ClientIdApp}",
            CancellationToken.None);

        tokens.Sub.Should().Be("usuario-chatgpt");
    }

    [Fact]
    public async Task CompletarAsync_Error_Access_Denied_Da_Mensaje_Propio()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);
        var usuarioId = Guid.NewGuid();

        var inicio = await sut.IniciarAsync(usuarioId, null, CancellationToken.None);
        var parametros = Parametros(inicio.Url);

        var act = () => sut.CompletarAsync(
            usuarioId,
            $"http://127.0.0.1:1455/auth/callback?error=access_denied&state={Uri.EscapeDataString(parametros["state"])}",
            CancellationToken.None);

        await act.Should().ThrowAsync<IaConfigurationException>()
            .WithMessage("Has rechazado el permiso en ChatGPT.");
    }

    [Fact]
    public async Task RefrescarAsync_Rota_El_Refresh_Token()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);

        var conexion = new IaConexion
        {
            Id = Guid.NewGuid(),
            Proveedor = "CHATGPT",
            OauthClientId = ClientIdApp,
            OauthSub = "usuario-chatgpt",
            RefreshTokenProtegido = "refresh-viejo",
            CredencialProtegida = "access-viejo"
        };

        var tokens = await sut.RefrescarAsync(conexion, CancellationToken.None);

        tokens.AccessToken.Should().Be("access-nuevo");
        tokens.RefreshToken.Should().Be("refresh-nuevo");

        var formulario = QueryHelpers.ParseQuery("?" + openAi.Formularios.Single())
            .ToDictionary(x => x.Key, x => x.Value.ToString(), StringComparer.Ordinal);
        formulario["grant_type"].Should().Be("refresh_token");
        formulario["refresh_token"].Should().Be("refresh-viejo");
        formulario.Should().NotContainKey("scope");
    }

    [Fact]
    public async Task RefrescarAsync_Con_Invalid_Grant_Pide_Reautenticacion()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso { EstadoToken = HttpStatusCode.BadRequest };
        var sut = BuildSut(openAi, db);

        var conexion = new IaConexion
        {
            Id = Guid.NewGuid(),
            Proveedor = "CHATGPT",
            OauthClientId = ClientIdApp,
            RefreshTokenProtegido = "refresh-viejo"
        };

        var act = () => sut.RefrescarAsync(conexion, CancellationToken.None);

        await act.Should().ThrowAsync<IaReautenticacionRequeridaException>();
    }

    [Fact]
    public async Task RefrescarAsync_Con_Error_Temporal_No_Borra_Las_Credenciales()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso { EstadoToken = HttpStatusCode.ServiceUnavailable };
        var sut = BuildSut(openAi, db);

        var conexion = new IaConexion
        {
            Id = Guid.NewGuid(),
            Proveedor = "CHATGPT",
            OauthClientId = ClientIdApp,
            RefreshTokenProtegido = "refresh-viejo"
        };

        var act = () => sut.RefrescarAsync(conexion, CancellationToken.None);

        await act.Should().ThrowAsync<IaProviderException>();
    }

    [Fact]
    public async Task RevocarAsync_Devuelve_True_Cuando_OpenAI_Acepta()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso();
        var sut = BuildSut(openAi, db);

        var conexion = new IaConexion
        {
            Id = Guid.NewGuid(),
            Proveedor = "CHATGPT",
            OauthClientId = ClientIdApp,
            RefreshTokenProtegido = "refresh-viejo"
        };

        (await sut.RevocarAsync(conexion, CancellationToken.None)).Should().BeTrue();
        openAi.PeticionesRevocacion.Should().Be(1);
    }

    [Fact]
    public async Task RevocarAsync_Reintenta_Una_Vez_Ante_5xx_Y_No_Lanza()
    {
        await using var db = BuildDbContext();
        using var openAi = new OpenAiFalso { EstadoRevocacion = HttpStatusCode.InternalServerError };
        var sut = BuildSut(openAi, db);

        var conexion = new IaConexion
        {
            Id = Guid.NewGuid(),
            Proveedor = "CHATGPT",
            OauthClientId = ClientIdApp,
            RefreshTokenProtegido = "refresh-viejo"
        };

        (await sut.RevocarAsync(conexion, CancellationToken.None)).Should().BeFalse();
        openAi.PeticionesRevocacion.Should().Be(2);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
