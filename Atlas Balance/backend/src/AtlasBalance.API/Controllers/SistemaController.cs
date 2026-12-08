using System.Security.Claims;
using System.Text.Json;
using AtlasBalance.API.Authorization;
using AtlasBalance.API.Constants;
using AtlasBalance.API.Services;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AtlasBalance.API.Controllers;

[ApiController]
[Authorize(Roles = "ADMIN")]
[Route("api/sistema")]
public sealed class SistemaController : ControllerBase
{
    private readonly IWatchdogClientService _watchdogClientService;
    private readonly IActualizacionService _actualizacionService;
    private readonly IAuditService _auditService;

    public SistemaController(
        IWatchdogClientService watchdogClientService,
        IActualizacionService actualizacionService,
        IAuditService auditService)
    {
        _watchdogClientService = watchdogClientService;
        _actualizacionService = actualizacionService;
        _auditService = auditService;
    }

    // V-03.03: cada llamada sale a Internet a consultar el repositorio de
    // versiones; entra en el cubo de operaciones caras.
    [EnableRateLimiting(RateLimitingSetup.PolicyNames.Expensive)]
    [HttpGet("version-disponible")]
    public async Task<IActionResult> VersionDisponible(CancellationToken cancellationToken)
    {
        var data = await _actualizacionService.CheckVersionDisponibleAsync(cancellationToken);
        return Ok(data);
    }

    [HttpPost("actualizar")]
    [EnableRateLimiting(RateLimitingSetup.PolicyNames.Expensive)]
    public async Task<IActionResult> Actualizar([FromBody] ActualizacionRequest? request, CancellationToken cancellationToken)
    {
        var available = await _actualizacionService.CheckVersionDisponibleAsync(cancellationToken);
        if (!available.ActualizacionDisponible)
        {
            return BadRequest(new { error = available.Mensaje ?? "No hay actualización disponible." });
        }

        if (!available.Instalable)
        {
            return BadRequest(new
            {
                error = available.Mensaje ?? "La actualizacion no es instalable.",
                bloqueos = available.Bloqueos
            });
        }

        var result = await _actualizacionService.IniciarActualizacionDetalleAsync(
            request?.SourcePath,
            request?.TargetPath,
            cancellationToken);
        var accepted = result.Accepted;

        // V-02.07: es la accion de admin con mas alcance de toda la app (sustituye
        // los binarios en produccion) y hasta ahora no dejaba rastro en AUDITORIAS.
        // Se audita el intento, aceptado o rechazado.
        await _auditService.LogAsync(
            User.GetUserIdOrNull(),
            AuditActions.SistemaActualizacionIniciada,
            AuditOrigenes.Sistema,
            null,
            HttpContext,
            JsonSerializer.Serialize(new
            {
                aceptada_por_watchdog = accepted,
                codigo_rechazo = result.Code,
                version_actual = available.VersionActual,
                version_disponible = available.VersionDisponible,
                // Las rutas las elige un admin autenticado y ActualizacionService
                // ya las valida; se registran porque son parte del "que hizo".
                source_path = request?.SourcePath,
                target_path = request?.TargetPath
            }),
            cancellationToken);

        if (!accepted)
        {
            if (!string.IsNullOrWhiteSpace(result.Code) && !string.IsNullOrWhiteSpace(result.Message))
            {
                // El Watchdog informo la causa: 409 si esta ocupado, 422 si el
                // paquete o su configuracion impiden instalar.
                var status = result.Code == "operation_in_progress"
                    ? StatusCodes.Status409Conflict
                    : StatusCodes.Status422UnprocessableEntity;
                return StatusCode(status, new { error = result.Message, code = result.Code });
            }

            // Watchdog antiguo o fallo previo al envio: sin causa concreta.
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Watchdog rechazó la actualización." });
        }

        return Accepted(new { message = "Actualización iniciada" });
    }

    [HttpGet("estado")]
    public async Task<IActionResult> Estado(CancellationToken cancellationToken)
    {
        var estado = await _watchdogClientService.GetEstadoAsync(cancellationToken);
        return Ok(estado);
    }
}
