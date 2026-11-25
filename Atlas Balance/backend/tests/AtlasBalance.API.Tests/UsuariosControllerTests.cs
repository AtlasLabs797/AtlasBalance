using System.Security.Claims;
using FluentAssertions;
using AtlasBalance.API.Controllers;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Constants;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AtlasBalance.API.Tests;

public class UsuariosControllerTests
{
    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task Crear_Should_Create_User_With_Emails_And_Permissions_And_Audit()
    {
        await using var db = BuildDbContext();
        var audit = TestAuditService.Create(db);
        var controller = new UsuariosController(db, audit);

        var adminId = Guid.NewGuid();
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, adminId.ToString()),
            new Claim(ClaimTypes.Role, "ADMIN")
        }, "TestAuth");

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };

        var credentialValue = string.Concat("QaUser", "123456!");
        var request = new CreateUsuarioRequest
        {
            Email = "controller.test@atlasbalance.local",
            NombreCompleto = "Controller Test",
            Rol = RolUsuario.EMPLEADO,
            Activo = true,
            PrimerLogin = true,
            Password = credentialValue,
            Emails = new[] { "controller.test@atlasbalance.local", "notify.test@atlasbalance.local" },
            Permisos = new[]
            {
                new SavePermisoUsuarioRequest
                {
                    PuedeVerCuentas = true,
                    PuedeAgregarLineas = true,
                    PuedeEditarLineas = true,
                    PuedeEliminarLineas = false,
                    PuedeImportar = true,
                    PuedeVerDashboard = true,
                    ColumnasVisibles = new[] { "fecha", "monto" },
                    ColumnasEditables = new[] { "monto" }
                }
            }
        };

        var result = await controller.Crear(request, CancellationToken.None);

        result.Should().BeOfType<CreatedAtActionResult>();

        var created = await db.Usuarios.FirstOrDefaultAsync(x => x.Email == request.Email);
        created.Should().NotBeNull();
        created!.NombreCompleto.Should().Be(request.NombreCompleto);

        var userEmails = await db.UsuarioEmails.Where(x => x.UsuarioId == created.Id).ToListAsync();
        userEmails.Should().HaveCount(2);
        userEmails.Should().Contain(x => x.EsPrincipal && x.Email == request.Email);

        var permisos = await db.PermisosUsuario.Where(x => x.UsuarioId == created.Id).ToListAsync();
        permisos.Should().HaveCount(1);
        permisos[0].PuedeVerCuentas.Should().BeTrue();
        permisos[0].PuedeEditarLineas.Should().BeTrue();

        var auditRows = await db.Auditorias.Where(x => x.EntidadId == created.Id && x.TipoAccion == AuditActions.CreateUsuario).ToListAsync();
        auditRows.Should().HaveCount(1);
    }

    [Fact]
    public async Task Crear_Should_Reject_Manager_Without_DataScope()
    {
        await using var db = BuildDbContext();
        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());

        var request = new CreateUsuarioRequest
        {
            Email = "manager.no-scope@atlasbalance.local",
            NombreCompleto = "Manager Without Scope",
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = true,
            Password = "Manager12345!",
            Emails = new[] { "manager.no-scope@atlasbalance.local" },
            Permisos = Array.Empty<SavePermisoUsuarioRequest>()
        };

        var result = await controller.Crear(request, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        (await db.Usuarios.AnyAsync(x => x.Email == request.Email)).Should().BeFalse();
    }

    [Fact]
    public async Task Actualizar_Should_Revoke_Sessions_When_Admin_Resets_Password()
    {
        await using var db = BuildDbContext();
        var audit = TestAuditService.Create(db);
        var controller = new UsuariosController(db, audit);
        var adminId = Guid.NewGuid();
        controller.ControllerContext = BuildControllerContext(adminId);

        var user = new Usuario
        {
            Id = Guid.NewGuid(),
            Email = "reset.target@atlasbalance.local",
            NombreCompleto = "Reset Target",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("OldPass123!", workFactor: 12),
            Rol = RolUsuario.EMPLEADO,
            Activo = true,
            PrimerLogin = false,
            FechaCreacion = DateTime.UtcNow
        };
        db.Usuarios.Add(user);
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UsuarioId = user.Id,
            TokenHash = "token-hash",
            ExpiraEn = DateTime.UtcNow.AddDays(1),
            CreadoEn = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var originalStamp = user.SecurityStamp;

        var request = new UpdateUsuarioRequest
        {
            Email = user.Email,
            NombreCompleto = user.NombreCompleto,
            Rol = user.Rol,
            Activo = true,
            PrimerLogin = false,
            // S-5: el PUT exige el cuerpo completo; "puede_usar_ia" es
            // obligatorio (si no, el 400 por campo ausente enmascararia el
            // comportamiento que este test comprueba).
            PuedeUsarIa = false,
            PasswordNueva = "Cambio-Seguro-9471!",
            Emails = new[] { user.Email },
            Permisos = Array.Empty<SavePermisoUsuarioRequest>()
        };

        var result = await controller.Actualizar(user.Id, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var persisted = await db.Usuarios.SingleAsync(x => x.Id == user.Id);
        persisted.SecurityStamp.Should().NotBe(originalStamp);
        persisted.PasswordChangedAt.Should().NotBeNull();
        BCrypt.Net.BCrypt.Verify("Cambio-Seguro-9471!", persisted.PasswordHash).Should().BeTrue();
        (await db.RefreshTokens.SingleAsync(x => x.UsuarioId == user.Id)).RevocadoEn.Should().NotBeNull();
        (await db.Auditorias.AnyAsync(x => x.EntidadId == user.Id && x.TipoAccion == AuditActions.LoginAccessReset)).Should().BeTrue();
    }

    [Fact]
    public async Task GuardarPermisos_Should_Revoke_Target_User_Sessions()
    {
        await using var db = BuildDbContext();
        var audit = TestAuditService.Create(db);
        var controller = new UsuariosController(db, audit);
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());

        var user = new Usuario
        {
            Id = Guid.NewGuid(),
            Email = "perms.target@atlasbalance.local",
            NombreCompleto = "Perms Target",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("OldPass123!", workFactor: 12),
            Rol = RolUsuario.EMPLEADO,
            Activo = true,
            PrimerLogin = false,
            FechaCreacion = DateTime.UtcNow,
            SecurityStamp = "old-stamp"
        };
        db.Usuarios.Add(user);
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UsuarioId = user.Id,
            TokenHash = "permissions-token-hash",
            ExpiraEn = DateTime.UtcNow.AddDays(1),
            CreadoEn = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var request = new[]
        {
            new SavePermisoUsuarioRequest
            {
                PuedeVerCuentas = true,
                PuedeVerDashboard = true
            }
        };

        var result = await controller.GuardarPermisos(user.Id, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var persisted = await db.Usuarios.SingleAsync(x => x.Id == user.Id);
        persisted.SecurityStamp.Should().NotBe("old-stamp");
        (await db.RefreshTokens.SingleAsync(x => x.UsuarioId == user.Id)).RevocadoEn.Should().NotBeNull();
        (await db.Auditorias.AnyAsync(x => x.EntidadId == user.Id && x.TipoAccion == AuditActions.CambioPermisos)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GuardarPermisos_Should_Preserve_Column_Order(bool individualAccount, bool sendColumns)
    {
        await using var db = BuildDbContext();
        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());
        var usuarioId = Guid.NewGuid();
        var titularId = Guid.NewGuid();
        var cuentaId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario { Id = usuarioId, Email = "orden@test.local", NombreCompleto = "Usuario", PasswordHash = "hash", Rol = RolUsuario.EMPLEADO, Activo = true });
        db.Titulares.Add(new Titular { Id = titularId, Nombre = "Titular", Tipo = TipoTitular.EMPRESA });
        db.Cuentas.Add(new Cuenta { Id = cuentaId, TitularId = titularId, Nombre = "Cuenta", Divisa = "EUR", Activa = true });
        db.PreferenciasUsuarioCuenta.Add(new PreferenciaUsuarioCuenta
        {
            Id = Guid.NewGuid(), UsuarioId = usuarioId, TitularId = titularId, CuentaId = cuentaId,
            ColumnasVisibles = "[\"fecha\",\"monto\"]", OrdenColumnas = "[\"monto\",\"fecha\",\"concepto\"]"
        });
        await db.SaveChangesAsync();

        var request = new SavePermisoUsuarioRequest
        {
            CuentaId = cuentaId, TitularId = titularId, PuedeVerCuentas = true,
            ColumnasVisibles = sendColumns ? ["fecha", "monto"] : null
        };
        var result = individualAccount
            ? await controller.GuardarPermisoCuenta(usuarioId, cuentaId, request, CancellationToken.None)
            : await controller.GuardarPermisos(usuarioId, [request], CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var preference = await db.PreferenciasUsuarioCuenta.SingleAsync(p => p.UsuarioId == usuarioId);
        preference.OrdenColumnas.Should().Be("[\"monto\",\"fecha\",\"concepto\"]");
    }

    [Fact]
    public async Task GuardarPermisos_Should_Reject_More_Than_500_Items_Before_Querying_User()
    {
        await using var db = BuildDbContext();
        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());
        var request = Enumerable.Range(0, 501)
            .Select(_ => new SavePermisoUsuarioRequest())
            .ToArray();

        var result = await controller.GuardarPermisos(Guid.NewGuid(), request, CancellationToken.None);

        var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        badRequest.Value.Should().BeEquivalentTo(new
        {
            error = "No se pueden guardar mas de 500 permisos por usuario"
        });
    }

    [Fact]
    public async Task RevocarMfa_Should_Clear_Authenticator_And_Revoke_Target_User_Sessions()
    {
        await using var db = BuildDbContext();
        var audit = TestAuditService.Create(db);
        var controller = new UsuariosController(db, audit);
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());

        var user = new Usuario
        {
            Id = Guid.NewGuid(),
            Email = "mfa.target@atlasbalance.local",
            NombreCompleto = "Mfa Target",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("OldPass123!", workFactor: 12),
            Rol = RolUsuario.EMPLEADO,
            Activo = true,
            PrimerLogin = false,
            FechaCreacion = DateTime.UtcNow,
            SecurityStamp = "old-stamp",
            MfaEnabled = true,
            MfaSecret = TotpService.GenerateSecret(),
            MfaEnabledAt = DateTime.UtcNow.AddDays(-1),
            MfaLastAcceptedStep = 123
        };
        db.Usuarios.Add(user);
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UsuarioId = user.Id,
            TokenHash = "mfa-token-hash",
            ExpiraEn = DateTime.UtcNow.AddDays(1),
            CreadoEn = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var result = await controller.RevocarMfa(user.Id, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var persisted = await db.Usuarios.SingleAsync(x => x.Id == user.Id);
        persisted.MfaEnabled.Should().BeFalse();
        persisted.MfaSecret.Should().BeNull();
        persisted.MfaEnabledAt.Should().BeNull();
        persisted.MfaLastAcceptedStep.Should().BeNull();
        persisted.SecurityStamp.Should().NotBe("old-stamp");
        (await db.RefreshTokens.SingleAsync(x => x.UsuarioId == user.Id)).RevocadoEn.Should().NotBeNull();
        (await db.Auditorias.AnyAsync(x => x.EntidadId == user.Id && x.TipoAccion == AuditActions.MfaRevoked)).Should().BeTrue();
    }

    [Fact]
    public async Task Actualizar_Should_Reject_Deactivating_Only_Active_Admin()
    {
        await using var db = BuildDbContext();
        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());
        var admin = CreateUser(RolUsuario.ADMIN, activo: true);
        db.Usuarios.Add(admin);
        await db.SaveChangesAsync();

        var request = new UpdateUsuarioRequest
        {
            Email = admin.Email,
            NombreCompleto = admin.NombreCompleto,
            Rol = RolUsuario.ADMIN,
            Activo = false,
            PrimerLogin = false,
            PuedeUsarIa = false,
            Emails = new[] { admin.Email },
            Permisos = Array.Empty<SavePermisoUsuarioRequest>()
        };

        var result = await controller.Actualizar(admin.Id, request, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        (await db.Usuarios.SingleAsync(x => x.Id == admin.Id)).Activo.Should().BeTrue();
    }

    [Fact]
    public async Task Actualizar_Should_Reject_Self_Demotion_From_Admin()
    {
        await using var db = BuildDbContext();
        var actor = CreateUser(RolUsuario.ADMIN, activo: true);
        var otherAdmin = CreateUser(RolUsuario.ADMIN, activo: true);
        db.Usuarios.AddRange(actor, otherAdmin);
        await db.SaveChangesAsync();

        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(actor.Id);
        var request = new UpdateUsuarioRequest
        {
            Email = actor.Email,
            NombreCompleto = actor.NombreCompleto,
            Rol = RolUsuario.GERENTE,
            Activo = true,
            PrimerLogin = false,
            PuedeUsarIa = false,
            Emails = new[] { actor.Email },
            Permisos = Array.Empty<SavePermisoUsuarioRequest>()
        };

        var result = await controller.Actualizar(actor.Id, request, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        (await db.Usuarios.SingleAsync(x => x.Id == actor.Id)).Rol.Should().Be(RolUsuario.ADMIN);
    }

    [Fact]
    public async Task Eliminar_Should_Reject_Deleting_Only_Active_Admin()
    {
        await using var db = BuildDbContext();
        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());
        var admin = CreateUser(RolUsuario.ADMIN, activo: true);
        db.Usuarios.Add(admin);
        await db.SaveChangesAsync();

        var result = await controller.Eliminar(admin.Id, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        (await db.Usuarios.SingleAsync(x => x.Id == admin.Id)).DeletedAt.Should().BeNull();
    }

    // V-02.08: la lista Emails (alertas) solo tenia MaxLength en el numero de
    // items; un email malformado almacenado rompia cada evaluacion de alertas
    // (FormatException de MimeKit) y devolvia 500 tras insertar el extracto.
    [Fact]
    public async Task Crear_Should_Reject_Malformed_Alert_Email()
    {
        await using var db = BuildDbContext();
        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());

        var request = new CreateUsuarioRequest
        {
            Email = "malformed.alerts@atlasbalance.local",
            NombreCompleto = "Malformed Alert Email",
            Rol = RolUsuario.EMPLEADO,
            Activo = true,
            PrimerLogin = true,
            Password = "Valid1234!Ab",
            Emails = new[] { "roto\r\n@atlasbalance.local" },
            Permisos = Array.Empty<SavePermisoUsuarioRequest>()
        };

        var result = await controller.Crear(request, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        db.UsuarioEmails.Any(x => x.Email.Contains("roto")).Should().BeFalse();
    }

    private static ControllerContext BuildControllerContext(Guid adminId)
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, adminId.ToString()),
            new Claim(ClaimTypes.Role, "ADMIN")
        }, "TestAuth");

        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };
    }

    private static Usuario CreateUser(RolUsuario rol, bool activo)
    {
        var id = Guid.NewGuid();
        return new Usuario
        {
            Id = id,
            Email = $"{id:N}@atlasbalance.local",
            NombreCompleto = $"User {id:N}",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Valid1234!Ab", workFactor: 12),
            Rol = rol,
            Activo = activo,
            PrimerLogin = false,
            FechaCreacion = DateTime.UtcNow
        };
    }
}
