using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Http;

namespace AtlasBalance.API.Tests;

// IAuditService que descarta todo: los tests que lo usan no prueban auditoria.
internal sealed class NoOpAuditService : IAuditService
{
    public Task LogAsync(
        Guid? usuarioId,
        string tipoAccion,
        string? entidadTipo,
        Guid? entidadId,
        HttpContext httpContext,
        string? detallesJson,
        CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task LogAsync(
        Guid? usuarioId,
        string tipoAccion,
        string? entidadTipo,
        Guid? entidadId,
        string? ipAddress,
        string? detallesJson,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
}
