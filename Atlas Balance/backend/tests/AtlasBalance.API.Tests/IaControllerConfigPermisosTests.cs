using System.Security.Claims;
using System.Text.Json;
using AtlasBalance.API.Caching;
using AtlasBalance.API.Controllers;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaPlanner;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AtlasBalance.API.Tests;

/// <summary>
/// SEC V-03.03: GET /api/ia/config no comprobaba PuedeUsarIa, asi que cualquier
/// usuario autenticado veia la configuracion de IA (provider, modelo, estado y
/// limites). Aplica el mismo check que Modelos y Chat: usuario activo y con
/// PuedeUsarIa, o 403 con "No tienes permiso para usar la IA.".
/// </summary>
public sealed class IaControllerConfigPermisosTests
{
    private static AppDbContext BuildDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new AppDbContext(options);
    }

    [Fact]
    public async Task Config_Should_Return_403_When_User_Cannot_Use_Ia()
    {
        await using var db = BuildDbContext();
        var userId = await SeedAsync(db, puedeUsarIa: false);

        var aiService = new StubAtlasAiService();
        var controller = BuildController(db, userId, aiService);
        var result = await controller.Config(CancellationToken.None);

        var forbidden = result.Should().BeOfType<ObjectResult>().Subject;
        forbidden.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        JsonSerializer.Serialize(forbidden.Value).Should().Contain("No tienes permiso para usar la IA.");
        aiService.ConfigCalls.Should().Be(0);
    }

    [Fact]
    public async Task Config_Should_Return_403_When_User_Is_Inactive()
    {
        await using var db = BuildDbContext();
        var userId = await SeedAsync(db, puedeUsarIa: true, activo: false);

        var aiService = new StubAtlasAiService();
        var controller = BuildController(db, userId, aiService);
        var result = await controller.Config(CancellationToken.None);

        var forbidden = result.Should().BeOfType<ObjectResult>().Subject;
        forbidden.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        aiService.ConfigCalls.Should().Be(0);
    }

    [Fact]
    public async Task Config_Should_Return_Ok_When_User_Can_Use_Ia()
    {
        await using var db = BuildDbContext();
        var userId = await SeedAsync(db, puedeUsarIa: true);

        var aiService = new StubAtlasAiService();
        var controller = BuildController(db, userId, aiService);
        var result = await controller.Config(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        aiService.ConfigCalls.Should().Be(1);
    }

    private static async Task<Guid> SeedAsync(AppDbContext db, bool puedeUsarIa, bool activo = true)
    {
        var userId = Guid.NewGuid();
        db.Usuarios.Add(new Usuario
        {
            Id = userId,
            Email = "ia.config.controller@atlasbalance.local",
            NombreCompleto = "IA Config Controller",
            PasswordHash = "hash",
            Rol = RolUsuario.EMPLEADO,
            Activo = activo,
            PuedeUsarIa = puedeUsarIa
        });
        await db.SaveChangesAsync();
        return userId;
    }

    private static IaController BuildController(AppDbContext db, Guid userId, IAtlasAiService aiService)
    {
        var controller = new IaController(
            aiService,
            new UserAccessService(
                db,
                new CacheService(new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance),
                Options.Create(new CachingOptions())),
            new InMemoryConversationMemory(),
            db);

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, nameof(RolUsuario.EMPLEADO))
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
    /// El servicio real no hace falta: lo que se prueba es el check de permiso
    /// del controller. Se cuenta cuantas veces se llega a llamar.
    /// </summary>
    private sealed class StubAtlasAiService : IAtlasAiService
    {
        public Task<IaConfigResponse> GetConfigAsync(UserAccessScope scope, CancellationToken cancellationToken)
        {
            ConfigCalls++;
            return Task.FromResult(new IaConfigResponse { Habilitada = true, UsuarioPuedeUsar = true });
        }

        public int ConfigCalls { get; private set; }

        public Task<IReadOnlyList<IaModelResponse>> GetModelsAsync(string? provider, string? search, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IaModelResponse>>([]);

        public Task<IaChatResponse> AskAsync(
            UserAccessScope scope,
            string question,
            string? ipAddress,
            CancellationToken cancellationToken,
            string? requestedModel = null,
            Guid? paisId = null,
            string? requestedThinkingMode = null) =>
            Task.FromResult(new IaChatResponse());
    }
}
