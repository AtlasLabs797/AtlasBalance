using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using AtlasBalance.API.RateLimiting;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace AtlasBalance.API.Tests;

/// <summary>
/// V-02.07: cubre <see cref="RateLimitingOptions"/> (defaults y enlace de
/// configuracion) y la logica de particionado de <c>RateLimitingSetup</c>.
///
/// <c>RateLimitingSetup</c> es <c>internal static</c>, pero
/// AtlasBalance.API ya declara
/// <c>[assembly: InternalsVisibleTo("AtlasBalance.API.Tests")]</c>
/// (ver Properties/AssemblyInfo.cs), asi que se puede llamar a
/// <c>AddAtlasRateLimiting</c> directamente y ejercitar el
/// <see cref="RateLimiterOptions.GlobalLimiter"/> real en vez de reimplementar
/// la seleccion de particion a mano. Los metodos que hacen esa seleccion
/// (ResolvePartition, IsAuthPath, Window, ResolveUserId, etc.) son
/// <c>private</c>, no <c>internal</c>: InternalsVisibleTo no da acceso a
/// miembros privados, asi que la unica via para cubrir esa logica es
/// black-box, a traves del limiter que la propia configuracion produce.
///
/// Son tests unitarios puros: no se monta WebApplicationFactory ni hay
/// servidor HTTP real. El PartitionedRateLimiter se resuelve desde un
/// ServiceProvider en memoria y se le hacen peticiones de prueba
/// directamente con HttpContexts sinteticos.
/// </summary>
public sealed class RateLimitingSetupTests
{
    [Fact]
    public void Defaults_Should_Match_Documented_Windows()
    {
        var options = new RateLimitingOptions();

        options.Enabled.Should().BeTrue();
        options.Window.Should().Be(TimeSpan.FromSeconds(60));
        options.LoginLockDuration.Should().Be(TimeSpan.FromMinutes(30));
        options.LoginFailureWindow.Should().Be(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public void Defaults_Should_Match_Documented_Thresholds()
    {
        var options = new RateLimitingOptions();

        options.AuthPerMinutePerIp.Should().Be(10);
        options.HealthPerMinutePerIp.Should().Be(30);
        options.AnonymousPerMinutePerIp.Should().Be(60);
        options.ReadPerMinutePerUser.Should().Be(300);
        options.WritePerMinutePerUser.Should().Be(60);
        options.ExpensivePerMinutePerUser.Should().Be(5);
        options.LoginMaxFailedAttemptsPerAccount.Should().Be(5);
        options.LoginMaxFailuresPerIpAndEmail.Should().Be(3);
        options.LoginMaxFailuresPerIp.Should().Be(7);
    }

    [Fact]
    public void Configure_Should_Bind_RateLimitingOptions_Section_And_Apply_Overrides()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{RateLimitingOptions.SectionName}:ReadPerMinutePerUser"] = "123"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddAtlasRateLimiting(configuration);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<RateLimitingOptions>>().Value;

        options.ReadPerMinutePerUser.Should().Be(123);
        // El bind de Configure<T> es incremental sobre section: las propiedades
        // no presentes en la configuracion deben seguir en su valor por defecto.
        options.AuthPerMinutePerIp.Should().Be(10);
        options.WritePerMinutePerUser.Should().Be(60);
    }

    [Fact]
    public void PolicyNames_Expensive_Should_Be_Stable_Identifier()
    {
        RateLimitingSetup.PolicyNames.Expensive.Should().Be("atlas-expensive");
    }

    [Fact]
    public void GlobalLimiter_Should_Not_Limit_NonApi_Paths()
    {
        using var provider = BuildProvider();
        var limiter = ResolveGlobalLimiter(provider);

        var context = BuildContext(provider, "/index.html", "GET", ip: "10.0.0.1");

        for (var i = 0; i < 50; i++)
        {
            using var lease = limiter.AttemptAcquire(context);
            lease.IsAcquired.Should().BeTrue("los estaticos de la SPA no consumen presupuesto de API");
        }
    }

    [Fact]
    public void GlobalLimiter_Should_Not_Exempt_Liveness_Based_On_Path_Alone()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{RateLimitingOptions.SectionName}:AnonymousPerMinutePerIp"] = "1"
        });
        var limiter = ResolveGlobalLimiter(provider);

        var context = BuildContext(provider, "/api/health", "GET", ip: "10.0.0.1");

        using var firstLease = limiter.AttemptAcquire(context);
        firstLease.IsAcquired.Should().BeTrue();
        using var secondLease = limiter.AttemptAcquire(context);
        secondLease.IsAcquired.Should().BeFalse();
    }

    [Fact]
    public void GlobalLimiter_Should_Share_Health_Budget_Between_Readiness_And_Functional()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{RateLimitingOptions.SectionName}:HealthPerMinutePerIp"] = "2"
        });
        var limiter = ResolveGlobalLimiter(provider);

        using (var readinessLease = limiter.AttemptAcquire(
                   BuildContext(provider, "/api/health/ready", "GET", ip: "10.0.0.2")))
        {
            readinessLease.IsAcquired.Should().BeTrue();
        }

        using (var functionalLease = limiter.AttemptAcquire(
                   BuildContext(provider, "/api/health/functional", "GET", ip: "10.0.0.2")))
        {
            functionalLease.IsAcquired.Should().BeTrue();
        }

        using var exhaustedLease = limiter.AttemptAcquire(
            BuildContext(provider, "/api/health/ready", "GET", ip: "10.0.0.2"));
        exhaustedLease.IsAcquired.Should().BeFalse(
            "readiness y functional ejecutan trabajo de BD y no deben duplicar el presupuesto al alternar rutas");
    }

    [Fact]
    public void GlobalLimiter_Should_Not_Exempt_Unknown_Health_Variants()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{RateLimitingOptions.SectionName}:AnonymousPerMinutePerIp"] = "1"
        });
        var limiter = ResolveGlobalLimiter(provider);

        using var firstLease = limiter.AttemptAcquire(
            BuildContext(provider, "/api/health/ready/extra", "GET", ip: "10.0.0.3"));
        firstLease.IsAcquired.Should().BeTrue();

        using var secondLease = limiter.AttemptAcquire(
            BuildContext(provider, "/api/health/ready/extra", "GET", ip: "10.0.0.3"));
        secondLease.IsAcquired.Should().BeFalse(
            "una variante que no corresponde a una ruta registrada no puede heredar la exencion del liveness");
    }

    [Fact]
    public void GlobalLimiter_Should_Not_Limit_OpenClaw_Integration_Path()
    {
        using var provider = BuildProvider();
        var limiter = ResolveGlobalLimiter(provider);

        var context = BuildContext(provider, "/api/integration/openclaw/eventos", "POST", ip: "10.0.0.1");

        for (var i = 0; i < 50; i++)
        {
            using var lease = limiter.AttemptAcquire(context);
            lease.IsAcquired.Should().BeTrue("OpenClaw ya tiene su propio limite por token en IntegrationAuthMiddleware");
        }
    }

    [Fact]
    public void GlobalLimiter_Should_Partition_Auth_Path_By_Ip()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{RateLimitingOptions.SectionName}:AuthPerMinutePerIp"] = "2"
        });
        var limiter = ResolveGlobalLimiter(provider);

        var contextIp1 = BuildContext(provider, "/api/auth/login", "POST", ip: "10.0.0.1");

        using (var lease1 = limiter.AttemptAcquire(contextIp1))
        {
            lease1.IsAcquired.Should().BeTrue();
        }
        using (var lease2 = limiter.AttemptAcquire(contextIp1))
        {
            lease2.IsAcquired.Should().BeTrue();
        }
        using (var lease3 = limiter.AttemptAcquire(contextIp1))
        {
            lease3.IsAcquired.Should().BeFalse("el limite configurado por IP en /api/auth/login es 2");
        }

        var contextIp2 = BuildContext(provider, "/api/auth/login", "POST", ip: "10.0.0.2");
        using var leaseOtherIp = limiter.AttemptAcquire(contextIp2);
        leaseOtherIp.IsAcquired.Should().BeTrue("cada IP tiene su propio cubo, no comparten presupuesto");
    }

    [Fact]
    public void GlobalLimiter_Should_Partition_Anonymous_Path_By_Ip()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{RateLimitingOptions.SectionName}:AnonymousPerMinutePerIp"] = "2"
        });
        var limiter = ResolveGlobalLimiter(provider);

        var context = BuildContext(provider, "/api/telemetria", "POST", ip: "10.0.0.5");

        using (var lease1 = limiter.AttemptAcquire(context))
        {
            lease1.IsAcquired.Should().BeTrue();
        }
        using (var lease2 = limiter.AttemptAcquire(context))
        {
            lease2.IsAcquired.Should().BeTrue();
        }
        using var lease3 = limiter.AttemptAcquire(context);
        lease3.IsAcquired.Should().BeFalse("una ruta anonima bajo /api que no es de auth usa el cubo anonimo por IP");
    }

    [Fact]
    public void GlobalLimiter_Should_Partition_Read_Requests_By_User()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{RateLimitingOptions.SectionName}:ReadPerMinutePerUser"] = "2"
        });
        var limiter = ResolveGlobalLimiter(provider);

        var context = BuildContext(provider, "/api/cuentas", "GET", ip: "10.0.0.9", userId: "user-1");

        using (var lease1 = limiter.AttemptAcquire(context))
        {
            lease1.IsAcquired.Should().BeTrue();
        }
        using (var lease2 = limiter.AttemptAcquire(context))
        {
            lease2.IsAcquired.Should().BeTrue();
        }
        using var lease3 = limiter.AttemptAcquire(context);
        lease3.IsAcquired.Should().BeFalse("los GET autenticados particionan por usuario, no por IP");
    }

    [Fact]
    public void GlobalLimiter_Should_Partition_Write_Requests_By_User_Separately_From_Reads()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{RateLimitingOptions.SectionName}:WritePerMinutePerUser"] = "1",
            [$"{RateLimitingOptions.SectionName}:ReadPerMinutePerUser"] = "1"
        });
        var limiter = ResolveGlobalLimiter(provider);

        var writeContext = BuildContext(provider, "/api/cuentas", "POST", ip: "10.0.0.9", userId: "user-2");
        using (var writeLease = limiter.AttemptAcquire(writeContext))
        {
            writeLease.IsAcquired.Should().BeTrue();
        }
        using var writeLeaseSecond = limiter.AttemptAcquire(writeContext);
        writeLeaseSecond.IsAcquired.Should().BeFalse("el cubo de escritura del usuario ya esta agotado");

        // El cubo de lectura del mismo usuario es independiente del de escritura.
        var readContext = BuildContext(provider, "/api/cuentas", "GET", ip: "10.0.0.9", userId: "user-2");
        using var readLease = limiter.AttemptAcquire(readContext);
        readLease.IsAcquired.Should().BeTrue("read y write son cubos distintos aunque el usuario sea el mismo");
    }

    [Fact]
    public void PolicyNames_IaChat_Should_Be_Stable_Identifier()
    {
        RateLimitingSetup.PolicyNames.IaChat.Should().Be("atlas-ia-chat");
    }

    /// <summary>
    /// V-03.01 (hallazgo #2): <c>ResolveIaChatPartition</c> es la funcion de particion que
    /// <c>AddPolicy(PolicyNames.IaChat, ...)</c> registra en el pipeline HTTP real. Como las
    /// politicas nombradas no exponen un <see cref="PartitionedRateLimiter{HttpContext}"/>
    /// publico (a diferencia de <see cref="RateLimiterOptions.GlobalLimiter"/>), el test monta
    /// uno identico a mano con esa misma funcion para ejercitar el limitador de concurrencia
    /// sin levantar el pipeline de ASP.NET Core completo.
    /// </summary>
    [Fact]
    public void IaChatPolicy_Should_Reject_Second_Concurrent_Request_From_Same_User()
    {
        var limiter = PartitionedRateLimiter.Create<HttpContext, string>(RateLimitingSetup.ResolveIaChatPartition);

        var context = BuildContext(BuildProvider(), "/api/ia/chat", "POST", ip: "10.0.0.9", userId: "user-1");

        using var firstLease = limiter.AttemptAcquire(context);
        firstLease.IsAcquired.Should().BeTrue("la primera peticion de IA del usuario debe pasar");

        using var secondLease = limiter.AttemptAcquire(context);
        secondLease.IsAcquired.Should().BeFalse(
            "una segunda peticion concurrente del mismo usuario debe rechazarse: el limite de concurrencia es 1 y no hay cola");
    }

    [Fact]
    public void IaChatPolicy_Should_Not_Block_Different_Users_From_Each_Other()
    {
        var limiter = PartitionedRateLimiter.Create<HttpContext, string>(RateLimitingSetup.ResolveIaChatPartition);

        var contextUser1 = BuildContext(BuildProvider(), "/api/ia/chat", "POST", ip: "10.0.0.9", userId: "user-1");
        var contextUser2 = BuildContext(BuildProvider(), "/api/ia/chat", "POST", ip: "10.0.0.9", userId: "user-2");

        using var leaseUser1 = limiter.AttemptAcquire(contextUser1);
        leaseUser1.IsAcquired.Should().BeTrue();

        using var leaseUser2 = limiter.AttemptAcquire(contextUser2);
        leaseUser2.IsAcquired.Should().BeTrue("cada usuario tiene su propio cubo de concurrencia, no comparten presupuesto");
    }

    [Fact]
    public void IaChatPolicy_Should_Allow_New_Request_After_Previous_Lease_Is_Released()
    {
        var limiter = PartitionedRateLimiter.Create<HttpContext, string>(RateLimitingSetup.ResolveIaChatPartition);

        var context = BuildContext(BuildProvider(), "/api/ia/chat", "POST", ip: "10.0.0.9", userId: "user-1");

        using (var firstLease = limiter.AttemptAcquire(context))
        {
            firstLease.IsAcquired.Should().BeTrue();
        }
        // El using anterior libera el permiso al hacer Dispose, simulando que la peticion
        // en curso termino (exito, error del proveedor o excepcion): la siguiente peticion
        // del mismo usuario ya no deberia chocar contra el limite de concurrencia.

        using var secondLease = limiter.AttemptAcquire(context);
        secondLease.IsAcquired.Should().BeTrue("tras liberar el permiso de la peticion anterior, el usuario puede volver a preguntar");
    }

    [Fact]
    public void GlobalLimiter_Should_Not_Limit_When_Disabled()
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{RateLimitingOptions.SectionName}:Enabled"] = "false",
            [$"{RateLimitingOptions.SectionName}:AuthPerMinutePerIp"] = "1"
        });
        var limiter = ResolveGlobalLimiter(provider);

        var context = BuildContext(provider, "/api/auth/login", "POST", ip: "10.0.0.1");

        for (var i = 0; i < 10; i++)
        {
            using var lease = limiter.AttemptAcquire(context);
            lease.IsAcquired.Should().BeTrue("Enabled=false es el interruptor de emergencia: nada se limita");
        }
    }

    /// <summary>
    /// V-03.03: el cubo de auth debe cubrir tambien las variantes de ruta que
    /// llegan al mismo endpoint de login (mayusculas y barra final). Si una de
    /// ellas cae en el cubo anonimo (60/min por defecto) el limite de fuerza
    /// bruta por IP se puede esquivar cambiando un caracter de la URL.
    /// </summary>
    [Theory]
    [InlineData("/api/auth/login")]
    [InlineData("/API/AUTH/LOGIN")]
    [InlineData("/api/auth/login/")]
    public void GlobalLimiter_Should_Limit_Auth_Path_Variants(string path)
    {
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            [$"{RateLimitingOptions.SectionName}:AuthPerMinutePerIp"] = "1"
        });
        var limiter = ResolveGlobalLimiter(provider);

        var context = BuildContext(provider, path, "POST", ip: "10.0.0.7");

        using var firstLease = limiter.AttemptAcquire(context);
        firstLease.IsAcquired.Should().BeTrue();

        using var secondLease = limiter.AttemptAcquire(context);
        secondLease.IsAcquired.Should().BeFalse(
            $"la variante {path} de login debe caer en el cubo de auth, no en el anonimo");
    }

    /// <summary>
    /// V-03.03: la doble barra inicial ("//api/auth/login") no empieza por el
    /// segmento "/api" que usa ResolvePartition, asi que queda exenta del limite.
    /// La pregunta es si eso es un bypass real, y solo lo es si la peticion llega
    /// al endpoint de login. Este test levanta el pipeline real (UseRouting +
    /// UseRateLimiter + MapPost) y comprueba que NO llega: el enrutado de ASP.NET
    /// Core no casa "//api/auth/login" con la ruta "/api/auth/login", responde 404
    /// y por tanto no hay endpoint de login que proteger. Si en el futuro el
    /// enrutado empezara a tolerar barras repetidas, este test fallaria y habria
    /// que normalizar la ruta en ResolvePartition.
    /// </summary>
    [Fact]
    public async Task Doble_Barra_Inicial_En_Login_No_Debe_Alcanzar_El_Endpoint()
    {
        await using var fixture = await RateLimiterHostFixture.StartAsync();

        var first = await fixture.PostAsync("//api/auth/login");
        var second = await fixture.PostAsync("//api/auth/login");

        first.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "el enrutado no casa la doble barra inicial con /api/auth/login: no hay bypass");
        second.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "sin endpoint alcanzado, la exencion del limitador es irrelevante");
    }

    private sealed class RateLimiterHostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private RateLimiterHostFixture(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<RateLimiterHostFixture> StartAsync()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"{RateLimitingOptions.SectionName}:AuthPerMinutePerIp"] = "1",
                    [$"{RateLimitingOptions.SectionName}:AnonymousPerMinutePerIp"] = "1"
                })
                .Build();

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing"
            });

            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration["AllowedHosts"] = "*";
            builder.Logging.ClearProviders();
            builder.Services.AddAtlasRateLimiting(configuration);

            var app = builder.Build();
            app.UseRouting();
            app.UseRateLimiter();
            app.MapPost("/api/auth/login", () => Results.Ok());

            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            var url = addresses!.Addresses.First();

            return new RateLimiterHostFixture(app, new HttpClient { BaseAddress = new Uri(url) });
        }

        public async Task<HttpResponseMessage> PostAsync(string path)
        {
            // Uri absoluta construida a mano: new Uri(base, "//api/auth/login") se
            // interpretaria como URL relativa al esquema (//host/ruta).
            var requestUri = new Uri(Client.BaseAddress!.GetLeftPart(UriPartial.Authority) + path);
            requestUri.AbsolutePath.Should().Be(path, "la doble barra debe llegar intacta al servidor");

            return await Client.PostAsync(requestUri, content: null);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private static ServiceProvider BuildProvider(Dictionary<string, string?>? overrides = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(overrides ?? new Dictionary<string, string?>())
            .Build();

        var services = new ServiceCollection();
        services.AddAtlasRateLimiting(configuration);
        return services.BuildServiceProvider();
    }

    private static PartitionedRateLimiter<HttpContext> ResolveGlobalLimiter(IServiceProvider provider)
    {
        var rateLimiterOptions = provider.GetRequiredService<IOptions<RateLimiterOptions>>().Value;
        return rateLimiterOptions.GlobalLimiter!;
    }

    private static DefaultHttpContext BuildContext(
        IServiceProvider provider,
        string path,
        string method,
        string ip,
        string? userId = null)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = provider
        };
        context.Request.Path = path;
        context.Request.Method = method;
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);

        if (userId is not null)
        {
            var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId) }, "TestAuth");
            context.User = new ClaimsPrincipal(identity);
        }

        return context;
    }
}
