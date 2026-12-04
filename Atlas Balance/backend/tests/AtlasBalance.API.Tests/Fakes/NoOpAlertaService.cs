using AtlasBalance.API.DTOs;
using AtlasBalance.API.Services;

namespace AtlasBalance.API.Tests;

// IAlertaService que no hace nada: los tests que lo usan no prueban alertas.
internal sealed class NoOpAlertaService : IAlertaService
{
    public Task EvaluateSaldoPostAsync(Guid cuentaId, Guid? actorUserId, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task<IReadOnlyList<AlertaActivaItemResponse>> GetAlertasActivasAsync(UserAccessScope scope, Guid? paisId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<AlertaActivaItemResponse>>([]);
}
