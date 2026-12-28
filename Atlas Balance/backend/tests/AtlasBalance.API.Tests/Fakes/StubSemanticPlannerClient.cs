using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaPlanner;

namespace AtlasBalance.API.Tests;

// ISemanticPlannerClient que devuelve siempre el mismo JSON (o null).
internal sealed class StubSemanticPlannerClient : ISemanticPlannerClient
{
    private readonly string? _json;

    public StubSemanticPlannerClient(string? json)
    {
        _json = json;
    }

    public Task<SemanticPlanResponse> PlanToJsonAsync(
        string pregunta,
        IReadOnlyList<string> allowedOperations,
        CancellationToken cancellationToken,
        string? modelo = null,
        AiPseudonymMap? pseudonyms = null)
    {
        return Task.FromResult(new SemanticPlanResponse(_json, true));
    }
}
