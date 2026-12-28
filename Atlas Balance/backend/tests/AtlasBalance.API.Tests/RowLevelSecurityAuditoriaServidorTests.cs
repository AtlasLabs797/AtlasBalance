using System.Net;
using AtlasBalance.API.Caching;
using AtlasBalance.API.Controllers;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Logging;
using AtlasBalance.API.Middleware;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace AtlasBalance.API.Tests;

// AUDITORIAS solo admite INSERT en contexto user, auth, admin o system. Lo que el
// servidor audita durante una peticion anonima o de integracion daba 42501. Estos
// tests usan los interceptores y middlewares reales contra PostgreSQL.
public sealed partial class RowLevelSecurityTests
{
    [Fact(Timeout = 120000)]
    public async Task Auditoria_De_401_Anonimo_Se_Guarda_Con_Rls()
    {
        await using var entorno = await CrearEntornoAuditoriaAsync();
        var ip = $"10.1.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}";
        var http = entorno.CrearPeticion("GET", "/api/cuentas", ip);
        var errores = new ErroresLogger<SecurityAuditMiddleware>();
        var middleware = new SecurityAuditMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            },
            new MemoryCache(new MemoryCacheOptions()),
            new ConfigurationBuilder().Build(),
            errores);

        await middleware.InvokeAsync(http);

        errores.Excepciones.Should().BeEmpty();
        await using var system = await OpenSystemAsync(entorno.RuntimeConnection);
        (await ExecuteScalarAsync<long>(system, $"""SELECT count(*) FROM "AUDITORIAS" WHERE ip_address = '{ip}'""")).Should().Be(1);
    }

    [Fact(Timeout = 120000)]
    public async Task Peticion_De_Integracion_Y_Resolver_Nombres_No_Fallan_Por_La_Auditoria()
    {
        await using var entorno = await CrearEntornoAuditoriaAsync();
        const string plainToken = "sk_atlas_balance_prueba_rls_auditoria";
        var tokenId = Guid.NewGuid();
        await using (var system = await OpenSystemAsync(entorno.RuntimeConnection))
        await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                         .UseNpgsql(system).UseSnakeCaseNamingConvention().Options))
        {
            var creador = Guid.NewGuid();
            db.Usuarios.Add(new Usuario { Id = creador, Email = $"{creador:N}@test.invalid", NombreCompleto = "Token owner", PasswordHash = "unused", Rol = RolUsuario.ADMIN, Activo = true });
            db.IntegrationTokens.Add(new IntegrationToken
            {
                Id = tokenId,
                Nombre = "rls",
                TokenHash = entorno.TokenService(db).ComputeSha256(plainToken),
                EndpointScopesJson = "[\"resolver-nombres\"]",
                UsuarioCreadorId = creador
            });
            db.IntegrationPermissions.Add(new IntegrationPermission { Id = Guid.NewGuid(), TokenId = tokenId });
            await db.SaveChangesAsync();
        }

        var http = entorno.CrearPeticion("POST", "/api/integration/openclaw/resolver-nombres", "10.2.0.1");
        http.Request.Headers.Authorization = $"Bearer {plainToken}";
        var requestDb = http.RequestServices.GetRequiredService<AppDbContext>();
        IActionResult? resultado = null;
        var middleware = new IntegrationAuthMiddleware(
            async ctx =>
            {
                var controller = new IntegrationOpenClawController(requestDb, new IntegrationAuthorizationService(requestDb), null!)
                {
                    ControllerContext = new ControllerContext { HttpContext = ctx }
                };
                resultado = await controller.ResolverNombres(new ResolverNombresRequest(), CancellationToken.None);
            },
            new MemoryCache(new MemoryCacheOptions()),
            new SystemClock());

        await middleware.InvokeAsync(http, requestDb, entorno.TokenService(requestDb));

        resultado.Should().BeOfType<OkObjectResult>();
        await using var verify = await OpenSystemAsync(entorno.RuntimeConnection);
        (await ExecuteScalarAsync<long>(verify, $"""SELECT count(*) FROM "AUDITORIAS" WHERE tipo_accion = 'integration_resolver_nombres' AND entidad_id = '{tokenId}'""")).Should().Be(1);
        (await ExecuteScalarAsync<long>(verify, $"""SELECT count(*) FROM "AUDITORIA_INTEGRACIONES" WHERE token_id = '{tokenId}'""")).Should().Be(1);
        (await ExecuteScalarAsync<bool>(verify, $"""SELECT fecha_ultima_uso IS NOT NULL FROM "INTEGRATION_TOKENS" WHERE id = '{tokenId}'""")).Should().BeTrue();
    }

    private async Task<EntornoAuditoria> CrearEntornoAuditoriaAsync()
    {
        var (migrationConnection, runtimeConnection) = await CreateRoleConnectionStringsAsync();
        await MigrateAsync(migrationConnection);
        await ConfigureRlsRuntimeAsync(migrationConnection, runtimeConnection);

        var accessor = new HttpContextAccessor();
        var signer = new AuditSigner(new AuditSigningKey("clave-de-firma-de-pruebas-de-32-caracteres"));
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o
            .UseNpgsql(runtimeConnection)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(
                new RlsDbCommandInterceptor(accessor, new RlsContextSecret(RlsContextSecret)),
                new AuditSaveChangesInterceptor(accessor, NullLogger<AuditSaveChangesInterceptor>.Instance, signer)));
        services.AddScoped<IAuditService>(sp => new AuditService(
            sp.GetRequiredService<AppDbContext>(), accessor, signer, new TestAuditService.NoOpSecurityEventLog()));
        return new EntornoAuditoria(runtimeConnection, services.BuildServiceProvider(), accessor);
    }

    private sealed class EntornoAuditoria(string runtimeConnection, ServiceProvider provider, HttpContextAccessor accessor) : IAsyncDisposable
    {
        private readonly AsyncServiceScope _scope = provider.CreateAsyncScope();

        public string RuntimeConnection => runtimeConnection;

        public DefaultHttpContext CrearPeticion(string metodo, string ruta, string ip)
        {
            var http = new DefaultHttpContext { RequestServices = _scope.ServiceProvider };
            http.Request.Method = metodo;
            http.Request.Path = ruta;
            http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            accessor.HttpContext = http;
            return http;
        }

        public IntegrationTokenService TokenService(AppDbContext db)
        {
            var opciones = Options.Create(new CachingOptions());
            return new IntegrationTokenService(
                db,
                new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance),
                opciones);
        }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await provider.DisposeAsync();
        }
    }

    private sealed class ErroresLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Excepciones { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
            {
                Excepciones.Add($"{formatter(state, exception)} -> {exception.InnerException?.Message ?? exception.Message}");
            }
        }
    }
}
