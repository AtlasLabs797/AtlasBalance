using System.Net;
using System.Text;

namespace AtlasBalance.API.Tests;

// V-02.09 (Fase 1.5): HttpClientFactory que sirve el body del catalogo
// de OpenRouter para los tests de filtrado.
internal sealed class StaticAiHttpClientFactory : IHttpClientFactory
{
    private readonly string? _openRouterModelsBody;

    public StaticAiHttpClientFactory(string? openRouterModelsBody = null)
    {
        _openRouterModelsBody = openRouterModelsBody;
    }

    public HttpClient CreateClient(string name)
    {
        var handler = new StaticHandler(_openRouterModelsBody);
        return new HttpClient(handler)
        {
            BaseAddress = new Uri(name switch
            {
                "openai" => "https://openai.test/v1/",
                "minimax" => "https://minimax.test/v1/",
                _ => "https://openrouter.test/api/v1/"
            })
        };
    }
}

internal sealed class StaticHandler : HttpMessageHandler
{
    private const string DefaultOpenRouterModels = """
        {"data":[
          {"id":"openrouter/auto","name":"OpenRouter Auto"},
          {"id":"nvidia/nemotron-3-super-120b-a12b:free","name":"Nemotron"},
          {"id":"openai/gpt-oss-120b:free","name":"gpt-oss-120b"},
          {"id":"google/gemma-4-31b-it:free","name":"Gemma 4"},
          {"id":"minimax/minimax-m2.5:free","name":"MiniMax M2.5"},
          {"id":"z-ai/glm-4.5-air:free","name":"GLM 4.5 Air"},
          {"id":"qwen/qwen3-coder:free","name":"Qwen3 Coder"}
        ]}
        """;

    private const string DefaultChatResponse =
        "{\"choices\":[{\"message\":{\"content\":\"Seguros detectados: 100,00 EUR.\"}}],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":20}}";

    private readonly string? _modelsBody;

    public StaticHandler(string? modelsBody)
    {
        _modelsBody = modelsBody;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // GET /models -> catalogo, POST /chat/completions -> respuesta del chat.
        if (request.Method == HttpMethod.Get)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_modelsBody ?? DefaultOpenRouterModels, Encoding.UTF8, "application/json")
            });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(DefaultChatResponse, Encoding.UTF8, "application/json")
        });
    }
}
