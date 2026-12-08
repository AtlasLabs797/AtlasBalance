using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using AtlasBalance.API.Controllers;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Middleware;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

using AtlasBalance.API.Caching;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
namespace AtlasBalance.API.Tests;

public sealed class IntegracionesControllerTests
{
    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new AppDbContext(options);
    }

    private static IntegracionesController BuildController(AppDbContext dbContext)
    {
        var controller = new IntegracionesController(
            dbContext,
            TestAuditService.Create(dbContext),
            new IntegrationTokenService(
                dbContext,
                new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance),
                Options.Create(new CachingOptions())),
            // V-02.06 (MED-29): el cleaner vive en memoria cache, pero en
            // tests InMemory la limpieza es un no-op. Pasamos una
            // instancia real (usa MemoryCache internamente).
            new IntegrationRateLimitCleaner(
                new MemoryCache(new MemoryCacheOptions()),
                new SystemClock()));

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Role, "ADMIN")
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
    public async Task Crear_Should_Reject_Token_Without_Scope_Permissions()
    {
        await using var dbContext = BuildDbContext();
        var controller = BuildController(dbContext);

        var result = await controller.Crear(new CreateIntegrationTokenRequest
        {
            Nombre = "sin-scope",
            PermisoLectura = true,
            PermisoEscritura = false,
            Permisos = []
        }, CancellationToken.None);

        var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonSerializer.Serialize(badRequest.Value).Should().Contain("al menos un permiso de alcance");
    }

    [Fact]
    public async Task Crear_Should_Reject_Invalid_Access_Type_Or_Missing_Global_Permission()
    {
        await using var dbContext = BuildDbContext();
        var controller = BuildController(dbContext);

        var invalidAccessType = await controller.Crear(new CreateIntegrationTokenRequest
        {
            Nombre = "invalid-access",
            PermisoLectura = true,
            PermisoEscritura = false,
            Permisos =
            [
                new SaveIntegrationPermissionRequest { AccesoTipo = "admin" }
            ]
        }, CancellationToken.None);

        var invalidAccessTypeBadRequest = invalidAccessType.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonSerializer.Serialize(invalidAccessTypeBadRequest.Value)
            .Should()
            .Contain("lectura")
            .And.Contain("escritura");

        var invalidWriteScope = await controller.Crear(new CreateIntegrationTokenRequest
        {
            Nombre = "invalid-write-scope",
            PermisoLectura = true,
            PermisoEscritura = false,
            Permisos =
            [
                new SaveIntegrationPermissionRequest { AccesoTipo = "escritura" }
            ]
        }, CancellationToken.None);

        var invalidWriteScopeBadRequest = invalidWriteScope.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonSerializer.Serialize(invalidWriteScopeBadRequest.Value)
            .Should()
            .Contain("no permite escritura");
    }

    [Fact]
    public async Task Crear_Should_Normalize_And_Persist_Access_Type()
    {
        await using var dbContext = BuildDbContext();
        var controller = BuildController(dbContext);

        var result = await controller.Crear(new CreateIntegrationTokenRequest
        {
            Nombre = "global-read",
            PermisoLectura = true,
            PermisoEscritura = false,
            Permisos =
            [
                new SaveIntegrationPermissionRequest { AccesoTipo = " Lectura " }
            ]
        }, CancellationToken.None);

        result.Should().BeOfType<CreatedAtActionResult>();

        var storedPermission = await dbContext.IntegrationPermissions.SingleAsync();
        storedPermission.AccesoTipo.Should().Be("lectura");
    }

    [Fact]
    public async Task Crear_Should_Preserve_Empty_Endpoint_Scopes_As_No_Access()
    {
        await using var dbContext = BuildDbContext();
        var controller = BuildController(dbContext);

        var result = await controller.Crear(new CreateIntegrationTokenRequest
        {
            Nombre = "sin-endpoints",
            PermisoLectura = true,
            Permisos = [new SaveIntegrationPermissionRequest { AccesoTipo = "lectura" }],
            Scopes = []
        }, CancellationToken.None);

        result.Should().BeOfType<CreatedAtActionResult>();
        (await dbContext.IntegrationTokens.SingleAsync()).EndpointScopesJson.Should().Be("[]");
    }

    [Fact]
    public async Task Crear_Should_Reject_Unknown_Endpoint_Scope()
    {
        await using var dbContext = BuildDbContext();
        var controller = BuildController(dbContext);

        var result = await controller.Crear(new CreateIntegrationTokenRequest
        {
            Nombre = "scope-invalido",
            PermisoLectura = true,
            Permisos = [new SaveIntegrationPermissionRequest { AccesoTipo = "lectura" }],
            Scopes = ["saldos", "inventado"]
        }, CancellationToken.None);

        JsonSerializer.Serialize(result.Should().BeOfType<BadRequestObjectResult>().Subject.Value)
            .Should().Contain("Scope desconocido");
        (await dbContext.IntegrationTokens.CountAsync()).Should().Be(0);
    }

    // V-03.03: DELETE tokens/{id} solo hacia soft delete. Como la validacion usa
    // una cache por hash, el token eliminado seguia autenticando hasta que la
    // entrada caducara: ademas de borrarlo debe quedar REVOCADO y hay que
    // invalidar la cache de tokens activos.
    [Fact]
    public async Task Eliminar_Should_Revoke_Token_And_Invalidate_Active_Tokens_Cache()
    {
        await using var dbContext = BuildDbContext();
        var controller = BuildController(dbContext);

        var tokenId = Guid.NewGuid();
        dbContext.IntegrationTokens.Add(new IntegrationToken
        {
            Id = tokenId,
            Nombre = "a-eliminar",
            Tipo = "openclaw",
            PermisoLectura = true,
            Estado = EstadoTokenIntegracion.Activo,
            TokenHash = "hash-irrelevante",
            FechaCreacion = DateTime.UtcNow,
            EndpointScopesJson = "[]",
            UsuarioCreadorId = Guid.NewGuid()
        });
        await dbContext.SaveChangesAsync();

        var result = await controller.Eliminar(tokenId, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();

        var token = await dbContext.IntegrationTokens
            .IgnoreQueryFilters()
            .SingleAsync(x => x.Id == tokenId);
        token.DeletedAt.Should().NotBeNull();
        token.Estado.Should().Be(EstadoTokenIntegracion.Revocado);
        token.FechaRevocacion.Should().NotBeNull();
    }

    // V-03.03: la invalidacion de la cache es lo que hace que el token deje de
    // autorizar YA (no al expirar su TTL). Se comprueba con la cache real: se
    // calienta con ValidateActiveTokenAsync y se vuelve a validar tras borrar.
    [Fact]
    public async Task Eliminar_Should_Stop_Token_From_Authenticating_Immediately()
    {
        await using var dbContext = BuildDbContext();
        var cacheService = new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var tokenService = new IntegrationTokenService(dbContext, cacheService, Options.Create(new CachingOptions()));
        var controller = BuildController(dbContext, tokenService);

        var tokenId = Guid.NewGuid();
        const string tokenPlano = "sk_atlas_balance_prueba";
        dbContext.IntegrationTokens.Add(new IntegrationToken
        {
            Id = tokenId,
            Nombre = "a-eliminar-cache",
            Tipo = "openclaw",
            PermisoLectura = true,
            Estado = EstadoTokenIntegracion.Activo,
            TokenHash = tokenService.ComputeSha256(tokenPlano),
            FechaCreacion = DateTime.UtcNow,
            EndpointScopesJson = "[]",
            UsuarioCreadorId = Guid.NewGuid()
        });
        await dbContext.SaveChangesAsync();

        // Calienta la cache por hash: es la entrada que seguia autorizando.
        (await tokenService.ValidateActiveTokenAsync(tokenPlano, CancellationToken.None)).Should().NotBeNull();

        await controller.Eliminar(tokenId, CancellationToken.None);

        (await tokenService.ValidateActiveTokenAsync(tokenPlano, CancellationToken.None)).Should().BeNull();
    }

    private static IntegracionesController BuildController(AppDbContext dbContext, IIntegrationTokenService tokenService)
    {
        var controller = new IntegracionesController(
            dbContext,
            TestAuditService.Create(dbContext),
            tokenService,
            new IntegrationRateLimitCleaner(
                new MemoryCache(new MemoryCacheOptions()),
                new SystemClock()));

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Role, "ADMIN")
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
