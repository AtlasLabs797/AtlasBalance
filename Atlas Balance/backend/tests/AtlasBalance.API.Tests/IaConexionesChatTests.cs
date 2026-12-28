using System.Net;
using System.Text;
using System.Text.Json;
using AtlasBalance.API.Caching;
using AtlasBalance.API.Constants;
using AtlasBalance.API.Controllers;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaConexiones;
using AtlasBalance.API.Services.IaPlanner;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AtlasBalance.API.Tests;

// V-03.04: el chat y el planificador usan las conexiones de IA. Estos tests
// cubren el contrato nuevo: protocolo por proveedor, credencial de la conexion,
// reintento sin ajustes, marcado de reautenticacion, plan de ChatGPT y reglas
// de modelo/nivel por usuario.
public class IaConexionesChatTests
{
    private const string RespuestaChat =
        "{\"choices\":[{\"message\":{\"content\":\"Seguros detectados: 100,00 EUR.\"}}],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":20}}";

    private const string RespuestaSseChatGpt =
        "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Seguros detectados: 100,00 EUR.\"}\n\n" +
        "data: {\"type\":\"response.completed\",\"response\":{\"model\":\"gpt-5\",\"usage\":{\"input_tokens\":120,\"output_tokens\":20}}}\n\n";

    private static AppDbContext BuildDbContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static AtlasAiService BuildSut(AppDbContext db, IHttpClientFactory http) =>
        new(
            db,
            http,
            new PlainTextSecretProtector(),
            new UserAccessService(db, new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance), Options.Create(new CachingOptions())),
            TestAuditService.Create(db),
            NullLogger<AtlasAiService>.Instance);

    private static AtlasAiService BuildSut(AppDbContext db, IHttpClientFactory http, IIntentPlanner planner) =>
        new(
            db,
            http,
            new PlainTextSecretProtector(),
            new UserAccessService(db, new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance), Options.Create(new CachingOptions())),
            TestAuditService.Create(db),
            NullLogger<AtlasAiService>.Instance,
            planner,
            new PlanExecutor(),
            new FinancialToolsService(
                db,
                new UserAccessService(db, new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance), Options.Create(new CachingOptions()))),
            new DocumentationHelpService(string.Empty),
            new InMemoryConversationMemory());

    private static UserAccessScope AdminScope(Guid userId) => new()
    {
        UserId = userId,
        IsAdmin = true,
        HasPermissions = true,
        HasGlobalAccess = true
    };

    private static async Task<Guid> SeedUsuarioAsync(AppDbContext db, bool puedeUsarIa = true)
    {
        var userId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = $"ia.conexiones.{userId:N}@atlasbalance.local",
            NombreCompleto = "IA Conexiones",
            PasswordHash = "hash",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PuedeUsarIa = puedeUsarIa
        });

        // La clave es unica: solo se siembra una vez por contexto.
        if (!db.Configuraciones.Local.Any(x => x.Clave == "ai_enabled"))
        {
            db.Configuraciones.AddRange(
                new Configuracion { Clave = "ai_enabled", Valor = "true", Tipo = "bool", Descripcion = "IA habilitada" },
                new Configuracion { Clave = "ai_max_output_tokens", Valor = "100", Tipo = "int", Descripcion = "Salida" },
                new Configuracion { Clave = "ai_max_context_rows", Valor = "5", Tipo = "int", Descripcion = "Contexto" });
        }

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return userId;
    }

    [Fact]
    public async Task Chat_Por_ChatGpt_Usa_Responses_Sin_Temperature_Ni_Max_Output_Tokens()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        var conexion = IaConexionTestSeed.Agregar(db, "CHATGPT", "gpt-5", niveles: ["auto", "low", "medium", "high"]);
        // El token OAuth debe seguir vigente: si no, ObtenerCredencialAsync refresca.
        conexion.TokenExpiraEn = DateTime.UtcNow.AddHours(1);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaSseChatGpt));
        var sut = BuildSut(db, http);

        var result = await sut.AskAsync(AdminScope(userId), "Resumen de gastos", "127.0.0.1", TestContext.Current.CancellationToken);

        result.Respuesta.Should().Be("Seguros detectados: 100,00 EUR.");
        result.Provider.Should().Be("CHATGPT");
        http.LastUrl.Should().EndWith("responses");
        http.LastPayload.Should().NotContain("temperature");
        http.LastPayload.Should().NotContain("max_output_tokens");
        http.LastPayload.Should().Contain("\"stream\":true");
        var audit = await db.Auditorias.SingleAsync(x => x.TipoAccion == AuditActions.IaConsulta, TestContext.Current.CancellationToken);
        audit.DetallesJson.Should().Contain("\"conexion_id\"");
    }

    [Fact]
    public async Task Chat_Por_Anthropic_Usa_Messages_Y_Normaliza_La_Respuesta()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        IaConexionTestSeed.Agregar(db, "ANTHROPIC", "claude-sonnet-4", apiKey: "sk-ant-test", niveles: ["auto", "low", "high"]);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var cuerpo = "{\"model\":\"claude-sonnet-4\",\"content\":[{\"type\":\"thinking\",\"thinking\":\"interno\"},{\"type\":\"text\",\"text\":\"Seguros detectados: 100,00 EUR.\"}],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":120,\"output_tokens\":20}}";
        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, cuerpo));
        var sut = BuildSut(db, http);

        var result = await sut.AskAsync(AdminScope(userId), "Resumen de gastos", "127.0.0.1", TestContext.Current.CancellationToken);

        result.Respuesta.Should().Be("Seguros detectados: 100,00 EUR.");
        result.Respuesta.Should().NotContain("interno");
        result.Provider.Should().Be("ANTHROPIC");
        http.LastUrl.Should().EndWith("messages");
        http.LastPayload.Should().Contain("\"max_tokens\"");
    }

    [Fact]
    public async Task Chat_Reintenta_Una_Vez_Sin_Ajustes_Tras_Un_400()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        IaConexionTestSeed.Agregar(db, "OPENAI", "gpt-4o-mini");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory(
            (HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"unsupported parameter\"}}"),
            (HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http);

        var result = await sut.AskAsync(
            AdminScope(userId),
            "Resumen de gastos",
            "127.0.0.1",
            TestContext.Current.CancellationToken,
            requestedThinkingMode: "high");

        http.RequestCount.Should().Be(2);
        http.Payloads[0].Should().Contain("\"reasoning_effort\":\"high\"");
        http.Payloads[1].Should().NotContain("reasoning_effort");
        http.Payloads[1].Should().NotContain("temperature");
        result.ThinkingModeAplicado.Should().Be("auto");
    }

    [Fact]
    public async Task Chat_Con_401_Marca_La_Conexion_Para_Reautenticar()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        var conexion = IaConexionTestSeed.Agregar(db, "OPENAI", "gpt-4o-mini");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.Unauthorized, "{\"error\":\"invalid api key sk-secreta\"}"));
        var sut = BuildSut(db, http);

        var act = () => sut.AskAsync(AdminScope(userId), "Resumen de gastos", "127.0.0.1", TestContext.Current.CancellationToken);

        var excepcion = await act.Should().ThrowAsync<IaProviderException>();
        excepcion.Which.Message.Should().NotContain("sk-secreta");
        (await db.IaConexiones.AsNoTracking().SingleAsync(x => x.Id == conexion.Id, TestContext.Current.CancellationToken))
            .Estado.Should().Be(EstadoIaConexion.RequiereReautenticacion);
    }

    [Fact]
    public async Task Chat_Con_403_Marca_Error_Pero_No_Pide_Reautenticar()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        var conexion = IaConexionTestSeed.Agregar(db, "OPENAI", "gpt-4o-mini");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.Forbidden, "{\"error\":\"region not supported\"}"));
        var sut = BuildSut(db, http);

        var act = () => sut.AskAsync(AdminScope(userId), "Resumen de gastos", "127.0.0.1", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<IaProviderException>();
        (await db.IaConexiones.AsNoTracking().SingleAsync(x => x.Id == conexion.Id, TestContext.Current.CancellationToken))
            .Estado.Should().Be(EstadoIaConexion.Error);
    }

    [Theory]
    [InlineData("subscription_sharing_usage_limit_exceeded", "Se ha alcanzado el limite de uso del plan de ChatGPT conectado. Un administrador puede revisarlo en https://chatgpt.com/settings/usage.")]
    [InlineData("subscription_sharing_user_not_eligible", "El plan de ChatGPT conectado no permite usar la IA desde otras aplicaciones.")]
    [InlineData("subscription_sharing_usage_unavailable", "ChatGPT no esta disponible ahora mismo. Reintenta en unos minutos.")]
    [InlineData("subscription_sharing_user_unavailable", "ChatGPT no esta disponible ahora mismo. Reintenta en unos minutos.")]
    public async Task Chat_Traduce_Los_Codigos_De_Plan_De_ChatGpt(string codigo, string mensajeEsperado)
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        var conexion = IaConexionTestSeed.Agregar(db, "CHATGPT", "gpt-5");
        conexion.TokenExpiraEn = DateTime.UtcNow.AddHours(1);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory(
            (HttpStatusCode.BadRequest, $"{{\"error\":{{\"code\":\"{codigo}\",\"message\":\"detalle interno\"}}}}"));
        var sut = BuildSut(db, http);

        var act = () => sut.AskAsync(AdminScope(userId), "Resumen de gastos", "127.0.0.1", TestContext.Current.CancellationToken);

        var excepcion = await act.Should().ThrowAsync<IaProviderException>();
        excepcion.Which.Message.Should().Be(mensajeEsperado);
        excepcion.Which.Message.Should().NotContain("detalle interno");
    }

    // V-03.04: la conexion activa es general; la usan todos los usuarios con permiso.
    [Fact]
    public async Task Dos_Usuarios_Distintos_Usan_La_Misma_Conexion()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        var otroId = await SeedUsuarioAsync(db);
        var conexion = IaConexionTestSeed.Agregar(db, "CHATGPT", "gpt-5");
        conexion.TokenExpiraEn = DateTime.UtcNow.AddHours(1);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory(
            (HttpStatusCode.OK, RespuestaSseChatGpt),
            (HttpStatusCode.OK, RespuestaSseChatGpt));
        var sut = BuildSut(db, http);

        var propio = await sut.AskAsync(AdminScope(userId), "Resumen de gastos", "127.0.0.1", TestContext.Current.CancellationToken);
        propio.Provider.Should().Be("CHATGPT");

        var ajeno = await sut.AskAsync(AdminScope(otroId), "Resumen de gastos", "127.0.0.1", TestContext.Current.CancellationToken);
        ajeno.Provider.Should().Be("CHATGPT");

        http.RequestCount.Should().Be(2);
        (await db.IaConexiones.AsNoTracking().CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    // Nombres JSON que leen las pantallas (types/index.ts). Los e2e usan una API
    // simulada y no detectarian un cambio de nombre aqui.
    [Fact]
    public void El_Json_De_Ia_Usa_Los_Nombres_Que_Lee_El_Frontend()
    {
        var opciones = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower
        };
        string Json(object valor) => System.Text.Json.JsonSerializer.Serialize(valor, opciones);

        Json(new IaConfigResponse { Modelos = [new IaModeloChatDto()] }).Should()
            .ContainAll("\"usa_plan_chatgpt\"", "\"modelos\"", "\"niveles_pensamiento\"", "\"gratuito\"",
                "\"conexion_nombre\"", "\"usuario_puede_usar\"", "\"mensaje_estado\"", "\"permite_retencion_datos\"");
        Json(new IaConexionResponse()).Should()
            .ContainAll("\"proveedor_nombre\"", "\"tipo_autenticacion\"", "\"ultimo_error\"", "\"cuenta_email\"",
                "\"modelos_actualizados_en\"", "\"activa\"");
        Json(new IaProveedorDto()).Should().Contain("\"requiere_url\"");
        Json(new IntegrationTokenListItemResponse()).Should().Contain("\"anonimizar_nombres\"");
        System.Text.Json.JsonSerializer.Deserialize<IaChatRequest>(
            "{\"pregunta\":\"x\",\"model\":\"m\",\"thinking_mode\":\"low\"}", opciones)!
            .ThinkingMode.Should().Be("low");
    }

    // "o1" no pasa la validacion de formato de OpenRouter: manda el catalogo.
    [Theory]
    [InlineData("gpt-4o-mini")]
    [InlineData("o1")]
    public async Task Se_Puede_Pedir_Cualquier_Modelo_Detectado(string modelo)
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        IaConexionTestSeed.Agregar(
            db,
            "OPENAI",
            "gpt-4o",
            catalogo: Catalogo(("gpt-4o", ["auto", "low"]), (modelo, ["auto", "low"])));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http);

        var result = await sut.AskAsync(
            AdminScope(userId),
            "Resumen de gastos",
            "127.0.0.1",
            TestContext.Current.CancellationToken,
            modelo);

        result.Model.Should().Be(modelo);
        http.LastPayload.Should().Contain($"\"model\":\"{modelo}\"");
        http.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Un_Modelo_No_Detectado_Se_Rechaza_Sin_Llamar_Al_Proveedor()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        IaConexionTestSeed.Agregar(db, "OPENAI", "gpt-4o");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http);

        var act = () => sut.AskAsync(
            AdminScope(userId),
            "Resumen de gastos",
            "127.0.0.1",
            TestContext.Current.CancellationToken,
            "gpt-4o-mini");

        await act.Should().ThrowAsync<IaConfigurationException>()
            .WithMessage("*No puedes usar ese modelo*");
        http.RequestCount.Should().Be(0);
        var audit = await db.Auditorias.SingleAsync(TestContext.Current.CancellationToken);
        audit.DetallesJson.Should().Contain("requested_model_not_allowed");
    }

    [Fact]
    public async Task Un_Modelo_Gratuito_Sin_Autorizacion_No_Aparece_En_Config_Ni_Se_Puede_Pedir()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        IaConexionTestSeed.Agregar(
            db,
            "OPENROUTER",
            AiConfiguration.OpenRouterAutoModel,
            catalogo: Catalogo(
                (AiConfiguration.OpenRouterAutoModel, ["auto"]),
                ("qwen/qwen3-coder:free", ["auto"])));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http);

        var config = await sut.GetConfigAsync(AdminScope(userId), TestContext.Current.CancellationToken);
        config.Modelos.Select(x => x.Id).Should().NotContain("qwen/qwen3-coder:free");
        config.Modelos.Select(x => x.Id).Should().Contain(AiConfiguration.OpenRouterAutoModel);

        var act = () => sut.AskAsync(
            AdminScope(userId),
            "Resumen de gastos",
            "127.0.0.1",
            TestContext.Current.CancellationToken,
            "qwen/qwen3-coder:free");

        await act.Should().ThrowAsync<IaConfigurationException>()
            .WithMessage("*No puedes usar ese modelo*");
        http.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Un_Modelo_Gratuito_Con_Autorizacion_Se_Puede_Pedir()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        db.Configuraciones.Add(new Configuracion
        {
            Clave = "ai_allow_data_retention",
            Valor = "true",
            Tipo = "bool",
            Descripcion = "Permitir modelos gratuitos"
        });
        IaConexionTestSeed.Agregar(
            db,
            "OPENROUTER",
            AiConfiguration.OpenRouterAutoModel,
            catalogo: Catalogo(
                (AiConfiguration.OpenRouterAutoModel, ["auto"]),
                ("qwen/qwen3-coder:free", ["auto"])));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http);

        var config = await sut.GetConfigAsync(AdminScope(userId), TestContext.Current.CancellationToken);
        config.Modelos.Should().Contain(x => x.Id == "qwen/qwen3-coder:free" && x.Gratuito);

        var result = await sut.AskAsync(
            AdminScope(userId),
            "Resumen de gastos",
            "127.0.0.1",
            TestContext.Current.CancellationToken,
            "qwen/qwen3-coder:free");

        result.Model.Should().Be("qwen/qwen3-coder:free");
        http.LastPayload.Should().Contain("\"model\":\"qwen/qwen3-coder:free\"");
        http.LastPayload.Should().NotContain("\"zdr\"");
    }

    [Fact]
    public async Task El_Nivel_Valido_Del_Modelo_Pedido_Llega_A_La_Peticion()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        IaConexionTestSeed.Agregar(
            db,
            "OPENAI",
            "gpt-4o",
            catalogo: Catalogo(
                ("gpt-4o", ["auto", "low"]),
                ("gpt-5", ["auto", "low", "medium", "high"])));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http);

        var result = await sut.AskAsync(
            AdminScope(userId),
            "Resumen de gastos",
            "127.0.0.1",
            TestContext.Current.CancellationToken,
            "gpt-5",
            null,
            "high");

        result.ThinkingModeAplicado.Should().Be("high");
        http.LastPayload.Should().Contain("\"reasoning_effort\":\"high\"");
    }

    [Fact]
    public async Task Un_Nivel_No_Admitido_Por_El_Modelo_Pedido_Se_Degrada_A_Auto()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        IaConexionTestSeed.Agregar(
            db,
            "OPENAI",
            "gpt-5",
            catalogo: Catalogo(
                ("gpt-4o", ["auto", "low"]),
                ("gpt-5", ["auto", "low", "medium", "high"])));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http);

        var result = await sut.AskAsync(
            AdminScope(userId),
            "Resumen de gastos",
            "127.0.0.1",
            TestContext.Current.CancellationToken,
            "gpt-4o",
            null,
            "high");

        result.ThinkingModeAplicado.Should().Be("auto");
        http.LastPayload.Should().NotContain("reasoning_effort");
        var audit = await db.Auditorias.SingleAsync(
            x => x.TipoAccion == AuditActions.IaConsultaBloqueada,
            TestContext.Current.CancellationToken);
        audit.DetallesJson.Should().Contain("rejected_thinking_mode");
    }

    [Fact]
    public async Task Sin_Modelo_La_Respuesta_Local_Funciona_Y_La_Del_Proveedor_Da_El_Mensaje()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        IaConexionTestSeed.Agregar(db, "OPENAI", null);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http);

        var local = await sut.AskAsync(
            AdminScope(userId),
            "Que significa el saldo de una cuenta?",
            "127.0.0.1",
            TestContext.Current.CancellationToken);

        local.Origen.Should().Be("local");
        http.RequestCount.Should().Be(0);

        var act = () => sut.AskAsync(
            AdminScope(userId),
            "Resumen de gastos",
            "127.0.0.1",
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<IaConfigurationException>()
            .WithMessage("Elige un modelo de IA junto a la caja del chat.");
        http.RequestCount.Should().Be(0);
        var audit = await db.Auditorias.SingleAsync(
            x => x.TipoAccion == AuditActions.IaConsultaBloqueada,
            TestContext.Current.CancellationToken);
        audit.DetallesJson.Should().Contain("missing_model");
    }

    [Fact]
    public async Task El_Planificador_Semantico_Usa_El_Modelo_Pedido()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        IaConexionTestSeed.Agregar(
            db,
            "OPENAI",
            "gpt-4o",
            catalogo: Catalogo(("gpt-4o", ["auto"]), ("gpt-4o-mini", ["auto"])));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var semantico = new CapturandoSemanticPlannerClient();
        var planner = new IntentPlanner(semantico, NullLogger<IntentPlanner>.Instance);
        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http, planner);

        await sut.AskAsync(
            AdminScope(userId),
            "Resumen de gastos",
            "127.0.0.1",
            TestContext.Current.CancellationToken,
            "gpt-4o-mini");

        semantico.Modelo.Should().Be("gpt-4o-mini");
    }

    private static IReadOnlyList<IaModeloInfo> Catalogo(params (string Id, string[] Niveles)[] modelos) =>
        modelos
            .Select(x => new IaModeloInfo
            {
                Id = x.Id,
                Nombre = x.Id,
                NivelesPensamiento = x.Niveles.ToList(),
                OrigenNiveles = IaOrigenNiveles.Proveedor
            })
            .ToList();

    private sealed class CapturandoSemanticPlannerClient : ISemanticPlannerClient
    {
        public string? Modelo { get; private set; }

        public Task<SemanticPlanResponse> PlanToJsonAsync(
            string pregunta,
            IReadOnlyList<string> allowedOperations,
            CancellationToken cancellationToken,
            string? modelo = null,
            AiPseudonymMap? pseudonyms = null)
        {
            Modelo = modelo;
            return Task.FromResult(new SemanticPlanResponse(null, false));
        }
    }

    [Fact]
    public async Task El_Plan_De_ChatGpt_No_Tiene_Coste_Pero_Si_Cuenta_Peticiones()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        db.Configuraciones.AddRange(
            new Configuracion { Clave = "ai_input_cost_per_1m_tokens_eur", Valor = "1000", Tipo = "decimal", Descripcion = "Coste entrada" },
            new Configuracion { Clave = "ai_output_cost_per_1m_tokens_eur", Valor = "1000", Tipo = "decimal", Descripcion = "Coste salida" });
        var conexion = IaConexionTestSeed.Agregar(db, "CHATGPT", "gpt-5");
        conexion.TokenExpiraEn = DateTime.UtcNow.AddHours(1);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaSseChatGpt));
        var sut = BuildSut(db, http);

        var result = await sut.AskAsync(AdminScope(userId), "Resumen de gastos", "127.0.0.1", TestContext.Current.CancellationToken);

        result.CosteEstimadoEur.Should().Be(0m);
        var uso = await db.IaUsoUsuarios.SingleAsync(x => x.UsuarioId == userId, TestContext.Current.CancellationToken);
        uso.Requests.Should().Be(1);
        uso.CosteEstimadoEur.Should().Be(0m);
    }

    [Fact]
    public async Task Una_Conexion_En_Reautenticacion_No_Llega_Al_Proveedor()
    {
        await using var db = BuildDbContext();
        var userId = await SeedUsuarioAsync(db);
        // El nombre de una conexion ChatGPT lleva el correo de la cuenta.
        var conexion = IaConexionTestSeed.Agregar(db, "OPENAI", "gpt-4o", nombre: "ChatGPT (persona@ejemplo.test)");
        conexion.Estado = EstadoIaConexion.RequiereReautenticacion;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var http = new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat));
        var sut = BuildSut(db, http);

        var act = () => sut.AskAsync(AdminScope(userId), "Resumen de gastos", "127.0.0.1", TestContext.Current.CancellationToken);

        var excepcion = await act.Should().ThrowAsync<IaConfigurationException>()
            .WithMessage("La conexion con OpenAI ha caducado*");
        excepcion.Which.Message.Should().NotContain("@");
        http.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Update_De_Configuracion_Acepta_Desactivar_La_Retencion_Sin_Modelos_Gratuitos()
    {
        await using var db = BuildDbContext();
        IaConexionTestSeed.Agregar(db, "OPENROUTER", AiConfiguration.OpenRouterAutoModel);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var controller = BuildConfiguracionController(db);
        var result = await controller.Update(BuildUpdateRequest(permiteRetencionDatos: false), TestContext.Current.CancellationToken);

        result.Should().BeOfType<OkObjectResult>();
    }

    private static UpdateConfiguracionRequest BuildUpdateRequest(bool permiteRetencionDatos) => new()
    {
        Smtp = new UpdateSmtpConfigRequest
        {
            Host = "smtp.local",
            Port = 587,
            User = "user",
            Password = "",
            From = "noreply@test.local"
        },
        General = new UpdateGeneralConfigRequest
        {
            AppBaseUrl = "https://app.local",
            AppUpdateCheckUrl = ConfigurationDefaults.UpdateCheckUrl,
            BackupPath = "C:\\backups",
            ExportPath = "C:\\exports"
        },
        Dashboard = new UpdateDashboardConfigRequest(),
        Ia = new UpdateIaConfigRequest { Habilitada = true, PermiteRetencionDatos = permiteRetencionDatos }
    };

    private static ConfiguracionController BuildConfiguracionController(AppDbContext db)
    {
        var userId = Guid.NewGuid();
        var userAccess = new UserAccessService(
            db,
            new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance),
            Options.Create(new CachingOptions()));

        var controller = new ConfiguracionController(
            db,
            new NoOpEmailService(),
            TestAuditService.Create(db),
            NullLogger<ConfiguracionController>.Instance,
            new PlainTextSecretProtector(),
            new SmtpTestRateLimit(),
            BuildSut(db, new SecuenciaHttpClientFactory((HttpStatusCode.OK, RespuestaChat))),
            userAccess);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId.ToString()),
                    new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, nameof(RolUsuario.ADMIN))
                ], "TestAuth"))
            }
        };

        return controller;
    }

    private sealed class NoOpEmailService : IEmailService
    {
        public Task SendAccountLockedAsync(IReadOnlyList<string> recipients, DateTime lockedAtUtc, int lockMinutes, string? ipSummary, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendSaldoBajoAlertAsync(
            IReadOnlyList<string> recipients,
            string titularNombre,
            string cuentaNombre,
            Guid cuentaId,
            string divisa,
            decimal saldoActual,
            decimal saldoMinimo,
            string? conceptoUltimoMovimiento,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendTestEmailAsync(string recipient, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendSecurityAlertAsync(
            IReadOnlyList<string> recipients,
            string regla,
            string severidad,
            string resumen,
            IReadOnlyList<string> detalles,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendPlazoFijoVencimientoAsync(
            IReadOnlyList<string> recipients,
            string titularNombre,
            string cuentaNombre,
            Guid cuentaId,
            DateOnly fechaVencimiento,
            EstadoPlazoFijo estado,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SecuenciaHttpClientFactory : IHttpClientFactory
    {
        private readonly List<(HttpStatusCode Estado, string Cuerpo)> _respuestas;
        private readonly Handler _handler;

        public SecuenciaHttpClientFactory(params (HttpStatusCode Estado, string Cuerpo)[] respuestas)
        {
            _respuestas = respuestas.ToList();
            _handler = new Handler(this);
        }

        public List<string> Payloads { get; } = [];
        public List<string> Urls { get; } = [];
        public int RequestCount => Payloads.Count;
        public string LastPayload => Payloads.LastOrDefault() ?? string.Empty;
        public string LastUrl => Urls.LastOrDefault() ?? string.Empty;

        public HttpClient CreateClient(string name) => new(_handler)
        {
            BaseAddress = new Uri("https://ia.test/v1/")
        };

        private sealed class Handler : HttpMessageHandler
        {
            private readonly SecuenciaHttpClientFactory _owner;

            public Handler(SecuenciaHttpClientFactory owner) => _owner = owner;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                _owner.Urls.Add(request.RequestUri?.ToString() ?? string.Empty);
                _owner.Payloads.Add(request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken));

                var indice = Math.Min(_owner.Payloads.Count - 1, _owner._respuestas.Count - 1);
                var (estado, cuerpo) = _owner._respuestas[indice];
                return new HttpResponseMessage(estado)
                {
                    Content = new StringContent(cuerpo, Encoding.UTF8, "application/json")
                };
            }
        }
    }
}
