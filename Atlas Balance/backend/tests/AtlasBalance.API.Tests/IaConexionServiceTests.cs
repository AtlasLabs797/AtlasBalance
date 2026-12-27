using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaConexiones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AtlasBalance.API.Tests;

public class IaConexionServiceTests
{
    private sealed class ProtectingSecretProtector : ISecretProtector
    {
        public string ProtectForStorage(string? value) =>
            string.IsNullOrWhiteSpace(value) ? string.Empty : "enc:" + value.Trim();

        public string? UnprotectFromStorage(string? storedValue) =>
            storedValue is null
                ? null
                : storedValue.StartsWith("enc:", StringComparison.Ordinal)
                    ? storedValue[4..]
                    : storedValue;

        public bool IsProtected(string? storedValue) =>
            storedValue?.StartsWith("enc:", StringComparison.Ordinal) == true;
    }

    private sealed class CatalogoFalso : IIaCatalogoModelos
    {
        public List<IaModeloInfo> Modelos { get; set; } = new();
        public Exception? Excepcion { get; set; }
        public int Llamadas { get; private set; }
        public string? UltimaCredencial { get; private set; }

        public Task<IReadOnlyList<IaModeloInfo>> DetectarAsync(
            IaProveedor proveedor,
            string? baseUrl,
            string credencial,
            CancellationToken ct)
        {
            Llamadas++;
            UltimaCredencial = credencial;
            return Excepcion is not null
                ? Task.FromException<IReadOnlyList<IaModeloInfo>>(Excepcion)
                : Task.FromResult<IReadOnlyList<IaModeloInfo>>(Modelos);
        }
    }

    private sealed class OauthFalso : IChatGptOAuthService
    {
        public int Refrescos { get; private set; }
        public int Revocaciones { get; private set; }
        public bool RevocarOk { get; set; } = true;
        public Exception? ExcepcionRefresco { get; set; }

        public ChatGptTokens Tokens { get; set; } = new(
            "app_123",
            "sub-1",
            "admin@atlasbalance.local",
            "access-nuevo",
            "refresh-nuevo",
            "id-nuevo",
            DateTime.UtcNow.AddHours(1),
            null);

        public Task<ChatGptInicioResultado> IniciarAsync(Guid usuarioId, IaConexion? reautenticar, CancellationToken ct) =>
            Task.FromResult(new ChatGptInicioResultado("https://auth.openai.com/authorize", DateTime.UtcNow.AddMinutes(10)));

        public Task<ChatGptTokens> CompletarAsync(Guid usuarioId, string callbackUrl, CancellationToken ct) =>
            Task.FromResult(Tokens);

        public Task<ChatGptTokens> RefrescarAsync(IaConexion conexion, CancellationToken ct)
        {
            Refrescos++;
            return ExcepcionRefresco is not null
                ? Task.FromException<ChatGptTokens>(ExcepcionRefresco)
                : Task.FromResult(Tokens with { ConexionId = conexion.Id });
        }

        public Task<bool> RevocarAsync(IaConexion conexion, CancellationToken ct)
        {
            Revocaciones++;
            return Task.FromResult(RevocarOk);
        }
    }

    private static AppDbContext BuildDbContext(string? nombre = null) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(nombre ?? Guid.NewGuid().ToString())
            .Options);

    private static IaConexionService BuildSut(
        AppDbContext db,
        CatalogoFalso catalogo,
        OauthFalso oauth,
        IServiceScopeFactory? scopeFactory = null) =>
        new(db, catalogo, oauth, new ProtectingSecretProtector(), scopeFactory);

    private static IaConexion Conexion(
        string proveedor,
        bool activa = false,
        string? modelo = "gpt-4o") =>
        new()
        {
            Id = Guid.NewGuid(),
            Nombre = proveedor,
            Proveedor = proveedor,
            Activa = activa,
            Modelo = modelo,
            CredencialProtegida = "enc:access-viejo",
            RefreshTokenProtegido = "enc:refresh-viejo",
            ModelosJson = "[]",
            FechaCreacion = DateTime.UtcNow
        };

    [Fact]
    public async Task CrearAsync_Con_Clave_Rechazada_No_Guarda_Nada()
    {
        await using var db = BuildDbContext();
        var catalogo = new CatalogoFalso { Excepcion = new IaCredencialRechazadaException("rechazada") };
        var sut = BuildSut(db, catalogo, new OauthFalso());

        var act = () => sut.CrearAsync(
            Guid.NewGuid(),
            new CrearIaConexionRequest { Proveedor = "OPENAI", ApiKey = "sk-mala" },
            CancellationToken.None);

        await act.Should().ThrowAsync<IaCredencialRechazadaException>();
        (await db.IaConexiones.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CrearAsync_Guarda_La_Credencial_Protegida_Y_La_Conexion_Inactiva()
    {
        await using var db = BuildDbContext();
        var catalogo = new CatalogoFalso
        {
            Modelos = [new IaModeloInfo { Id = "gpt-4o", Nombre = "GPT-4o", NivelesPensamiento = ["auto"] }]
        };
        var sut = BuildSut(db, catalogo, new OauthFalso());

        var respuesta = await sut.CrearAsync(
            Guid.NewGuid(),
            new CrearIaConexionRequest { Proveedor = "OPENAI", ApiKey = "sk-secreta" },
            CancellationToken.None);

        var fila = await db.IaConexiones.SingleAsync();
        fila.CredencialProtegida.Should().NotBe("sk-secreta");
        fila.CredencialProtegida.Should().StartWith("enc:");
        fila.Activa.Should().BeFalse();
        fila.Modelo.Should().BeNull();
        fila.Nombre.Should().Be("OpenAI");

        respuesta.TipoAutenticacion.Should().Be("api_key");
        respuesta.Modelos.Should().ContainSingle();
    }

    [Theory]
    [InlineData("PERSONALIZADO", "", true)]
    [InlineData("OPENAI", "", false)]
    [InlineData("OPENAI", "sk con espacio", false)]
    public async Task CrearAsync_Solo_Admite_Clave_Vacia_En_Un_Servidor_Propio(string proveedor, string clave, bool valida)
    {
        await using var db = BuildDbContext();
        var sut = BuildSut(db, new CatalogoFalso(), new OauthFalso());
        var peticion = new CrearIaConexionRequest
        {
            Proveedor = proveedor,
            ApiKey = clave,
            BaseUrl = proveedor == "PERSONALIZADO" ? "http://localhost:11434/v1/" : null
        };

        var act = () => sut.CrearAsync(Guid.NewGuid(), peticion, CancellationToken.None);

        if (valida)
        {
            await act.Should().NotThrowAsync();
        }
        else
        {
            await act.Should().ThrowAsync<IaConfigurationException>();
        }
    }

    [Fact]
    public async Task DetectarModelosAsync_De_ChatGpt_Refresca_Un_Token_Caducado()
    {
        await using var db = BuildDbContext();
        var conexion = Conexion("CHATGPT");
        conexion.TokenExpiraEn = DateTime.UtcNow.AddHours(-1);
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var catalogo = new CatalogoFalso { Modelos = [new IaModeloInfo { Id = "gpt-4o", Nombre = "gpt-4o" }] };
        var sut = BuildSut(db, catalogo, new OauthFalso());

        await sut.DetectarModelosAsync(conexion.Id, CancellationToken.None);

        catalogo.UltimaCredencial.Should().Be("access-nuevo");
        var fila = await db.IaConexiones.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        fila.RefreshTokenProtegido.Should().Be("enc:refresh-nuevo");
        fila.ModelosJson.Should().Contain("gpt-4o");
    }

    // V-03.04: si el modelo inicial ya no aparece en un catalogo no vacio, se
    // olvida (sin aviso ni UltimoError): el chat lo pedira explicito.
    [Fact]
    public async Task DetectarModelosAsync_Olvida_El_Modelo_Inicial_Que_Desaparecio()
    {
        await using var db = BuildDbContext();
        var conexion = Conexion("OPENAI", modelo: "gpt-4o");
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var catalogo = new CatalogoFalso { Modelos = [new IaModeloInfo { Id = "gpt-5", Nombre = "GPT-5" }] };
        var sut = BuildSut(db, catalogo, new OauthFalso());

        await sut.DetectarModelosAsync(conexion.Id, CancellationToken.None);

        var fila = await db.IaConexiones.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        fila.Modelo.Should().BeNull();
        fila.UltimoError.Should().BeNull();
    }

    [Fact]
    public async Task DetectarModelosAsync_Con_Clave_Rechazada_Pide_Reautenticar()
    {
        await using var db = BuildDbContext();
        var conexion = Conexion("OPENAI");
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var sut = BuildSut(db, new CatalogoFalso { Excepcion = new IaCredencialRechazadaException("no") }, new OauthFalso());

        var act = () => sut.DetectarModelosAsync(conexion.Id, CancellationToken.None);

        await act.Should().ThrowAsync<IaCredencialRechazadaException>();
        (await db.IaConexiones.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).Estado
            .Should().Be(EstadoIaConexion.RequiereReautenticacion);
    }

    // V-03.04: la conexion activa es general; activar una desactiva cualquier otra.
    [Fact]
    public async Task ActivarAsync_Desactiva_Cualquier_Otra_Activa()
    {
        await using var db = BuildDbContext();
        var activa = Conexion("OPENAI", activa: true);
        var otra = Conexion("OPENROUTER");
        db.IaConexiones.AddRange(activa, otra);
        await db.SaveChangesAsync();

        var sut = BuildSut(db, new CatalogoFalso(), new OauthFalso());

        var respuesta = await sut.ActivarAsync(otra.Id, CancellationToken.None);

        respuesta.Activa.Should().BeTrue();
        (await db.IaConexiones.AsNoTracking().SingleAsync(x => x.Id == activa.Id)).Activa.Should().BeFalse();
        (await db.IaConexiones.AsNoTracking().SingleAsync(x => x.Id == otra.Id)).Activa.Should().BeTrue();
    }

    [Fact]
    public async Task ActivarAsync_Desactiva_Una_ChatGpt_Al_Activar_Una_De_Clave_Api()
    {
        await using var db = BuildDbContext();
        var chatGpt = Conexion("CHATGPT", activa: true, modelo: null);
        var claveApi = Conexion("OPENAI", modelo: null);
        db.IaConexiones.AddRange(chatGpt, claveApi);
        await db.SaveChangesAsync();

        var sut = BuildSut(db, new CatalogoFalso(), new OauthFalso());

        await sut.ActivarAsync(claveApi.Id, CancellationToken.None);

        (await db.IaConexiones.AsNoTracking().SingleAsync(x => x.Id == chatGpt.Id)).Activa.Should().BeFalse();
        (await db.IaConexiones.AsNoTracking().SingleAsync(x => x.Id == claveApi.Id)).Activa.Should().BeTrue();
    }

    [Fact]
    public async Task ActivarAsync_No_Exige_Modelo_Elegido()
    {
        await using var db = BuildDbContext();
        var conexion = Conexion("OPENAI", modelo: null);
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync();

        var sut = BuildSut(db, new CatalogoFalso(), new OauthFalso());

        var respuesta = await sut.ActivarAsync(conexion.Id, CancellationToken.None);

        respuesta.Activa.Should().BeTrue();
    }

    // V-03.04: la conexion activa es la misma para todos los usuarios.
    [Fact]
    public async Task ResolverAsync_Devuelve_La_Activa_Para_Cualquier_Usuario()
    {
        await using var db = BuildDbContext();
        db.IaConexiones.AddRange(
            Conexion("CHATGPT", activa: true, modelo: "gpt-5"),
            Conexion("OPENAI", modelo: "gpt-4o"));
        await db.SaveChangesAsync();

        var sut = BuildSut(db, new CatalogoFalso(), new OauthFalso());

        var efectiva = await sut.ResolverAsync(CancellationToken.None);

        efectiva.Should().NotBeNull();
        efectiva!.Proveedor.Id.Should().Be("CHATGPT");
        efectiva.ModeloInicial.Should().Be("gpt-5");
    }

    [Fact]
    public async Task ResolverAsync_Devuelve_Null_Sin_Conexion_Activa()
    {
        await using var db = BuildDbContext();
        db.IaConexiones.Add(Conexion("OPENAI"));
        await db.SaveChangesAsync();

        var sut = BuildSut(db, new CatalogoFalso(), new OauthFalso());

        (await sut.ResolverAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ResolverAsync_Devuelve_Null_Si_El_Proveedor_No_Existe()
    {
        await using var db = BuildDbContext();
        db.IaConexiones.Add(Conexion("PROVEEDOR_INVENTADO", activa: true));
        await db.SaveChangesAsync();

        var sut = BuildSut(db, new CatalogoFalso(), new OauthFalso());

        (await sut.ResolverAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ObtenerCredencialAsync_Refresca_Rota_Y_Guarda()
    {
        await using var db = BuildDbContext();
        var conexion = Conexion("CHATGPT");
        conexion.TokenExpiraEn = DateTime.UtcNow.AddMinutes(1);
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync();

        var oauth = new OauthFalso();
        var sut = BuildSut(db, new CatalogoFalso(), oauth);

        var credencial = await sut.ObtenerCredencialAsync(conexion.Id, CancellationToken.None);

        credencial.Should().Be("access-nuevo");
        oauth.Refrescos.Should().Be(1);

        var fila = await db.IaConexiones.AsNoTracking().SingleAsync();
        fila.CredencialProtegida.Should().Be("enc:access-nuevo");
        fila.RefreshTokenProtegido.Should().Be("enc:refresh-nuevo");
        fila.IdTokenProtegido.Should().Be("enc:id-nuevo");
        fila.TokenExpiraEn.Should().BeAfter(DateTime.UtcNow.AddMinutes(30));
    }

    [Fact]
    public async Task ObtenerCredencialAsync_No_Refresca_Si_El_Token_Aun_Vale()
    {
        await using var db = BuildDbContext();
        var conexion = Conexion("CHATGPT");
        conexion.TokenExpiraEn = DateTime.UtcNow.AddHours(1);
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync();

        var oauth = new OauthFalso();
        var sut = BuildSut(db, new CatalogoFalso(), oauth);

        var credencial = await sut.ObtenerCredencialAsync(conexion.Id, CancellationToken.None);

        credencial.Should().Be("access-viejo");
        oauth.Refrescos.Should().Be(0);
    }

    [Fact]
    public async Task ObtenerCredencialAsync_Concurrente_Refresca_Una_Sola_Vez()
    {
        var nombre = Guid.NewGuid().ToString();
        await using var db = BuildDbContext(nombre);

        var servicios = new ServiceCollection();
        servicios.AddDbContext<AppDbContext>(opciones => opciones.UseInMemoryDatabase(nombre));
        var proveedor = servicios.BuildServiceProvider();

        var conexion = Conexion("CHATGPT");
        conexion.TokenExpiraEn = DateTime.UtcNow.AddMinutes(1);
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync();

        var oauth = new OauthFalso();
        var sut = BuildSut(db, new CatalogoFalso(), oauth, proveedor.GetRequiredService<IServiceScopeFactory>());

        var resultados = await Task.WhenAll(
            sut.ObtenerCredencialAsync(conexion.Id, CancellationToken.None),
            sut.ObtenerCredencialAsync(conexion.Id, CancellationToken.None));

        oauth.Refrescos.Should().Be(1);
        resultados.Should().AllBe("access-nuevo");
    }

    [Fact]
    public async Task ObtenerCredencialAsync_Con_Invalid_Grant_Marca_Reautenticacion()
    {
        await using var db = BuildDbContext();
        var conexion = Conexion("CHATGPT");
        conexion.TokenExpiraEn = DateTime.UtcNow.AddMinutes(1);
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync();

        var oauth = new OauthFalso
        {
            ExcepcionRefresco = new IaReautenticacionRequeridaException("La sesion de ChatGPT ha caducado.")
        };
        var sut = BuildSut(db, new CatalogoFalso(), oauth);

        var act = () => sut.ObtenerCredencialAsync(conexion.Id, CancellationToken.None);

        await act.Should().ThrowAsync<IaReautenticacionRequeridaException>();

        var fila = await db.IaConexiones.AsNoTracking().SingleAsync();
        fila.Estado.Should().Be(EstadoIaConexion.RequiereReautenticacion);
        fila.UltimoError.Should().Be("La sesion de ChatGPT ha caducado.");
    }

    [Fact]
    public async Task EliminarAsync_Borra_La_Fila_Y_Avisa_Si_No_Se_Confirmo_La_Revocacion()
    {
        await using var db = BuildDbContext();
        var conexion = Conexion("CHATGPT");
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync();

        var oauth = new OauthFalso { RevocarOk = false };
        var sut = BuildSut(db, new CatalogoFalso(), oauth);

        var resultado = await sut.EliminarAsync(conexion.Id, CancellationToken.None);

        resultado.Should().NotBeNull();
        resultado!.Aviso.Should().NotBeNullOrWhiteSpace();
        oauth.Revocaciones.Should().Be(1);
        (await db.IaConexiones.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task EliminarAsync_Devuelve_Null_Si_No_Existe()
    {
        await using var db = BuildDbContext();
        var sut = BuildSut(db, new CatalogoFalso(), new OauthFalso());

        (await sut.EliminarAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task MarcarErrorAsync_Y_LimpiarErrorAsync_Solo_Escriben_Cuando_Hay_Error()
    {
        await using var db = BuildDbContext();
        var conexion = Conexion("OPENAI");
        db.IaConexiones.Add(conexion);
        await db.SaveChangesAsync();

        var sut = BuildSut(db, new CatalogoFalso(), new OauthFalso());

        await sut.MarcarErrorAsync(conexion.Id, false, "El proveedor no respondio.", CancellationToken.None);
        var conError = await db.IaConexiones.AsNoTracking().SingleAsync();
        conError.Estado.Should().Be(EstadoIaConexion.Error);
        conError.UltimoError.Should().Be("El proveedor no respondio.");

        await sut.LimpiarErrorAsync(conexion.Id, CancellationToken.None);
        var limpio = await db.IaConexiones.AsNoTracking().SingleAsync();
        limpio.Estado.Should().Be(EstadoIaConexion.Conectada);
        limpio.UltimoError.Should().BeNull();
    }
}
