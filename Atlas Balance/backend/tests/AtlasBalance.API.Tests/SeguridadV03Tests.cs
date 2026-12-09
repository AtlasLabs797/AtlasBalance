using System.Security.Claims;
using System.Text;
using FluentAssertions;
using AtlasBalance.API.Caching;
using AtlasBalance.API.Constants;
using AtlasBalance.API.Controllers;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.RateLimiting;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AtlasBalance.API.Tests;

/// <summary>
/// V-03.03: endurecimientos de sesion y de credenciales.
/// - inactividad del refresh token (complementa a S-13, vida maxima)
/// - limite de 72 bytes de bcrypt
/// - el reset de contrasena por admin fuerza primer login
/// - RevocarMfa no permite auto-revocacion ni dejar al ultimo admin sin MFA
/// </summary>
public class SeguridadV03Tests
{
    private static IConfiguration BuildConfig(int idleTimeoutMinutes = 120, int accessTokenExpMinutes = 60) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:Secret"] = "test-secret-key-minimum-32-characters-long",
                ["JwtSettings:AccessTokenExpMinutes"] = accessTokenExpMinutes.ToString(),
                ["JwtSettings:RefreshTokenExpDays"] = "7",
                ["JwtSettings:MaxSessionDays"] = "30",
                ["JwtSettings:IdleTimeoutMinutes"] = idleTimeoutMinutes.ToString(),
                ["Security:RequireMfaForWebUsers"] = "false"
            })
            .Build();

    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static AuthService BuildSut(AppDbContext db, IConfiguration configuration) =>
        new(
            db,
            configuration,
            TestAuditService.Create(db),
            new PlainTextSecretProtector(),
            new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance),
            Options.Create(new CachingOptions()),
            Options.Create(new RateLimitingOptions()),
            null);

    private static Usuario BuildActiveUser(string email) => new()
    {
        Id = Guid.NewGuid(),
        Email = email,
        PasswordHash = BCrypt.Net.BCrypt.HashPassword("Valid1234!Ab", workFactor: 12),
        NombreCompleto = "V03 User",
        Rol = RolUsuario.EMPLEADO,
        Activo = true,
        PrimerLogin = false,
        FechaCreacion = DateTime.UtcNow
    };

    private static string HashToken(string token) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    // ---------------------------------------------------------------------
    // Inactividad del refresh token.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task RefreshToken_Should_Fail_When_The_Session_Is_Idle()
    {
        await using var db = BuildDbContext();
        var user = BuildActiveUser("v03-inactivo@test.local");
        db.Usuarios.Add(user);
        await db.SaveChangesAsync();

        var sut = BuildSut(db, BuildConfig(idleTimeoutMinutes: 120));
        var login = await sut.LoginAsync(user.Email, "Valid1234!Ab", "10.40.50.60", CancellationToken.None);

        // CreadoEn es el momento de la ultima rotacion: hace 121 minutos que
        // nadie renueva la sesion.
        var stored = await db.RefreshTokens.SingleAsync(x => x.TokenHash == HashToken(login.RefreshToken!));
        stored.CreadoEn = DateTime.UtcNow.AddMinutes(-121);
        await db.SaveChangesAsync();

        Func<Task> refresh = () => sut.RefreshTokenAsync(login.RefreshToken!, "10.40.50.60", CancellationToken.None);
        var exception = await refresh.Should().ThrowAsync<AuthException>();

        exception.Which.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        exception.Which.Message.Should().Be("La sesion ha caducado por inactividad. Vuelve a iniciar sesion.");

        var tokens = await db.RefreshTokens.Where(x => x.UsuarioId == user.Id).ToListAsync();
        tokens.Should().OnlyContain(x => x.RevocadoEn != null);

        var auditoria = await db.Auditorias
            .SingleAsync(x => x.TipoAccion == AuditActions.SessionExpired);
        auditoria.DetallesJson.Should().Contain("inactividad");
    }

    [Fact]
    public async Task RefreshToken_Should_Keep_The_Session_Alive_Below_The_Idle_Timeout()
    {
        await using var db = BuildDbContext();
        var user = BuildActiveUser("v03-activo@test.local");
        db.Usuarios.Add(user);
        await db.SaveChangesAsync();

        var sut = BuildSut(db, BuildConfig(idleTimeoutMinutes: 120));
        var login = await sut.LoginAsync(user.Email, "Valid1234!Ab", "10.40.50.61", CancellationToken.None);

        var stored = await db.RefreshTokens.SingleAsync(x => x.TokenHash == HashToken(login.RefreshToken!));
        stored.CreadoEn = DateTime.UtcNow.AddMinutes(-119);
        await db.SaveChangesAsync();

        var refreshed = await sut.RefreshTokenAsync(login.RefreshToken!, "10.40.50.61", CancellationToken.None);

        refreshed.AccessToken.Should().NotBeNullOrWhiteSpace();
        refreshed.RefreshToken.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task RefreshToken_Should_Clamp_The_Idle_Timeout_To_The_Access_Token_Lifetime()
    {
        await using var db = BuildDbContext();
        var user = BuildActiveUser("v03-clamp@test.local");
        db.Usuarios.Add(user);
        await db.SaveChangesAsync();

        // 10 minutos configurados quedan por debajo de la vida del access token
        // (60) + 5: el minimo efectivo es 65 minutos.
        var sut = BuildSut(db, BuildConfig(idleTimeoutMinutes: 10));
        var login = await sut.LoginAsync(user.Email, "Valid1234!Ab", "10.40.50.62", CancellationToken.None);

        var stored = await db.RefreshTokens.SingleAsync(x => x.TokenHash == HashToken(login.RefreshToken!));
        stored.CreadoEn = DateTime.UtcNow.AddMinutes(-30);
        await db.SaveChangesAsync();

        var refreshed = await sut.RefreshTokenAsync(login.RefreshToken!, "10.40.50.62", CancellationToken.None);
        refreshed.RefreshToken.Should().NotBeNullOrWhiteSpace("30 minutos de inactividad no pueden caducar una sesion que rota cada 60");
    }

    [Fact]
    public async Task RefreshToken_Should_Expire_When_The_Clamped_Idle_Timeout_Is_Exceeded()
    {
        await using var db = BuildDbContext();
        var user = BuildActiveUser("v03-clamp-excedido@test.local");
        db.Usuarios.Add(user);
        await db.SaveChangesAsync();

        var sut = BuildSut(db, BuildConfig(idleTimeoutMinutes: 10));
        var login = await sut.LoginAsync(user.Email, "Valid1234!Ab", "10.40.50.63", CancellationToken.None);

        var stored = await db.RefreshTokens.SingleAsync(x => x.TokenHash == HashToken(login.RefreshToken!));
        stored.CreadoEn = DateTime.UtcNow.AddMinutes(-70);
        await db.SaveChangesAsync();

        Func<Task> refresh = () => sut.RefreshTokenAsync(login.RefreshToken!, "10.40.50.63", CancellationToken.None);
        var exception = await refresh.Should().ThrowAsync<AuthException>();

        exception.Which.Message.Should().Be("La sesion ha caducado por inactividad. Vuelve a iniciar sesion.");
    }

    // ---------------------------------------------------------------------
    // Limite de 72 bytes de bcrypt.
    // ---------------------------------------------------------------------

    [Fact]
    public void TryValidatePassword_Should_Reject_More_Than_72_Bytes()
    {
        var password = string.Concat(Enumerable.Repeat("Zx9!kLm#2qPw", 7)); // 84 bytes ASCII

        var result = SecurityPolicy.TryValidatePassword(password, out var error);

        result.Should().BeFalse();
        error.Should().Contain("72 bytes");
    }

    [Fact]
    public void TryValidatePassword_Should_Accept_Exactly_72_Bytes()
    {
        var password = string.Concat(Enumerable.Repeat("Zx9!kLm#2qPw", 6)); // 72 bytes ASCII

        SecurityPolicy.TryValidatePassword(password, out var error).Should().BeTrue(error);
    }

    [Fact]
    public void TryValidatePassword_Should_Count_Utf8_Bytes_Not_Characters()
    {
        // 40 caracteres pero 80 bytes UTF-8: bcrypt los truncaria a 72.
        var password = string.Concat(Enumerable.Repeat("á", 40));

        var result = SecurityPolicy.TryValidatePassword(password, out var error);

        result.Should().BeFalse();
        error.Should().Contain("72 bytes");
    }

    [Fact]
    public void TryValidatePassword_Should_Measure_The_Raw_String_That_Gets_Hashed()
    {
        // Recortada son 72 bytes (justo en el limite), pero lo que se hashea es
        // la cadena cruda (78 bytes): el limite tiene que mirar la misma cadena
        // que BCrypt, no la recortada.
        var password = string.Concat(Enumerable.Repeat("Zx9!kLm#2qPw", 6)) + "      ";

        Encoding.UTF8.GetByteCount(password.Trim()).Should().BeLessThanOrEqualTo(72);
        var result = SecurityPolicy.TryValidatePassword(password, out var error);

        result.Should().BeFalse();
        error.Should().Contain("72 bytes");
    }

    // ---------------------------------------------------------------------
    // Reset de contrasena por admin y guardas de RevocarMfa.
    // ---------------------------------------------------------------------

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

    private static Usuario CreateUser(RolUsuario rol, bool activo = true) => new()
    {
        Id = Guid.NewGuid(),
        Email = $"{Guid.NewGuid():N}@atlasbalance.local",
        NombreCompleto = "V03 Controller User",
        PasswordHash = BCrypt.Net.BCrypt.HashPassword("Valid1234!Ab", workFactor: 12),
        Rol = rol,
        Activo = activo,
        PrimerLogin = false,
        FechaCreacion = DateTime.UtcNow,
        SecurityStamp = "old-stamp",
        MfaEnabled = true,
        MfaSecret = TotpService.GenerateSecret(),
        MfaEnabledAt = DateTime.UtcNow.AddDays(-1)
    };

    [Fact]
    public async Task Actualizar_Should_Force_PrimerLogin_When_The_Admin_Sets_A_New_Password()
    {
        await using var db = BuildDbContext();
        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());

        var user = CreateUser(RolUsuario.EMPLEADO);
        db.Usuarios.Add(user);
        await db.SaveChangesAsync();

        var request = new UpdateUsuarioRequest
        {
            Email = user.Email,
            NombreCompleto = user.NombreCompleto,
            Rol = user.Rol,
            Activo = true,
            // El admin pide explicitamente NO forzar el cambio: se ignora.
            PrimerLogin = false,
            PuedeUsarIa = false,
            PasswordNueva = "Cambio-Seguro-9471!",
            Emails = new[] { user.Email },
            Permisos = Array.Empty<SavePermisoUsuarioRequest>()
        };

        var result = await controller.Actualizar(user.Id, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        var persisted = await db.Usuarios.SingleAsync(x => x.Id == user.Id);
        persisted.PrimerLogin.Should().BeTrue("un reset por admin obliga al usuario a cambiar la contrasena");
    }

    [Fact]
    public async Task Actualizar_Should_Keep_The_Request_PrimerLogin_When_No_Password_Is_Set()
    {
        await using var db = BuildDbContext();
        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());

        var user = CreateUser(RolUsuario.EMPLEADO);
        db.Usuarios.Add(user);
        await db.SaveChangesAsync();

        var request = new UpdateUsuarioRequest
        {
            Email = user.Email,
            NombreCompleto = user.NombreCompleto,
            Rol = user.Rol,
            Activo = true,
            PrimerLogin = false,
            PuedeUsarIa = false,
            PasswordNueva = null,
            Emails = new[] { user.Email },
            Permisos = Array.Empty<SavePermisoUsuarioRequest>()
        };

        var result = await controller.Actualizar(user.Id, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        (await db.Usuarios.SingleAsync(x => x.Id == user.Id)).PrimerLogin.Should().BeFalse();
    }

    [Fact]
    public async Task RevocarMfa_Should_Reject_Revoking_The_Admin_Own_Mfa()
    {
        await using var db = BuildDbContext();
        var actor = CreateUser(RolUsuario.ADMIN);
        var otherAdmin = CreateUser(RolUsuario.ADMIN);
        db.Usuarios.AddRange(actor, otherAdmin);
        await db.SaveChangesAsync();

        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(actor.Id);

        var result = await controller.RevocarMfa(actor.Id, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        var persisted = await db.Usuarios.SingleAsync(x => x.Id == actor.Id);
        persisted.MfaEnabled.Should().BeTrue();
        persisted.MfaSecret.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task RevocarMfa_Should_Reject_Leaving_The_Last_Active_Admin_Without_Mfa()
    {
        await using var db = BuildDbContext();
        var target = CreateUser(RolUsuario.ADMIN);
        db.Usuarios.Add(target);
        await db.SaveChangesAsync();

        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(Guid.NewGuid());

        var result = await controller.RevocarMfa(target.Id, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        (await db.Usuarios.SingleAsync(x => x.Id == target.Id)).MfaEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task RevocarMfa_Should_Allow_Revoking_An_Admin_When_Another_Active_Admin_Exists()
    {
        await using var db = BuildDbContext();
        var target = CreateUser(RolUsuario.ADMIN);
        var otherAdmin = CreateUser(RolUsuario.ADMIN);
        db.Usuarios.AddRange(target, otherAdmin);
        await db.SaveChangesAsync();

        var controller = new UsuariosController(db, TestAuditService.Create(db));
        controller.ControllerContext = BuildControllerContext(otherAdmin.Id);

        var result = await controller.RevocarMfa(target.Id, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        (await db.Usuarios.SingleAsync(x => x.Id == target.Id)).MfaEnabled.Should().BeFalse();
    }
}
