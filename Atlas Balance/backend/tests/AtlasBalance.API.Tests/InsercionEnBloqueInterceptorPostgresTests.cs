using System.Net;
using AtlasBalance.API.Caching;
using AtlasBalance.API.Data;
using AtlasBalance.API.Models;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace AtlasBalance.API.Tests;

[Trait("Category", "Postgres")]
[Collection(PostgresCollection.Name)]
public sealed class InsercionEnBloqueInterceptorPostgresTests(PostgresFixture fixture)
{
    [Fact]
    public async Task Bloque_Guarda_Lo_Mismo_Que_Ef_Con_Auditoria_Firmada_Y_Cache_Invalidada()
    {
        var cuentaId = await SembrarCuentaAsync();
        var conBloque = Extractos(cuentaId, desdeFila: 1);
        var conEf = Extractos(cuentaId, desdeFila: 1001);
        var cache = new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var metricas = new CacheNamespace(Services.DashboardService.MetricsNamespace);
        var cargas = 0;
        Task<string> LeerCacheAsync() => cache.GetOrLoadAsync(metricas, cuentaId.ToString(), _ => Task.FromResult($"{++cargas}"), TimeSpan.FromMinutes(5), CancellationToken.None);
        await LeerCacheAsync();

        var (comandosBloque, guardadas) = await GuardarAsync(conBloque, cache, enBloque: true);
        guardadas.Should().BePositive();
        await LeerCacheAsync();
        cargas.Should().Be(2, "las altas en bloque tambien invalidan las metricas");
        await GuardarAsync(conEf, cache, enBloque: false);
        comandosBloque.Should().BeLessThan(6);

        await using var db = new AppDbContext(Opciones().Options);
        var filas = await db.Extractos.AsNoTracking().Where(x => x.CuentaId == cuentaId).OrderBy(x => x.FilaNumero).ToListAsync();
        var extras = await db.ExtractosColumnasExtra.AsNoTracking().ToDictionaryAsync(x => x.ExtractoId, x => x.Valor);
        filas.Should().HaveCount(60);
        for (var i = 0; i < 30; i++)
        {
            filas[i].Should().BeEquivalentTo(filas[i + 30], o => o.Excluding(x => x.Id).Excluding(x => x.FilaNumero));
            extras[filas[i].Id].Should().Be(extras[filas[i + 30].Id]);
        }

        var ids = filas.Take(30).Select(x => (Guid?)x.Id).ToList();
        var auditorias = await db.Auditorias.AsNoTracking().Where(x => ids.Contains(x.EntidadId)).ToListAsync();
        auditorias.Should().HaveCount(30).And.OnlyContain(x => x.TipoAccion == "entity_insert_Extracto");
        auditorias.Select(x => x.Secuencia).Should().OnlyHaveUniqueItems();
        auditorias.Should().OnlyContain(x => TestAuditService.Signer().Verificar(x));
        auditorias.Should().OnlyContain(x => IPAddress.Loopback.Equals(x.IpAddress));
    }

    [Fact]
    public async Task Bloque_Con_Fila_Repetida_Lanza_El_Mismo_Error_Que_Ef_Y_No_Deja_Nada()
    {
        var cuentaId = await SembrarCuentaAsync();
        var extractos = Extractos(cuentaId, desdeFila: 1);
        extractos[5].Extracto.FilaNumero = extractos[4].Extracto.FilaNumero;
        var cache = new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);

        var guardar = () => GuardarAsync(extractos, cache, enBloque: true);

        var error = (await guardar.Should().ThrowAsync<DbUpdateException>()).Which.InnerException.Should().BeOfType<PostgresException>().Subject;
        error.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        error.ConstraintName.Should().Be("ix_extractos_cuenta_id_fila_numero");
        await using var db = new AppDbContext(Opciones().Options);
        (await db.Extractos.CountAsync(x => x.CuentaId == cuentaId)).Should().Be(0);
    }

    private DbContextOptionsBuilder<AppDbContext> Opciones() =>
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(fixture.ConnectionString).UseSnakeCaseNamingConvention();

    private async Task<(int Comandos, int Guardadas)> GuardarAsync(
        List<(Extracto Extracto, ExtractoColumnaExtra Extra)> filas, CacheService cache, bool enBloque)
    {
        var auditoria = new AuditSaveChangesInterceptor(new HttpContextAccessor(), NullLogger<AuditSaveChangesInterceptor>.Instance, TestAuditService.Signer());
        auditoria.SetContextoAuditoria(null, "127.0.0.1");
        var contador = new ContadorComandos();
        var opciones = Opciones().AddInterceptors(
            auditoria, new DashboardCacheInvalidationInterceptor(new DashboardCacheInvalidator(cache), cache), contador);
        if (enBloque)
        {
            opciones.AddInterceptors(new InsercionEnBloqueInterceptor());
        }

        await using var db = new AppDbContext(opciones.Options);
        await using var transaccion = await db.Database.BeginTransactionAsync();
        db.Extractos.AddRange(filas.Select(x => x.Extracto));
        db.ExtractosColumnasExtra.AddRange(filas.Select(x => x.Extra));
        var guardadas = await db.SaveChangesAsync();
        await transaccion.CommitAsync();
        return (contador.Comandos, guardadas);
    }

    private static List<(Extracto Extracto, ExtractoColumnaExtra Extra)> Extractos(Guid cuentaId, int desdeFila) =>
        Enumerable.Range(0, 30).Select(i =>
        {
            var extracto = new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = new DateOnly(2026, 1, 1).AddDays(i),
                Concepto = i % 3 == 0 ? null : $"Nómina \"ñ\" <b>&\\ línea {i}\n\t€ 😀",
                Comentarios = i % 2 == 0 ? "" : " espacios ",
                Monto = -12345678901234.5678m + i,
                Saldo = i * 0.0001m,
                FilaNumero = desdeFila + i,
                Checked = i % 2 == 0,
                ImportacionFilaOrigen = i % 4 == 0 ? null : i,
                // 7 decimales: PostgreSQL guarda 6 y Npgsql trunca, no redondea.
                FechaImportacion = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc).AddTicks(1234569),
                FechaCreacion = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc).AddTicks(9999999)
            };
            return (extracto, new ExtractoColumnaExtra { Id = Guid.NewGuid(), ExtractoId = extracto.Id, NombreColumna = "Año", Valor = $"{{\"no\": \"es json\"}} {i}" });
        }).ToList();

    private async Task<Guid> SembrarCuentaAsync()
    {
        await using var db = new AppDbContext(Opciones().Options);
        await db.Database.MigrateAsync();
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Bloque", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Bloque", Divisa = "EUR", Activa = true };
        db.AddRange(titular, cuenta);
        await db.SaveChangesAsync();
        return cuenta.Id;
    }

    private sealed class ContadorComandos : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Comandos { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Comandos++;
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Comandos++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
