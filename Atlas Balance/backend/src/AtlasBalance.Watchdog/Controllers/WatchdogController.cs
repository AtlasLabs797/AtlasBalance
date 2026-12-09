using AtlasBalance.Watchdog.Models;
using AtlasBalance.Watchdog.Services;
using Microsoft.AspNetCore.Mvc;

namespace AtlasBalance.Watchdog.Controllers;

[ApiController]
[Route("watchdog")]
public sealed class WatchdogController : ControllerBase
{
    private readonly IWatchdogOperationsService _operationsService;
    private readonly IWatchdogStateStore _stateStore;
    private readonly ILogger<WatchdogController> _logger;

    public WatchdogController(
        IWatchdogOperationsService operationsService,
        IWatchdogStateStore stateStore,
        ILogger<WatchdogController>? logger = null)
    {
        _operationsService = operationsService;
        _stateStore = stateStore;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<WatchdogController>.Instance;
    }

    private IActionResult RejectUpdateRequest(string message)
    {
        // Mensajes fijos (sin rutas ni input del caller): seguros de loguear.
        _logger.LogWarning("Solicitud de actualizacion rechazada en el Watchdog: {Reason}", message);
        return BadRequest(new { code = WatchdogUpdateCodes.InvalidRequest, error = message });
    }

    [HttpPost("restaurar-backup")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(AtlasBalance.Watchdog.RateLimiting.WatchdogRateLimiting.SensitiveOperationsPolicy)]
    public async Task<IActionResult> RestaurarBackup([FromBody] RestaurarBackupRequest? request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.BackupPath) || request.OperationId is null || request.OperationId == Guid.Empty)
        {
            return BadRequest(new { error = "backup_path y operation_id son obligatorios" });
        }

        var accepted = await _operationsService.StartRestoreAsync(request.BackupPath, request.OperationId.Value, cancellationToken);
        if (!accepted)
        {
            return Conflict(new { error = "Ya hay una operacion watchdog en ejecucion o backup invalido" });
        }

        return Accepted(new { message = "Restauracion iniciada" });
    }

    [HttpPost("actualizar-app")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(AtlasBalance.Watchdog.RateLimiting.WatchdogRateLimiting.SensitiveOperationsPolicy)]
    public async Task<IActionResult> ActualizarApp([FromBody] ActualizarAppRequest? request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.SourcePath) || string.IsNullOrWhiteSpace(request.TargetPath))
        {
            return RejectUpdateRequest("source_path y target_path son obligatorios");
        }

        // V-02.06 (PR F3): la verificacion de firma requiere el ZIP firmado
        // y su clave publica. Antes este endpoint aceptaba el campo opcional
        // y el Watchdog pasaba a "modo legacy" sin firma; en produccion eso
        // es exactamente el camino que puede instalar un ZIP manipulado.
        if (string.IsNullOrWhiteSpace(request.PackageZipPath))
        {
            return RejectUpdateRequest("Solicitud de actualizacion invalida.");
        }

        if (!TryGetFullPath(request.SourcePath, out var sourcePath) ||
            !TryGetFullPath(request.TargetPath, out var targetPath) ||
            !TryGetFullPath(request.PackageZipPath, out var packageZipPath))
        {
            return RejectUpdateRequest("Solicitud de actualizacion invalida.");
        }

        if (!Directory.Exists(sourcePath))
        {
            return RejectUpdateRequest("source_path no existe");
        }

        if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            return RejectUpdateRequest("source_path y target_path no pueden ser iguales");
        }

        if (!System.IO.File.Exists(packageZipPath))
        {
            return RejectUpdateRequest("El paquete de actualizacion no esta disponible.");
        }

        var result = await _operationsService.TryStartUpdateAsync(sourcePath, targetPath, packageZipPath, cancellationToken);
        if (!result.Accepted)
        {
            var code = result.Code ?? WatchdogUpdateCodes.IntegrityFailed;
            var body = new { code, error = result.Message ?? "El Watchdog rechazo la actualizacion." };
            // 409: el recurso (el Watchdog) esta ocupado, reintentable mas tarde.
            // 422: la peticion esta bien formada pero el paquete o la configuracion
            // del Watchdog no permiten procesarla; reintentar no cambia nada hasta
            // que un admin lo corrija. El `code` distingue la causa concreta.
            return code == WatchdogUpdateCodes.OperationInProgress
                ? Conflict(body)
                : UnprocessableEntity(body);
        }

        return Accepted(new { message = "Actualizacion iniciada" });
    }

    [HttpGet("estado")]
    public async Task<IActionResult> Estado(CancellationToken cancellationToken)
    {
        var state = await _stateStore.GetAsync(cancellationToken);
        return Ok(new WatchdogEstadoResponse
        {
            Estado = state.Estado,
            Operacion = state.Operacion,
            OperationId = state.OperationId,
            Mensaje = state.Mensaje,
            UpdatedAt = state.UpdatedAt,
            UpdateReadiness = _operationsService.GetUpdateReadiness()
        });
    }

    private static bool TryGetFullPath(string rawPath, out string fullPath)
    {
        try
        {
            fullPath = Path.GetFullPath(rawPath);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            fullPath = string.Empty;
            return false;
        }
    }
}
