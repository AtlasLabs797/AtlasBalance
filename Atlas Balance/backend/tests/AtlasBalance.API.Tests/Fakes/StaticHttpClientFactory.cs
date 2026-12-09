namespace AtlasBalance.API.Tests;

// IHttpClientFactory sin red: cada test elige si quiere un HttpClient nuevo,
// uno ya construido, uno con BaseAddress o uno sobre un handler propio.
internal sealed class StaticHttpClientFactory : IHttpClientFactory
{
    private readonly HttpClient? _client;
    private readonly HttpMessageHandler? _handler;

    public StaticHttpClientFactory()
    {
    }

    public StaticHttpClientFactory(HttpClient client)
    {
        _client = client;
    }

    public StaticHttpClientFactory(HttpMessageHandler handler)
    {
        _handler = handler;
    }

    public StaticHttpClientFactory(Uri baseAddress)
    {
        _client = new HttpClient { BaseAddress = baseAddress };
    }

    public HttpClient CreateClient(string name)
    {
        if (_client is not null)
        {
            return _client;
        }

        return _handler is null
            ? new HttpClient()
            : new HttpClient(_handler, disposeHandler: false);
    }
}
