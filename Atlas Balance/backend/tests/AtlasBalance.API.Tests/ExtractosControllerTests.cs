using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using AtlasBalance.API.Controllers;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace AtlasBalance.API.Tests;

public sealed class ExtractosControllerTests
{
    [Fact]
    public void SaveColumnasVisiblesRequest_Should_Deserialize_Global_Scope_From_Snake_Case_Json()
    {
        const string withNullCuentaId = """
        {
          "cuenta_id": null,
          "titular_id": null,
          "pais_id": null,
          "columnas_visibles": ["fecha", "monto"]
        }
        """;

        const string withoutCuentaId = """
        {
          "columnas_visibles": ["fecha", "monto"]
        }
        """;

        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        };

        var requestWithNull = JsonSerializer.Deserialize<SaveColumnasVisiblesRequest>(withNullCuentaId, options);
        var requestWithoutCuenta = JsonSerializer.Deserialize<SaveColumnasVisiblesRequest>(withoutCuentaId, options);

        requestWithNull.Should().NotBeNull();
        requestWithNull!.CuentaId.Should().BeNull();
        requestWithNull.TitularId.Should().BeNull();
        requestWithNull.PaisId.Should().BeNull();
        requestWithNull.ColumnasVisibles.Should().BeEquivalentTo("fecha", "monto");

        requestWithoutCuenta.Should().NotBeNull();
        requestWithoutCuenta!.CuentaId.Should().BeNull();
        requestWithoutCuenta.ColumnasVisibles.Should().BeEquivalentTo("fecha", "monto");
    }

    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task SaveColumnasVisibles_Should_Store_Global_Scope_When_CuentaId_Is_Null()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        await db.SaveChangesAsync();

        var controller = new ExtractosController(db, new NoOpAlertaService(), NullLogger<AtlasBalance.API.Controllers.ExtractosController>.Instance, TestUserAccess.Create(db));
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, nameof(RolUsuario.GERENTE))
        ], "TestAuth");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };

        var result = await controller.SaveColumnasVisibles(
            new SaveColumnasVisiblesRequest
            {
                CuentaId = null,
                ColumnasVisibles = ["fecha", "monto"],
                OrdenColumnas = ["monto", "concepto", "fecha"]
            },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var pref = await db.PreferenciasUsuarioCuenta.SingleAsync();
        pref.UsuarioId.Should().Be(userId);
        pref.PaisId.Should().BeNull();
        pref.TitularId.Should().BeNull();
        pref.CuentaId.Should().BeNull();
        pref.ColumnasVisibles.Should().Contain("monto");
        JsonSerializer.Deserialize<string[]>(pref.OrdenColumnas!).Should().Equal("monto", "concepto", "fecha");

        var readResult = await controller.GetColumnasVisibles(ct: CancellationToken.None);
        readResult.Should().BeOfType<OkObjectResult>();
        var readPayload = readResult.As<OkObjectResult>().Value;
        readPayload.Should().NotBeNull();
        readPayload!.GetType().GetProperty("columnas_visibles")!.GetValue(readPayload)
            .Should().BeEquivalentTo(new[] { "fecha", "monto" });
        readPayload.GetType().GetProperty("orden_columnas")!.GetValue(readPayload)
            .Should().BeEquivalentTo(new[] { "monto", "concepto", "fecha" });

        await controller.SaveColumnasVisibles(new SaveColumnasVisiblesRequest { ColumnasVisibles = ["fecha"] }, CancellationToken.None);
        JsonSerializer.Deserialize<string[]>(pref.OrdenColumnas!).Should().Equal("monto", "concepto", "fecha");
    }

    [Fact]
    public async Task GetCuentaResumen_Should_Anchor_Selected_Period_To_Latest_Movement()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var latestMovement = DateOnly.FromDateTime(DateTime.UtcNow.Date).AddMonths(-2);
        var periodStart = latestMovement.AddMonths(-1);

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.resumen@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Resumen",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Resumen", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta
        {
            Id = cuentaId,
            TitularId = titularId,
            Nombre = "Cuenta Resumen",
            Iban = "ES9121000418450200051332",
            BancoNombre = "CaixaBank",
            Divisa = "EUR",
            Activa = true
        });
        db.Extractos.AddRange(
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = periodStart.AddDays(-1),
                Monto = 999m,
                Saldo = 999m,
                FilaNumero = 1
            },
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = periodStart,
                Monto = 100m,
                Saldo = 1099m,
                FilaNumero = 2
            },
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = latestMovement,
                Monto = -30m,
                Saldo = 1069m,
                FilaNumero = 3
            });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);

        var result = await controller.GetCuentaResumen(cuentaId, "1m", null, CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var summary = ok.Value.Should().BeOfType<CuentaResumenKpiResponse>().Subject;
        // V-02-07: el KPI de cuenta devuelve el IBAN enmascarado (minimizacion de datos).
        summary.Iban.Should().Be("********************1332");
        summary.BancoNombre.Should().Be("CaixaBank");
        summary.SaldoActual.Should().Be(1069m);
        summary.IngresosMes.Should().Be(100m);
        summary.EgresosMes.Should().Be(30m);
    }

    [Fact]
    public async Task Crear_Should_Insert_Intermediate_Row_And_Shift_FilaNumeros()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.insert@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Insert",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Insert", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Insert", Divisa = "EUR", Activa = true });
        db.Extractos.AddRange(
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Abajo",
                Monto = 1m,
                Saldo = 1m,
                FilaNumero = 1
            },
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Medio",
                Monto = 2m,
                Saldo = 3m,
                FilaNumero = 2
            },
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Arriba",
                Monto = 3m,
                Saldo = 6m,
                FilaNumero = 3
            });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);

        var result = await controller.Crear(new CreateExtractoRequest
        {
            CuentaId = cuentaId,
            InsertBeforeFilaNumero = 3,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Nueva intermedia",
            Monto = 0m,
            Saldo = 6m
        }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var ordered = await db.Extractos.Where(e => e.CuentaId == cuentaId).OrderByDescending(e => e.FilaNumero).ToListAsync();
        ordered.Select(e => e.Concepto).Should().Equal("Arriba", "Nueva intermedia", "Medio", "Abajo");
        ordered.Select(e => e.FilaNumero).Should().Equal(4, 3, 2, 1);
    }

    [Fact]
    public async Task Listar_Should_Not_Return_Deleted_Rows_To_NonAdmin_Even_When_Requested()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.extractos@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Extractos",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Extractos", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Extractos", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeVerCuentas = true
        });
        db.Extractos.AddRange(
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Visible",
                Monto = 10m,
                Saldo = 10m,
                FilaNumero = 1
            },
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Eliminado",
                Monto = 20m,
                Saldo = 30m,
                FilaNumero = 2,
                DeletedAt = DateTime.UtcNow,
                DeletedById = userId
            });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.Listar(incluirEliminados: true, ct: CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var page = ok.Value.Should().BeOfType<PaginatedResponse<ExtractoListItemResponse>>().Subject;
        page.Total.Should().Be(1);
        page.Data.Should().ContainSingle();
        page.Data.Single().Concepto.Should().Be("Visible");
        page.Data.Single().DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task Listar_Should_Return_Empty_For_DashboardOnly_GlobalPermission()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularAId = Guid.NewGuid();
        var titularBId = Guid.NewGuid();
        var cuentaAId = Guid.NewGuid();
        var cuentaBId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.dashboard-only@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Dashboard",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.AddRange(
            new Titular { Id = titularAId, Nombre = "Titular A", Tipo = TipoTitular.EMPRESA },
            new Titular { Id = titularBId, Nombre = "Titular B", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.AddRange(
            new Cuenta { Id = cuentaAId, TitularId = titularAId, Nombre = "Cuenta A", Divisa = "EUR", Activa = true },
            new Cuenta { Id = cuentaBId, TitularId = titularBId, Nombre = "Cuenta B", Divisa = "USD", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = null,
            TitularId = null,
            PuedeAgregarLineas = false,
            PuedeEditarLineas = false,
            PuedeEliminarLineas = false,
            PuedeImportar = false,
            PuedeVerDashboard = true
        });
        db.Extractos.AddRange(
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaAId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Cuenta A",
                Monto = 10m,
                Saldo = 10m,
                FilaNumero = 1
            },
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaBId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Cuenta B",
                Monto = 20m,
                Saldo = 20m,
                FilaNumero = 1
            });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.Listar(ct: CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var page = ok.Value.Should().BeOfType<PaginatedResponse<ExtractoListItemResponse>>().Subject;
        page.Total.Should().Be(0);
        page.Data.Should().BeEmpty();
    }

    [Fact]
    public async Task Listar_Should_Return_Empty_For_DashboardOnly_ScopedPermission()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.dashboard-scoped@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Dashboard Scoped",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Scoped", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Scoped", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            TitularId = titularId,
            PuedeVerDashboard = true
        });
        db.Extractos.Add(new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "No visible",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 1
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.Listar(ct: CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var page = ok.Value.Should().BeOfType<PaginatedResponse<ExtractoListItemResponse>>().Subject;
        page.Total.Should().Be(0);
        page.Data.Should().BeEmpty();
    }

    [Fact]
    public async Task Listar_Should_Return_All_Rows_For_ViewAccounts_GlobalPermission()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularAId = Guid.NewGuid();
        var titularBId = Guid.NewGuid();
        var cuentaAId = Guid.NewGuid();
        var cuentaBId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.all-accounts@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Todas Cuentas",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.AddRange(
            new Titular { Id = titularAId, Nombre = "Titular A", Tipo = TipoTitular.EMPRESA },
            new Titular { Id = titularBId, Nombre = "Titular B", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.AddRange(
            new Cuenta { Id = cuentaAId, TitularId = titularAId, Nombre = "Cuenta A", Divisa = "EUR", Activa = true },
            new Cuenta { Id = cuentaBId, TitularId = titularBId, Nombre = "Cuenta B", Divisa = "USD", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = null,
            TitularId = null,
            PuedeVerCuentas = true
        });
        db.Extractos.AddRange(
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaAId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Cuenta A",
                Monto = 10m,
                Saldo = 10m,
                FilaNumero = 1
            },
            new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaBId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Cuenta B",
                Monto = 20m,
                Saldo = 20m,
                FilaNumero = 1
            });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.Listar(ct: CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var page = ok.Value.Should().BeOfType<PaginatedResponse<ExtractoListItemResponse>>().Subject;
        page.Total.Should().Be(2);
        page.Data.Select(row => row.Concepto).Should().BeEquivalentTo("Cuenta A", "Cuenta B");
    }

    [Fact]
    public async Task Listar_Should_Return_Nonempty_ExtraColumns_From_Account_Scope_Beyond_Filters_And_Page()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var firstExtractoId = Guid.NewGuid();
        var secondExtractoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.extractos.columnas-disponibles@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Columnas Disponibles",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Columnas Disponibles", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Columnas Disponibles", Divisa = "EUR", Activa = true });
        db.Extractos.AddRange(
            new Extracto
            {
                Id = firstExtractoId,
                CuentaId = cuentaId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Pagina sin extra",
                Monto = 10m,
                Saldo = 10m,
                FilaNumero = 1
            },
            new Extracto
            {
                Id = secondExtractoId,
                CuentaId = cuentaId,
                Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
                Concepto = "Pagina con extra",
                Monto = 20m,
                Saldo = 30m,
                FilaNumero = 2
            });
        db.ExtractosColumnasExtra.AddRange(
            new ExtractoColumnaExtra { Id = Guid.NewGuid(), ExtractoId = secondExtractoId, NombreColumna = "canal", Valor = "Banca online" },
            new ExtractoColumnaExtra { Id = Guid.NewGuid(), ExtractoId = secondExtractoId, NombreColumna = "vacia", Valor = "  " });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);

        var result = await controller.Listar(page: 1, pageSize: 1, sortBy: "fila_numero", sortDir: "asc", cuentaId: cuentaId, search: "sin extra", ct: CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var page = ok.Value.Should().BeOfType<PaginatedResponse<ExtractoListItemResponse>>().Subject;
        page.Data.Should().ContainSingle(row => row.Id == firstExtractoId);
        page.ColumnasDisponibles.Should().ContainSingle().Which.Should().Be("canal");
    }

    [Fact]
    public async Task Listar_Should_Filter_By_PaisId()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var paisAId = Guid.NewGuid();
        var paisBId = Guid.NewGuid();
        var cuentaAId = Guid.NewGuid();
        var cuentaBId = Guid.NewGuid();
        var cuentaSinPaisId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.extractos.pais@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Extractos Pais",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Paises.AddRange(
            new Pais { Id = paisAId, Nombre = "Espana", CodigoIso2 = "ES", Activo = true },
            new Pais { Id = paisBId, Nombre = "Mexico", CodigoIso2 = "MX", Activo = true });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Pais", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.AddRange(
            new Cuenta { Id = cuentaAId, TitularId = titularId, Nombre = "Cuenta ES", Divisa = "EUR", PaisId = paisAId, Activa = true },
            new Cuenta { Id = cuentaBId, TitularId = titularId, Nombre = "Cuenta MX", Divisa = "MXN", PaisId = paisBId, Activa = true },
            new Cuenta { Id = cuentaSinPaisId, TitularId = titularId, Nombre = "Cuenta General", Divisa = "EUR", Activa = true });
        db.Extractos.AddRange(
            new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaAId, Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date), Concepto = "Movimiento ES", Monto = 10m, Saldo = 10m, FilaNumero = 1 },
            new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaBId, Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date), Concepto = "Movimiento MX", Monto = 20m, Saldo = 20m, FilaNumero = 1 },
            new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaSinPaisId, Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date), Concepto = "Movimiento General", Monto = 30m, Saldo = 30m, FilaNumero = 1 });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);

        var result = await controller.Listar(paisId: paisAId, ct: CancellationToken.None);

        var page = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<PaginatedResponse<ExtractoListItemResponse>>().Subject;
        page.Total.Should().Be(1);
        page.Data.Should().ContainSingle();
        page.Data.Single().Concepto.Should().Be("Movimiento ES");
        page.Data.Single().CuentaId.Should().Be(cuentaAId);
    }

    [Fact]
    public async Task GetCuentaResumen_Should_Return_NotFound_When_PaisId_Does_Not_Match()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var paisAId = Guid.NewGuid();
        var paisBId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.extractos.resumen.pais@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Extractos Resumen Pais",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Paises.AddRange(
            new Pais { Id = paisAId, Nombre = "Espana", CodigoIso2 = "ES", Activo = true },
            new Pais { Id = paisBId, Nombre = "Mexico", CodigoIso2 = "MX", Activo = true });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Pais", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta ES", Divisa = "EUR", PaisId = paisAId, Activa = true });
        db.Extractos.Add(new Extracto { Id = Guid.NewGuid(), CuentaId = cuentaId, Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date), Concepto = "Movimiento ES", Monto = 10m, Saldo = 10m, FilaNumero = 1 });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);

        var result = await controller.GetCuentaResumen(cuentaId, "1m", paisBId, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Restaurar_Should_Require_DeletePermission()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.restore@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Restore",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Restore", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Restore", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeVerCuentas = true,
            PuedeAgregarLineas = true,
            PuedeEliminarLineas = false
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Eliminado",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 1,
            DeletedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.Restaurar(extractoId, CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
        (await db.Extractos.IgnoreQueryFilters().SingleAsync(x => x.Id == extractoId)).DeletedAt.Should().NotBeNull();
    }

    /// <summary>
    /// H3: al restaurar, la linea vuelve a entrar en los indices parciales de
    /// la tabla (huella de importacion y fila_numero). Si el movimiento se
    /// reimporto mientras estaba en la papelera, el guardado choca con el
    /// indice unico y la API debe responder 409, no 500.
    ///
    /// El provider InMemory no crea indices unicos, asi que la violacion se
    /// provoca con un interceptor que lanza el mismo DbUpdateException que
    /// Npgsql deja (PostgresException 23505). El caso real contra PostgreSQL
    /// esta en ExtractosRestaurarPostgresTests.
    /// </summary>
    [Fact]
    public async Task Restaurar_Devuelve409_CuandoElGuardadoChocaConUnaViolacionDeIndiceUnico()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new ViolacionIndiceUnicoInterceptor())
            .Options;
        await using var db = new AppDbContext(options);

        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.restore-409@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Restore 409",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Restore 409", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Restore 409", Divisa = "EUR", Activa = true });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Reimportado",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 1,
            ImportacionFingerprint = "huella-reimportada",
            DeletedAt = DateTime.UtcNow,
            DeletedById = userId
        });
        await db.SaveChangesAsync();

        // Instancia que el controlador va a usar (misma entrada del change
        // tracker): sirve para comprobar que queda desvinculada.
        var entidad = db.ChangeTracker.Entries<Extracto>().Single(e => e.Entity.Id == extractoId).Entity;

        var controller = BuildController(db, userId, RolUsuario.ADMIN);

        var result = await controller.Restaurar(extractoId, CancellationToken.None);

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        var error = conflict.Value!.GetType().GetProperty("error")!.GetValue(conflict.Value) as string;
        error.Should().Contain("No se puede restaurar");

        // El guardado no llego a aplicarse: la linea sigue en la papelera.
        var enPapelera = await db.Extractos.IgnoreQueryFilters().SingleAsync(x => x.Id == extractoId);
        enPapelera.DeletedAt.Should().NotBeNull();

        // No se escribe auditoria de una restauracion que no ha ocurrido.
        (await db.Auditorias.CountAsync()).Should().Be(0);

        // La entidad queda desvinculada: el DbContext no sigue sucio.
        db.Entry(entidad).State.Should().Be(EntityState.Detached);
    }

    [Fact]
    public async Task GetAuditCelda_Should_Not_Return_Audit_For_Deleted_Extracto_To_NonAdmin()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.audit-soft-delete@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Audit",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Audit", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Audit", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeVerCuentas = true
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Eliminado",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 1,
            DeletedAt = DateTime.UtcNow
        });
        db.Auditorias.Add(new Auditoria
        {
            Id = Guid.NewGuid(),
            TipoAccion = "extracto_actualizado",
            EntidadTipo = "EXTRACTOS",
            EntidadId = extractoId,
            ColumnaNombre = "concepto",
            ValorAnterior = "Antes",
            ValorNuevo = "Despues",
            Timestamp = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.GetAuditCelda(extractoId, "concepto", ct: CancellationToken.None);

        // S-8 (LOTE 6): el extracto EXISTE (esta en la papelera) y el actor no es
        // admin, asi que no tiene permiso sobre el -> 403. Antes devolvia 404
        // ("no existe"), que no distingue "no existe" de "no me dejan".
        result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task ToggleFlag_Should_Require_Flagged_EditPermission_When_Flag_Changes()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.flag-note@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Nota Flag",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Flag", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Flag", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeEditarLineas = true
        });
        db.PreferenciasUsuarioCuenta.Add(new PreferenciaUsuarioCuenta
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            ColumnasEditables = """["flagged_nota"]"""
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Flag",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 1,
            Flagged = false
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.ToggleFlag(extractoId, new ToggleFlagRequest { Flagged = true, Nota = "No autorizada" }, CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
        var extracto = await db.Extractos.SingleAsync(x => x.Id == extractoId);
        extracto.Flagged.Should().BeFalse();
        extracto.FlaggedNota.Should().BeNull();
    }

    [Fact]
    public async Task ToggleFlag_Should_Allow_Note_Edit_When_Flag_Does_Not_Change()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.flag-note-ok@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Nota Flag OK",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Flag OK", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Flag OK", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeEditarLineas = true
        });
        db.PreferenciasUsuarioCuenta.Add(new PreferenciaUsuarioCuenta
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            ColumnasEditables = """["flagged_nota"]"""
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Flag",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 1,
            Flagged = true,
            FlaggedNota = "Anterior"
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.ToggleFlag(extractoId, new ToggleFlagRequest { Flagged = true, Nota = "Nueva" }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var extracto = await db.Extractos.SingleAsync(x => x.Id == extractoId);
        extracto.Flagged.Should().BeTrue();
        extracto.FlaggedNota.Should().Be("Nueva");
    }

    [Fact]
    public async Task ToggleFlag_Should_Clear_All_Flagged_Fields_When_Unflagging()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        var flaggedAt = DateTime.UtcNow.AddMinutes(-5);

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.flag-unflag@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Unflag",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Unflag", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Unflag", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeEditarLineas = true
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Unflag",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 1,
            Flagged = true,
            FlaggedNota = "Quitar",
            FlaggedAt = flaggedAt,
            FlaggedById = userId
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.ToggleFlag(extractoId, new ToggleFlagRequest { Flagged = false }, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var extracto = await db.Extractos.SingleAsync(x => x.Id == extractoId);
        extracto.Flagged.Should().BeFalse();
        extracto.FlaggedNota.Should().BeNull();
        extracto.FlaggedAt.Should().BeNull();
        extracto.FlaggedById.Should().BeNull();
        extracto.UsuarioModificacionId.Should().Be(userId);
        extracto.FechaModificacion.Should().NotBeNull();

        var auditoria = await db.Auditorias.SingleAsync(a => a.TipoAccion == "extracto_toggle_flag" && a.ColumnaNombre == "flagged");
        auditoria.ValorAnterior.Should().Be("True");
        auditoria.ValorNuevo.Should().Be("False");
    }

    [Fact]
    public async Task ToggleFlag_Should_Forbid_Unflag_When_Flagged_Column_Not_In_Editable_Set()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.flag-unflag-forbid@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Unflag Forbid",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Unflag Forbid", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Unflag Forbid", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeEditarLineas = true
        });
        db.PreferenciasUsuarioCuenta.Add(new PreferenciaUsuarioCuenta
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            ColumnasEditables = """["flagged_nota"]"""
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Unflag",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 1,
            Flagged = true,
            FlaggedNota = "Persistente",
            FlaggedAt = DateTime.UtcNow,
            FlaggedById = userId
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.ToggleFlag(extractoId, new ToggleFlagRequest { Flagged = false }, CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
        var extracto = await db.Extractos.SingleAsync(x => x.Id == extractoId);
        extracto.Flagged.Should().BeTrue();
        extracto.FlaggedNota.Should().Be("Persistente");
        extracto.FlaggedAt.Should().NotBeNull();
        extracto.FlaggedById.Should().Be(userId);
    }

    [Fact]
    public async Task SaveColumnasVisibles_Should_Store_Exact_Country_Titular_Account_Scope()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var paisId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.columnas.scope@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Columnas Scope",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Paises.Add(new Pais { Id = paisId, Nombre = "Espana", CodigoIso2 = "ES", Activo = true });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Columnas", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, PaisId = paisId, Nombre = "Cuenta Columnas", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            PaisId = paisId,
            TitularId = titularId,
            PuedeVerCuentas = true
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.SaveColumnasVisibles(
            new SaveColumnasVisiblesRequest
            {
                CuentaId = cuentaId,
                ColumnasVisibles = ["fecha", "monto"]
            },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var pref = await db.PreferenciasUsuarioCuenta.SingleAsync();
        pref.UsuarioId.Should().Be(userId);
        pref.PaisId.Should().Be(paisId);
        pref.TitularId.Should().Be(titularId);
        pref.CuentaId.Should().Be(cuentaId);
        pref.ColumnasVisibles.Should().Contain("monto");
    }

    [Fact]
    public async Task Actualizar_Should_Not_Treat_VisibleColumns_Preference_As_Unrestricted_EditColumns()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var paisId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.columnas.edit@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Columnas Edit",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Paises.Add(new Pais { Id = paisId, Nombre = "Espana", CodigoIso2 = "ES", Activo = true });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Edit", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, PaisId = paisId, Nombre = "Cuenta Edit", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            PaisId = paisId,
            TitularId = titularId,
            PuedeVerCuentas = true,
            PuedeEditarLineas = true
        });
        db.PreferenciasUsuarioCuenta.AddRange(
            new PreferenciaUsuarioCuenta
            {
                Id = Guid.NewGuid(),
                UsuarioId = userId,
                PaisId = paisId,
                TitularId = titularId,
                ColumnasEditables = """["fecha"]"""
            },
            new PreferenciaUsuarioCuenta
            {
                Id = Guid.NewGuid(),
                UsuarioId = userId,
                PaisId = paisId,
                TitularId = titularId,
                CuentaId = cuentaId,
                ColumnasVisibles = """["fecha","monto"]"""
            });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Movimiento",
            Monto = 10m,
            Saldo = 10m,
            FilaNumero = 1
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.Actualizar(
            extractoId,
            new UpdateExtractoRequest { Monto = 20m },
            CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        var extracto = await db.Extractos.SingleAsync(x => x.Id == extractoId);
        extracto.Monto.Should().Be(10m);
    }

    [Fact]
    public async Task GetCuentasTitular_Should_Forbid_Unauthorized_Titular()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.sinpermiso@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Sin Permiso",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Privado", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = Guid.NewGuid(), TitularId = titularId, Nombre = "Cuenta Privada", Divisa = "EUR", Activa = true });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.GetCuentasTitular(titularId, "1m", null, CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task GuardarDesglose_Should_Create_Summary_And_Not_Mutate_Extracto()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.desglose@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Desglose",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);
        var version = await GetDesgloseVersion(controller, extractoId);

        var result = await controller.GuardarDesglose(
            extractoId,
            new ExtractoDesgloseUpsertRequest
            {
                Version = version,
                Lineas =
                [
                    new ExtractoDesgloseLineaRequest { TerceroNombre = "Persona A", Importe = -60m },
                    new ExtractoDesgloseLineaRequest { TerceroNombre = "Persona B", Importe = -40m, Notas = "Cuota julio" }
                ]
            },
            CancellationToken.None);

        var payload = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ExtractoDesgloseResumenResponse>().Subject;
        payload.Count.Should().Be(2);
        payload.Total.Should().Be(-100m);
        payload.Estado.Should().Be("cuadrado");
        payload.Diferencia.Should().Be(0m);

        var extracto = await db.Extractos.SingleAsync(x => x.Id == extractoId);
        extracto.Monto.Should().Be(-100m);
        extracto.Saldo.Should().Be(900m);
        extracto.FilaNumero.Should().Be(7);

        var listResult = await controller.Listar(ct: CancellationToken.None);
        var listPayload = listResult.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PaginatedResponse<ExtractoListItemResponse>>().Subject;
        var row = listPayload.Data.Single();
        row.DesgloseCount.Should().Be(2);
        row.DesgloseTotal.Should().Be(-100m);
        row.DesgloseEstado.Should().Be("cuadrado");
    }

    [Fact]
    public async Task GuardarDesglose_Should_SoftDelete_Omitted_Lines()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        var keptLineId = Guid.NewGuid();
        var omittedLineId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.desglose.softdelete@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Desglose Soft Delete",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        db.ExtractosDesgloses.AddRange(
            new ExtractoDesglose { Id = keptLineId, ExtractoId = extractoId, Orden = 1, TerceroNombre = "Persona A", Importe = -60m },
            new ExtractoDesglose { Id = omittedLineId, ExtractoId = extractoId, Orden = 2, TerceroNombre = "Persona B", Importe = -40m });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);
        var version = await GetDesgloseVersion(controller, extractoId);

        var result = await controller.GuardarDesglose(
            extractoId,
            new ExtractoDesgloseUpsertRequest
            {
                Version = version,
                Lineas =
                [
                    new ExtractoDesgloseLineaRequest { Id = keptLineId, TerceroNombre = "Persona A actualizada", Importe = -60m }
                ]
            },
            CancellationToken.None);

        var payload = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ExtractoDesgloseResumenResponse>().Subject;
        payload.Count.Should().Be(1);
        payload.Total.Should().Be(-60m);
        payload.Estado.Should().Be("descuadrado");

        var allLines = await db.ExtractosDesgloses.IgnoreQueryFilters().Where(x => x.ExtractoId == extractoId).ToListAsync();
        allLines.Single(x => x.Id == keptLineId).DeletedAt.Should().BeNull();
        allLines.Single(x => x.Id == omittedLineId).DeletedAt.Should().NotBeNull();
        (await db.ExtractosDesgloses.CountAsync(x => x.ExtractoId == extractoId)).Should().Be(1);
    }

    [Fact]
    public async Task GuardarDesglose_Should_Return_Conflict_When_Version_Is_Stale()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.desglose.conflict@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Desglose Conflict",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        db.ExtractosDesgloses.Add(new ExtractoDesglose
        {
            Id = lineId,
            ExtractoId = extractoId,
            Orden = 1,
            TerceroNombre = "Persona A",
            Importe = -100m
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);
        var staleVersion = await GetDesgloseVersion(controller, extractoId);
        var firstSave = await controller.GuardarDesglose(
            extractoId,
            new ExtractoDesgloseUpsertRequest
            {
                Version = staleVersion,
                Lineas = [new ExtractoDesgloseLineaRequest { Id = lineId, TerceroNombre = "Persona A", Importe = -80m }]
            },
            CancellationToken.None);
        firstSave.Should().BeOfType<OkObjectResult>();

        var result = await controller.GuardarDesglose(
            extractoId,
            new ExtractoDesgloseUpsertRequest
            {
                Version = staleVersion,
                Lineas = [new ExtractoDesgloseLineaRequest { Id = lineId, TerceroNombre = "Persona A", Importe = -60m }]
            },
            CancellationToken.None);

        result.Should().BeOfType<ConflictObjectResult>();
        var line = await db.ExtractosDesgloses.SingleAsync(x => x.Id == lineId);
        line.Importe.Should().Be(-80m);
    }

    [Fact]
    public async Task GuardarDesglose_Should_Reject_Invalid_Lines()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.desglose.invalid@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Desglose Invalid",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);
        var version = await GetDesgloseVersion(controller, extractoId);

        var result = await controller.GuardarDesglose(
            extractoId,
            new ExtractoDesgloseUpsertRequest
            {
                Version = version,
                Lineas = [new ExtractoDesgloseLineaRequest { TerceroNombre = " ", Importe = -10m }]
            },
            CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task GuardarDesglose_Should_Reject_Missing_Lineas_Without_Deleting_Current_Lines()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.desglose.missing-lineas@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Desglose Missing Lineas",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        db.ExtractosDesgloses.Add(new ExtractoDesglose
        {
            Id = lineId,
            ExtractoId = extractoId,
            Orden = 1,
            TerceroNombre = "Persona A",
            Importe = -100m
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.ADMIN);
        var version = await GetDesgloseVersion(controller, extractoId);

        var result = await controller.GuardarDesglose(extractoId, new ExtractoDesgloseUpsertRequest { Version = version }, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        var allLines = await db.ExtractosDesgloses.IgnoreQueryFilters().Where(x => x.ExtractoId == extractoId).ToListAsync();
        allLines.Should().ContainSingle();
        allLines.Single().DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task GuardarDesglose_Should_Forbid_When_User_Cannot_Edit_Lineas()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.desglose.viewonly@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Desglose View Only",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeVerCuentas = true,
            PuedeEditarLineas = false
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);
        var version = await GetDesgloseVersion(controller, extractoId);

        var result = await controller.GuardarDesglose(
            extractoId,
            new ExtractoDesgloseUpsertRequest
            {
                Version = version,
                Lineas = [new ExtractoDesgloseLineaRequest { TerceroNombre = "Persona A", Importe = -100m }]
            },
            CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task GuardarDesglose_Should_Forbid_When_User_Cannot_Edit_Desglose_Column()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.desglose.column-denied@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Desglose Column Denied",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeVerCuentas = true,
            PuedeEditarLineas = true
        });
        db.PreferenciasUsuarioCuenta.Add(new PreferenciaUsuarioCuenta
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            ColumnasEditables = """["fecha"]"""
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);
        var version = await GetDesgloseVersion(controller, extractoId);

        var result = await controller.GuardarDesglose(
            extractoId,
            new ExtractoDesgloseUpsertRequest
            {
                Version = version,
                Lineas = [new ExtractoDesgloseLineaRequest { TerceroNombre = "Persona A", Importe = -100m }]
            },
            CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
        (await db.ExtractosDesgloses.CountAsync(x => x.ExtractoId == extractoId)).Should().Be(0);
    }

    [Fact]
    public async Task GetDesglose_Should_Allow_User_With_View_Access()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.desglose.view@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Desglose View",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeVerCuentas = true
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        db.ExtractosDesgloses.Add(new ExtractoDesglose
        {
            Id = Guid.NewGuid(),
            ExtractoId = extractoId,
            Orden = 1,
            TerceroNombre = "Persona A",
            Importe = -100m
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.GetDesglose(extractoId, CancellationToken.None);

        var payload = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ExtractoDesgloseResumenResponse>().Subject;
        payload.Count.Should().Be(1);
        payload.Estado.Should().Be("cuadrado");
    }

    // V-03.03: omitir lineas en el body las BORRA. Sin PuedeEliminarLineas el
    // desglose no se puede vaciar, aunque se tenga permiso de edicion.
    [Fact]
    public async Task GuardarDesglose_Should_Forbid_When_Deleting_Lines_Without_Delete_Permission()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        var keptLineId = Guid.NewGuid();
        var omittedLineId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.desglose.no-delete@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Desglose No Delete",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeVerCuentas = true,
            PuedeEditarLineas = true,
            PuedeEliminarLineas = false
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        db.ExtractosDesgloses.AddRange(
            new ExtractoDesglose { Id = keptLineId, ExtractoId = extractoId, Orden = 1, TerceroNombre = "Persona A", Importe = -60m },
            new ExtractoDesglose { Id = omittedLineId, ExtractoId = extractoId, Orden = 2, TerceroNombre = "Persona B", Importe = -40m });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);
        var version = await GetDesgloseVersion(controller, extractoId);

        // El body omite la segunda linea: eso es un borrado.
        var result = await controller.GuardarDesglose(
            extractoId,
            new ExtractoDesgloseUpsertRequest
            {
                Version = version,
                Lineas =
                [
                    new ExtractoDesgloseLineaRequest { Id = keptLineId, TerceroNombre = "Persona A", Importe = -60m }
                ]
            },
            CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();

        // No se ha tocado nada: la linea omitida sigue viva y con su importe.
        var allLines = await db.ExtractosDesgloses.IgnoreQueryFilters().Where(x => x.ExtractoId == extractoId).ToListAsync();
        allLines.Should().HaveCount(2);
        allLines.Should().OnlyContain(x => x.DeletedAt == null);
    }

    // V-03.03: un upsert sin bajas NO exige permiso de borrado; sigue valiendo
    // solo CanEdit + CanEditColumn("desglose").
    [Fact]
    public async Task GuardarDesglose_Should_Allow_Upsert_Without_Delete_Permission_When_No_Line_Is_Removed()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        var extractoId = Guid.NewGuid();
        var existingLineId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.desglose.upsert@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente Desglose Upsert",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Desglose", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta Desglose", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            CuentaId = cuentaId,
            PuedeVerCuentas = true,
            PuedeEditarLineas = true,
            PuedeEliminarLineas = false
        });
        db.Extractos.Add(new Extracto
        {
            Id = extractoId,
            CuentaId = cuentaId,
            Fecha = DateOnly.FromDateTime(DateTime.UtcNow.Date),
            Concepto = "Recibo domiciliado",
            Monto = -100m,
            Saldo = 900m,
            FilaNumero = 7
        });
        db.ExtractosDesgloses.Add(new ExtractoDesglose
        {
            Id = existingLineId,
            ExtractoId = extractoId,
            Orden = 1,
            TerceroNombre = "Persona A",
            Importe = -60m
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);
        var version = await GetDesgloseVersion(controller, extractoId);

        // Se mantiene la linea existente y se anade otra: no hay borrados.
        var result = await controller.GuardarDesglose(
            extractoId,
            new ExtractoDesgloseUpsertRequest
            {
                Version = version,
                Lineas =
                [
                    new ExtractoDesgloseLineaRequest { Id = existingLineId, TerceroNombre = "Persona A", Importe = -60m },
                    new ExtractoDesgloseLineaRequest { TerceroNombre = "Persona B", Importe = -40m }
                ]
            },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var allLines = await db.ExtractosDesgloses.IgnoreQueryFilters().Where(x => x.ExtractoId == extractoId).ToListAsync();
        allLines.Should().HaveCount(2);
        allLines.Should().OnlyContain(x => x.DeletedAt == null);
    }

    private static async Task<string> GetDesgloseVersion(ExtractosController controller, Guid extractoId)
    {
        var result = await controller.GetDesglose(extractoId, CancellationToken.None);
        var payload = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ExtractoDesgloseResumenResponse>().Subject;
        payload.Version.Should().NotBeNullOrWhiteSpace();
        return payload.Version;
    }

    private static ExtractosController BuildController(AppDbContext db, Guid userId, RolUsuario role)
    {
        var controller = new ExtractosController(db, new NoOpAlertaService(), NullLogger<AtlasBalance.API.Controllers.ExtractosController>.Instance, TestUserAccess.Create(db));
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, role.ToString())
        ], "TestAuth");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };

        return controller;
    }

    /// <summary>
    /// Simula el 23505 de PostgreSQL cuando se guarda un extracto modificado.
    /// El provider InMemory no tiene indices unicos: el conflicto se provoca
    /// en el interceptor, que es donde Npgsql deja la excepcion real.
    /// </summary>
    private sealed class ViolacionIndiceUnicoInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var choca = eventData.Context!.ChangeTracker
                .Entries<Extracto>()
                .Any(e => e.State == EntityState.Modified);
            if (choca)
            {
                throw new DbUpdateException(
                    "23505",
                    new PostgresException(
                        "duplicate key value violates unique constraint",
                        "ERROR",
                        "ERROR",
                        PostgresErrorCodes.UniqueViolation));
            }

            return ValueTask.FromResult(result);
        }
    }
}

/// <summary>
/// H3 contra PostgreSQL real: los indices unicos que choca al restaurar
/// (huella de importacion y fila_numero) solo existen en PostgreSQL. Con
/// InMemory no hay indice que dispare la violacion, asi que estos casos solo
/// se pueden comprobar aqui.
///
/// Vive en este fichero (y no en la suite de importacion) porque su objeto es
/// el controlador de extractos: la clase de arriba es la que cubre el
/// camino con InMemory.
/// </summary>
[Trait("Category", "Postgres")]
[Collection(PostgresCollection.Name)]
public sealed class ExtractosRestaurarPostgresTests
{
    private readonly PostgresFixture _fixture;

    public ExtractosRestaurarPostgresTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private DbContextOptions<AppDbContext> BuildOptions() =>
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_fixture.ConnectionString + ";Include Error Detail=true")
            .UseSnakeCaseNamingConvention()
            .Options;

    /// <summary>
    /// La linea en la papelera se reimporto mientras estaba borrada (el indice
    /// parcial no la tenia en cuenta). Al restaurar choca con la linea viva
    /// que tiene la misma huella: 409, no 500.
    /// </summary>
    [Fact]
    public async Task Restaurar_Devuelve409_SiLaHuellaYaExisteEnUnaLineaViva()
    {
        var options = BuildOptions();

        await using (var setup = new AppDbContext(options))
        {
            await setup.Database.MigrateAsync();
        }

        var (userId, cuentaId) = await SeedCuentaAsync(options);
        var huella = new string('a', 64);
        var extractoBorradoId = Guid.NewGuid();

        await using (var db = new AppDbContext(options))
        {
            // Linea viva con la huella: ocupa el indice parcial.
            db.Extractos.Add(new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = new DateOnly(2026, 4, 1),
                Concepto = "Reimportada",
                Monto = 100m,
                Saldo = 100m,
                FilaNumero = 1,
                ImportacionFingerprint = huella,
                UsuarioCreacionId = userId
            });
            // Linea en la papelera con la MISMA huella: al restaurarla choca.
            db.Extractos.Add(new Extracto
            {
                Id = extractoBorradoId,
                CuentaId = cuentaId,
                Fecha = new DateOnly(2026, 4, 1),
                Concepto = "Reimportada",
                Monto = 100m,
                Saldo = 100m,
                FilaNumero = 2,
                ImportacionFingerprint = huella,
                UsuarioCreacionId = userId,
                DeletedAt = DateTime.UtcNow,
                DeletedById = userId
            });
            await db.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            var controller = BuildController(db, userId);
            var result = await controller.Restaurar(extractoBorradoId, CancellationToken.None);

            var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
            var error = conflict.Value!.GetType().GetProperty("error")!.GetValue(conflict.Value) as string;
            error.Should().Contain("No se puede restaurar");
        }

        await using (var verify = new AppDbContext(options))
        {
            var enPapelera = await verify.Extractos.IgnoreQueryFilters().SingleAsync(x => x.Id == extractoBorradoId);
            enPapelera.DeletedAt.Should().NotBeNull("el guardado no pudo aplicarse");

            (await verify.Auditorias.CountAsync(a => a.TipoAccion == "extracto_restaurado"))
                .Should().Be(0, "no se audita una restauracion que no ha ocurrido");
        }
    }

    /// <summary>
    /// El mismo catch cubre el indice de fila_numero: al restaurar una linea
    /// borrada cuyo numero de fila ya ocupa una linea viva, tambien es 409.
    /// </summary>
    [Fact]
    public async Task Restaurar_Devuelve409_SiElFilaNumeroYaExisteEnUnaLineaViva()
    {
        var options = BuildOptions();

        await using (var setup = new AppDbContext(options))
        {
            await setup.Database.MigrateAsync();
        }

        var (userId, cuentaId) = await SeedCuentaAsync(options);
        var extractoBorradoId = Guid.NewGuid();

        await using (var db = new AppDbContext(options))
        {
            db.Extractos.Add(new Extracto
            {
                Id = Guid.NewGuid(),
                CuentaId = cuentaId,
                Fecha = new DateOnly(2026, 4, 1),
                Concepto = "Viva",
                Monto = 100m,
                Saldo = 100m,
                FilaNumero = 7,
                UsuarioCreacionId = userId
            });
            db.Extractos.Add(new Extracto
            {
                Id = extractoBorradoId,
                CuentaId = cuentaId,
                Fecha = new DateOnly(2026, 4, 1),
                Concepto = "Borrada",
                Monto = 200m,
                Saldo = 300m,
                FilaNumero = 7,
                UsuarioCreacionId = userId,
                DeletedAt = DateTime.UtcNow,
                DeletedById = userId
            });
            await db.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            var controller = BuildController(db, userId);
            var result = await controller.Restaurar(extractoBorradoId, CancellationToken.None);

            var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
            var error = conflict.Value!.GetType().GetProperty("error")!.GetValue(conflict.Value) as string;
            error.Should().Contain("No se puede restaurar");
        }

        await using (var verify = new AppDbContext(options))
        {
            var enPapelera = await verify.Extractos.IgnoreQueryFilters().SingleAsync(x => x.Id == extractoBorradoId);
            enPapelera.DeletedAt.Should().NotBeNull("el guardado no pudo aplicarse");
        }
    }

    private static async Task<(Guid UserId, Guid CuentaId)> SeedCuentaAsync(DbContextOptions<AppDbContext> options)
    {
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        await using var db = new AppDbContext(options);
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = $"extractos-restaurar-{userId:N}@test.local",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("TestPass123!Ab", workFactor: 12),
            NombreCompleto = "Admin Restaurar Postgres",
            Rol = RolUsuario.ADMIN,
            Activo = true
        });
        db.Titulares.Add(new Titular
        {
            Id = titularId,
            Nombre = "Titular Restaurar Postgres",
            Tipo = TipoTitular.EMPRESA
        });
        db.Cuentas.Add(new Cuenta
        {
            Id = cuentaId,
            TitularId = titularId,
            Nombre = "Cuenta Restaurar Postgres",
            Divisa = "EUR",
            Activa = true
        });
        await db.SaveChangesAsync();

        return (userId, cuentaId);
    }

    private static ExtractosController BuildController(AppDbContext db, Guid userId)
    {
        var controller = new ExtractosController(
            db,
            new NoOpAlertaService(),
            NullLogger<ExtractosController>.Instance,
            TestUserAccess.Create(db));
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, nameof(RolUsuario.ADMIN))
        ], "TestAuth");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };

        return controller;
    }
}
