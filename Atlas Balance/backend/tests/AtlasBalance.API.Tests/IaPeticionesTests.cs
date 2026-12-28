using System.Text.Json;
using AtlasBalance.API.Services.IaConexiones;
using FluentAssertions;
using Xunit;

namespace AtlasBalance.API.Tests;

public class IaPeticionesTests
{
    private static IaPeticion Peticion(
        string proveedor,
        string modelo,
        IaModeloInfo? info = null,
        string nivel = "auto",
        bool sinAjustes = false) =>
        new(
            IaProveedores.Buscar(proveedor)!,
            null,
            modelo,
            info,
            "credencial-secreta",
            "eres el asistente",
            ["pregunta", "contexto"],
            nivel,
            700,
            0.1,
            sinAjustes);

    private static IaModeloInfo Info(string id, params string[] niveles) => new()
    {
        Id = id,
        Nombre = id,
        NivelesPensamiento = [.. niveles],
        OrigenNiveles = "proveedor"
    };

    private static async Task<JsonElement> CuerpoAsync(HttpRequestMessage request)
    {
        var json = await request.Content!.ReadAsStringAsync();
        return JsonDocument.Parse(json).RootElement;
    }

    [Theory]
    [InlineData("minimal", 2000)]
    [InlineData("low", 2000)]
    [InlineData("auto", 8000)]
    [InlineData("on", 8000)]
    [InlineData("medium", 8000)]
    [InlineData("high", 16000)]
    [InlineData("xhigh", 24000)]
    [InlineData("max", 32000)]
    [InlineData("off", 0)]
    public void ReservaRazonamiento_Segun_Nivel(string nivel, int esperado)
    {
        var info = Info("modelo", "auto", "low", "medium", "high", "xhigh", "max", "minimal", "on", "off");

        IaPeticiones.ReservaRazonamiento(info, nivel).Should().Be(esperado);
    }

    [Fact]
    public void ReservaRazonamiento_Es_Cero_Si_El_Modelo_Solo_Tiene_Auto()
    {
        IaPeticiones.ReservaRazonamiento(Info("modelo", "auto"), "high").Should().Be(0);
        IaPeticiones.ReservaRazonamiento(null, "high").Should().Be(0);
    }

    [Fact]
    public void ReservaRazonamiento_MiniMax_M31_Flash_En_Auto_Reserva_Como_Max()
    {
        var info = Info("MiniMax-M3.1-Flash", "auto", "low", "medium", "high", "xhigh", "max");

        IaPeticiones.ReservaRazonamiento(info, "auto").Should().Be(32000);
    }

    [Fact]
    public async Task Crear_OpenRouter_Conserva_Cabeceras_Razonamiento_Y_Privacidad()
    {
        var info = Info("openai/gpt-5", "auto", "low", "medium", "high");

        using var request = IaPeticiones.Crear(Peticion("OPENROUTER", "openai/gpt-5", info, "high"));
        var cuerpo = await CuerpoAsync(request);

        request.Headers.TryGetValues("X-OpenRouter-Title", out var titulo).Should().BeTrue();
        titulo!.Single().Should().Be("Atlas Balance");
        request.Headers.TryGetValues("X-Title", out _).Should().BeTrue();
        request.Headers.Authorization!.ToString().Should().Be("Bearer credencial-secreta");

        cuerpo.GetProperty("model").GetString().Should().Be("openai/gpt-5");
        cuerpo.GetProperty("reasoning").GetProperty("effort").GetString().Should().Be("high");
        cuerpo.GetProperty("temperature").GetDouble().Should().Be(0.1);
        cuerpo.GetProperty("max_tokens").GetInt32().Should().Be(700 + 16000);
        cuerpo.GetProperty("stream").GetBoolean().Should().BeFalse();
        cuerpo.GetProperty("provider").GetProperty("zdr").GetBoolean().Should().BeTrue();
        cuerpo.GetProperty("messages").GetArrayLength().Should().Be(3);
    }

    [Fact]
    public async Task Crear_OpenRouter_En_Auto_Excluye_El_Razonamiento()
    {
        using var request = IaPeticiones.Crear(Peticion("OPENROUTER", "openai/gpt-5", Info("openai/gpt-5", "auto"), "auto"));
        var cuerpo = await CuerpoAsync(request);

        cuerpo.GetProperty("reasoning").GetProperty("exclude").GetBoolean().Should().BeTrue();
        cuerpo.GetProperty("reasoning").TryGetProperty("effort", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Crear_OpenRouter_Traduce_Off_A_None()
    {
        using var request = IaPeticiones.Crear(Peticion("OPENROUTER", "openai/gpt-5", Info("openai/gpt-5", "auto", "off"), "off"));
        var cuerpo = await CuerpoAsync(request);

        cuerpo.GetProperty("reasoning").GetProperty("effort").GetString().Should().Be("none");
        cuerpo.GetProperty("max_tokens").GetInt32().Should().Be(700);
    }

    [Fact]
    public async Task Crear_MiniMax_M31_Flash_En_Auto_Envia_Max_Y_Une_Los_Mensajes()
    {
        var info = Info("MiniMax-M3.1-Flash", "auto", "low", "medium", "high", "xhigh", "max");

        using var request = IaPeticiones.Crear(Peticion("MINIMAX", "MiniMax-M3.1-Flash", info, "auto"));
        var cuerpo = await CuerpoAsync(request);

        cuerpo.GetProperty("reasoning_effort").GetString().Should().Be("max");
        cuerpo.GetProperty("reasoning_split").GetBoolean().Should().BeTrue();
        cuerpo.GetProperty("max_completion_tokens").GetInt32().Should().Be(700 + 32000);
        cuerpo.TryGetProperty("max_tokens", out _).Should().BeFalse();

        var mensajes = cuerpo.GetProperty("messages");
        mensajes.GetArrayLength().Should().Be(2);
        mensajes[0].GetProperty("role").GetString().Should().Be("system");
        mensajes[1].GetProperty("content").GetString().Should().Be("pregunta\n\ncontexto");
    }

    [Theory]
    [InlineData("auto", "disabled")]
    [InlineData("off", "disabled")]
    [InlineData("on", "adaptive")]
    public async Task Crear_MiniMax_M3_Envia_Thinking(string nivel, string esperado)
    {
        var info = Info("MiniMax-M3", "auto", "on", "off");

        using var request = IaPeticiones.Crear(Peticion("MINIMAX", "MiniMax-M3", info, nivel));
        var cuerpo = await CuerpoAsync(request);

        cuerpo.GetProperty("thinking").GetProperty("type").GetString().Should().Be(esperado);
        cuerpo.TryGetProperty("reasoning_effort", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Crear_OpenAI_Usa_Max_Completion_Tokens_Y_Solo_Envia_Temperatura_Si_El_Modelo_La_Admite()
    {
        var sinTemperatura = Info("gpt-5", "auto", "low", "high") with { AdmiteTemperatura = false };
        using var request = IaPeticiones.Crear(Peticion("OPENAI", "gpt-5", sinTemperatura, "low"));
        var cuerpo = await CuerpoAsync(request);

        cuerpo.GetProperty("max_completion_tokens").GetInt32().Should().Be(700 + 2000);
        cuerpo.TryGetProperty("max_tokens", out _).Should().BeFalse();
        cuerpo.GetProperty("reasoning_effort").GetString().Should().Be("low");
        cuerpo.TryGetProperty("temperature", out _).Should().BeFalse();

        var conTemperatura = Info("gpt-4o") with { AdmiteTemperatura = true };
        using var otro = IaPeticiones.Crear(Peticion("OPENAI", "gpt-4o", conTemperatura, "auto"));
        var otroCuerpo = await CuerpoAsync(otro);

        otroCuerpo.GetProperty("temperature").GetDouble().Should().Be(0.1);
        otroCuerpo.TryGetProperty("reasoning_effort", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Crear_Responses_No_Envia_Ningun_Campo_Prohibido()
    {
        var info = Info("gpt-5", "auto", "low", "medium", "high");

        using var request = IaPeticiones.Crear(Peticion("CHATGPT", "gpt-5", info, "medium"));
        var cuerpo = await CuerpoAsync(request);

        cuerpo.GetProperty("model").GetString().Should().Be("gpt-5");
        cuerpo.GetProperty("instructions").GetString().Should().Be("eres el asistente");
        cuerpo.GetProperty("store").GetBoolean().Should().BeFalse();
        cuerpo.GetProperty("stream").GetBoolean().Should().BeTrue();
        cuerpo.GetProperty("reasoning").GetProperty("effort").GetString().Should().Be("medium");

        var input = cuerpo.GetProperty("input");
        input.GetArrayLength().Should().Be(2);
        input[0].GetProperty("role").GetString().Should().Be("user");
        input[0].GetProperty("content").GetString().Should().Be("pregunta");

        cuerpo.TryGetProperty("temperature", out _).Should().BeFalse();
        cuerpo.TryGetProperty("max_output_tokens", out _).Should().BeFalse();
        cuerpo.TryGetProperty("metadata", out _).Should().BeFalse();
        cuerpo.TryGetProperty("user", out _).Should().BeFalse();
        cuerpo.TryGetProperty("truncation", out _).Should().BeFalse();
        cuerpo.TryGetProperty("messages", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Crear_Anthropic_Envia_Messages_Unidos_Sin_Temperatura()
    {
        var info = Info("claude-x", "auto", "low", "medium", "high", "xhigh", "max", "off");

        using var request = IaPeticiones.Crear(Peticion("ANTHROPIC", "claude-x", info, "high"));
        var cuerpo = await CuerpoAsync(request);

        request.Headers.TryGetValues("x-api-key", out var apiKey).Should().BeTrue();
        apiKey!.Single().Should().Be("credencial-secreta");

        cuerpo.GetProperty("system").GetString().Should().Be("eres el asistente");
        cuerpo.GetProperty("max_tokens").GetInt32().Should().Be(700 + 16000);
        cuerpo.GetProperty("output_config").GetProperty("effort").GetString().Should().Be("high");
        cuerpo.TryGetProperty("temperature", out _).Should().BeFalse();

        var mensajes = cuerpo.GetProperty("messages");
        mensajes.GetArrayLength().Should().Be(1);
        mensajes[0].GetProperty("content").GetString().Should().Be("pregunta\n\ncontexto");
    }

    [Fact]
    public async Task Crear_Anthropic_En_Off_Desactiva_Thinking_Y_En_Auto_No_Envia_Esfuerzo()
    {
        var info = Info("claude-x", "auto", "low", "off");

        using var off = IaPeticiones.Crear(Peticion("ANTHROPIC", "claude-x", info, "off"));
        var cuerpoOff = await CuerpoAsync(off);
        cuerpoOff.GetProperty("thinking").GetProperty("type").GetString().Should().Be("disabled");
        cuerpoOff.TryGetProperty("output_config", out _).Should().BeFalse();

        using var auto = IaPeticiones.Crear(Peticion("ANTHROPIC", "claude-x", info, "auto"));
        var cuerpoAuto = await CuerpoAsync(auto);
        cuerpoAuto.TryGetProperty("thinking", out _).Should().BeFalse();
        cuerpoAuto.TryGetProperty("output_config", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Crear_Sin_Ajustes_No_Envia_Nivel_Ni_Temperatura()
    {
        var info = Info("openai/gpt-5", "auto", "high");

        using var openrouter = IaPeticiones.Crear(Peticion("OPENROUTER", "openai/gpt-5", info, "high", sinAjustes: true));
        var cuerpoOpenRouter = await CuerpoAsync(openrouter);
        cuerpoOpenRouter.TryGetProperty("reasoning", out _).Should().BeFalse();
        cuerpoOpenRouter.TryGetProperty("temperature", out _).Should().BeFalse();
        cuerpoOpenRouter.GetProperty("max_tokens").GetInt32().Should().Be(700 + 16000);

        using var responses = IaPeticiones.Crear(Peticion("CHATGPT", "gpt-5", info, "high", sinAjustes: true));
        var cuerpoResponses = await CuerpoAsync(responses);
        cuerpoResponses.TryGetProperty("reasoning", out _).Should().BeFalse();

        using var anthropic = IaPeticiones.Crear(Peticion("ANTHROPIC", "claude-x", info, "high", sinAjustes: true));
        var cuerpoAnthropic = await CuerpoAsync(anthropic);
        cuerpoAnthropic.TryGetProperty("output_config", out _).Should().BeFalse();
        cuerpoAnthropic.TryGetProperty("thinking", out _).Should().BeFalse();
    }

    [Fact]
    public void NormalizarRespuesta_ChatCompletions_Se_Devuelve_Tal_Cual()
    {
        const string payload = """{"choices":[{"message":{"content":"hola"}}]}""";

        IaPeticiones.NormalizarRespuesta(IaProtocolo.ChatCompletions, payload).Should().Be(payload);
    }

    [Fact]
    public void NormalizarRespuesta_Responses_Completado_Usa_El_Texto_De_Output()
    {
        const string payload = """
        data: {"type":"response.output_text.delta","delta":"hola"}
        data: {"type":"response.completed","response":{"model":"gpt-5","output":[{"content":[{"type":"output_text","text":"hola mundo"}]}],"usage":{"input_tokens":10,"output_tokens":20}}}

        """;

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.Responses, payload));
        var root = documento.RootElement;

        root.GetProperty("model").GetString().Should().Be("gpt-5");
        root.GetProperty("choices")[0].GetProperty("finish_reason").GetString().Should().Be("stop");
        root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString().Should().Be("hola mundo");
        root.GetProperty("usage").GetProperty("prompt_tokens").GetInt32().Should().Be(10);
        root.GetProperty("usage").GetProperty("completion_tokens").GetInt32().Should().Be(20);
    }

    [Fact]
    public void NormalizarRespuesta_Responses_Sin_Output_Usa_Los_Eventos_De_Texto()
    {
        const string payload = """
        data: {"type":"response.output_text.done","text":"texto final"}
        data: {"type":"response.completed","response":{"model":"gpt-5","output":[],"usage":{"input_tokens":1,"output_tokens":2}}}
        """;

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.Responses, payload));

        documento.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()
            .Should().Be("texto final");
    }

    [Fact]
    public void NormalizarRespuesta_Responses_Sin_Output_Ni_Done_Usa_Los_Deltas()
    {
        const string payload = """
        data: {"type":"response.output_text.delta","delta":"ho"}
        data: {"type":"response.output_text.delta","delta":"la"}
        data: {"type":"response.completed","response":{"model":"gpt-5","output":[]}}
        """;

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.Responses, payload));

        documento.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()
            .Should().Be("hola");
    }

    [Theory]
    [InlineData("max_output_tokens", "length")]
    [InlineData("content_filter", "content_filter")]
    public void NormalizarRespuesta_Responses_Incompleto_Marca_El_Motivo(string motivo, string esperado)
    {
        var payload = """
        data: {"type":"response.incomplete","response":{"model":"gpt-5","output":[{"content":[{"type":"output_text","text":"parcial"}]}],"incomplete_details":{"reason":"MOTIVO"}}}
        """.Replace("MOTIVO", motivo);

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.Responses, payload));

        documento.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString().Should().Be(esperado);
    }

    [Fact]
    public void NormalizarRespuesta_Responses_Fallido_Devuelve_Error()
    {
        const string payload = """
        data: {"type":"response.failed","response":{"error":{"code":"server_error","message":"exploto"}}}
        """;

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.Responses, payload));

        documento.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("server_error");
        documento.RootElement.GetProperty("error").GetProperty("message").GetString().Should().Be("exploto");
    }

    [Fact]
    public void NormalizarRespuesta_Responses_Con_Evento_Error_Devuelve_Error()
    {
        const string payload = """data: {"type":"error","code":"rate_limit","message":"demasiado"}""";

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.Responses, payload));

        documento.RootElement.GetProperty("error").GetProperty("message").GetString().Should().Be("demasiado");
    }

    [Fact]
    public void NormalizarRespuesta_Responses_Cortado_Devuelve_Stream_Interrupted()
    {
        const string payload = """data: {"type":"response.output_text.delta","delta":"ho"}""";

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.Responses, payload));

        documento.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("stream_interrupted");
    }

    [Fact]
    public void NormalizarRespuesta_Responses_Json_De_Error_Se_Reescribe()
    {
        using var documento = JsonDocument.Parse(
            IaPeticiones.NormalizarRespuesta(IaProtocolo.Responses, """{"detail":"sin permiso"}"""));

        documento.RootElement.GetProperty("error").GetProperty("message").GetString().Should().Be("sin permiso");
    }

    [Fact]
    public void NormalizarRespuesta_Anthropic_Concatena_Bloques_De_Texto()
    {
        const string payload = """
        {"model":"claude-x","content":[{"type":"thinking","thinking":"interno"},{"type":"text","text":"hola "},{"type":"text","text":"mundo"}],
         "stop_reason":"end_turn","usage":{"input_tokens":5,"output_tokens":7}}
        """;

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.AnthropicMessages, payload));
        var root = documento.RootElement;

        root.GetProperty("model").GetString().Should().Be("claude-x");
        root.GetProperty("choices")[0].GetProperty("finish_reason").GetString().Should().Be("stop");
        root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString().Should().Be("hola mundo");
        root.GetProperty("usage").GetProperty("prompt_tokens").GetInt32().Should().Be(5);
        root.GetProperty("usage").GetProperty("completion_tokens").GetInt32().Should().Be(7);
    }

    [Theory]
    [InlineData("max_tokens", "length")]
    [InlineData("refusal", "content_filter")]
    [InlineData("end_turn", "stop")]
    public void NormalizarRespuesta_Anthropic_Traduce_Stop_Reason(string stopReason, string esperado)
    {
        var payload = $$"""{"content":[{"type":"text","text":"x"}],"stop_reason":"{{stopReason}}"}""";

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.AnthropicMessages, payload));

        documento.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString().Should().Be(esperado);
    }

    [Fact]
    public void NormalizarRespuesta_Anthropic_Error_Se_Convierte_En_Error_De_Proveedor()
    {
        const string payload = """{"type":"error","error":{"type":"invalid_request_error","message":"mal"}}""";

        using var documento = JsonDocument.Parse(IaPeticiones.NormalizarRespuesta(IaProtocolo.AnthropicMessages, payload));

        documento.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_request_error");
        documento.RootElement.GetProperty("error").GetProperty("message").GetString().Should().Be("mal");
    }

    [Fact]
    public void NormalizarRespuesta_Json_Invalido_Se_Devuelve_Tal_Cual()
    {
        IaPeticiones.NormalizarRespuesta(IaProtocolo.AnthropicMessages, "no es json").Should().Be("no es json");
        IaPeticiones.NormalizarRespuesta(IaProtocolo.Responses, "no es json").Should().Be("no es json");
    }
}
