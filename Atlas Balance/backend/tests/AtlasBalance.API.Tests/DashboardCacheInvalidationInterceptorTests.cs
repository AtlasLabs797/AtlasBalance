using AtlasBalance.API.Caching;
using AtlasBalance.API.Data;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AtlasBalance.API.Tests;

// El interceptor miraba el ChangeTracker en SavedChanges, cuando EF ya habia
// hecho AcceptAllChanges y todas las entradas estan en Unchanged: no invalidaba
// nunca. Ahora captura en SavingChanges y aplica en SavedChanges.
public sealed class DashboardCacheInvalidationInterceptorTests
{
    private static AppDbContext BuildDbContext(
        SpyInvalidator spy,
        string databaseName,
        InMemoryDatabaseRoot? root = null)
    {
        var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();
        optionsBuilder.UseInMemoryDatabase(databaseName, root ?? new InMemoryDatabaseRoot());
        optionsBuilder.AddInterceptors(new DashboardCacheInvalidationInterceptor(
            spy,
            new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance)));

        return new AppDbContext(optionsBuilder.Options);
    }

    [Fact]
    public async Task SaveChanges_Debe_Invalidar_Al_Dar_De_Alta()
    {
        var spy = new SpyInvalidator();
        await using var db = BuildDbContext(spy, Guid.NewGuid().ToString());

        db.DivisasActivas.Add(new DivisaActiva { Codigo = "JPY", Activa = true });
        await db.SaveChangesAsync();

        spy.Metrics.Should().Be(1);
        spy.Reference.Should().Be(1);
        spy.Scope.Should().Be(0);
    }

    [Fact]
    public async Task SaveChanges_Debe_Invalidar_Al_Modificar()
    {
        var spy = new SpyInvalidator();
        await using var db = BuildDbContext(spy, Guid.NewGuid().ToString());

        var pais = new Pais { Id = Guid.NewGuid(), Nombre = "Espana", CodigoIso2 = "ES" };
        db.Paises.Add(pais);
        await db.SaveChangesAsync();
        spy.Reset();

        pais.Nombre = "España";
        await db.SaveChangesAsync();

        spy.Scope.Should().Be(1);
        spy.Metrics.Should().Be(0);
    }

    [Fact]
    public async Task SaveChanges_Debe_Invalidar_Al_Borrar()
    {
        var spy = new SpyInvalidator();
        await using var db = BuildDbContext(spy, Guid.NewGuid().ToString());

        var divisa = new DivisaActiva { Codigo = "JPY", Activa = true };
        db.DivisasActivas.Add(divisa);
        await db.SaveChangesAsync();
        spy.Reset();

        db.DivisasActivas.Remove(divisa);
        await db.SaveChangesAsync();

        spy.Metrics.Should().Be(1);
        spy.Reference.Should().Be(1);
    }

    [Fact]
    public async Task SaveChanges_Debe_Invalidar_La_Referencia_Aunque_Otra_Clave_No_La_Afecte()
    {
        // Dos Configuracion en el mismo SaveChanges: la primera si cambia la
        // referencia del dashboard y la segunda (SMTP) no. La segunda no puede
        // anular la invalidacion que pidio la primera.
        var spy = new SpyInvalidator();
        await using var db = BuildDbContext(spy, Guid.NewGuid().ToString());

        db.Configuraciones.AddRange(
            new Configuracion { Clave = "dashboard_color_ingresos", Valor = "#000000" },
            new Configuracion { Clave = "smtp_host", Valor = "smtp.test.local" });
        await db.SaveChangesAsync();

        spy.Reference.Should().Be(1);
    }

    [Fact]
    public async Task SaveChanges_De_Algo_No_Relacionado_No_Debe_Invalidar()
    {
        var spy = new SpyInvalidator();
        await using var db = BuildDbContext(spy, Guid.NewGuid().ToString());

        db.NotificacionesAdmin.Add(new NotificacionAdmin
        {
            Id = Guid.NewGuid(),
            Tipo = "PRUEBA",
            Mensaje = "Sin relacion con el dashboard",
            Leida = false,
            Fecha = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        spy.Metrics.Should().Be(0);
        spy.Reference.Should().Be(0);
        spy.Scope.Should().Be(0);
    }

    [Fact]
    public async Task SaveChanges_Fallido_No_Debe_Invalidar()
    {
        var databaseName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var spy = new SpyInvalidator();
        var clave = "smtp_host";

        await using (var seed = BuildDbContext(new SpyInvalidator(), databaseName, root))
        {
            seed.Configuraciones.Add(new Configuracion { Clave = clave, Valor = "smtp.test.local" });
            await seed.SaveChangesAsync();
        }

        await using var db = BuildDbContext(spy, databaseName, root);
        var configuracion = await db.Configuraciones.SingleAsync(x => x.Clave == clave);
        db.Configuraciones.Remove(configuracion);

        // Otro contexto borra la fila antes: el SaveChanges de este falla por
        // concurrencia y no debe invalidar nada.
        await using (var otro = BuildDbContext(new SpyInvalidator(), databaseName, root))
        {
            otro.Configuraciones.Remove(new Configuracion { Clave = clave, Valor = "smtp.test.local" });
            await otro.SaveChangesAsync();
        }

        var act = () => db.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>();

        spy.Metrics.Should().Be(0);
        spy.Reference.Should().Be(0);
        spy.Scope.Should().Be(0);

        // El estado pendiente se descarta: un guardado posterior que si sale
        // bien tampoco invalida por arrastre.
        db.ChangeTracker.Clear();
        db.NotificacionesAdmin.Add(new NotificacionAdmin
        {
            Id = Guid.NewGuid(),
            Tipo = "PRUEBA",
            Mensaje = "Sin relacion con el dashboard",
            Leida = false,
            Fecha = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        spy.Metrics.Should().Be(0);
        spy.Reference.Should().Be(0);
        spy.Scope.Should().Be(0);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task Token_De_Integracion_Solo_Se_Invalida_Si_Cambia_Algo_Mas_Que_Su_Uso(bool revocar, int cargasEsperadas)
    {
        var cache = new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new DashboardCacheInvalidationInterceptor(new SpyInvalidator(), cache))
            .Options);
        var token = new IntegrationToken { Id = Guid.NewGuid(), Nombre = "t", TokenHash = "h", UsuarioCreadorId = Guid.NewGuid() };
        db.IntegrationTokens.Add(token);
        await db.SaveChangesAsync();

        var cargas = 0;
        Task<string?> Cargar() => cache.GetOrLoadAsync<string?>(
            new CacheNamespace(IntegrationTokenService.Namespace),
            "h",
            _ => { cargas++; return Task.FromResult<string?>("valor"); },
            TimeSpan.FromMinutes(1),
            CancellationToken.None);
        await Cargar();

        token.FechaUltimaUso = DateTime.UtcNow;
        token.LastUsedIpAddress = "10.0.0.1";
        if (revocar)
        {
            token.Estado = EstadoTokenIntegracion.Revocado;
        }
        await db.SaveChangesAsync();
        await Cargar();

        cargas.Should().Be(cargasEsperadas);
    }

    private sealed class SpyInvalidator : IDashboardCacheInvalidator
    {
        public int Scope { get; private set; }
        public int Reference { get; private set; }
        public int Metrics { get; private set; }

        public void InvalidateDashboardScope() => Scope++;

        public void InvalidateDashboardReference() => Reference++;

        public void InvalidateDashboardMetrics() => Metrics++;

        public void Reset()
        {
            Scope = 0;
            Reference = 0;
            Metrics = 0;
        }
    }
}
