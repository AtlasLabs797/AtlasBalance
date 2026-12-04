using AtlasBalance.API.DTOs;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;

namespace AtlasBalance.API.Tests;

// IPlazoFijoService que no hace nada: los tests que lo usan no prueban plazos fijos.
internal sealed class NoOpPlazoFijoService : IPlazoFijoService
{
    public Task<int> ProcesarVencimientosAsync(DateOnly hoy, CancellationToken cancellationToken)
        => Task.FromResult(0);

    public Task<PlazoFijoResponse> RenovarAsync(Guid cuentaId, RenovarPlazoFijoRequest request, Guid? actorUserId, HttpContext httpContext, CancellationToken cancellationToken)
        => Task.FromResult(new PlazoFijoResponse { CuentaId = cuentaId });
}
