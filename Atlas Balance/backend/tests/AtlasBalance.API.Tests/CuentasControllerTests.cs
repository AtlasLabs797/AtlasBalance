using System.Security.Claims;
using FluentAssertions;
using AtlasBalance.API.Controllers;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

using AtlasBalance.API.Caching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
namespace AtlasBalance.API.Tests;

public sealed class CuentasControllerTests
{
    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task Obtener_Should_Return_Forbid_When_Cuenta_Is_Outside_User_Scope()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularPermitidoId = Guid.NewGuid();
        var titularBloqueadoId = Guid.NewGuid();
        var cuentaPermitidaId = Guid.NewGuid();
        var cuentaBloqueadaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.idor.cuentas@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente IDOR Cuentas",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.AddRange(
            new Titular { Id = titularPermitidoId, Nombre = "Titular Permitido", Tipo = TipoTitular.EMPRESA },
            new Titular { Id = titularBloqueadoId, Nombre = "Titular Bloqueado", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.AddRange(
            new Cuenta { Id = cuentaPermitidaId, TitularId = titularPermitidoId, Nombre = "Cuenta Permitida", Divisa = "EUR", Activa = true },
            new Cuenta { Id = cuentaBloqueadaId, TitularId = titularBloqueadoId, Nombre = "Cuenta Bloqueada", Divisa = "EUR", Activa = true });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            TitularId = titularPermitidoId,
            PuedeVerCuentas = true
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var permitida = await controller.Obtener(cuentaPermitidaId, false, CancellationToken.None);
        var bloqueada = await controller.Obtener(cuentaBloqueadaId, false, CancellationToken.None);

        permitida.Should().BeOfType<OkObjectResult>();
        bloqueada.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task Obtener_Should_Return_Forbid_When_Titular_Is_SoftDeleted_For_NonAdmin()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "gerente.idor.softdeleted@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Gerente IDOR SoftDeleted",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular
        {
            Id = titularId,
            Nombre = "Titular Eliminado",
            Tipo = TipoTitular.EMPRESA,
            DeletedAt = DateTime.UtcNow
        });
        db.Cuentas.Add(new Cuenta
        {
            Id = cuentaId,
            TitularId = titularId,
            Nombre = "Cuenta Huérfana",
            Divisa = "EUR",
            Activa = true
        });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            TitularId = titularId,
            PuedeVerCuentas = true
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, RolUsuario.GERENTE);

        var result = await controller.Obtener(cuentaId, false, CancellationToken.None);

        result.Should().BeOfType<ForbidResult>();
    }

    private static CuentasController BuildController(AppDbContext db, Guid userId, RolUsuario role = RolUsuario.ADMIN)
    {
        var controller = new CuentasController(db, new UserAccessService(db, new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance), Options.Create(new CachingOptions())), TestAuditService.Create(db), new NoOpPlazoFijoService());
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

    [Fact]
    public async Task Crear_Should_Create_PlazoFijo_With_Metadata()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var referenciaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.plazo@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Plazo",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Autonomo Uno", Tipo = TipoTitular.AUTONOMO });
        db.DivisasActivas.Add(new DivisaActiva { Codigo = "EUR", Activa = true, EsBase = true });
        db.Cuentas.Add(new Cuenta { Id = referenciaId, TitularId = titularId, Nombre = "Cuenta Referencia", Divisa = "EUR", Activa = true });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId);

        var result = await controller.Crear(new SaveCuentaRequest
        {
            TitularId = titularId,
            Nombre = "Deposito 6 meses",
            Divisa = "EUR",
            TipoCuenta = TipoCuenta.PLAZO_FIJO,
            PlazoFijo = new SavePlazoFijoRequest
            {
                FechaInicio = new DateOnly(2026, 4, 25),
                FechaVencimiento = new DateOnly(2026, 10, 25),
                InteresPrevisto = 120m,
                Renovable = true,
                CuentaReferenciaId = referenciaId,
                Notas = "Renovar si compensa"
            }
        }, CancellationToken.None);

        result.Should().BeOfType<CreatedAtActionResult>();
        var cuenta = await db.Cuentas.SingleAsync(c => c.Nombre == "Deposito 6 meses");
        cuenta.TipoCuenta.Should().Be(TipoCuenta.PLAZO_FIJO);
        cuenta.EsEfectivo.Should().BeFalse();
        cuenta.FormatoId.Should().BeNull();

        var plazo = await db.PlazosFijos.SingleAsync(p => p.CuentaId == cuenta.Id);
        plazo.FechaVencimiento.Should().Be(new DateOnly(2026, 10, 25));
        plazo.Estado.Should().Be(EstadoPlazoFijo.ACTIVO);
    }

    // V-02.07: el IBAN solo pasaba por Trim(), asi que un numero con una errata se
    // guardaba tal cual. Se valida unicamente en cuentas NORMAL, que son las
    // unicas donde el campo llega a persistirse.
    private static async Task<(AppDbContext Db, CuentasController Controller, Guid TitularId)> BuildCuentaFixtureAsync(string emailSufijo)
    {
        var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = $"admin.{emailSufijo}@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Iban",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = $"Titular {emailSufijo}", Tipo = TipoTitular.EMPRESA });
        db.DivisasActivas.Add(new DivisaActiva { Codigo = "EUR", Activa = true, EsBase = true });
        await db.SaveChangesAsync();

        return (db, BuildController(db, userId), titularId);
    }

    [Fact]
    public async Task Crear_Should_Reject_Iban_With_Bad_CheckDigits()
    {
        var (db, controller, titularId) = await BuildCuentaFixtureAsync("iban-malo");
        await using var _ = db;

        var result = await controller.Crear(new SaveCuentaRequest
        {
            TitularId = titularId,
            Nombre = "Cuenta con errata",
            Divisa = "EUR",
            TipoCuenta = TipoCuenta.NORMAL,
            Iban = "ES9921000418450200051332"
        }, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        (await db.Cuentas.AnyAsync(c => c.Nombre == "Cuenta con errata")).Should().BeFalse();
    }

    [Fact]
    public async Task Crear_Should_Accept_Valid_Iban_And_Persist_It_Verbatim()
    {
        var (db, controller, titularId) = await BuildCuentaFixtureAsync("iban-bueno");
        await using var _ = db;

        var result = await controller.Crear(new SaveCuentaRequest
        {
            TitularId = titularId,
            Nombre = "Cuenta valida",
            Divisa = "EUR",
            TipoCuenta = TipoCuenta.NORMAL,
            Iban = "ES91 2100 0418 4502 0005 1332"
        }, CancellationToken.None);

        result.Should().BeOfType<CreatedAtActionResult>();

        var cuenta = await db.Cuentas.SingleAsync(c => c.Nombre == "Cuenta valida");
        // Se valida normalizado pero se persiste lo que escribio el usuario: el
        // formato con espacios es el que se ensena en los extractos del banco.
        cuenta.Iban.Should().Be("ES91 2100 0418 4502 0005 1332");
    }

    [Fact]
    public async Task Crear_Should_Ignore_Invalid_Iban_For_NonNormal_Accounts()
    {
        var (db, controller, titularId) = await BuildCuentaFixtureAsync("iban-efectivo");
        await using var _ = db;

        var result = await controller.Crear(new SaveCuentaRequest
        {
            TitularId = titularId,
            Nombre = "Caja sin iban",
            Divisa = "EUR",
            TipoCuenta = TipoCuenta.EFECTIVO,
            Iban = "ES00"
        }, CancellationToken.None);

        result.Should().BeOfType<CreatedAtActionResult>();
        (await db.Cuentas.SingleAsync(c => c.Nombre == "Caja sin iban")).Iban.Should().BeNull();
    }

    [Fact]
    public async Task Crear_Should_Keep_Formato_For_Efectivo()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var formatoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.efectivo@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Efectivo",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Caja Central", Tipo = TipoTitular.EMPRESA });
        db.DivisasActivas.Add(new DivisaActiva { Codigo = "EUR", Activa = true, EsBase = true });
        db.FormatosImportacion.Add(new FormatoImportacion
        {
            Id = formatoId,
            Nombre = "Caja EUR",
            BancoNombre = "Caja",
            Divisa = "EUR",
            Activo = true,
            MapeoJson = "{\"tipo_monto\":\"una_columna\",\"fecha\":0,\"concepto\":1,\"monto\":2,\"saldo\":3,\"columnas_extra\":[]}"
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId);

        var result = await controller.Crear(new SaveCuentaRequest
        {
            TitularId = titularId,
            Nombre = "Caja Oficina",
            Divisa = "EUR",
            TipoCuenta = TipoCuenta.EFECTIVO,
            FormatoId = formatoId,
            BancoNombre = "No deberia persistir",
            NumeroCuenta = "123",
            Iban = "ES00"
        }, CancellationToken.None);

        result.Should().BeOfType<CreatedAtActionResult>();
        var cuenta = await db.Cuentas.SingleAsync(c => c.Nombre == "Caja Oficina");
        cuenta.TipoCuenta.Should().Be(TipoCuenta.EFECTIVO);
        cuenta.EsEfectivo.Should().BeTrue();
        cuenta.FormatoId.Should().Be(formatoId);
        cuenta.BancoNombre.Should().BeNull();
        cuenta.NumeroCuenta.Should().BeNull();
        cuenta.Iban.Should().BeNull();
    }

    [Fact]
    public async Task Listar_Should_Filter_By_TipoTitular_And_TipoCuenta()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var empresaId = Guid.NewGuid();
        var autonomoId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.filtros@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Filtros",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.AddRange(
            new Titular { Id = empresaId, Nombre = "Empresa", Tipo = TipoTitular.EMPRESA },
            new Titular { Id = autonomoId, Nombre = "Autonomo", Tipo = TipoTitular.AUTONOMO });
        db.Cuentas.AddRange(
            new Cuenta { Id = Guid.NewGuid(), TitularId = empresaId, Nombre = "Banco Empresa", Divisa = "EUR", TipoCuenta = TipoCuenta.NORMAL, Activa = true },
            new Cuenta { Id = Guid.NewGuid(), TitularId = autonomoId, Nombre = "Deposito Autonomo", Divisa = "EUR", TipoCuenta = TipoCuenta.PLAZO_FIJO, Activa = true });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId);

        var result = await controller.Listar(tipoTitular: TipoTitular.AUTONOMO, tipoCuenta: TipoCuenta.PLAZO_FIJO, cancellationToken: CancellationToken.None);

        var page = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<PaginatedResponse<CuentaListItemResponse>>().Subject;
        page.Data.Should().ContainSingle();
        page.Data.Single().Nombre.Should().Be("Deposito Autonomo");
        page.Data.Single().TitularTipo.Should().Be(nameof(TipoTitular.AUTONOMO));
        page.Data.Single().TipoCuenta.Should().Be(nameof(TipoCuenta.PLAZO_FIJO));
    }

    [Fact]
    public async Task Listar_Should_Filter_By_PaisId()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var paisAId = Guid.NewGuid();
        var paisBId = Guid.NewGuid();
        var titularId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.pais.cuentas@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Pais Cuentas",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Paises.AddRange(
            new Pais { Id = paisAId, Nombre = "Espana", CodigoIso2 = "ES", Activo = true },
            new Pais { Id = paisBId, Nombre = "Mexico", CodigoIso2 = "MX", Activo = true });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Pais", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.AddRange(
            new Cuenta { Id = Guid.NewGuid(), TitularId = titularId, Nombre = "Cuenta ES", Divisa = "EUR", PaisId = paisAId, Activa = true },
            new Cuenta { Id = Guid.NewGuid(), TitularId = titularId, Nombre = "Cuenta MX", Divisa = "MXN", PaisId = paisBId, Activa = true },
            new Cuenta { Id = Guid.NewGuid(), TitularId = titularId, Nombre = "Cuenta General", Divisa = "EUR", Activa = true });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId);

        var result = await controller.Listar(paisId: paisAId, cancellationToken: CancellationToken.None);

        var page = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<PaginatedResponse<CuentaListItemResponse>>().Subject;
        page.Total.Should().Be(1);
        page.Data.Should().ContainSingle();
        page.Data.Single().Nombre.Should().Be("Cuenta ES");
        page.Data.Single().PaisId.Should().Be(paisAId);
        page.Data.Single().PaisNombre.Should().Be("Espana");
    }

    [Fact]
    public async Task Listar_Should_Return_Masked_Iban_And_NumeroCuenta()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.listar.mask@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Listar Mask",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Mask", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta
        {
            Id = cuentaId,
            TitularId = titularId,
            Nombre = "Cuenta Mask",
            NumeroCuenta = "1234567890",
            Iban = "ES9121000418450200051332",
            Divisa = "EUR",
            Activa = true
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId);

        var result = await controller.Listar(cancellationToken: CancellationToken.None);

        var page = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<PaginatedResponse<CuentaListItemResponse>>().Subject;
        var item = page.Data.Single();
        item.Iban.Should().Be("********************1332");
        item.NumeroCuenta.Should().Be("******7890");
    }

    [Fact]
    public async Task Obtener_Should_Return_Full_Iban_And_NumeroCuenta_For_Edit_Form()
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "admin.detalle.mask@test.local",
            PasswordHash = "hash",
            NombreCompleto = "Admin Detalle Mask",
            Rol = RolUsuario.ADMIN,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Detalle", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta
        {
            Id = cuentaId,
            TitularId = titularId,
            Nombre = "Cuenta Detalle",
            NumeroCuenta = "1234567890",
            Iban = "ES9121000418450200051332",
            Divisa = "EUR",
            Activa = true
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId);

        var result = await controller.Obtener(cuentaId, false, CancellationToken.None);

        var item = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<CuentaListItemResponse>().Subject;
        item.Iban.Should().Be("ES9121000418450200051332");
        item.NumeroCuenta.Should().Be("1234567890");
    }

    private static async Task<(AppDbContext Db, CuentasController Controller, Guid CuentaId, Guid TitularId)> BuildIbanFixtureAsync(RolUsuario role)
    {
        var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = $"{role}.iban@test.local".ToLowerInvariant(),
            PasswordHash = "hash",
            NombreCompleto = "Usuario Iban",
            Rol = role,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Iban", Tipo = TipoTitular.EMPRESA });
        db.DivisasActivas.Add(new DivisaActiva { Codigo = "EUR", Activa = true, EsBase = true });
        db.Cuentas.Add(new Cuenta
        {
            Id = cuentaId,
            TitularId = titularId,
            Nombre = "Cuenta Iban",
            Iban = "ES9121000418450200051332",
            Divisa = "EUR",
            Activa = true
        });
        if (role != RolUsuario.ADMIN)
        {
            db.PermisosUsuario.Add(new PermisoUsuario
            {
                Id = Guid.NewGuid(),
                UsuarioId = userId,
                TitularId = titularId,
                PuedeVerCuentas = true
            });
        }
        await db.SaveChangesAsync();

        return (db, BuildController(db, userId, role), cuentaId, titularId);
    }

    [Theory]
    [InlineData(RolUsuario.GERENTE)]
    [InlineData(RolUsuario.EMPLEADO)]
    public async Task Obtener_Should_Mask_Iban_For_NonAdmin(RolUsuario role)
    {
        var (db, controller, cuentaId, _) = await BuildIbanFixtureAsync(role);
        await using var _ = db;

        var result = await controller.Obtener(cuentaId, false, CancellationToken.None);

        var item = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<CuentaListItemResponse>().Subject;
        item.Iban.Should().Be("********************1332");
    }

    // V-03.03: el detalle devolvia el numero de cuenta EN CLARO a cualquier
    // usuario con permiso de lectura (el listado ya lo enmascaraba).
    [Theory]
    [InlineData(RolUsuario.GERENTE)]
    [InlineData(RolUsuario.EMPLEADO)]
    public async Task Obtener_Should_Mask_NumeroCuenta_For_NonAdmin(RolUsuario role)
    {
        await using var db = BuildDbContext();
        var userId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();

        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = $"{role}.detalle.numero@test.local".ToLowerInvariant(),
            PasswordHash = "hash",
            NombreCompleto = "Usuario Numero Cuenta",
            Rol = role,
            Activo = true,
            PrimerLogin = false
        });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular Numero", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta
        {
            Id = cuentaId,
            TitularId = titularId,
            Nombre = "Cuenta Numero",
            NumeroCuenta = "1234567890",
            Divisa = "EUR",
            Activa = true
        });
        db.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = userId,
            TitularId = titularId,
            PuedeVerCuentas = true
        });
        await db.SaveChangesAsync();

        var controller = BuildController(db, userId, role);

        var result = await controller.Obtener(cuentaId, false, CancellationToken.None);

        var item = result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<CuentaListItemResponse>().Subject;
        item.NumeroCuenta.Should().Be("******7890");
    }

    [Fact]
    public async Task Actualizar_Should_Keep_Stored_Iban_When_Request_Iban_Is_Masked()
    {
        var (db, controller, cuentaId, titularId) = await BuildIbanFixtureAsync(RolUsuario.ADMIN);
        await using var _ = db;

        var result = await controller.Actualizar(cuentaId, new SaveCuentaRequest
        {
            TitularId = titularId,
            Nombre = "Cuenta Iban renombrada",
            Divisa = "EUR",
            TipoCuenta = TipoCuenta.NORMAL,
            Activa = true,
            Iban = "********************1332"
        }, CancellationToken.None);

        result.Should().NotBeOfType<BadRequestObjectResult>();
        var cuenta = await db.Cuentas.SingleAsync(c => c.Id == cuentaId);
        cuenta.Iban.Should().Be("ES9121000418450200051332");
        cuenta.Nombre.Should().Be("Cuenta Iban renombrada");
    }

    [Fact]
    public async Task Listar_Search_By_Iban_Should_Match_Only_For_Admin()
    {
        var (adminDb, adminController, _, _) = await BuildIbanFixtureAsync(RolUsuario.ADMIN);
        await using var _a = adminDb;
        var (gerenteDb, gerenteController, _, _) = await BuildIbanFixtureAsync(RolUsuario.GERENTE);
        await using var _g = gerenteDb;

        var adminResult = await adminController.Listar(search: "0418450200", cancellationToken: CancellationToken.None);
        var gerenteResult = await gerenteController.Listar(search: "0418450200", cancellationToken: CancellationToken.None);

        adminResult.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<PaginatedResponse<CuentaListItemResponse>>().Subject.Data.Should().HaveCount(1);
        gerenteResult.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<PaginatedResponse<CuentaListItemResponse>>().Subject.Data.Should().BeEmpty();
    }
}
