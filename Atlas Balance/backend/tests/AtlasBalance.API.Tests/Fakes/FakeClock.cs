using AtlasBalance.API.Services;

namespace AtlasBalance.API.Tests;

// Reloj fijo: la mayoria de tests solo necesitan un instante concreto.
// Para avanzar el tiempo hace falta otra clase con UtcNow mutable.
internal sealed class FakeClock(DateTime utcNow) : IClock
{
    public DateTime UtcNow { get; } = utcNow;
}
