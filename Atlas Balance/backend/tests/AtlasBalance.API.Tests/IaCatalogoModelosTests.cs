using System.Net;
using System.Text;
using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaConexiones;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AtlasBalance.API.Tests;

public class IaCatalogoModelosTests
{
    private sealed record PeticionCapturada(string Url, bool TieneBearer, string? ApiKey, string? VersionAnthropic);

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public List<PeticionCapturada> Peticiones { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Peticiones.Add(new PeticionCapturada(
                request.RequestUri!.ToString(),
                request.Headers.Authorization is not null,
                request.Headers.TryGetValues("x-api-key", out var apiKey) ? apiKey.FirstOrDefault() : null,
                request.Headers.TryGetValues("anthropic-version", out var version) ? version.FirstOrDefault() : null));

            return Task.FromResult(_responder(request));
        }
    }

    private sealed class HandlerHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        private readonly Dictionary<string, Uri> _bases;

        public HandlerHttpClientFactory(HttpMessageHandler handler)
        {
            _handler = handler;
            _bases = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase)
            {
                ["openrouter"] = new Uri("https://openrouter.ai/api/v1/"),
                ["openai"] = new Uri("https://api.openai.com/v1/"),
                ["minimax"] = new Uri("https://api.minimax.io/v1/")
            };
        }

        public HttpClient CreateClient(string name)
        {
            var cliente = new HttpClient(_handler, disposeHandler: false);
            if (_bases.TryGetValue(name, out var baseUri))
            {
                cliente.BaseAddress = baseUri;
            }

            return cliente;
        }
    }

    private static HttpResponseMessage Json(string contenido, HttpStatusCode estado = HttpStatusCode.OK) =>
        new(estado) { Content = new StringContent(contenido, Encoding.UTF8, "application/json") };

    private static IaCatalogoModelos BuildSut(CapturingHandler handler) =>
        new(
            new HandlerHttpClientFactory(handler),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<IaCatalogoModelos>.Instance);

    [Fact]
    public async Task DetectarAsync_OpenRouter_Interpreta_Niveles_Y_Descarta_No_Textuales()
    {
        var catalogo = """
        {"data":[
          {"id":"openai/gpt-5","name":"GPT-5","context_length":400000,
           "architecture":{"output_modalities":["text"]},
           "supported_parameters":["temperature","reasoning"],
           "reasoning":{"supported_efforts":null,"default_effort":"medium"}},
          {"id":"google/gemini-imagen","name":"Imagen","architecture":{"output_modalities":["text","image"]}},
          {"id":"x/sin-razonamiento"}
        ]}
        """;

        var handler = new CapturingHandler(_ => Json(catalogo));
        var sut = BuildSut(handler);

        var modelos = await sut.DetectarAsync(IaProveedores.Buscar("OPENROUTER")!, null, "clave", CancellationToken.None);

        modelos.Select(x => x.Id).Should().BeEquivalentTo(["openai/gpt-5", "x/sin-razonamiento"]);

        var gpt = modelos.Single(x => x.Id == "openai/gpt-5");
        gpt.NivelesPensamiento.Should().Equal("auto", "off", "minimal", "low", "medium", "high", "xhigh");
        gpt.NivelPredeterminado.Should().Be("medium");
        gpt.OrigenNiveles.Should().Be("proveedor");
        gpt.AdmiteTemperatura.Should().BeTrue();
        gpt.ContextLength.Should().Be(400000);

        var sinRazonamiento = modelos.Single(x => x.Id == "x/sin-razonamiento");
        sinRazonamiento.NivelesPensamiento.Should().Equal("auto");
        sinRazonamiento.OrigenNiveles.Should().Be("proveedor");

        handler.Peticiones.Should().ContainSingle();
        handler.Peticiones[0].TieneBearer.Should().BeTrue();
    }

    [Fact]
    public async Task DetectarAsync_OpenRouter_Omite_Off_Cuando_El_Razonamiento_Es_Obligatorio()
    {
        var catalogo = """
        {"data":[{"id":"a/b","reasoning":{"supported_efforts":["low","none"],"mandatory":true}}]}
        """;

        var sut = BuildSut(new CapturingHandler(_ => Json(catalogo)));

        var modelos = await sut.DetectarAsync(IaProveedores.Buscar("OPENROUTER")!, null, "clave", CancellationToken.None);

        modelos.Single().NivelesPensamiento.Should().Equal("auto", "low");
    }

    [Fact]
    public async Task DetectarAsync_Traduce_None_A_Off()
    {
        var catalogo = """{"data":[{"id":"a/b","reasoning":{"supported_efforts":["none","high"]}}]}""";

        var sut = BuildSut(new CapturingHandler(_ => Json(catalogo)));

        var modelos = await sut.DetectarAsync(IaProveedores.Buscar("OPENROUTER")!, null, "clave", CancellationToken.None);

        modelos.Single().NivelesPensamiento.Should().Equal("auto", "off", "high");
    }

    [Fact]
    public async Task DetectarAsync_Con_Credencial_Rechazada_Lanza_IaCredencialRechazadaException()
    {
        var sut = BuildSut(new CapturingHandler(_ => Json("{\"error\":\"no\"}", HttpStatusCode.Unauthorized)));

        var act = () => sut.DetectarAsync(IaProveedores.Buscar("OPENAI")!, null, "mala", CancellationToken.None);

        await act.Should().ThrowAsync<IaCredencialRechazadaException>();
    }

    [Fact]
    public async Task DetectarAsync_Personalizado_Sin_Listado_Devuelve_Lista_Vacia()
    {
        var sut = BuildSut(new CapturingHandler(_ => Json("no encontrado", HttpStatusCode.NotFound)));

        var modelos = await sut.DetectarAsync(
            IaProveedores.Buscar("PERSONALIZADO")!,
            "https://mia.local/v1/",
            "clave",
            CancellationToken.None);

        modelos.Should().BeEmpty();
    }

    [Fact]
    public async Task DetectarAsync_Error_De_Red_Lanza_IaProviderException_Sin_Volcar_El_Cuerpo()
    {
        var sut = BuildSut(new CapturingHandler(_ => Json("{\"detalle\":\"secreto\"}", HttpStatusCode.InternalServerError)));

        var act = () => sut.DetectarAsync(IaProveedores.Buscar("OPENAI")!, null, "clave", CancellationToken.None);

        var ex = await act.Should().ThrowAsync<IaProviderException>();
        ex.Which.Message.Should().NotContain("secreto");
    }

    [Fact]
    public async Task DetectarAsync_Anthropic_Pagina_Y_Usa_Cabeceras_Propias()
    {
        var pagina1 = """
        {"data":[{"id":"claude-x","display_name":"Claude X","max_input_tokens":200000,
                  "capabilities":{"effort":{"supported":true,"low":{"supported":true},"high":{"supported":true},"max":{"supported":false}},
                                 "thinking":{"supported":true,"types":{"disabled":{"supported":true}}}}}],
         "has_more":true,"last_id":"claude-x"}
        """;

        var pagina2 = """
        {"data":[{"id":"claude-y","display_name":"Claude Y","capabilities":{"effort":{"supported":false}}}],
         "has_more":false,"last_id":"claude-y"}
        """;

        var handler = new CapturingHandler(request =>
            request.RequestUri!.Query.Contains("after_id", StringComparison.Ordinal) ? Json(pagina2) : Json(pagina1));

        var sut = BuildSut(handler);

        var modelos = await sut.DetectarAsync(IaProveedores.Buscar("ANTHROPIC")!, null, "clave", CancellationToken.None);

        modelos.Select(x => x.Id).Should().Equal("claude-x", "claude-y");
        modelos[0].NivelesPensamiento.Should().Equal("auto", "off", "low", "high");
        modelos[0].OrigenNiveles.Should().Be("proveedor");
        modelos[0].AdmiteTemperatura.Should().BeFalse();
        modelos[0].ContextLength.Should().Be(200000);
        modelos[1].NivelesPensamiento.Should().Equal("auto");

        handler.Peticiones.Should().HaveCount(2);
        handler.Peticiones[0].ApiKey.Should().Be("clave");
        handler.Peticiones[0].VersionAnthropic.Should().Be("2023-06-01");
        handler.Peticiones[0].TieneBearer.Should().BeFalse();
        handler.Peticiones[1].Url.Should().Contain("after_id=claude-x");
    }

    [Fact]
    public async Task DetectarAsync_ChatGpt_Filtra_Por_Visibilidad_Y_Usa_Referencia_Si_Faltan_Niveles()
    {
        var chatgpt = """
        {"models":[
          {"slug":"gpt-5","display_name":"GPT-5","visibility":"list","context_window":400000,
           "supported_reasoning_levels":[{"effort":"low"},{"effort":"high"}],"default_reasoning_level":"medium"},
          {"slug":"gpt-4o","display_name":"GPT-4o","visibility":"list"},
          {"slug":"interno","display_name":"Interno","visibility":"hidden"}
        ]}
        """;

        var referencia = """
        {"data":[{"id":"openai/gpt-4o","name":"GPT-4o","context_length":128000,
                  "supported_parameters":["temperature"],
                  "reasoning":{"supported_efforts":["low","medium"]}}]}
        """;

        var handler = new CapturingHandler(request =>
            request.Headers.Authorization is null ? Json(referencia) : Json(chatgpt));

        var sut = BuildSut(handler);

        var modelos = await sut.DetectarAsync(IaProveedores.Buscar("CHATGPT")!, null, "token", CancellationToken.None);

        modelos.Select(x => x.Id).Should().Equal("gpt-5", "gpt-4o");

        var gpt5 = modelos[0];
        gpt5.NivelesPensamiento.Should().Equal("auto", "low", "high");
        gpt5.OrigenNiveles.Should().Be("proveedor");
        gpt5.NivelPredeterminado.Should().Be("medium");

        var gpt4o = modelos[1];
        gpt4o.NivelesPensamiento.Should().Equal("auto", "low", "medium");
        gpt4o.OrigenNiveles.Should().Be("referencia");
        gpt4o.ContextLength.Should().Be(128000);
        gpt4o.AdmiteTemperatura.Should().BeFalse();
    }

    [Fact]
    public async Task DetectarAsync_Generico_Quita_Prefijo_Models_Y_Excluye_Modelos_De_No_Chat()
    {
        var catalogo = """
        {"data":[
          {"id":"models/gemini-2.5-pro"},
          {"id":"text-embedding-3-small"},
          {"id":"gpt-4o-2024-08-06"},
          {"id":"gpt-4o"},
          {"id":"gpt-4o"}
        ]}
        """;

        var referencia = """
        {"data":[{"id":"openai/gpt-4o","context_length":128000,"supported_parameters":["temperature"],
                  "reasoning":{"supported_efforts":["low"]}}]}
        """;

        var handler = new CapturingHandler(request =>
            request.Headers.Authorization is null ? Json(referencia) : Json(catalogo));

        var sut = BuildSut(handler);

        var modelos = await sut.DetectarAsync(IaProveedores.Buscar("OPENAI")!, null, "clave", CancellationToken.None);

        modelos.Select(x => x.Id).Should().Equal("gemini-2.5-pro", "gpt-4o-2024-08-06", "gpt-4o");

        // Coincide por id y, si no, quitando el sufijo de fecha.
        modelos[1].NivelesPensamiento.Should().Equal("auto", "low");
        modelos[1].OrigenNiveles.Should().Be("referencia");
        modelos[2].AdmiteTemperatura.Should().BeTrue();

        modelos[0].NivelesPensamiento.Should().Equal("auto");
        modelos[0].OrigenNiveles.Should().Be("desconocido");
        modelos[0].AdmiteTemperatura.Should().BeNull();
    }

    [Fact]
    public async Task DetectarAsync_Sin_Referencia_Deja_Solo_Auto_Y_Origen_Desconocido()
    {
        var catalogo = """{"data":[{"id":"gpt-4o"}]}""";

        var handler = new CapturingHandler(request =>
            request.Headers.Authorization is null
                ? Json("caido", HttpStatusCode.InternalServerError)
                : Json(catalogo));

        var sut = BuildSut(handler);

        var modelos = await sut.DetectarAsync(IaProveedores.Buscar("OPENAI")!, null, "clave", CancellationToken.None);

        var modelo = modelos.Single();
        modelo.NivelesPensamiento.Should().Equal("auto");
        modelo.OrigenNiveles.Should().Be("desconocido");
        modelo.AdmiteTemperatura.Should().BeNull();
    }

    [Fact]
    public async Task DetectarAsync_MiniMax_Usa_Los_Niveles_Fijos()
    {
        var catalogo = """{"data":[{"id":"MiniMax-M3"},{"id":"MiniMax-M2.7"},{"id":"MiniMax-M3.1-Flash"}]}""";

        var handler = new CapturingHandler(request =>
            request.Headers.Authorization is null ? Json("{\"data\":[]}") : Json(catalogo));

        var sut = BuildSut(handler);

        var modelos = await sut.DetectarAsync(IaProveedores.Buscar("MINIMAX")!, null, "clave", CancellationToken.None);

        modelos[0].NivelesPensamiento.Should().Equal("auto", "on", "off");
        modelos[0].OrigenNiveles.Should().Be("referencia");
        modelos[1].NivelesPensamiento.Should().Equal("auto");
        modelos[1].OrigenNiveles.Should().Be("referencia");
        modelos[2].OrigenNiveles.Should().Be("desconocido");
    }

    [Fact]
    public async Task DetectarAsync_Con_Un_200_Que_No_Es_Un_Catalogo_Falla()
    {
        var sut = BuildSut(new CapturingHandler(_ => Json("esto no es json")));

        var act = () => sut.DetectarAsync(IaProveedores.Buscar("OPENAI")!, null, "clave", CancellationToken.None);

        await act.Should().ThrowAsync<IaProviderException>();
    }
}
