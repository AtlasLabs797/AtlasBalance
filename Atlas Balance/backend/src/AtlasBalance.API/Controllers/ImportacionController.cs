using System.Security.Claims;
using AtlasBalance.API.Authorization;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AtlasBalance.API.Controllers;

[ApiController]
[Authorize]
[Route("api/importacion")]
public sealed class ImportacionController : ControllerBase
{
    private readonly IImportacionService _importacionService;

    public ImportacionController(IImportacionService importacionService)
    {
        _importacionService = importacionService;
    }

    [HttpGet("contexto")]
    public async Task<IActionResult> Contexto([FromQuery] Guid? paisId = null, CancellationToken cancellationToken = default)
    {
        if (!TryGetActor(out var userId, out var rol))
        {
            return Unauthorized(new { error = "Usuario no autenticado" });
        }

        var result = await _importacionService.GetContextoAsync(userId, rol, paisId, cancellationToken);
        return Ok(result);
    }

    [HttpGet("lotes")]
    public async Task<IActionResult> ListarLotes(
        [FromQuery] Guid? cuentaId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string sortBy = "fecha_creacion",
        [FromQuery] string sortDir = "desc",
        CancellationToken cancellationToken = default)
    {
        if (!TryGetActor(out var userId, out var rol))
        {
            return Unauthorized(new { error = "Usuario no autenticado" });
        }

        try
        {
            var result = await _importacionService.ListarLotesAsync(userId, rol, cuentaId, page, pageSize, sortBy, sortDir, cancellationToken);
            return Ok(result);
        }
        catch (ImportacionException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message, code = ex.Code });
        }
    }

    [HttpGet("lotes/pendientes")]
    public async Task<IActionResult> ListarLotesPendientes(
        [FromQuery] Guid? paisId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetActor(out var userId, out var rol))
        {
            return Unauthorized(new { error = "Usuario no autenticado" });
        }

        var result = await _importacionService.ListarLotesPendientesAsync(userId, rol, paisId, page, pageSize, cancellationToken);
        return Ok(result);
    }

    [HttpPost("lotes")]
    public async Task<IActionResult> CrearLote([FromBody] ImportacionLoteCrearRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var userId, out var rol))
        {
            return Unauthorized(new { error = "Usuario no autenticado" });
        }

        try
        {
            var result = await _importacionService.CrearLoteAsync(userId, rol, request, HttpContext, cancellationToken);
            return CreatedAtAction(nameof(ObtenerLote), new { id = result.Lote.Id }, result);
        }
        catch (ImportacionException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message, code = ex.Code });
        }
    }

    [HttpGet("lotes/{id:guid}")]
    public async Task<IActionResult> ObtenerLote(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var userId, out var rol))
        {
            return Unauthorized(new { error = "Usuario no autenticado" });
        }

        try
        {
            var result = await _importacionService.ObtenerLoteAsync(userId, rol, id, cancellationToken);
            return Ok(result);
        }
        catch (ImportacionException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message, code = ex.Code });
        }
    }

    [HttpPost("lotes/{id:guid}/confirmar")]
    public async Task<IActionResult> ConfirmarLote(Guid id, [FromBody] ImportacionLoteConfirmarRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var userId, out var rol))
        {
            return Unauthorized(new { error = "Usuario no autenticado" });
        }

        try
        {
            var result = await _importacionService.ConfirmarLoteAsync(userId, rol, id, request, HttpContext, cancellationToken);
            return Ok(result);
        }
        catch (ImportacionException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message, code = ex.Code });
        }
    }

    [HttpPost("lotes/{id:guid}/descartar")]
    public async Task<IActionResult> DescartarLote(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var userId, out var rol))
        {
            return Unauthorized(new { error = "Usuario no autenticado" });
        }

        try
        {
            var result = await _importacionService.DescartarLoteAsync(userId, rol, id, HttpContext, cancellationToken);
            return Ok(result);
        }
        catch (ImportacionException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message, code = ex.Code });
        }
    }

    [HttpPost("lotes/{id:guid}/revertir")]
    public async Task<IActionResult> RevertirLote(Guid id, [FromBody] ImportacionLoteRevertirRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var userId, out var rol))
        {
            return Unauthorized(new { error = "Usuario no autenticado" });
        }

        try
        {
            var result = await _importacionService.RevertirLoteAsync(userId, rol, id, request, HttpContext, cancellationToken);
            return Ok(result);
        }
        catch (ImportacionException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message, code = ex.Code });
        }
    }

    [HttpPost("plazo-fijo/movimiento")]
    public async Task<IActionResult> RegistrarMovimientoPlazoFijo([FromBody] ImportacionPlazoFijoMovimientoRequest request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new { error = "Selecciona una cuenta y adjunta el archivo que quieres importar." });
        }

        if (!TryGetActor(out var userId, out var rol))
        {
            return Unauthorized(new { error = "Usuario no autenticado" });
        }

        try
        {
            var result = await _importacionService.RegistrarMovimientoPlazoFijoAsync(userId, rol, request, HttpContext, cancellationToken);
            return Ok(result);
        }
        catch (ImportacionException ex)
        {
            return StatusCode(ex.StatusCode, new { error = ex.Message, code = ex.Code });
        }
    }

    private bool TryGetActor(out Guid userId, out string rol)
    {
        rol = User.FindFirstValue(ClaimTypes.Role) ?? string.Empty;
        return User.TryGetUserId(out userId);
    }
}
