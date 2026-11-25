using System.Net;
using System.Text;
using FluentAssertions;
using AtlasBalance.API.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AtlasBalance.API.Tests;

public class WatchdogClientServiceTests
{
    [Fact]
    public async Task GetEstadoAsync_Should_Parse_CamelCase_Response_When_StateFile_Is_Missing()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchdogSettings:BaseUrl"] = "http://localhost:5001",
                ["WatchdogSettings:SharedSecret"] = "secret-test",
                ["WatchdogSettings:StateFilePath"] = Path.Combine(Path.GetTempPath(), $"watchdog-state-missing-{Guid.NewGuid():N}.json")
            })
            .Build();

        var client = new HttpClient(new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"estado\":\"RUNNING\",\"operacion\":\"RESTORE_BACKUP\",\"mensaje\":\"Restaurando\",\"updatedAt\":\"2026-04-15T18:55:00Z\"}",
                    Encoding.UTF8,
                    "application/json")
            }))
        {
            BaseAddress = new Uri("http://localhost:5001")
        };

        var service = new WatchdogClientService(
            new StaticHttpClientFactory(client),
            configuration,
            NullLogger<WatchdogClientService>.Instance);

        var result = await service.GetEstadoAsync(CancellationToken.None);

        result.Estado.Should().Be("RUNNING");
        result.Operacion.Should().Be("RESTORE_BACKUP");
        result.Mensaje.Should().Be("Restaurando");
        result.UpdatedAt.Should().Be(DateTime.Parse("2026-04-15T18:55:00Z").ToUniversalTime());
    }

    [Fact]
    public async Task SolicitarActualizacionAsync_Should_Reject_Non_Local_Watchdog_BaseAddress()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchdogSettings:SharedSecret"] = "secret-test"
            })
            .Build();

        var client = new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted)))
        {
            BaseAddress = new Uri("https://example.com")
        };

        var service = new WatchdogClientService(
            new StaticHttpClientFactory(client),
            configuration,
            NullLogger<WatchdogClientService>.Instance);

        Func<Task> action = async () => await service.SolicitarActualizacionAsync(
            "C:\\AtlasBalance\\updates\\v",
            "C:\\AtlasBalance\\api",
            null,
            CancellationToken.None);

        await action.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(409, "operation_in_progress", "ocupado", "operacion en ejecucion")]
    [InlineData(422, "signing_key_missing", "x", "ReleaseSigningPublicKeyPem")]
    [InlineData(422, "signing_key_invalid", "x", "no es una clave RSA valida")]
    [InlineData(422, "integrity_failed", "La firma RSA del paquete no es valida.", "La firma RSA del paquete no es valida.")]
    public async Task SolicitarActualizacionDetalleAsync_Should_Map_Watchdog_Error_Codes(int status, string code, string watchdogError, string expectedFragment)
    {
        var service = CreateService(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(new { code, error = watchdogError }),
                Encoding.UTF8,
                "application/json")
        });

        var result = await service.SolicitarActualizacionDetalleAsync("C:\\a", "C:\\b", "C:\\c.zip", CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.Code.Should().Be(code);
        result.Message.Should().Contain(expectedFragment);
    }

    [Theory]
    [InlineData("{\"error\":\"Ya hay una operacion watchdog en ejecucion o el paquete no paso la verificacion de integridad\"}")]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("{\"code\":\"something_new\"}")]
    public async Task SolicitarActualizacionDetalleAsync_Should_Fallback_To_Generic_For_Unknown_Bodies(string body)
    {
        var service = CreateService(new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });

        var result = await service.SolicitarActualizacionDetalleAsync("C:\\a", "C:\\b", "C:\\c.zip", CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.Message.Should().BeNull();
        (await service.SolicitarActualizacionAsync("C:\\a", "C:\\b", "C:\\c.zip", CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task GetUpdateReadinessAsync_Should_Parse_Snake_Case_Block()
    {
        var service = CreateService(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"estado\":\"IDLE\",\"update_readiness\":{\"ready\":false,\"signing_key_configured\":false,\"signing_key_valid\":false,\"signing_key_fingerprint\":null,\"use_external_package_updater\":true,\"problems\":[\"signing_key_missing\"]}}",
                Encoding.UTF8,
                "application/json")
        });

        var readiness = await service.GetUpdateReadinessAsync(CancellationToken.None);

        readiness.Should().NotBeNull();
        readiness!.SigningKeyConfigured.Should().BeFalse();
        readiness.SigningKeyValid.Should().BeFalse();
        readiness.UseExternalPackageUpdater.Should().BeTrue();
        readiness.Problems.Should().Contain("signing_key_missing");
    }

    [Fact]
    public async Task GetUpdateReadinessAsync_Should_Return_Null_For_Older_Watchdog_Without_The_Block()
    {
        var service = CreateService(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"estado\":\"IDLE\",\"mensaje\":null}", Encoding.UTF8, "application/json")
        });

        (await service.GetUpdateReadinessAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task GetUpdateReadinessAsync_Should_Return_Null_When_Watchdog_Fails()
    {
        var service = CreateService(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        (await service.GetUpdateReadinessAsync(CancellationToken.None)).Should().BeNull();
    }

    private static WatchdogClientService CreateService(HttpResponseMessage response)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchdogSettings:SharedSecret"] = "secret-test"
            })
            .Build();
        var client = new HttpClient(new StubHttpMessageHandler(_ => response))
        {
            BaseAddress = new Uri("http://localhost:5001")
        };
        return new WatchdogClientService(
            new StaticHttpClientFactory(client),
            configuration,
            NullLogger<WatchdogClientService>.Instance);
    }

    private sealed class StaticHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;

        public StaticHttpClientFactory(HttpClient client)
        {
            _client = client;
        }

        public HttpClient CreateClient(string name) => _client;
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request));
    }
}
