namespace AtlasBalance.API.DTOs;

/// <summary>
/// Respuesta minima de las sondas publicas: solo proyectan el estado y nunca
/// exponen el detalle de la comprobacion.
/// </summary>
internal sealed record HealthStatusResponse(string Status);

internal static class HealthProbeResponses
{
    public static HealthStatusResponse Liveness() => new("healthy");

    public static HealthStatusResponse Readiness(SaludResponse salud) =>
        new(salud.Estado == EstadoSalud.NoSano ? "not_ready" : "ready");

    public static HealthStatusResponse Functional(bool contextIsValid, bool insertSucceeded) =>
        new(contextIsValid && insertSucceeded ? "functional" : "not_functional");
}
