using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AtlasBalance.API.Tests;

// V-03.03: el lote de sugerencias SIN CuentaId incluia cuentas inactivas que la
// ruta con CuentaId descarta en EnsureCuentaPermitidaAsync, y recortaba a 1000
// filas con un orden sin desempate (el recorte era arbitrario entre movimientos
// con la misma fecha esperada).
public class ConciliacionSugerenciasLoteTests
{
    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task SugerirAsync_Sin_CuentaId_No_Debe_Evaluar_Cuentas_Inactivas()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var fecha = new DateOnly(2026, 6, 29);
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Lote", Tipo = TipoTitular.EMPRESA };
        var cuentaActiva = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Activa", Divisa = "EUR", Activa = true };
        var cuentaInactiva = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Inactiva", Divisa = "EUR", Activa = false };

        db.Titulares.Add(titular);
        db.Cuentas.AddRange(cuentaActiva, cuentaInactiva);
        db.Extractos.AddRange(
            new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaActiva.Id, Fecha = fecha, Concepto = "Pago REF-1", Monto = 100m, Saldo = 100m, FilaNumero = 1 },
            new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaInactiva.Id, Fecha = fecha, Concepto = "Pago REF-2", Monto = 200m, Saldo = 200m, FilaNumero = 1 });
        db.MovimientosEsperados.AddRange(
            new MovimientoEsperado { Id = Guid.NewGuid(), CuentaId = cuentaActiva.Id, FechaEsperada = fecha, Monto = 100m, Divisa = "EUR", Estado = "pendiente", Origen = "manual", UsuarioCreacionId = userId, FechaCreacion = DateTime.UtcNow },
            new MovimientoEsperado { Id = Guid.NewGuid(), CuentaId = cuentaInactiva.Id, FechaEsperada = fecha, Monto = 200m, Divisa = "EUR", Estado = "pendiente", Origen = "manual", UsuarioCreacionId = userId, FechaCreacion = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var service = new ConciliacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var sugerencias = await service.SugerirAsync(
            userId,
            RolUsuario.ADMIN.ToString(),
            new ConciliacionSugerirRequest { VentanaDias = 1 },
            new DefaultHttpContext(),
            CancellationToken.None);

        sugerencias.MovimientosEvaluados.Should().Be(1);
        sugerencias.Sugerencias.Should().ContainSingle();
        sugerencias.Sugerencias[0].CuentaId.Should().Be(cuentaActiva.Id);
        (await db.MovimientosEsperados.SingleAsync(x => x.CuentaId == cuentaInactiva.Id))
            .Estado.Should().Be("pendiente", "el lote no debe tocar una cuenta inactiva");
    }

    [Fact]
    public async Task SugerirAsync_Recorta_El_Lote_Con_Desempate_Estable_Por_Id()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var fecha = new DateOnly(2026, 6, 29);
        var titular = new Titular { Id = Guid.NewGuid(), Nombre = "Titular Recorte", Tipo = TipoTitular.EMPRESA };
        var cuenta = new Cuenta { Id = Guid.NewGuid(), TitularId = titular.Id, Nombre = "Cuenta Recorte", Divisa = "EUR", Activa = true };

        db.Titulares.Add(titular);
        db.Cuentas.Add(cuenta);
        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuenta.Id,
            Fecha = fecha,
            Concepto = "Pago",
            Monto = 100m,
            Saldo = 100m,
            FilaNumero = 1
        });

        // 1001 movimientos con la MISMA fecha esperada, insertados en orden
        // descendente de Id: sin desempate, el Take(1000) se dejaria fuera el Id
        // mas bajo y el recorte seria arbitrario.
        var ids = Enumerable.Range(0, 1001)
            .Select(_ => Guid.NewGuid())
            .OrderByDescending(x => x)
            .ToList();

        db.MovimientosEsperados.AddRange(ids.Select(id => new MovimientoEsperado
        {
            Id = id,
            CuentaId = cuenta.Id,
            FechaEsperada = fecha,
            Monto = 100m,
            Divisa = "EUR",
            Estado = "pendiente",
            Origen = "manual",
            UsuarioCreacionId = userId,
            FechaCreacion = DateTime.UtcNow
        }));
        await db.SaveChangesAsync();

        var service = new ConciliacionService(db, TestAuditService.Create(db), TestUserAccess.Create(db));

        var sugerencias = await service.SugerirAsync(
            userId,
            RolUsuario.ADMIN.ToString(),
            new ConciliacionSugerirRequest { VentanaDias = 1 },
            new DefaultHttpContext(),
            CancellationToken.None);

        sugerencias.MovimientosEvaluados.Should().Be(1000);

        var pendientes = await db.MovimientosEsperados
            .Where(x => x.Estado == "pendiente")
            .Select(x => x.Id)
            .ToListAsync();

        pendientes.Should().ContainSingle();
        pendientes[0].Should().Be(ids.Max(), "el recorte se queda con los 1000 Id mas bajos");
    }
}
