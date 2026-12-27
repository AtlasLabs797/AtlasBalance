using AtlasBalance.API.Data;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace AtlasBalance.API.Services.IaConexiones;

/// <summary>
/// V-03.04: el chat y el planificador semantico necesitan un IIaConexionService
/// aunque nadie se lo inyecte (constructores cortos que usan los tests). Se
/// construye con los mismos dbContext/httpClientFactory/secretProtector y un
/// MemoryCache propio, para no depender del contenedor.
/// </summary>
public static class IaConexionServiceFactory
{
    public static IIaConexionService Crear(
        AppDbContext dbContext,
        IHttpClientFactory httpClientFactory,
        ISecretProtector secretProtector)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new IaConexionService(
            dbContext,
            new IaCatalogoModelos(httpClientFactory, cache, NullLogger<IaCatalogoModelos>.Instance),
            new ChatGptOAuthService(httpClientFactory, cache, secretProtector, dbContext, NullLogger<ChatGptOAuthService>.Instance),
            secretProtector);
    }
}
