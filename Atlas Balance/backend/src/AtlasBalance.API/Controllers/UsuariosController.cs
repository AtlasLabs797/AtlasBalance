using System.Security.Claims;
using System.Text.Json;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Constants;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AtlasBalance.API.Controllers;

[ApiController]
[Authorize(Roles = "ADMIN")]
[Route("api/usuarios")]
public sealed class UsuariosController : ControllerBase
{
    private const int MaxPermisosPorUsuario = 500;

    private readonly AppDbContext _dbContext;
    private readonly IAuditService _auditService;

    public UsuariosController(AppDbContext dbContext, IAuditService auditService)
    {
        _dbContext = dbContext;
        _auditService = auditService;
    }

    [HttpGet("catalogos-permisos")]
    public async Task<IActionResult> CatalogosPermisos(CancellationToken cancellationToken)
    {
        var titulares = await _dbContext.Titulares
            .OrderBy(t => t.Nombre)
            .Select(t => new { id = t.Id, nombre = t.Nombre })
            .ToListAsync(cancellationToken);

        var paises = await _dbContext.Paises
            .Where(p => p.Activo)
            .OrderBy(p => p.Nombre)
            .Select(p => new { id = p.Id, nombre = p.Nombre, codigo_iso2 = p.CodigoIso2 })
            .ToListAsync(cancellationToken);

        var cuentas = await (
            from c in _dbContext.Cuentas
            join t in _dbContext.Titulares on c.TitularId equals t.Id into titularesJoin
            from titular in titularesJoin.DefaultIfEmpty()
            join p in _dbContext.Paises on c.PaisId equals p.Id into paisesJoin
            from pais in paisesJoin.DefaultIfEmpty()
            orderby c.Nombre
            select new
            {
                id = c.Id,
                nombre = c.Nombre,
                titular_id = c.TitularId,
                titular_nombre = titular != null ? titular.Nombre : null,
                pais_id = c.PaisId,
                pais_nombre = pais != null ? pais.Nombre : null
            })
            .ToListAsync(cancellationToken);

        return Ok(new { titulares, cuentas, paises });
    }

    [HttpGet]
    public async Task<IActionResult> Listar(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string sortBy = "fecha_creacion",
        [FromQuery] string sortDir = "desc",
        [FromQuery] string? search = null,
        [FromQuery] bool incluirEliminados = false,
        [FromQuery] bool soloEliminados = false,
        CancellationToken cancellationToken = default)
    {
        // SEC V-02.09: cota del filtro libre que viaja a LIKE/ILike; evita
        // busquedas kilometricas gastando CPU en cada listado.
        if (search is { Length: > 200 })
        {
            search = search[..200];
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);

        // El controlador entero es [Authorize(Roles = "ADMIN")]: solo un ADMIN
        // llega aqui, asi que no hace falta un chequeo adicional por rol.
        IQueryable<Usuario> query = incluirEliminados || soloEliminados
            ? _dbContext.Usuarios.IgnoreQueryFilters()
            : _dbContext.Usuarios;

        // F-2: el filtro de solo eliminados se aplica ANTES de contar y paginar,
        // de modo que "total" y las paginas cubren unicamente la papelera.
        if (soloEliminados)
        {
            query = query.Where(u => u.DeletedAt != null);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(u => u.Email.ToLower().Contains(term) || u.NombreCompleto.ToLower().Contains(term));
        }

        query = ApplySorting(query, sortBy, desc);

        var total = await query.CountAsync(cancellationToken);
        var data = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(u => new UsuarioListItemResponse
            {
                Id = u.Id,
                Email = u.Email,
                NombreCompleto = u.NombreCompleto,
                Rol = u.Rol.ToString(),
                Activo = u.Activo,
                PrimerLogin = u.PrimerLogin,
                PuedeUsarIa = u.PuedeUsarIa,
                MfaEnabled = u.MfaEnabled,
                MfaRequired = u.Rol == RolUsuario.ADMIN,
                FechaCreacion = u.FechaCreacion,
                FechaUltimaLogin = u.FechaUltimaLogin,
                DeletedAt = u.DeletedAt,
                BloqueadoHasta = u.LockedUntil,
                IntentosFallidos = u.FailedLoginAttempts
            })
            .ToListAsync(cancellationToken);

        await AplicaPoliticaMfaAsync(data, cancellationToken);

        return Ok(new PaginatedResponse<UsuarioListItemResponse>
        {
            Data = data,
            Total = total,
            Page = page,
            PageSize = pageSize,
            TotalPages = (int)Math.Ceiling(total / (double)pageSize)
        });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Obtener(Guid id, [FromQuery] bool incluirEliminados = false, CancellationToken cancellationToken = default)
    {
        var userQuery = incluirEliminados ? _dbContext.Usuarios.IgnoreQueryFilters() : _dbContext.Usuarios;
        var usuario = await userQuery.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        var emails = await _dbContext.UsuarioEmails
            .Where(x => x.UsuarioId == id)
            .OrderByDescending(x => x.EsPrincipal)
            .ThenBy(x => x.Email)
            .Select(x => x.Email)
            .ToListAsync(cancellationToken);

        var permisos = await LoadPermisosAsync(id, cancellationToken);

        var detalle = new UsuarioDetalleResponse
        {
            Usuario = new UsuarioListItemResponse
            {
                Id = usuario.Id,
                Email = usuario.Email,
                NombreCompleto = usuario.NombreCompleto,
                Rol = usuario.Rol.ToString(),
                Activo = usuario.Activo,
                PrimerLogin = usuario.PrimerLogin,
                PuedeUsarIa = usuario.PuedeUsarIa,
                MfaEnabled = usuario.MfaEnabled,
                MfaRequired = usuario.Rol == RolUsuario.ADMIN,
                FechaCreacion = usuario.FechaCreacion,
                FechaUltimaLogin = usuario.FechaUltimaLogin,
                DeletedAt = usuario.DeletedAt,
                BloqueadoHasta = usuario.LockedUntil,
                IntentosFallidos = usuario.FailedLoginAttempts
            },
            Emails = emails,
            Permisos = permisos
        };

        await AplicaPoliticaMfaAsync(new[] { detalle.Usuario }, cancellationToken);
        return Ok(detalle);
    }

    private async Task AplicaPoliticaMfaAsync(IReadOnlyList<UsuarioListItemResponse> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
        {
            return;
        }

        var requireNonAdmin = await _dbContext.Configuraciones
            .AsNoTracking()
            .Where(x => x.Clave == SecurityConfigurationDefaults.MfaRequireForNonAdminUsersKey)
            .Select(x => x.Valor)
            .FirstOrDefaultAsync(cancellationToken);
        var requireNonAdminEffective = !(!string.IsNullOrWhiteSpace(requireNonAdmin) && bool.TryParse(requireNonAdmin, out var explicitValue) ? explicitValue : true);

        foreach (var item in items)
        {
            if (item.Rol.Equals(RolUsuario.ADMIN.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                item.MfaRequired = true;
                continue;
            }

            // V-02.06: el campo MfaRequired del listado refleja la politica
            // vigente. Para no administradores, depende del interruptor
            // almacenado en CONFIGURACION (con fallback seguro true).
            item.MfaRequired = !requireNonAdminEffective;
        }
    }

    [HttpGet("{id:guid}/permisos")]
    public async Task<IActionResult> ObtenerPermisos(Guid id, CancellationToken cancellationToken)
    {
        if (!await UsuarioExisteAsync(id, includeDeleted: true, cancellationToken))
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        var permisos = await LoadPermisosAsync(id, cancellationToken);
        return Ok(permisos);
    }

    [HttpPut("{id:guid}/permisos")]
    public async Task<IActionResult> GuardarPermisos(Guid id, [FromBody] IReadOnlyList<SavePermisoUsuarioRequest> permisos, CancellationToken cancellationToken)
    {
        if (permisos is null || permisos.Count > MaxPermisosPorUsuario)
        {
            return BadRequest(new { error = $"No se pueden guardar mas de {MaxPermisosPorUsuario} permisos por usuario" });
        }

        var usuario = await _dbContext.Usuarios.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        var validation = await ValidatePermisosAsync(permisos, cancellationToken);
        if (!validation.Ok)
        {
            return BadRequest(new { error = validation.Error });
        }

        var roleValidation = ValidateRolePermissions(usuario.Rol, permisos);
        if (!roleValidation.Ok)
        {
            return BadRequest(new { error = roleValidation.Error });
        }

        // V-02.08: deteccion de redundancias. Antes se guardaban en silencio y
        // solo ocupaban espacio en PERMISOS_USUARIO y en la auditoria de cambios.
        // Ahora se devuelven al admin para que decida: el contrato es 409 + lista
        // de pares (redundante, cubierta_por) ordenados por indice de entrada.
        var redundancias = DetectPermisosRedundantes(permisos);
        if (redundancias.Count > 0)
        {
            return Conflict(new
            {
                error = "Hay permisos redundantes. Quita los más restrictivos o amplía los más generales antes de guardar.",
                redundantes = redundancias
            });
        }

        var before = await LoadPermisosAuditSnapshotAsync(id, cancellationToken);
        await UpsertPermisosAsync(id, permisos, cancellationToken);
        var revokedRefreshTokens = await RotateAndRevokeSessionsAsync(usuario, DateTime.UtcNow, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);
        var after = await LoadPermisosAuditSnapshotAsync(id, cancellationToken);

        await _auditService.LogAsync(
            GetCurrentUserId(),
            AuditActions.CambioPermisos,
            "USUARIOS",
            id,
            HttpContext,
            JsonSerializer.Serialize(new { before, after, refresh_tokens_revocados = revokedRefreshTokens }),
            cancellationToken);

        return Ok(new { message = "Permisos actualizados" });
    }

    [HttpGet("{id:guid}/permisos/cuenta/{cuentaId:guid}")]
    public async Task<IActionResult> ObtenerPermisoCuenta(Guid id, Guid cuentaId, CancellationToken cancellationToken)
    {
        if (!await UsuarioExisteAsync(id, includeDeleted: true, cancellationToken))
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        var permiso = await _dbContext.PermisosUsuario
            .Where(x => x.UsuarioId == id && x.CuentaId == cuentaId)
            .FirstOrDefaultAsync(cancellationToken);
        if (permiso is null)
        {
            return NotFound(new { error = "Permiso no encontrado para la cuenta indicada" });
        }

        var preferencia = await _dbContext.PreferenciasUsuarioCuenta
            .Where(x => x.UsuarioId == id && x.PaisId == permiso.PaisId && x.TitularId == permiso.TitularId && x.CuentaId == permiso.CuentaId)
            .FirstOrDefaultAsync(cancellationToken);

        return Ok(MapPermiso(permiso, preferencia));
    }

    [HttpPut("{id:guid}/permisos/cuenta/{cuentaId:guid}")]
    public async Task<IActionResult> GuardarPermisoCuenta(Guid id, Guid cuentaId, [FromBody] SavePermisoUsuarioRequest request, CancellationToken cancellationToken)
    {
        var usuario = await _dbContext.Usuarios.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        var normalizedRequest = new SavePermisoUsuarioRequest
        {
            CuentaId = cuentaId,
            TitularId = request.TitularId,
            PaisId = request.PaisId,
            PuedeVerCuentas = request.PuedeVerCuentas,
            PuedeAgregarLineas = request.PuedeAgregarLineas,
            PuedeEditarLineas = request.PuedeEditarLineas,
            PuedeEliminarLineas = request.PuedeEliminarLineas,
            PuedeImportar = request.PuedeImportar,
            PuedeVerDashboard = request.PuedeVerDashboard,
            PuedeRevisarLineas = request.PuedeRevisarLineas,
            PuedeAprobarImportaciones = request.PuedeAprobarImportaciones,
            PuedeConciliar = request.PuedeConciliar,
            PuedeCerrarConciliacion = request.PuedeCerrarConciliacion,
            ColumnasVisibles = request.ColumnasVisibles,
            ColumnasEditables = request.ColumnasEditables
        };

        var validation = await ValidatePermisosAsync([normalizedRequest], cancellationToken);
        if (!validation.Ok)
        {
            return BadRequest(new { error = validation.Error });
        }

        var before = await LoadPermisosAuditSnapshotAsync(id, cancellationToken);

        var existing = await _dbContext.PermisosUsuario
            .Where(x => x.UsuarioId == id && x.CuentaId == cuentaId)
            .ToListAsync(cancellationToken);
        _dbContext.PermisosUsuario.RemoveRange(existing);

        // S-2: la fila de preferencias NO se borra. Contiene la PREFERENCIA del
        // usuario (ColumnasVisibles y OrdenColumnas), que el admin no escribe.
        // Solo se actualizan las columnas que pertenecen al admin.
        await AddPermisoAsync(id, normalizedRequest);
        await AplicaColumnasAdminAsync(id, [normalizedRequest], limpiarAlcancesNoGestionados: false, cancellationToken);
        var revokedRefreshTokens = await RotateAndRevokeSessionsAsync(usuario, DateTime.UtcNow, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);

        var after = await LoadPermisosAuditSnapshotAsync(id, cancellationToken);
        await _auditService.LogAsync(
            GetCurrentUserId(),
            AuditActions.CambioPermisos,
            "USUARIOS",
            id,
            HttpContext,
            JsonSerializer.Serialize(new { before, after, cuenta_id = cuentaId, refresh_tokens_revocados = revokedRefreshTokens }),
            cancellationToken);

        return Ok(new { message = "Permiso de cuenta actualizado" });
    }

    [HttpGet("{id:guid}/emails")]
    public async Task<IActionResult> ObtenerEmails(Guid id, CancellationToken cancellationToken)
    {
        if (!await UsuarioExisteAsync(id, includeDeleted: true, cancellationToken))
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        return Ok(await LoadEmailsAsync(id, cancellationToken));
    }

    [HttpPost("{id:guid}/emails")]
    public async Task<IActionResult> CrearEmail(Guid id, [FromBody] SaveUsuarioEmailRequest request, CancellationToken cancellationToken)
    {
        var usuario = await _dbContext.Usuarios.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        if (string.IsNullOrWhiteSpace(request.Email))
        {
            return BadRequest(new { error = "Email obligatorio" });
        }

        // V-02.08: sin validacion de formato, un email malformado almacenado
        // rompia cada evaluacion de alertas (FormatException de MimeKit).
        var normalizedEmail = NormalizeEmail(request.Email);
        if (!TryValidateEmail(normalizedEmail, out var emailError))
        {
            return BadRequest(new { error = emailError });
        }

        var exists = await _dbContext.UsuarioEmails.AnyAsync(
            x => x.UsuarioId == id && x.Email.ToLower() == normalizedEmail,
            cancellationToken);
        if (exists)
        {
            return Conflict(new { error = "Ese email ya existe para el usuario" });
        }

        var before = await LoadEmailsAsync(id, cancellationToken);
        if (request.EsPrincipal)
        {
            var currentPrimary = await _dbContext.UsuarioEmails.Where(x => x.UsuarioId == id && x.EsPrincipal).ToListAsync(cancellationToken);
            foreach (var item in currentPrimary)
            {
                item.EsPrincipal = false;
            }
        }

        var shouldBePrimary = request.EsPrincipal || !await _dbContext.UsuarioEmails.AnyAsync(x => x.UsuarioId == id, cancellationToken);
        var email = new UsuarioEmail
        {
            Id = Guid.NewGuid(),
            UsuarioId = id,
            Email = normalizedEmail,
            EsPrincipal = shouldBePrimary
        };

        _dbContext.UsuarioEmails.Add(email);
        var revokedRefreshTokens = await RotateAndRevokeSessionsAsync(usuario, DateTime.UtcNow, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);

        var after = await LoadEmailsAsync(id, cancellationToken);
        await _auditService.LogAsync(
            GetCurrentUserId(),
            AuditActions.UpdateUsuario,
            "USUARIOS",
            id,
            HttpContext,
            JsonSerializer.Serialize(new { before, after, refresh_tokens_revocados = revokedRefreshTokens }),
            cancellationToken);

        return CreatedAtAction(nameof(ObtenerEmails), new { id }, new UsuarioEmailResponse
        {
            Id = email.Id,
            Email = email.Email,
            EsPrincipal = email.EsPrincipal
        });
    }

    [HttpDelete("{id:guid}/emails/{emailId:guid}")]
    public async Task<IActionResult> EliminarEmail(Guid id, Guid emailId, CancellationToken cancellationToken)
    {
        var usuario = await _dbContext.Usuarios.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        var email = await _dbContext.UsuarioEmails.FirstOrDefaultAsync(x => x.Id == emailId && x.UsuarioId == id, cancellationToken);
        if (email is null)
        {
            return NotFound(new { error = "Email no encontrado" });
        }

        var before = await LoadEmailsAsync(id, cancellationToken);
        var wasPrimary = email.EsPrincipal;
        _dbContext.UsuarioEmails.Remove(email);
        var revokedRefreshTokens = await RotateAndRevokeSessionsAsync(usuario, DateTime.UtcNow, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);

        if (wasPrimary)
        {
            await PromoteFirstEmailAsync(id, cancellationToken);
        }

        var after = await LoadEmailsAsync(id, cancellationToken);
        await _auditService.LogAsync(
            GetCurrentUserId(),
            AuditActions.UpdateUsuario,
            "USUARIOS",
            id,
            HttpContext,
            JsonSerializer.Serialize(new { before, after, refresh_tokens_revocados = revokedRefreshTokens }),
            cancellationToken);

        return Ok(new { message = "Email eliminado" });
    }

    [HttpPost]
    public async Task<IActionResult> Crear([FromBody] CreateUsuarioRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password) || string.IsNullOrWhiteSpace(request.NombreCompleto))
        {
            return BadRequest(new { error = "Email, nombre y password son obligatorios" });
        }

        if (!SecurityPolicy.TryValidatePassword(request.Password, out var passwordError, request.Email, request.NombreCompleto))
        {
            return BadRequest(new { error = passwordError });
        }

        var normalizedEmail = NormalizeEmail(request.Email);
        // V-02.08: validar formato tambien en alta y edicion de usuario (ver CrearEmail).
        if (!TryValidateEmail(normalizedEmail, out var emailError))
        {
            return BadRequest(new { error = emailError });
        }

        var exists = await _dbContext.Usuarios.IgnoreQueryFilters().AnyAsync(u => u.Email.ToLower() == normalizedEmail, cancellationToken);
        if (exists)
        {
            return Conflict(new { error = "Ya existe un usuario con ese email" });
        }

        var validation = await ValidatePermisosAsync(request.Permisos, cancellationToken);
        if (!validation.Ok)
        {
            return BadRequest(new { error = validation.Error });
        }

        var roleValidation = ValidateRolePermissions(request.Rol, request.Permisos);
        if (!roleValidation.Ok)
        {
            return BadRequest(new { error = roleValidation.Error });
        }

        // V-02.08: mismo chequeo de redundancia que PUT /usuarios/{id}/permisos.
        // El alta real de usuario pasa los permisos por este endpoint, no por
        // aquel, asi que sin esto la deteccion nunca se ejecutaba en el flujo
        // de UsuarioModal.save.
        var redundanciasCrear = DetectPermisosRedundantes(request.Permisos);
        if (redundanciasCrear.Count > 0)
        {
            return Conflict(new
            {
                error = "Hay permisos redundantes. Quita los más restrictivos o amplía los más generales antes de guardar.",
                redundantes = redundanciasCrear
            });
        }

        var usuario = new Usuario
        {
            Id = Guid.NewGuid(),
            Email = normalizedEmail,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.Password, workFactor: 12),
            NombreCompleto = request.NombreCompleto.Trim(),
            Rol = request.Rol,
            Activo = request.Activo,
            PrimerLogin = request.PrimerLogin,
            PuedeUsarIa = request.PuedeUsarIa,
            FechaCreacion = DateTime.UtcNow,
            SecurityStamp = UserSessionState.CreateSecurityStamp(),
            PasswordChangedAt = DateTime.UtcNow
        };

        _dbContext.Usuarios.Add(usuario);

        var normalizedEmails = NormalizeEmails(request.Emails);
        var invalidEmail = FindInvalidEmail(normalizedEmails);
        if (invalidEmail is not null)
        {
            return BadRequest(new { error = $"Email de alerta invalido: {invalidEmail}" });
        }

        await UpsertEmailsAsync(usuario.Id, normalizedEmails, cancellationToken);
        await UpsertPermisosAsync(usuario.Id, request.Permisos, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);

        await _auditService.LogAsync(GetCurrentUserId(), AuditActions.CreateUsuario, "USUARIOS", usuario.Id, HttpContext,
            JsonSerializer.Serialize(new
            {
                nuevo = new
                {
                    usuario.Email,
                    usuario.NombreCompleto,
                    rol = usuario.Rol.ToString(),
                    usuario.Activo,
                    usuario.PrimerLogin,
                    usuario.PuedeUsarIa,
                    emails = normalizedEmails,
                    permisos = request.Permisos
                }
            }), cancellationToken);

        if (request.Permisos.Count > 0)
        {
            await _auditService.LogAsync(
                GetCurrentUserId(),
                AuditActions.CambioPermisos,
                "USUARIOS",
                usuario.Id,
                HttpContext,
                JsonSerializer.Serialize(new { before = Array.Empty<object>(), after = request.Permisos }),
                cancellationToken);
        }

        return CreatedAtAction(nameof(Obtener), new { id = usuario.Id }, new { id = usuario.Id });
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Actualizar(Guid id, [FromBody] UpdateUsuarioRequest request, CancellationToken cancellationToken)
    {
        var usuario = await _dbContext.Usuarios.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.NombreCompleto))
        {
            return BadRequest(new { error = "Email y nombre son obligatorios" });
        }

        // S-5: el PUT es ESTRICTO, exige el CUERPO COMPLETO. Antes, un cuerpo
        // parcial aplicaba los valores por defecto del DTO (rol EMPLEADO,
        // activo false, sin primer login, sin IA, sin emails y sin permisos) y
        // degradaba al usuario sin avisar. Se responde 400 indicando los
        // campos que faltan, que es mas util que el 400 generico de
        // deserializacion.
        var camposFaltantes = CamposFaltantesActualizacion(request);
        if (camposFaltantes.Count > 0)
        {
            return BadRequest(new { error = $"Faltan campos obligatorios en la actualizacion del usuario: {string.Join(", ", camposFaltantes)}." });
        }

        // A partir de aqui todos los campos vienen: se aplican tal cual.
        var rol = request.Rol!.Value;
        var activo = request.Activo!.Value;
        var primerLogin = request.PrimerLogin!.Value;
        var puedeUsarIa = request.PuedeUsarIa!.Value;
        var emails = request.Emails!;
        var permisos = request.Permisos!;

        var validation = await ValidatePermisosAsync(permisos, cancellationToken);
        if (!validation.Ok)
        {
            return BadRequest(new { error = validation.Error });
        }

        var roleValidation = ValidateRolePermissions(rol, permisos);
        if (!roleValidation.Ok)
        {
            return BadRequest(new { error = roleValidation.Error });
        }

        // V-02.08: mismo chequeo de redundancia que PUT /usuarios/{id}/permisos.
        // La edicion real de usuario pasa los permisos por este endpoint, no por
        // aquel, asi que sin esto la deteccion nunca se ejecutaba en el flujo
        // de UsuarioModal.save.
        var redundanciasActualizar = DetectPermisosRedundantes(permisos);
        if (redundanciasActualizar.Count > 0)
        {
            return Conflict(new
            {
                error = "Hay permisos redundantes. Quita los más restrictivos o amplía los más generales antes de guardar.",
                redundantes = redundanciasActualizar
            });
        }

        var normalizedEmail = NormalizeEmail(request.Email);
        // V-02.08: validar formato tambien en edicion de usuario (ver CrearEmail).
        if (!TryValidateEmail(normalizedEmail, out var emailError))
        {
            return BadRequest(new { error = emailError });
        }

        var emailAlreadyExists = await _dbContext.Usuarios
            .IgnoreQueryFilters()
            .AnyAsync(u => u.Id != id && u.Email.ToLower() == normalizedEmail, cancellationToken);
        if (emailAlreadyExists)
        {
            return Conflict(new { error = "Ya existe un usuario con ese email" });
        }

        var actorId = GetCurrentUserId();
        var removesAdminAccess = usuario.Rol == RolUsuario.ADMIN &&
            (!activo || rol != RolUsuario.ADMIN);
        if (removesAdminAccess && !await HasAnotherActiveAdminAsync(usuario.Id, cancellationToken))
        {
            return BadRequest(new { error = "Debe quedar al menos un administrador activo." });
        }

        if (actorId == id && (!activo || rol != RolUsuario.ADMIN))
        {
            return BadRequest(new { error = "No puedes quitarte tu propio acceso de administrador." });
        }

        var before = new
        {
            usuario.Email,
            usuario.NombreCompleto,
            rol = usuario.Rol.ToString(),
            usuario.Activo,
            usuario.PrimerLogin,
            usuario.PuedeUsarIa,
            emails = await _dbContext.UsuarioEmails.Where(x => x.UsuarioId == id).OrderBy(x => x.Email).Select(x => x.Email).ToListAsync(cancellationToken),
            permisos = await LoadPermisosAuditSnapshotAsync(id, cancellationToken)
        };

        var shouldRevokeForDeactivation = usuario.Activo && !activo;

        usuario.Email = normalizedEmail;
        usuario.NombreCompleto = request.NombreCompleto.Trim();
        usuario.Rol = rol;
        usuario.Activo = activo;
        usuario.PrimerLogin = primerLogin;
        usuario.PuedeUsarIa = puedeUsarIa;

        var passwordChanged = false;
        var revokedRefreshTokens = 0;
        if (!string.IsNullOrWhiteSpace(request.PasswordNueva))
        {
            if (!SecurityPolicy.TryValidatePassword(request.PasswordNueva, out var resetPasswordError, usuario.Email, usuario.NombreCompleto))
            {
                return BadRequest(new { error = resetPasswordError });
            }
            var now = DateTime.UtcNow;
            usuario.PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.PasswordNueva, workFactor: 12);
            UserSessionState.RotateAfterPasswordChange(usuario, now);
            revokedRefreshTokens = await RevokeActiveRefreshTokensAsync(usuario.Id, now, cancellationToken);
            passwordChanged = true;
        }
        else if (shouldRevokeForDeactivation)
        {
            var now = DateTime.UtcNow;
            UserSessionState.RotateSecurityStamp(usuario);
            revokedRefreshTokens = await RevokeActiveRefreshTokensAsync(usuario.Id, now, cancellationToken);
        }
        else
        {
            revokedRefreshTokens = await RotateAndRevokeSessionsAsync(usuario, DateTime.UtcNow, cancellationToken);
        }

        var normalizedEmails = NormalizeEmails(emails);
        // V-02.08: validacion antes de persistir; si falla, nada se ha guardado
        // todavia (SaveChanges viene despues).
        var invalidEmail = FindInvalidEmail(normalizedEmails);
        if (invalidEmail is not null)
        {
            return BadRequest(new { error = $"Email de alerta invalido: {invalidEmail}" });
        }

        await UpsertEmailsAsync(usuario.Id, normalizedEmails, cancellationToken);
        await UpsertPermisosAsync(usuario.Id, permisos, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);

        var after = new
        {
            usuario.Email,
            usuario.NombreCompleto,
            rol = usuario.Rol.ToString(),
            usuario.Activo,
            usuario.PrimerLogin,
            usuario.PuedeUsarIa,
            emails = normalizedEmails,
            permisos = permisos
        };

        await _auditService.LogAsync(GetCurrentUserId(), AuditActions.UpdateUsuario, "USUARIOS", usuario.Id, HttpContext,
            JsonSerializer.Serialize(new { before, after, refresh_tokens_revocados = revokedRefreshTokens }), cancellationToken);

        if (passwordChanged)
        {
            await _auditService.LogAsync(
                GetCurrentUserId(),
                AuditActions.LoginAccessReset,
                "USUARIOS",
                usuario.Id,
                HttpContext,
                JsonSerializer.Serialize(new { password_reset = true, refresh_tokens_revocados = revokedRefreshTokens }),
                cancellationToken);
        }

        if (JsonSerializer.Serialize(before.permisos) != JsonSerializer.Serialize(after.permisos))
        {
            await _auditService.LogAsync(
                GetCurrentUserId(),
                AuditActions.CambioPermisos,
                "USUARIOS",
                usuario.Id,
                HttpContext,
                JsonSerializer.Serialize(new
                {
                    before = before.permisos,
                    after = after.permisos,
                    refresh_tokens_revocados = revokedRefreshTokens
                }),
                cancellationToken);
        }

        return Ok(new { message = "Usuario actualizado" });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Eliminar(Guid id, CancellationToken cancellationToken)
    {
        var usuario = await _dbContext.Usuarios.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        var actorId = GetCurrentUserId();
        if (actorId == id)
        {
            return BadRequest(new { error = "No puedes eliminar tu propio usuario" });
        }

        if (usuario.Rol == RolUsuario.ADMIN && !await HasAnotherActiveAdminAsync(usuario.Id, cancellationToken))
        {
            return BadRequest(new { error = "Debe quedar al menos un administrador activo." });
        }

        var before = new
        {
            usuario.Activo,
            usuario.DeletedAt,
            usuario.DeletedById
        };

        var deletedAt = DateTime.UtcNow;
        usuario.Activo = false;
        usuario.DeletedAt = deletedAt;
        usuario.DeletedById = actorId;
        UserSessionState.RotateSecurityStamp(usuario);
        var revokedRefreshTokens = await RevokeActiveRefreshTokensAsync(usuario.Id, deletedAt, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);

        var after = new
        {
            usuario.Activo,
            usuario.DeletedAt,
            usuario.DeletedById
        };

        await _auditService.LogAsync(actorId, AuditActions.DeleteUsuario, "USUARIOS", usuario.Id, HttpContext,
            JsonSerializer.Serialize(new { before, after, refresh_tokens_revocados = revokedRefreshTokens }), cancellationToken);

        return Ok(new { message = "Usuario eliminado" });
    }

    [HttpPost("{id:guid}/restaurar")]
    public async Task<IActionResult> Restaurar(Guid id, CancellationToken cancellationToken)
    {
        var usuario = await _dbContext.Usuarios.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        var before = new
        {
            usuario.Activo,
            usuario.DeletedAt,
            usuario.DeletedById
        };

        usuario.DeletedAt = null;
        usuario.DeletedById = null;
        usuario.Activo = true;
        var revokedRefreshTokens = await RotateAndRevokeSessionsAsync(usuario, DateTime.UtcNow, cancellationToken);

        await _dbContext.SaveChangesAsync(cancellationToken);

        var after = new
        {
            usuario.Activo,
            usuario.DeletedAt,
            usuario.DeletedById
        };

        await _auditService.LogAsync(GetCurrentUserId(), AuditActions.RestoreUsuario, "USUARIOS", usuario.Id, HttpContext,
            JsonSerializer.Serialize(new { before, after, refresh_tokens_revocados = revokedRefreshTokens }), cancellationToken);

        return Ok(new { message = "Usuario restaurado" });
    }

    // A-2: el bloqueo por intentos fallidos solo impide logins nuevos; las
    // sesiones abiertas siguen vivas. El admin necesita poder liberarlo cuando
    // el bloqueo se ha quedado pegado (contrasena cambiada por otra via, error
    // de tecleo en bloque, etc.).
    [HttpPost("{id:guid}/desbloquear")]
    public async Task<IActionResult> Desbloquear(Guid id, CancellationToken cancellationToken)
    {
        var usuario = await _dbContext.Usuarios.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        if (!usuario.LockedUntil.HasValue)
        {
            return BadRequest(new { error = "El usuario no esta bloqueado" });
        }

        var before = new
        {
            usuario.FailedLoginAttempts,
            usuario.LockedUntil
        };

        usuario.FailedLoginAttempts = 0;
        usuario.LockedUntil = null;
        await _dbContext.SaveChangesAsync(cancellationToken);

        await _auditService.LogAsync(GetCurrentUserId(), AuditActions.AccountUnlocked, "USUARIOS", usuario.Id, HttpContext,
            JsonSerializer.Serialize(new { before, after = new { failed_login_attempts = 0, locked_until = (DateTime?)null } }), cancellationToken);

        return Ok(new { message = "Usuario desbloqueado" });
    }

    [HttpPost("{id:guid}/mfa/revocar")]
    public async Task<IActionResult> RevocarMfa(Guid id, CancellationToken cancellationToken)
    {
        var usuario = await _dbContext.Usuarios.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (usuario is null)
        {
            return NotFound(new { error = "Usuario no encontrado" });
        }

        var before = new
        {
            usuario.MfaEnabled,
            has_mfa_secret = !string.IsNullOrWhiteSpace(usuario.MfaSecret),
            usuario.MfaEnabledAt,
            usuario.MfaLastAcceptedStep
        };

        var revokedAt = DateTime.UtcNow;
        usuario.MfaEnabled = false;
        usuario.MfaSecret = null;
        usuario.MfaEnabledAt = null;
        usuario.MfaLastAcceptedStep = null;
        var revokedRefreshTokens = await RotateAndRevokeSessionsAsync(usuario, revokedAt, cancellationToken);
        var trustedDevices = await _dbContext.MfaTrustedDevices
            .Where(x => x.UsuarioId == usuario.Id && x.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var trustedDevice in trustedDevices)
        {
            trustedDevice.RevokedAt = revokedAt;
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        var after = new
        {
            usuario.MfaEnabled,
            has_mfa_secret = !string.IsNullOrWhiteSpace(usuario.MfaSecret),
            usuario.MfaEnabledAt,
            usuario.MfaLastAcceptedStep
        };

        await _auditService.LogAsync(
            GetCurrentUserId(),
            AuditActions.MfaRevoked,
            "USUARIOS",
            usuario.Id,
            HttpContext,
            JsonSerializer.Serialize(new { before, after, refresh_tokens_revocados = revokedRefreshTokens, dispositivos_mfa_revocados = trustedDevices.Count }),
            cancellationToken);

        return Ok(new { message = "Authenticator revocado. El usuario tendra que configurarlo de nuevo en el proximo acceso." });
    }

    // S-5: campos que el PUT de usuario exige. Si falta alguno se responde 400
    // con la lista de campos que faltan (util para el cliente) en vez de un
    // 400 generico de deserializacion.
    private static List<string> CamposFaltantesActualizacion(UpdateUsuarioRequest request)
    {
        var faltan = new List<string>();
        if (request.Rol is null) faltan.Add("rol");
        if (request.Activo is null) faltan.Add("activo");
        if (request.PrimerLogin is null) faltan.Add("primer_login");
        if (request.PuedeUsarIa is null) faltan.Add("puede_usar_ia");
        if (request.Emails is null) faltan.Add("emails");
        if (request.Permisos is null) faltan.Add("permisos");
        return faltan;
    }

    private async Task<(bool Ok, string? Error)> ValidatePermisosAsync(IReadOnlyList<SavePermisoUsuarioRequest> permisos, CancellationToken cancellationToken)
    {
        foreach (var permiso in permisos)
        {
            // V-02.08: si llega cuenta, titular o pais son obligatorios. Una fila
            // "cuenta sin contexto" no se puede autorizar porque deja el alcance
            // sin dimensiones mas amplias y rompe la jerarquia Pais > Titular > Cuenta.
            if (permiso.CuentaId.HasValue && !permiso.TitularId.HasValue && !permiso.PaisId.HasValue)
            {
                return (false, "Una fila con cuenta debe indicar tambien el titular y/o el pais");
            }

            if (permiso.CuentaId.HasValue)
            {
                var cuenta = await _dbContext.Cuentas
                    .Where(c => c.Id == permiso.CuentaId.Value)
                    .Select(c => new { c.Id, c.TitularId, c.PaisId })
                    .FirstOrDefaultAsync(cancellationToken);
                if (cuenta is null)
                {
                    return (false, $"Cuenta inválida: {permiso.CuentaId}");
                }

                // V-02.08: titular y pais se validan de forma independiente.
                // Antes solo se comprobaban al estar ambos presentes.
                if (permiso.TitularId.HasValue && cuenta.TitularId != permiso.TitularId.Value)
                {
                    return (false, "La cuenta indicada no pertenece al titular seleccionado");
                }

                if (permiso.PaisId.HasValue && cuenta.PaisId != permiso.PaisId.Value)
                {
                    return (false, "La cuenta indicada no pertenece al país seleccionado");
                }
            }

            if (permiso.TitularId.HasValue)
            {
                var exists = await _dbContext.Titulares.AnyAsync(t => t.Id == permiso.TitularId.Value, cancellationToken);
                if (!exists)
                {
                    return (false, $"Titular inválido: {permiso.TitularId}");
                }
            }

            if (permiso.PaisId.HasValue)
            {
                var exists = await _dbContext.Paises.AnyAsync(p => p.Id == permiso.PaisId.Value && p.Activo, cancellationToken);
                if (!exists)
                {
                    return (false, $"País inválido: {permiso.PaisId}");
                }
            }
        }

        return (true, null);
    }

    private static (bool Ok, string? Error) ValidateRolePermissions(RolUsuario rol, IReadOnlyList<SavePermisoUsuarioRequest> permisos)
    {
        if (rol != RolUsuario.GERENTE)
        {
            return (true, null);
        }

        return permisos.Any(GrantsAccountDataAccess)
            ? (true, null)
            : (false, "Un gerente necesita al menos un permiso de datos: global, por país, titular o cuenta.");
    }

    // V-02.08: lista de pares (redundante, cubierta_por) para que el admin decida.
    // Politica: dos filas son redundantes si tienen los mismos flags y el scope
    // de una cubre al de la otra (cada dimension: null O igual). Se reportan en
    // orden de entrada para que el dialog del frontend pueda destacar las filas
    // a retirar.
    private static IReadOnlyList<object> DetectPermisosRedundantes(IReadOnlyList<SavePermisoUsuarioRequest> permisos)
    {
        var redundantes = new List<object>();
        for (var i = 0; i < permisos.Count; i++)
        {
            for (var j = i + 1; j < permisos.Count; j++)
            {
                var outer = permisos[i];
                var inner = permisos[j];
                if (!PermisosFlagsCoinciden(outer, inner))
                {
                    continue;
                }
                // V-02.08: probar ambas direcciones. Si la fila restrictiva va
                // primera (i) y la mas amplia despues (j), outer no cubre a inner
                // pero inner si cubre a outer, y el par tambien es redundante.
                if (ScopeCubiertoPor(outer, inner))
                {
                    redundantes.Add(new
                    {
                        scope = ScopeDto(inner),
                        cubierta_por = ScopeDto(outer)
                    });
                }
                else if (ScopeCubiertoPor(inner, outer))
                {
                    redundantes.Add(new
                    {
                        scope = ScopeDto(outer),
                        cubierta_por = ScopeDto(inner)
                    });
                }
            }
        }
        return redundantes;
    }

    private static bool PermisosFlagsCoinciden(SavePermisoUsuarioRequest a, SavePermisoUsuarioRequest b) =>
        a.PuedeVerCuentas == b.PuedeVerCuentas &&
        a.PuedeAgregarLineas == b.PuedeAgregarLineas &&
        a.PuedeEditarLineas == b.PuedeEditarLineas &&
        a.PuedeEliminarLineas == b.PuedeEliminarLineas &&
        a.PuedeImportar == b.PuedeImportar &&
        a.PuedeRevisarLineas == b.PuedeRevisarLineas &&
        a.PuedeAprobarImportaciones == b.PuedeAprobarImportaciones &&
        a.PuedeConciliar == b.PuedeConciliar &&
        a.PuedeCerrarConciliacion == b.PuedeCerrarConciliacion;

    private static bool ScopeCubiertoPor(SavePermisoUsuarioRequest outer, SavePermisoUsuarioRequest inner) =>
        (outer.PaisId == null || outer.PaisId == inner.PaisId) &&
        (outer.TitularId == null || outer.TitularId == inner.TitularId) &&
        (outer.CuentaId == null || outer.CuentaId == inner.CuentaId);

    private static object ScopeDto(SavePermisoUsuarioRequest permiso) => new
    {
        pais_id = permiso.PaisId,
        titular_id = permiso.TitularId,
        cuenta_id = permiso.CuentaId,
    };

    private static bool GrantsAccountDataAccess(SavePermisoUsuarioRequest permiso) =>
        permiso.PuedeVerCuentas ||
        permiso.PuedeAgregarLineas ||
        permiso.PuedeEditarLineas ||
        permiso.PuedeEliminarLineas ||
        permiso.PuedeImportar ||
        permiso.PuedeRevisarLineas ||
        permiso.PuedeAprobarImportaciones ||
        permiso.PuedeConciliar ||
        permiso.PuedeCerrarConciliacion;

    private async Task<bool> UsuarioExisteAsync(Guid id, bool includeDeleted, CancellationToken cancellationToken)
    {
        var query = includeDeleted ? _dbContext.Usuarios.IgnoreQueryFilters() : _dbContext.Usuarios;
        return await query.AnyAsync(u => u.Id == id, cancellationToken);
    }

    private async Task<List<UsuarioEmailResponse>> LoadEmailsAsync(Guid usuarioId, CancellationToken cancellationToken)
    {
        return await _dbContext.UsuarioEmails
            .Where(x => x.UsuarioId == usuarioId)
            .OrderByDescending(x => x.EsPrincipal)
            .ThenBy(x => x.Email)
            .Select(x => new UsuarioEmailResponse
            {
                Id = x.Id,
                Email = x.Email,
                EsPrincipal = x.EsPrincipal
            })
            .ToListAsync(cancellationToken);
    }

    private async Task PromoteFirstEmailAsync(Guid usuarioId, CancellationToken cancellationToken)
    {
        var nextPrimary = await _dbContext.UsuarioEmails
            .Where(x => x.UsuarioId == usuarioId)
            .OrderBy(x => x.Email)
            .FirstOrDefaultAsync(cancellationToken);

        if (nextPrimary is null)
        {
            return;
        }

        nextPrimary.EsPrincipal = true;
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<int> RevokeActiveRefreshTokensAsync(Guid usuarioId, DateTime revokedAt, CancellationToken cancellationToken)
    {
        var activeRefreshTokens = await _dbContext.RefreshTokens
            .Where(rt => rt.UsuarioId == usuarioId && rt.RevocadoEn == null && rt.ExpiraEn > revokedAt)
            .ToListAsync(cancellationToken);

        foreach (var refreshToken in activeRefreshTokens)
        {
            refreshToken.RevocadoEn = revokedAt;
        }

        return activeRefreshTokens.Count;
    }

    private async Task<int> RotateAndRevokeSessionsAsync(Usuario usuario, DateTime revokedAt, CancellationToken cancellationToken)
    {
        UserSessionState.RotateSecurityStamp(usuario);
        return await RevokeActiveRefreshTokensAsync(usuario.Id, revokedAt, cancellationToken);
    }

    private async Task<List<PermisoUsuarioResponse>> LoadPermisosAsync(Guid usuarioId, CancellationToken cancellationToken)
    {
        var permisos = await _dbContext.PermisosUsuario
            .Where(x => x.UsuarioId == usuarioId)
            .OrderBy(x => x.PaisId)
            .ThenBy(x => x.TitularId)
            .ThenBy(x => x.CuentaId)
            .ToListAsync(cancellationToken);
        var preferencias = await _dbContext.PreferenciasUsuarioCuenta
            .Where(x => x.UsuarioId == usuarioId)
            .ToListAsync(cancellationToken);

        return permisos.Select(permiso =>
        {
            var preferencia = preferencias.FirstOrDefault(pref => SameScope(pref, permiso));
            return MapPermiso(permiso, preferencia);
        }).ToList();
    }

    private async Task<List<object>> LoadPermisosAuditSnapshotAsync(Guid usuarioId, CancellationToken cancellationToken)
    {
        var permisos = await _dbContext.PermisosUsuario
            .Where(x => x.UsuarioId == usuarioId)
            .OrderBy(x => x.PaisId)
            .ThenBy(x => x.TitularId)
            .ThenBy(x => x.CuentaId)
            .ToListAsync(cancellationToken);
        var preferencias = await _dbContext.PreferenciasUsuarioCuenta
            .Where(x => x.UsuarioId == usuarioId)
            .ToListAsync(cancellationToken);

        var snapshot = permisos.Select(permiso =>
        {
            var preferencia = preferencias.FirstOrDefault(pref => SameScope(pref, permiso));
            return new
            {
                permiso.CuentaId,
                permiso.TitularId,
                permiso.PaisId,
                permiso.PuedeVerCuentas,
                permiso.PuedeAgregarLineas,
                permiso.PuedeEditarLineas,
                permiso.PuedeEliminarLineas,
                permiso.PuedeImportar,
                permiso.PuedeVerDashboard,
                permiso.PuedeRevisarLineas,
                permiso.PuedeAprobarImportaciones,
                permiso.PuedeConciliar,
                permiso.PuedeCerrarConciliacion,
                // S-2: la regla de columnas del admin. La preferencia del
                // usuario no entra en la instantanea de permisos.
                ColumnasVisibles = preferencia?.ColumnasVisiblesAdmin,
                ColumnasEditables = preferencia?.ColumnasEditables
            };
        });

        return snapshot.Cast<object>().ToList();
    }

    private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    // V-02.08: los emails de usuario alimentan las alertas (EmailService con
    // MimeKit). Un email malformado almacenado rompia cada evaluacion de alertas
    // y devolvia 500 tras insertar el extracto. Reutiliza el validador estricto
    // que ya existia para smtp_from.
    private static bool TryValidateEmail(string normalizedEmail, out string error)
    {
        try
        {
            EmailService.ValidateEmailAddressPublic(normalizedEmail, "Email");
            error = string.Empty;
            return true;
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string? FindInvalidEmail(IReadOnlyList<string> normalizedEmails)
    {
        foreach (var email in normalizedEmails)
        {
            if (!TryValidateEmail(email, out _))
            {
                return email;
            }
        }

        return null;
    }

    private static List<string> NormalizeEmails(IReadOnlyList<string> emails)
    {
        return emails
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task UpsertEmailsAsync(Guid usuarioId, IReadOnlyList<string> normalizedEmails, CancellationToken cancellationToken)
    {
        var existing = await _dbContext.UsuarioEmails.Where(x => x.UsuarioId == usuarioId).ToListAsync(cancellationToken);
        _dbContext.UsuarioEmails.RemoveRange(existing);

        for (var i = 0; i < normalizedEmails.Count; i++)
        {
            _dbContext.UsuarioEmails.Add(new UsuarioEmail
            {
                Id = Guid.NewGuid(),
                UsuarioId = usuarioId,
                Email = normalizedEmails[i],
                EsPrincipal = i == 0
            });
        }
    }

    private async Task UpsertPermisosAsync(Guid usuarioId, IReadOnlyList<SavePermisoUsuarioRequest> permisos, CancellationToken cancellationToken)
    {
        var existing = await _dbContext.PermisosUsuario.Where(x => x.UsuarioId == usuarioId).ToListAsync(cancellationToken);
        _dbContext.PermisosUsuario.RemoveRange(existing);

        foreach (var item in permisos)
        {
            await AddPermisoAsync(usuarioId, item);
        }

        // S-2: la matriz del admin fija la REGLA de columnas. Se aplica sobre la
        // fila de preferencia existente (creandola si hace falta) SIN tocar la
        // PREFERENCIA del usuario ni su orden de columnas, que viven en la misma
        // fila pero los escribe el usuario.
        await AplicaColumnasAdminAsync(usuarioId, permisos, limpiarAlcancesNoGestionados: true, cancellationToken);
    }

    // S-2: la REGLA de columnas del administrador (ColumnasVisiblesAdmin y
    // ColumnasEditables) y la PREFERENCIA del usuario (ColumnasVisibles y
    // OrdenColumnas) comparten fila en PREFERENCIAS_USUARIO_CUENTA, pero no se
    // pisan: solo el admin escribe las dos primeras y solo el usuario las
    // otras dos. Antes el guardado de permisos del admin hacia RemoveRange de
    // la fila entera, lo que borraba la preferencia y el orden del usuario.
    private async Task AplicaColumnasAdminAsync(
        Guid usuarioId,
        IReadOnlyList<SavePermisoUsuarioRequest> permisos,
        bool limpiarAlcancesNoGestionados,
        CancellationToken cancellationToken)
    {
        var preferencias = await _dbContext.PreferenciasUsuarioCuenta
            .Where(x => x.UsuarioId == usuarioId)
            .ToListAsync(cancellationToken);

        var alcances = permisos
            .GroupBy(x => new { x.PaisId, x.TitularId, x.CuentaId })
            .Select(x => x.Last())
            .ToList();

        foreach (var item in alcances)
        {
            var preferencia = preferencias.FirstOrDefault(p =>
                p.PaisId == item.PaisId && p.TitularId == item.TitularId && p.CuentaId == item.CuentaId);

            if (preferencia is null)
            {
                if (item.ColumnasVisibles is null && item.ColumnasEditables is null)
                {
                    // Sin regla de columnas no hay nada que guardar: no se crea
                    // una fila vacia que luego confunda al usuario.
                    continue;
                }

                AddPreferencia(usuarioId, item.PaisId, item.TitularId, item.CuentaId, item.ColumnasVisibles, item.ColumnasEditables);
                continue;
            }

            preferencia.ColumnasVisiblesAdmin = SerializaColumnas(item.ColumnasVisibles);
            preferencia.ColumnasEditables = SerializaColumnas(item.ColumnasEditables);
            preferencia.UpdatedAt = DateTime.UtcNow;
        }

        if (!limpiarAlcancesNoGestionados)
        {
            return;
        }

        // El admin ya no gestiona ese alcance: se retira SU regla, pero la
        // preferencia del usuario se conserva.
        foreach (var preferencia in preferencias.Where(p => !alcances.Any(a =>
                     p.PaisId == a.PaisId && p.TitularId == a.TitularId && p.CuentaId == a.CuentaId)))
        {
            preferencia.ColumnasVisiblesAdmin = null;
            preferencia.ColumnasEditables = null;
            preferencia.UpdatedAt = DateTime.UtcNow;
        }
    }

    private static string? SerializaColumnas(IReadOnlyList<string>? columnas) =>
        columnas is null ? null : JsonSerializer.Serialize(columnas);

    private Task AddPermisoAsync(Guid usuarioId, SavePermisoUsuarioRequest item)
    {
        _dbContext.PermisosUsuario.Add(new PermisoUsuario
        {
            Id = Guid.NewGuid(),
            UsuarioId = usuarioId,
            CuentaId = item.CuentaId,
            TitularId = item.TitularId,
            PaisId = item.PaisId,
            PuedeVerCuentas = item.PuedeVerCuentas,
            PuedeAgregarLineas = item.PuedeAgregarLineas,
            PuedeEditarLineas = item.PuedeEditarLineas,
            PuedeEliminarLineas = item.PuedeEliminarLineas,
            PuedeImportar = item.PuedeImportar,
            PuedeVerDashboard = item.PuedeVerDashboard,
            PuedeRevisarLineas = item.PuedeRevisarLineas,
            PuedeAprobarImportaciones = item.PuedeAprobarImportaciones,
            PuedeConciliar = item.PuedeConciliar,
            PuedeCerrarConciliacion = item.PuedeCerrarConciliacion
        });

        return Task.CompletedTask;
    }

    // S-2: AddPreferencia escribe la REGLA del administrador
    // (ColumnasVisiblesAdmin) y las columnas editables. La PREFERENCIA del
    // usuario (ColumnasVisibles) y su orden (OrdenColumnas) NO se tocan: los
    // escribe el usuario en PUT /api/extractos/columnas-visibles.
    private void AddPreferencia(Guid usuarioId, Guid? paisId, Guid? titularId, Guid? cuentaId, IReadOnlyList<string>? columnasVisiblesAdmin, IReadOnlyList<string>? columnasEditables)
    {
        _dbContext.PreferenciasUsuarioCuenta.Add(new PreferenciaUsuarioCuenta
        {
            Id = Guid.NewGuid(),
            UsuarioId = usuarioId,
            PaisId = paisId,
            TitularId = titularId,
            CuentaId = cuentaId,
            ColumnasVisiblesAdmin = SerializaColumnas(columnasVisiblesAdmin),
            ColumnasEditables = SerializaColumnas(columnasEditables),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
    }

    private static bool SameScope(PreferenciaUsuarioCuenta preferencia, PermisoUsuario permiso)
    {
        return preferencia.PaisId == permiso.PaisId &&
               preferencia.TitularId == permiso.TitularId &&
               preferencia.CuentaId == permiso.CuentaId;
    }

    private static IReadOnlyList<string>? ParseJsonArray(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(rawJson);
        }
        catch
        {
            return null;
        }
    }

    private static PermisoUsuarioResponse MapPermiso(PermisoUsuario permiso, PreferenciaUsuarioCuenta? preferencia)
    {
        return new PermisoUsuarioResponse
        {
            Id = permiso.Id,
            UsuarioId = permiso.UsuarioId,
            CuentaId = permiso.CuentaId,
            TitularId = permiso.TitularId,
            PaisId = permiso.PaisId,
            PuedeVerCuentas = permiso.PuedeVerCuentas,
            PuedeAgregarLineas = permiso.PuedeAgregarLineas,
            PuedeEditarLineas = permiso.PuedeEditarLineas,
            PuedeEliminarLineas = permiso.PuedeEliminarLineas,
            PuedeImportar = permiso.PuedeImportar,
            PuedeVerDashboard = permiso.PuedeVerDashboard,
            PuedeRevisarLineas = permiso.PuedeRevisarLineas,
            PuedeAprobarImportaciones = permiso.PuedeAprobarImportaciones,
            PuedeConciliar = permiso.PuedeConciliar,
            PuedeCerrarConciliacion = permiso.PuedeCerrarConciliacion,
            // S-2: el DTO que edita el modal del admin lleva la REGLA del admin
            // (ColumnasVisiblesAdmin). El nombre del campo JSON no cambia.
            ColumnasVisibles = ParseJsonArray(preferencia?.ColumnasVisiblesAdmin),
            ColumnasEditables = ParseJsonArray(preferencia?.ColumnasEditables)
        };
    }

    private IQueryable<Usuario> ApplySorting(IQueryable<Usuario> query, string sortBy, bool desc)
    {
        return (sortBy.ToLowerInvariant(), desc) switch
        {
            ("email", true) => query.OrderByDescending(u => u.Email),
            ("email", false) => query.OrderBy(u => u.Email),
            ("nombre_completo", true) => query.OrderByDescending(u => u.NombreCompleto),
            ("nombre_completo", false) => query.OrderBy(u => u.NombreCompleto),
            ("rol", true) => query.OrderByDescending(u => u.Rol),
            ("rol", false) => query.OrderBy(u => u.Rol),
            ("puede_usar_ia", true) => query.OrderByDescending(u => u.PuedeUsarIa),
            ("puede_usar_ia", false) => query.OrderBy(u => u.PuedeUsarIa),
            ("fecha_ultima_login", true) => query.OrderByDescending(u => u.FechaUltimaLogin),
            ("fecha_ultima_login", false) => query.OrderBy(u => u.FechaUltimaLogin),
            ("fecha_creacion", true) => query.OrderByDescending(u => u.FechaCreacion),
            ("fecha_creacion", false) => query.OrderBy(u => u.FechaCreacion),
            // Seccion 9 del informe: con un sortBy desconocido el caso por
            // defecto caia siempre en ascendente, ignorando sortDir=desc.
            _ => desc
                ? query.OrderByDescending(u => u.FechaCreacion)
                : query.OrderBy(u => u.FechaCreacion)
        };
    }

    private Guid? GetCurrentUserId()
    {
        var raw = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return Guid.TryParse(raw, out var userId) ? userId : null;
    }

    private Task<bool> HasAnotherActiveAdminAsync(Guid excludedUserId, CancellationToken cancellationToken)
    {
        return _dbContext.Usuarios
            .IgnoreQueryFilters()
            .AnyAsync(u =>
                u.Id != excludedUserId &&
                u.Rol == RolUsuario.ADMIN &&
                u.Activo &&
                u.DeletedAt == null,
                cancellationToken);
    }
}
