using System.Text.Json;
using AtlasBalance.API.Authorization;
using AtlasBalance.API.Constants;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.RateLimiting;
using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaConexiones;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AtlasBalance.API.Controllers;

[ApiController]
[Authorize(Roles = "ADMIN")]
[Route("api/ia/conexiones")]
public sealed class IaConexionesController : ControllerBase
{
    private const string EntidadTipo = "IA_CONEXIONES";

    private readonly IIaConexionService _conexionService;
    private readonly IAuditService _auditService;

    public IaConexionesController(IIaConexionService conexionService, IAuditService auditService)
    {
        _conexionService = conexionService;
        _auditService = auditService;
    }

    [HttpGet]
    public Task<IActionResult> Listar(CancellationToken cancellationToken) =>
        EjecutarAsync(async () => Ok(await _conexionService.ListarAsync(cancellationToken)));

    [HttpPost]
    [EnableRateLimiting(RateLimitingSetup.PolicyNames.Expensive)]
    public Task<IActionResult> Crear([FromBody] CrearIaConexionRequest request, CancellationToken cancellationToken) =>
        EjecutarAsync(async () =>
        {
            var usuarioId = ObtenerUsuarioId();
            var conexion = await _conexionService.CrearAsync(usuarioId, request, cancellationToken);
            await AuditarAsync(usuarioId, AuditActions.IaConexionCreada, conexion.Id, conexion, cancellationToken);
            return StatusCode(StatusCodes.Status201Created, conexion);
        });

    [HttpPost("{id:guid}/modelos")]
    [EnableRateLimiting(RateLimitingSetup.PolicyNames.Expensive)]
    public Task<IActionResult> Modelos(Guid id, CancellationToken cancellationToken) =>
        EjecutarAsync(async () =>
        {
            var usuarioId = ObtenerUsuarioId();
            var conexion = await _conexionService.DetectarModelosAsync(id, cancellationToken);
            if (conexion is null)
            {
                return NoEncontrada();
            }

            await AuditarAsync(usuarioId, AuditActions.IaConexionActualizada, conexion.Id, conexion, cancellationToken);
            return Ok(conexion);
        });

    [HttpPost("{id:guid}/activar")]
    public Task<IActionResult> Activar(Guid id, CancellationToken cancellationToken) =>
        EjecutarAsync(async () =>
        {
            var usuarioId = ObtenerUsuarioId();
            var conexion = await _conexionService.ActivarAsync(id, cancellationToken);
            if (conexion is null)
            {
                return NoEncontrada();
            }

            await AuditarAsync(usuarioId, AuditActions.IaConexionActivada, conexion.Id, conexion, cancellationToken);
            return Ok(conexion);
        });

    [HttpPost("{id:guid}/desactivar")]
    public Task<IActionResult> Desactivar(Guid id, CancellationToken cancellationToken) =>
        EjecutarAsync(async () =>
        {
            var usuarioId = ObtenerUsuarioId();
            var conexion = await _conexionService.DesactivarAsync(id, cancellationToken);
            if (conexion is null)
            {
                return NoEncontrada();
            }

            await AuditarAsync(usuarioId, AuditActions.IaConexionDesactivada, conexion.Id, conexion, cancellationToken);
            return Ok(conexion);
        });

    [HttpPost("{id:guid}/reautenticar")]
    [EnableRateLimiting(RateLimitingSetup.PolicyNames.Expensive)]
    public Task<IActionResult> Reautenticar(
        Guid id,
        [FromBody] ReautenticarIaConexionRequest request,
        CancellationToken cancellationToken) =>
        EjecutarAsync(async () =>
        {
            var usuarioId = ObtenerUsuarioId();
            var conexion = await _conexionService.ReautenticarAsync(id, request.ApiKey, cancellationToken);
            if (conexion is null)
            {
                return NoEncontrada();
            }

            await AuditarAsync(usuarioId, AuditActions.IaConexionReautenticada, conexion.Id, conexion, cancellationToken);
            return Ok(conexion);
        });

    [HttpDelete("{id:guid}")]
    public Task<IActionResult> Eliminar(Guid id, CancellationToken cancellationToken) =>
        EjecutarAsync(async () =>
        {
            var usuarioId = ObtenerUsuarioId();
            var resultado = await _conexionService.EliminarAsync(id, cancellationToken);
            if (resultado is null)
            {
                return NoEncontrada();
            }

            await AuditarAsync(
                usuarioId,
                AuditActions.IaConexionEliminada,
                resultado.Conexion.Id,
                resultado.Conexion,
                cancellationToken);

            return Ok(new EliminarIaConexionResponse { Aviso = resultado.Aviso });
        });

    [HttpPost("chatgpt/iniciar")]
    public Task<IActionResult> IniciarChatGpt(
        [FromBody] IniciarChatGptRequest request,
        CancellationToken cancellationToken) =>
        EjecutarAsync(async () =>
        {
            var usuarioId = ObtenerUsuarioId();
            var inicio = await _conexionService.IniciarChatGptAsync(usuarioId, request.ConexionId, cancellationToken);
            // La URL de autorizacion no se audita: lleva state y nonce.
            return inicio is null ? NoEncontrada() : Ok(inicio);
        });

    [HttpPost("chatgpt/completar")]
    [EnableRateLimiting(RateLimitingSetup.PolicyNames.Expensive)]
    public Task<IActionResult> CompletarChatGpt(
        [FromBody] CompletarChatGptRequest request,
        CancellationToken cancellationToken) =>
        EjecutarAsync(async () =>
        {
            var usuarioId = ObtenerUsuarioId();
            var conexion = await _conexionService.CompletarChatGptAsync(usuarioId, request.CallbackUrl, cancellationToken);
            await AuditarAsync(usuarioId, AuditActions.IaConexionCreada, conexion.Id, conexion, cancellationToken);
            return Ok(conexion);
        });

    private Guid ObtenerUsuarioId() =>
        User.GetUserIdOrNull() ?? throw new IaAccessDeniedException("Usuario no autenticado.");

    private IActionResult NoEncontrada() => NotFound(new { error = "La conexion no existe." });

    // Detalles: solo metadatos. Jamas claves, tokens, email ni URL de autorizacion.
    private Task AuditarAsync(
        Guid usuarioId,
        string accion,
        Guid entidadId,
        IaConexionResponse conexion,
        CancellationToken cancellationToken) =>
        _auditService.LogAsync(
            usuarioId,
            accion,
            EntidadTipo,
            entidadId,
            HttpContext,
            JsonSerializer.Serialize(new
            {
                nombre = conexion.Nombre,
                proveedor = conexion.Proveedor,
                activa = conexion.Activa
            }),
            cancellationToken);

    private static async Task<IActionResult> EjecutarAsync(Func<Task<IActionResult>> accion)
    {
        try
        {
            return await accion();
        }
        catch (IaCredencialRechazadaException)
        {
            return new BadRequestObjectResult(new { error = "El proveedor ha rechazado la clave." });
        }
        catch (IaReautenticacionRequeridaException ex)
        {
            return new BadRequestObjectResult(new { error = ex.Message });
        }
        catch (IaConfigurationException ex)
        {
            return new BadRequestObjectResult(new { error = ex.Message });
        }
        catch (IaAccessDeniedException ex)
        {
            return new ObjectResult(new { error = ex.Message }) { StatusCode = StatusCodes.Status403Forbidden };
        }
        catch (IaProviderException ex)
        {
            return new ObjectResult(new { error = ex.Message }) { StatusCode = StatusCodes.Status502BadGateway };
        }
    }
}
