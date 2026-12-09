using System.Security.Claims;

namespace AtlasBalance.API.Authorization;

/// <summary>
/// Lectura del usuario autenticado desde los claims. Sustituye a las copias
/// privadas que cada controller/servicio mantenia con el mismo cuerpo:
/// claim <c>ClaimTypes.NameIdentifier</c> con fallback a <c>sub</c> y parseo a Guid.
/// </summary>
public static class ClaimsPrincipalExtensions
{
    public static bool TryGetUserId(this ClaimsPrincipal user, out Guid userId)
    {
        var raw = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        return Guid.TryParse(raw, out userId);
    }

    public static Guid? GetUserIdOrNull(this ClaimsPrincipal user)
    {
        return user.TryGetUserId(out var userId) ? userId : null;
    }
}
