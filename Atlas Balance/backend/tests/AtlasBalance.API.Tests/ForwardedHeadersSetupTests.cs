using System.Net;
using AtlasBalance.API.Security;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AtlasBalance.API.Tests;

/// <summary>
/// V-03.03: <c>ForwardedHeadersOptions</c> trae por defecto KnownProxies=[::1] y
/// KnownIPNetworks=[127.0.0.0/8]. El codigo solo ANADIA lo configurado, asi que
/// con la seccion ForwardedHeaders vacia cualquier proceso local podia falsear
/// X-Forwarded-For (IP de auditoria y cubos de rate limit). Estos tests fijan el
/// comportamiento: sin proxy configurado no se confia en ninguno, ni en loopback.
/// </summary>
public sealed class ForwardedHeadersSetupTests
{
    [Fact]
    public void Sin_Configuracion_No_Debe_Confiar_En_Ningun_Proxy_Por_Defecto()
    {
        var options = new ForwardedHeadersOptions();

        ForwardedHeadersSetup.ConfigureForwardedHeadersOptions(options, BuildConfiguration());

        options.KnownProxies.Should().BeEmpty("sin proxy configurado no se confia en ninguno, ni siquiera loopback");
        options.KnownIPNetworks.Should().BeEmpty("sin red configurada no se confia en ninguna, ni siquiera 127.0.0.0/8");
        // V-03.03: con las dos listas vacias el middleware de .NET 10 acepta las
        // cabeceras de cualquier origen, asi que ademas se desactiva el procesado.
        options.ForwardedHeaders.Should().Be(ForwardedHeaders.None,
            "sin proxy declarado no se procesa ninguna cabecera X-Forwarded-*");
    }

    [Fact]
    public void Configuracion_Explicita_No_Debe_Arrastrar_Los_Defaults_De_Loopback()
    {
        var options = new ForwardedHeadersOptions();
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:KnownProxies:0"] = "10.0.0.5",
            ["ForwardedHeaders:KnownNetworks:0"] = "10.1.0.7/24"
        });

        ForwardedHeadersSetup.ConfigureForwardedHeadersOptions(options, configuration);

        options.KnownProxies.Select(proxy => proxy.ToString())
            .Should().Contain("10.0.0.5");
        // 10.1.0.7/24 se normaliza a la direccion base de la red (System.Net.IPNetwork
        // exige los bits de host a cero).
        options.KnownIPNetworks.Select(network => $"{network.BaseAddress}/{network.PrefixLength}")
            .Should().Contain("10.1.0.0/24");

        options.ForwardedHeaders.Should().Be(
            ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            "con proxy declarado si se procesan las cabeceras");

        options.KnownProxies.Select(proxy => proxy.ToString())
            .Should().NotContain("::1", "el default de loopback IPv6 no debe sobrevivir");
        options.KnownIPNetworks.Select(network => $"{network.BaseAddress}/{network.PrefixLength}")
            .Should().NotContain("127.0.0.0/8", "el default de loopback IPv4 no debe sobrevivir");
    }

    [Fact]
    public void Ip_Invalida_En_KnownProxies_Debe_Lanzar_InvalidOperationException()
    {
        var options = new ForwardedHeadersOptions();
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:KnownProxies:0"] = "no-es-una-ip"
        });

        var act = () => ForwardedHeadersSetup.ConfigureForwardedHeadersOptions(options, configuration);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*ForwardedHeaders:KnownProxies contiene una IP invalida: no-es-una-ip*");
    }

    [Fact]
    public void Red_Cidr_Invalida_En_KnownNetworks_Debe_Lanzar_InvalidOperationException()
    {
        var options = new ForwardedHeadersOptions();
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:KnownNetworks:0"] = "10.1.0.0/99"
        });

        var act = () => ForwardedHeadersSetup.ConfigureForwardedHeadersOptions(options, configuration);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*ForwardedHeaders:KnownNetworks contiene una red CIDR invalida: 10.1.0.0/99*");
    }

    [Fact]
    public async Task Sin_Proxy_Configurado_La_Ip_Remota_No_Debe_Venir_De_XForwardedFor()
    {
        await using var fixture = await ForwardedHeadersFixture.StartAsync(new Dictionary<string, string?>());

        var response = await fixture.SendAsync("203.0.113.9");

        response.Should().Be("127.0.0.1",
            "con la configuracion vacia X-Forwarded-For no se aplica: la peticion llega desde loopback");
    }

    [Fact]
    public async Task Con_Proxy_Configurado_La_Ip_Remota_Debe_Venir_De_XForwardedFor()
    {
        await using var fixture = await ForwardedHeadersFixture.StartAsync(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1"
        });

        var response = await fixture.SendAsync("203.0.113.9");

        response.Should().Be("203.0.113.9",
            "con el proxy de loopback declarado explicitamente si se confia en X-Forwarded-For");
    }

    private static IConfiguration BuildConfiguration(Dictionary<string, string?>? overrides = null)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(overrides ?? new Dictionary<string, string?>())
            .Build();
    }

    /// <summary>
    /// Host minimo con UseForwardedHeaders configurado por el metodo bajo test.
    /// Se monta igual que el fixture de TelemetriaControllerTests (WebApplication
    /// real sobre Kestrel en 127.0.0.1), asi que la conexion entra por loopback:
    /// Connection.RemoteIpAddress vale 127.0.0.1 sin tener que fijarla a mano.
    /// </summary>
    private sealed class ForwardedHeadersFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private ForwardedHeadersFixture(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<ForwardedHeadersFixture> StartAsync(Dictionary<string, string?> overrides)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing"
            });

            builder.WebHost.UseUrls("http://127.0.0.1:0");
            // appsettings de la API trae AllowedHosts=localhost, y el filtro de host
            // responde 400 a la llamada por 127.0.0.1. En el host de prueba no aplica.
            builder.Configuration["AllowedHosts"] = "*";
            builder.Logging.ClearProviders();

            var configuration = BuildConfiguration(overrides);
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
                ForwardedHeadersSetup.ConfigureForwardedHeadersOptions(options, configuration));

            var app = builder.Build();
            app.UseForwardedHeaders();
            app.MapGet("/ip", (HttpContext context) =>
                context.Connection.RemoteIpAddress?.ToString() ?? "desconocida");

            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            var url = addresses!.Addresses.First();

            return new ForwardedHeadersFixture(app, new HttpClient { BaseAddress = new Uri(url) });
        }

        public async Task<string> SendAsync(string forwardedFor)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/ip");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);

            using var response = await Client.SendAsync(request);
            response.EnsureSuccessStatusCode();

            return await response.Content.ReadAsStringAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
