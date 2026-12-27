using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace AtlasBalance.API.Services;

public interface IImportacionService
{
    Task<ImportacionContextoResponse> GetContextoAsync(Guid usuarioId, string rol, Guid? paisId, CancellationToken cancellationToken);
    Task<ImportacionValidarResponse> ValidarAsync(Guid usuarioId, string rol, ImportacionValidarRequest request, CancellationToken cancellationToken);
    Task<ImportacionConfirmarResponse> ConfirmarAsync(Guid usuarioId, string rol, ImportacionConfirmarRequest request, HttpContext httpContext, CancellationToken cancellationToken);
    Task<PaginatedResponse<ImportacionLoteResponse>> ListarLotesAsync(Guid usuarioId, string rol, Guid? cuentaId, int page, int pageSize, string sortBy, string sortDir, CancellationToken cancellationToken);
    Task<PaginatedResponse<ImportacionLoteResponse>> ListarLotesPendientesAsync(Guid usuarioId, string rol, Guid? paisId, int page, int pageSize, CancellationToken cancellationToken);
    Task<ImportacionLoteDetalleResponse> CrearLoteAsync(Guid usuarioId, string rol, ImportacionLoteCrearRequest request, HttpContext httpContext, CancellationToken cancellationToken);
    Task<ImportacionLoteDetalleResponse> ObtenerLoteAsync(Guid usuarioId, string rol, Guid id, CancellationToken cancellationToken);
    Task<ImportacionConfirmarResponse> ConfirmarLoteAsync(Guid usuarioId, string rol, Guid id, ImportacionLoteConfirmarRequest request, HttpContext httpContext, CancellationToken cancellationToken);
    Task<ImportacionLoteResponse> DescartarLoteAsync(Guid usuarioId, string rol, Guid id, HttpContext httpContext, CancellationToken cancellationToken);
    Task<ImportacionLoteResponse> RevertirLoteAsync(Guid usuarioId, string rol, Guid id, ImportacionLoteRevertirRequest request, HttpContext httpContext, CancellationToken cancellationToken);
    Task<ImportacionPlazoFijoMovimientoResponse> RegistrarMovimientoPlazoFijoAsync(Guid usuarioId, string rol, ImportacionPlazoFijoMovimientoRequest request, HttpContext httpContext, CancellationToken cancellationToken);
}

public sealed class ImportacionService : IImportacionService
{
    private const int MaxRawDataLength = 5 * 1024 * 1024;
    private const int MaxRows = 50_000;
    internal const int MaxExtraColumns = 64;
    internal const int MaxExtraColumnNameLength = 80;
    private const int MaxImportedCellLength = 4096;

    // R-7: las escrituras masivas (la importacion admite hasta 50.000 filas)
    // van por bloques, cada uno con su propio SaveChanges, dentro de la misma
    // transaccion. Un unico SaveChanges con 50.000 filas genera un comando
    // gigante: memoria, tiempo de transaccion, locks y rollback todo proporcionales.
    private const int TamanoBloqueInsercion = 1_000;

    // R2 (plan de duplicados): las listas que van a un Contains en SQL se
    // trocean en bloques. PostgreSQL admite como maximo 65.535 parametros por
    // consulta y la doble comparacion de huellas (v2 + v3) duplica la lista de
    // candidatos: sin trocear, un fichero grande revienta la consulta.
    private const int TamanoBloqueConsulta = 1_000;

    // Cotas de cordura para las fechas importadas. Ver AcceptIfWithinRange.
    private const int MinImportYear = 1990;
    private const int MaxImportYear = 2100;

    // H1 (Fase 2 del plan de duplicados): tolerancia de la comprobacion de
    // continuidad del saldo. Los importes se redondean a dos decimales antes
    // de comparar, asi que una diferencia de 0,005 o menos es ruido del
    // redondeo del banco, no una linea que falte.
    private const decimal ToleranciaDescuadre = 0.005m;

    private static readonly string[] DateFormats =
    [
        "dd/MM/yyyy",
        "d/M/yyyy",
        "yyyy-MM-dd",
        "yyyy-M-d",
        "dd-MM-yyyy",
        "d-M-yyyy"
    ];

    private static readonly JsonSerializerOptions SnakeCaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly AppDbContext _dbContext;
    private readonly IAuditService _auditService;
    private readonly IUserAccessService _userAccessService;
    private readonly IAlertaService? _alertaService;
    private readonly ILogger<ImportacionService> _logger;

    public ImportacionService(
        AppDbContext dbContext,
        IAuditService auditService,
        IUserAccessService userAccessService,
        IAlertaService? alertaService = null,
        ILogger<ImportacionService>? logger = null)
    {
        _dbContext = dbContext;
        _auditService = auditService;
        _userAccessService = userAccessService;
        _alertaService = alertaService;
        _logger = logger ?? NullLogger<ImportacionService>.Instance;
    }

    public async Task<ImportacionContextoResponse> GetContextoAsync(Guid usuarioId, string rol, Guid? paisId, CancellationToken cancellationToken)
    {
        var isAdmin = string.Equals(rol, RolUsuario.ADMIN.ToString(), StringComparison.OrdinalIgnoreCase);
        IQueryable<Cuenta> baseQuery = _dbContext.Cuentas.AsNoTracking().Where(c => c.Activa).ApplyPaisScope(paisId);

        List<PermisoUsuario> permisosImportacion = [];

        if (!isAdmin)
        {
            permisosImportacion = await _dbContext.PermisosUsuario
                .AsNoTracking()
                .Where(p => p.UsuarioId == usuarioId && (p.PuedeImportar || p.PuedeAprobarImportaciones))
                .ToListAsync(cancellationToken);

            if (permisosImportacion.Count == 0)
            {
                return new ImportacionContextoResponse { Cuentas = [] };
            }

            var hasGlobal = permisosImportacion.Any(p => p.PaisId is null && p.CuentaId is null && p.TitularId is null);
            if (!hasGlobal)
            {
                baseQuery = baseQuery.Where(c =>
                    _dbContext.PermisosUsuario.Any(p =>
                        p.UsuarioId == usuarioId &&
                        (p.PuedeImportar || p.PuedeAprobarImportaciones) &&
                        (p.PaisId == null || p.PaisId == c.PaisId) &&
                        (p.TitularId == null || p.TitularId == c.TitularId) &&
                        (p.CuentaId == null || p.CuentaId == c.Id)));
            }
        }

        var cuentas = await baseQuery
            .Join(_dbContext.Titulares.AsNoTracking(),
                cuenta => cuenta.TitularId,
                titular => titular.Id,
                (cuenta, titular) => new { cuenta, titular })
            .OrderBy(x => x.titular.Nombre)
            .ThenBy(x => x.cuenta.Nombre)
            .Select(x => new
            {
                x.cuenta.Id,
                x.cuenta.Nombre,
                x.cuenta.TitularId,
                TitularNombre = x.titular.Nombre,
                x.cuenta.Divisa,
                x.cuenta.PaisId,
                x.cuenta.EsEfectivo,
                TipoCuenta = x.cuenta.TipoCuenta == TipoCuenta.NORMAL && x.cuenta.EsEfectivo
                    ? TipoCuenta.EFECTIVO
                    : x.cuenta.TipoCuenta,
                x.cuenta.FormatoId,
                MapeoJson = x.cuenta.FormatoId == null
                    ? null
                    : _dbContext.FormatosImportacion
                        .Where(f => f.Id == x.cuenta.FormatoId && f.Activo)
                        .Select(f => f.MapeoJson)
                        .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        bool Permite(Guid cuentaId, Guid titularId, Guid? cuentaPaisId, Func<PermisoUsuario, bool> accion) =>
            isAdmin || permisosImportacion.Any(p =>
                accion(p) &&
                (p.PaisId == null || p.PaisId == cuentaPaisId) &&
                (p.TitularId == null || p.TitularId == titularId) &&
                (p.CuentaId == null || p.CuentaId == cuentaId));

        return new ImportacionContextoResponse
        {
            Cuentas = cuentas.Select(c => new CuentaImportacionContextoResponse
            {
                Id = c.Id,
                Nombre = c.Nombre,
                TitularNombre = c.TitularNombre,
                Divisa = c.Divisa,
                PaisId = c.PaisId,
                EsEfectivo = c.EsEfectivo,
                TipoCuenta = c.TipoCuenta.ToString(),
                FormatoId = c.FormatoId,
                FormatoPredefinido = ParseMapeoJson(c.MapeoJson),
                PuedeImportar = Permite(c.Id, c.TitularId, c.PaisId, p => p.PuedeImportar),
                PuedeAprobarImportaciones = Permite(c.Id, c.TitularId, c.PaisId, p => p.PuedeAprobarImportaciones)
            }).ToList()
        };
    }

    public async Task<ImportacionValidarResponse> ValidarAsync(Guid usuarioId, string rol, ImportacionValidarRequest request, CancellationToken cancellationToken)
    {
        var cuenta = await EnsureCuentaPermitidaAsync(usuarioId, rol, request.CuentaId ?? Guid.Empty, UserAccessAction.Importar, cancellationToken);
        EnsureNotPlazoFijoForFormattedImport(cuenta);

        var normalizedMap = NormalizeMap(request.Mapeo);
        var (rows, separator) = ParseRows(request.RawData, request.Separador);
        var validationRows = ValidateRows(rows, normalizedMap);

        // H4 (Fase 3 del plan de duplicados): el usuario ve que filas ya estan
        // en la cuenta antes de confirmar, no despues.
        var indicesDuplicados = await DetectarIndicesDuplicadosAsync(
            cuenta.Id,
            validationRows.Where(r => r.Valida).ToList(),
            cancellationToken);

        // H1 (Fase 2) + H4 (Fase 3): los avisos del fichero entero (orden,
        // descuadres de saldo y filas ya importadas). No bloquean.
        var advertencias = await ConstruirAdvertenciasFicheroAsync(
            cuenta.Id,
            validationRows,
            indicesDuplicados,
            cancellationToken);

        return new ImportacionValidarResponse
        {
            FilasOk = validationRows.Count(r => r.Valida),
            FilasError = validationRows.Count(r => !r.Valida),
            SeparadorDetectado = HumanSeparator(separator),
            Advertencias = advertencias,
            IndicesDuplicados = indicesDuplicados.OrderBy(x => x).ToList(),
            Filas = validationRows,
            Errores = validationRows
                .Where(r => !r.Valida)
                .Select(r => new ErrorFilaResponse
                {
                    FilaIndice = r.Indice,
                    Mensajes = r.Errores
                })
                .ToList()
        };
    }

    public async Task<PaginatedResponse<ImportacionLoteResponse>> ListarLotesAsync(
        Guid usuarioId,
        string rol,
        Guid? cuentaId,
        int page,
        int pageSize,
        string sortBy,
        string sortDir,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        if (cuentaId.HasValue)
        {
            await EnsureCuentaPermitidaAsync(usuarioId, rol, cuentaId.Value, UserAccessAction.Ver, cancellationToken);
        }

        var isAdmin = string.Equals(rol, RolUsuario.ADMIN.ToString(), StringComparison.OrdinalIgnoreCase);
        var query = _dbContext.ImportacionLotes.AsNoTracking().AsQueryable();
        if (cuentaId.HasValue)
        {
            query = query.Where(x => x.CuentaId == cuentaId.Value);
        }

        // V-03.03: el listado SIN cuentaId no aplicaba el filtro de cuenta que si
        // exige EnsureCuentaPermitidaAsync en la ruta con cuentaId (cuenta
        // activa + titular activo), asi que devolvia lotes de cuentas
        // desactivadas o de titulares borrados logicamente.
        query = query.Where(l =>
            _dbContext.Cuentas.Any(c =>
                c.Id == l.CuentaId &&
                c.Activa &&
                _dbContext.Titulares.Any(t => t.Id == c.TitularId && t.DeletedAt == null)));

        if (!isAdmin)
        {
            query = query.Where(l =>
                _dbContext.Cuentas.Any(c =>
                    c.Id == l.CuentaId &&
                    _dbContext.PermisosUsuario.Any(p =>
                        p.UsuarioId == usuarioId &&
                        (p.PuedeVerCuentas || p.PuedeImportar || p.PuedeRevisarLineas || p.PuedeAprobarImportaciones) &&
                        (p.PaisId == null || p.PaisId == c.PaisId) &&
                        (p.TitularId == null || p.TitularId == c.TitularId) &&
                        (p.CuentaId == null || p.CuentaId == c.Id))));
        }

        var total = await query.CountAsync(cancellationToken);
        // R-3 (seccion 9): el listado admite `sortBy`/`sortDir`. El valor por
        // defecto mantiene el orden por fecha de creacion descendente.
        var desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        var lotes = await ApplyLoteSorting(query, sortBy, desc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var cuentaIds = lotes.Select(x => x.CuentaId).Distinct().ToList();
        var cuentas = await _dbContext.Cuentas
            .AsNoTracking()
            .Where(x => cuentaIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        return PaginatedResponseFactory.Create(
            lotes.Select(x => MapLote(x, cuentas.TryGetValue(x.CuentaId, out var c) ? c.Nombre : null, cuentas.TryGetValue(x.CuentaId, out var cv) ? cv.Divisa : null)).ToList(),
            total,
            page,
            pageSize);
    }

    /// <summary>
    /// V-03.04: lotes validados sin confirmar de TODAS las cuentas en las que el
    /// usuario puede confirmar. Es la bandeja del aprobador: antes habia que ir
    /// cuenta por cuenta en el historial. Los lotes sin filas validas no se
    /// pueden confirmar y no aparecen.
    /// </summary>
    public async Task<PaginatedResponse<ImportacionLoteResponse>> ListarLotesPendientesAsync(
        Guid usuarioId,
        string rol,
        Guid? paisId,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var isAdmin = string.Equals(rol, RolUsuario.ADMIN.ToString(), StringComparison.OrdinalIgnoreCase);

        var query =
            from lote in _dbContext.ImportacionLotes.AsNoTracking()
            join cuenta in _dbContext.Cuentas.AsNoTracking().ApplyPaisScope(paisId) on lote.CuentaId equals cuenta.Id
            where (lote.Estado == "validado" || lote.Estado == "validado_con_errores") &&
                  lote.FilasValidas > 0 &&
                  cuenta.Activa &&
                  _dbContext.Titulares.Any(t => t.Id == cuenta.TitularId && t.DeletedAt == null) &&
                  (isAdmin || _dbContext.PermisosUsuario.Any(p =>
                      p.UsuarioId == usuarioId &&
                      p.PuedeAprobarImportaciones &&
                      (p.PaisId == null || p.PaisId == cuenta.PaisId) &&
                      (p.TitularId == null || p.TitularId == cuenta.TitularId) &&
                      (p.CuentaId == null || p.CuentaId == cuenta.Id)))
            select new { lote, cuenta.Nombre, cuenta.Divisa };

        var total = await query.CountAsync(cancellationToken);
        var filas = await query
            .OrderByDescending(x => x.lote.FechaCreacion)
            .ThenBy(x => x.lote.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return PaginatedResponseFactory.Create(
            filas.Select(x => MapLote(x.lote, x.Nombre, x.Divisa)).ToList(),
            total,
            page,
            pageSize);
    }

    public async Task<ImportacionLoteDetalleResponse> CrearLoteAsync(
        Guid usuarioId,
        string rol,
        ImportacionLoteCrearRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var cuenta = await EnsureCuentaPermitidaAsync(usuarioId, rol, request.CuentaId, UserAccessAction.Importar, cancellationToken);
        EnsureNotPlazoFijoForFormattedImport(cuenta);

        var rawData = request.RawData ?? string.Empty;
        var rawSize = Encoding.UTF8.GetByteCount(rawData);
        var declaredSize = request.TamanioBytes ?? rawSize;
        if (declaredSize < 0)
        {
            throw new ImportacionException("El tamano del archivo no es valido", StatusCodes.Status400BadRequest);
        }

        if (rawSize > MaxRawDataLength || declaredSize > MaxRawDataLength)
        {
            throw new ImportacionException("El archivo supera el limite de 5 MB", StatusCodes.Status413PayloadTooLarge);
        }

        var normalizedMap = NormalizeMap(request.Mapeo);
        var (rows, separator) = ParseRows(rawData, request.Separador);
        var validationRows = ValidateRows(rows, normalizedMap);
        var validRows = validationRows.Where(row => row.Valida).ToList();
        var fingerprintsByIndex = validRows.Count == 0
            ? new Dictionary<int, string>()
            : BuildImportFingerprints(cuenta.Id, validRows);
        var loteHash = validRows.Count == 0
            ? Sha256Hex($"empty|{cuenta.Id:N}|{Sha256Hex(rawData)}")
            : BuildImportBatchHash(validRows, fingerprintsByIndex);
        var rawHash = Sha256Hex(rawData);
        var idempotencyKey = NormalizeIdempotencyKey(httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault());
        if (idempotencyKey is not null)
        {
            var existing = await _dbContext.ImportacionLotes
                .FirstOrDefaultAsync(x => x.UsuarioCreadorId == usuarioId && x.IdempotencyKey == idempotencyKey, cancellationToken);
            if (existing is not null)
            {
                if (existing.CuentaId != cuenta.Id || !string.Equals(existing.Sha256, rawHash, StringComparison.Ordinal))
                {
                    throw new ImportacionException("La clave de idempotencia ya se uso con otro contenido", StatusCodes.Status409Conflict);
                }
                return await BuildLoteDetalleAsync(existing, cuenta.Nombre, cuenta.Divisa, cancellationToken);
            }
        }

        var lote = new ImportacionLote
        {
            Id = Guid.NewGuid(),
            CuentaId = cuenta.Id,
            UsuarioCreadorId = usuarioId,
            TipoOrigen = NormalizeTipoOrigen(request.TipoOrigen),
            NombreArchivo = TextNormalization.NormalizeOptionalText(request.NombreArchivo),
            TamanioBytes = declaredSize,
            Sha256 = rawHash,
            Separador = HumanSeparator(separator),
            MapeoJson = JsonSerializer.Serialize(normalizedMap, SnakeCaseJsonOptions),
            ResumenJson = JsonSerializer.Serialize(new
            {
                filas_total = validationRows.Count,
                filas_validas = validationRows.Count(row => row.Valida),
                filas_error = validationRows.Count(row => !row.Valida),
                filas_advertencia = validationRows.Count(row => row.Advertencias.Count > 0),
                filas_seleccionadas_default = validationRows.Count(row => row.Valida && row.Advertencias.Count == 0),
                divisa_cuenta = cuenta.Divisa,
                divisa_esperada = string.IsNullOrWhiteSpace(request.DivisaEsperada) ? null : request.DivisaEsperada.Trim().ToUpperInvariant(),
                divisa_mismatch = !string.IsNullOrWhiteSpace(request.DivisaEsperada)
                    && !string.Equals(request.DivisaEsperada.Trim().ToUpperInvariant(), cuenta.Divisa, StringComparison.OrdinalIgnoreCase)
            }, SnakeCaseJsonOptions),
            // V-02-05 (MED-13): RGPD. Solo persistir los primeros 2 KB del raw
            // original; el hash SHA-256 completo va en Notas como referencia
            // de integridad. Esto evita retener datos personales (DNIs, IBANs
            // ajenos, etc.) indefinidamente en IMPORTACION_LOTES.contenido_original.
            ContenidoOriginal = TruncarContenidoOriginal(rawData),
            Notas = string.IsNullOrEmpty(BuildDivisaMismatchNota(cuenta.Divisa, request.DivisaEsperada))
                ? $"sha256:{loteHash}"
                : $"{BuildDivisaMismatchNota(cuenta.Divisa, request.DivisaEsperada)} | sha256:{loteHash}",
            LoteHash = loteHash,
            IdempotencyKey = idempotencyKey,
            Estado = validationRows.Any(row => !row.Valida) ? "validado_con_errores" : "validado",
            FilasTotal = validationRows.Count,
            FilasValidas = validationRows.Count(row => row.Valida),
            FilasError = validationRows.Count(row => !row.Valida),
            FilasAdvertencia = validationRows.Count(row => row.Advertencias.Count > 0),
            FechaCreacion = DateTime.UtcNow
        };

        _dbContext.ImportacionLotes.Add(lote);

        // R-7: la cabecera del lote y sus filas de validacion (hasta 50.000)
        // se escriben dentro de una transaccion explicita y por bloques: cada
        // bloque tiene su propio SaveChanges, pero si un bloque falla se
        // revierte todo y no queda un lote a medias.
        var isRelational = _dbContext.Database.IsRelational();
        IDbContextTransaction? loteTx = null;
        try
        {
            if (isRelational && _dbContext.Database.CurrentTransaction is null)
            {
                loteTx = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
            }

            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (idempotencyKey is not null && IsImportacionIdempotencyUniqueViolation(ex))
            {
                // Dos requests pueden superar el SELECT previo a la vez. El indice
                // unico decide el ganador; el perdedor recarga la respuesta creada
                // por el ganador en vez de duplicar lote/filas.
                if (loteTx is not null)
                {
                    await loteTx.RollbackAsync(CancellationToken.None);
                    await loteTx.DisposeAsync();
                    loteTx = null;
                }

                _dbContext.ChangeTracker.Clear();
                var concurrent = await _dbContext.ImportacionLotes
                    .AsNoTracking()
                    .SingleAsync(x => x.UsuarioCreadorId == usuarioId && x.IdempotencyKey == idempotencyKey, cancellationToken);
                if (concurrent.CuentaId != cuenta.Id || !string.Equals(concurrent.Sha256, rawHash, StringComparison.Ordinal))
                {
                    throw new ImportacionException("La clave de idempotencia ya se uso con otro contenido", StatusCodes.Status409Conflict);
                }

                return await BuildLoteDetalleAsync(concurrent, cuenta.Nombre, cuenta.Divisa, cancellationToken);
            }

            for (var inicio = 0; inicio < validationRows.Count; inicio += TamanoBloqueInsercion)
            {
                var fin = Math.Min(inicio + TamanoBloqueInsercion, validationRows.Count);
                var bloque = new List<ImportacionLoteFila>(fin - inicio);
                for (var i = inicio; i < fin; i++)
                {
                    var row = validationRows[i];
                    bloque.Add(new ImportacionLoteFila
                    {
                        Id = Guid.NewGuid(),
                        LoteId = lote.Id,
                        Indice = row.Indice,
                        Valida = row.Valida,
                        SeleccionadaDefault = row.Valida && row.Advertencias.Count == 0,
                        Estado = ResolveLoteFilaEstado(row),
                        DatosJson = JsonSerializer.Serialize(row.Datos, SnakeCaseJsonOptions),
                        ErroresJson = JsonSerializer.Serialize(row.Errores, SnakeCaseJsonOptions),
                        AdvertenciasJson = JsonSerializer.Serialize(row.Advertencias, SnakeCaseJsonOptions),
                        Fingerprint = row.Valida ? fingerprintsByIndex.GetValueOrDefault(row.Indice) : null
                    });
                }

                _dbContext.ImportacionLoteFilas.AddRange(bloque);
                await _dbContext.SaveChangesAsync(cancellationToken);

                // El bloque ya esta en la BD: se suelta del ChangeTracker para
                // no tener las 50.000 filas vivas a la vez.
                foreach (var fila in bloque)
                {
                    _dbContext.Entry(fila).State = EntityState.Detached;
                }
            }

            if (loteTx is not null)
            {
                await loteTx.CommitAsync(cancellationToken);
                await loteTx.DisposeAsync();
                loteTx = null;
            }

            await _auditService.LogAsync(
                usuarioId,
                "importacion_lote_creado",
                "IMPORTACION_LOTES",
                lote.Id,
                httpContext,
                JsonSerializer.Serialize(new
                {
                    lote.CuentaId,
                    lote.TipoOrigen,
                    lote.NombreArchivo,
                    lote.TamanioBytes,
                    lote.Sha256,
                    lote.LoteHash,
                    lote.FilasTotal,
                    lote.FilasValidas,
                    lote.FilasError,
                    lote.FilasAdvertencia
                }, SnakeCaseJsonOptions),
                cancellationToken);

            return await BuildLoteDetalleAsync(lote, cuenta.Nombre, cuenta.Divisa, cancellationToken);
        }
        catch
        {
            if (loteTx is not null)
            {
                await loteTx.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
        finally
        {
            if (loteTx is not null)
            {
                await loteTx.DisposeAsync();
            }
        }
    }

    public async Task<ImportacionLoteDetalleResponse> ObtenerLoteAsync(Guid usuarioId, string rol, Guid id, CancellationToken cancellationToken)
    {
        var lote = await _dbContext.ImportacionLotes.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (lote is null)
        {
            throw new ImportacionException("Lote no encontrado", StatusCodes.Status404NotFound);
        }

        var cuenta = await EnsureCuentaPermitidaAsync(usuarioId, rol, lote.CuentaId, UserAccessAction.Ver, cancellationToken);
        return await BuildLoteDetalleAsync(lote, cuenta.Nombre, cuenta.Divisa, cancellationToken);
    }

    // R-3 (seccion 9): ordenacion de los lotes del historial. El caso por
    // defecto es fecha de creacion descendente, el que ya devolvia el listado.
    private static IOrderedQueryable<ImportacionLote> ApplyLoteSorting(IQueryable<ImportacionLote> query, string sortBy, bool desc)
    {
        var ordered = (sortBy.ToLowerInvariant(), desc) switch
        {
            ("estado", true) => query.OrderByDescending(x => x.Estado),
            ("estado", false) => query.OrderBy(x => x.Estado),
            ("nombre_archivo", true) => query.OrderByDescending(x => x.NombreArchivo),
            ("nombre_archivo", false) => query.OrderBy(x => x.NombreArchivo),
            ("filas_total", true) => query.OrderByDescending(x => x.FilasTotal),
            ("filas_total", false) => query.OrderBy(x => x.FilasTotal),
            ("tipo_origen", true) => query.OrderByDescending(x => x.TipoOrigen),
            ("tipo_origen", false) => query.OrderBy(x => x.TipoOrigen),
            ("fecha_creacion", true) => query.OrderByDescending(x => x.FechaCreacion),
            ("fecha_creacion", false) => query.OrderBy(x => x.FechaCreacion),
            _ => desc
                ? query.OrderByDescending(x => x.FechaCreacion)
                : query.OrderBy(x => x.FechaCreacion)
        };

        // B-15 (LOTE 5): desempate estable por clave primaria. Sin el, dos
        // lotes con la misma fecha de creacion pueden aparecer en paginas
        // distintas o ser omitidos.
        return ((IOrderedQueryable<ImportacionLote>)ordered).ThenBy(x => x.Id);
    }

    public async Task<ImportacionConfirmarResponse> ConfirmarLoteAsync(
        Guid usuarioId,
        string rol,
        Guid id,
        ImportacionLoteConfirmarRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        IDbContextTransaction? loteTx = null;
        if (_dbContext.Database.IsRelational())
        {
            loteTx = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        }

        ImportacionLote? lote = null;
        try
        {
        // V-02-05 (MED-14): lock por lote para evitar doble confirmacion concurrente
        // (dos clics rapidos del frontend). Si no lo conseguimos, devolvemos 409.
        var lockKey = $"importacion_lote_lock:{id:N}";
        var lockAcquired = false;
        try
        {
            lockAcquired = await TryAcquireAdvisoryXactLockAsync(lockKey, cancellationToken);
            if (!lockAcquired)
            {
                throw new ImportacionException("El lote esta siendo procesado por otra operacion", StatusCodes.Status409Conflict);
            }
        }
        catch (Npgsql.PostgresException)
        {
            // Si la BD no permite advisory lock (test con EF InMemory), seguimos
            // sin lock; el check de estado duplicado abajo cubre el caso comun.
        }

        lote = await _dbContext.ImportacionLotes.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (lote is null)
        {
            throw new ImportacionException("Lote no encontrado", StatusCodes.Status404NotFound);
        }

        await EnsureCuentaPermitidaAsync(usuarioId, rol, lote.CuentaId, UserAccessAction.AprobarImportacion, cancellationToken);
        var confirmationKey = NormalizeIdempotencyKey(httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault());
        if (lote.Estado == "confirmado" &&
            confirmationKey is not null &&
            string.Equals(lote.ConfirmacionIdempotencyKey, confirmationKey, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(lote.ConfirmacionResponseJson))
        {
            return JsonSerializer.Deserialize<ImportacionConfirmarResponse>(lote.ConfirmacionResponseJson, SnakeCaseJsonOptions)
                ?? throw new ImportacionException("La respuesta idempotente guardada no es valida", StatusCodes.Status409Conflict);
        }
        if (lote.Estado is "confirmado" or "revertido" or "descartado")
        {
            throw new ImportacionException("El lote ya esta cerrado", StatusCodes.Status409Conflict);
        }

        // V-02.06 (HIGH-1, bloqueante): si el lote fue creado con una divisa
        // esperada distinta a la de la cuenta, exigimos confirmacion explicita
        // del operador antes de tocar el extracto. Sin este ack devolvemos 400
        // con code "divisa_mismatch_requires_ack" para que el frontend pueda
        // mostrar el modal de confirmacion. El ack persiste en auditoria.
        var resumen = ParseLoteResumen(lote.ResumenJson);
        if (resumen.DivisaMismatch && !request.ForceConfirmDivisaMismatch)
        {
            throw new ImportacionException(
                "La divisa del archivo pegado no coincide con la divisa de la cuenta. " +
                "Vuelve a abrir el lote, marca la aceptacion explicita de la advertencia de divisa y reintenta la confirmacion.",
                StatusCodes.Status400BadRequest,
                "divisa_mismatch_requires_ack");
        }

        // En relacional las filas se leen sin tracking: su estado se marca con
        // ExecuteUpdate y no hace falta arrastrarlas por el ChangeTracker.
        var isRelationalFilas = _dbContext.Database.IsRelational();
        var filasQuery = _dbContext.ImportacionLoteFilas
            .Where(x => x.LoteId == id)
            .OrderBy(x => x.Indice);
        var filas = await (isRelationalFilas ? filasQuery.AsNoTracking() : filasQuery)
            .ToListAsync(cancellationToken);
        var filasAImportar = request.FilasAImportar?.ToHashSet() ??
                             filas.Where(x => x.SeleccionadaDefault).Select(x => x.Indice).ToHashSet();
        var filasConAdvertencias = filas
            .Where(x => x.Valida && filasAImportar.Contains(x.Indice) && ParseJsonList(x.AdvertenciasJson).Count > 0)
            .Select(x => x.Indice)
            .ToList();

        if (filasConAdvertencias.Count > 0 && !request.AceptaAdvertencias)
        {
            throw new ImportacionException(
                "El lote contiene filas seleccionadas con advertencias. Confirma acepta_advertencias=true para importarlas.",
                StatusCodes.Status400BadRequest);
        }

        var mapeo = ParseMapeoJson(lote.MapeoJson) ?? throw new ImportacionException("El mapeo guardado del lote no es valido", StatusCodes.Status409Conflict);
        var persistedValidationRows = filas.Select(fila => new FilaValidacionResponse
        {
            Indice = fila.Indice,
            Valida = fila.Valida,
            Datos = ParseJsonDictionary(fila.DatosJson),
            Errores = ParseJsonList(fila.ErroresJson),
            Advertencias = ParseJsonList(fila.AdvertenciasJson)
        }).ToList();

        var response = await ConfirmarCoreAsync(
                usuarioId,
                rol,
                new ImportacionConfirmarRequest
                {
                    CuentaId = lote.CuentaId,
                    RawData = string.Empty,
                    Separador = lote.Separador,
                    Mapeo = mapeo,
                    FilasAImportar = filasAImportar.ToList(),
                    LoteId = lote.Id
                },
                httpContext,
                cancellationToken,
                persistedValidationRows);

        lote.Estado = "confirmado";
        lote.FechaConfirmacion = DateTime.UtcNow;
        lote.ConfirmadoPorId = usuarioId;
        lote.AdvertenciasAceptadas = request.AceptaAdvertencias;
        lote.ConfirmacionIdempotencyKey = confirmationKey;

        var warnings = new List<string>();
        if (lote.UsuarioCreadorId == usuarioId)
        {
            warnings.Add("Maker-checker solo aviso: el mismo usuario creo y aprobo este lote.");
            AddAdminNotification(
                "maker_checker_importacion",
                "El mismo usuario creo y aprobo un lote de importacion.",
                new { lote_id = lote.Id, usuario_id = usuarioId, cuenta_id = lote.CuentaId });
        }

        response.Advertencias = warnings;
        lote.ConfirmacionResponseJson = JsonSerializer.Serialize(response, SnakeCaseJsonOptions);

        // R-7: el estado de las filas del lote (hasta 50.000) se marca con
        // ExecuteUpdate, en el mismo punto y dentro de la transaccion del lote:
        // mismo resultado sin recorrer el ChangeTracker. El SaveChanges posterior
        // guarda lo que si va por tracking (lote y notificacion maker-checker).
        // El proveedor InMemory de los tests no soporta ExecuteUpdate.
        var filasValidas = filas.Where(x => x.Valida).ToList();
        if (isRelationalFilas)
        {
            var indicesConfirmadas = filasValidas
                .Where(x => filasAImportar.Contains(x.Indice))
                .Select(x => x.Indice)
                .ToList();
            await _dbContext.ImportacionLoteFilas
                .Where(x => x.LoteId == id && x.Valida && indicesConfirmadas.Contains(x.Indice))
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.Estado, "confirmada"), cancellationToken);
            await _dbContext.ImportacionLoteFilas
                .Where(x => x.LoteId == id && x.Valida && !indicesConfirmadas.Contains(x.Indice))
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.Estado, "omitida"), cancellationToken);
        }
        else
        {
            for (var inicio = 0; inicio < filasValidas.Count; inicio += TamanoBloqueInsercion)
            {
                foreach (var fila in filasValidas.Skip(inicio).Take(TamanoBloqueInsercion))
                {
                    fila.Estado = filasAImportar.Contains(fila.Indice) ? "confirmada" : "omitida";
                }

                await _dbContext.SaveChangesAsync(cancellationToken);
            }
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        await _auditService.LogAsync(
            usuarioId,
            "importacion_lote_confirmado",
            "IMPORTACION_LOTES",
            lote.Id,
            httpContext,
            JsonSerializer.Serialize(new
            {
                lote.CuentaId,
                filas_a_importar = filasAImportar.Count,
                response.FilasImportadas,
                response.FilasDuplicadas,
                acepta_advertencias = request.AceptaAdvertencias,
                // V-02.06 (HIGH-1): auditar siempre la aceptacion explicita
                // de la advertencia de divisa. Si es true y el lote tenia
                // mismatch, queda registro forense de la decision.
                force_confirm_divisa_mismatch = request.ForceConfirmDivisaMismatch,
                divisa_cuenta = resumen.DivisaCuenta,
                divisa_esperada = resumen.DivisaEsperada,
                maker_checker_warning = warnings.Count > 0
            }, SnakeCaseJsonOptions),
            cancellationToken);

        if (loteTx is not null)
        {
            await loteTx.CommitAsync(cancellationToken);
        }

        await EvaluateSaldoAlertSafelyAsync(lote.CuentaId, usuarioId, cancellationToken);
        return response;
        }
        catch (ImportacionException)
        {
            if (loteTx is not null)
            {
                await loteTx.RollbackAsync(CancellationToken.None);
            }
            throw;
        }
        catch (Exception ex)
        {
            if (loteTx is not null)
            {
                await loteTx.RollbackAsync(CancellationToken.None);
            }

            _dbContext.ChangeTracker.Clear();

            // Peticion cancelada: el lote se queda en su estado previo (se puede
            // reconfirmar) y la cancelacion se propaga tal cual.
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            if (lote is not null)
            {
                var failedLote = await _dbContext.ImportacionLotes.FirstOrDefaultAsync(x => x.Id == lote.Id, CancellationToken.None);
                if (failedLote is not null)
                {
                    failedLote.Estado = "error";
                    failedLote.Notas = $"Confirmacion fallida: {Truncate(ex.Message, 500)}";
                    await _dbContext.SaveChangesAsync(CancellationToken.None);
                }
            }

            // Solo el id del lote: las filas del fichero no se registran en el log.
            _logger.LogError(ex, "Fallo al confirmar el lote de importacion {LoteId}", id);

            if (EsErrorDeBaseDeDatos(ex))
            {
                throw new ImportacionException(
                    "No se pudo guardar la importación por un error interno de la base de datos. " +
                    "No se ha aplicado ningún cambio y tus filas no son la causa. Avisa al administrador si se repite.",
                    StatusCodes.Status500InternalServerError,
                    "importacion_error_base_datos");
            }

            throw new ImportacionException(
                "La confirmacion fallo sin aplicar cambios parciales. Revisa la causa y reintenta.",
                StatusCodes.Status409Conflict);
        }
        finally
        {
            if (loteTx is not null)
            {
                await loteTx.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// V-03.04: retira de pendientes un lote sin confirmar. No toca movimientos: el
    /// lote y sus filas se conservan en el historial. Puede hacerlo quien confirma en
    /// esa cuenta o quien preparo el lote, si sigue pudiendo importar en ella.
    /// </summary>
    public async Task<ImportacionLoteResponse> DescartarLoteAsync(
        Guid usuarioId,
        string rol,
        Guid id,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        await using var tx = _dbContext.Database.IsRelational()
            ? await _dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        // Mismo lock que ConfirmarLoteAsync: un lote no se confirma y se descarta a la vez.
        if (tx is not null && !await TryAcquireAdvisoryXactLockAsync($"importacion_lote_lock:{id:N}", cancellationToken))
        {
            throw new ImportacionException("El lote esta siendo procesado por otra operacion", StatusCodes.Status409Conflict);
        }

        var lote = await _dbContext.ImportacionLotes.FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new ImportacionException("Lote no encontrado", StatusCodes.Status404NotFound);

        var scope = await _userAccessService.GetScopeAsync(usuarioId, rol, cancellationToken);
        var esPropio = lote.UsuarioCreadorId == usuarioId &&
                       await _userAccessService.CanCuentaAsync(UserAccessAction.Importar, lote.CuentaId, scope, cancellationToken);
        var cuenta = await EnsureCuentaPermitidaAsync(
            usuarioId,
            rol,
            lote.CuentaId,
            esPropio ? UserAccessAction.Importar : UserAccessAction.AprobarImportacion,
            cancellationToken);

        if (lote.Estado is not ("validado" or "validado_con_errores"))
        {
            throw new ImportacionException(
                $"El lote esta en estado '{lote.Estado}' y no se puede descartar",
                StatusCodes.Status409Conflict);
        }

        lote.Estado = "descartado";
        await _dbContext.SaveChangesAsync(cancellationToken);
        await _auditService.LogAsync(
            usuarioId,
            "importacion_lote_descartado",
            "IMPORTACION_LOTES",
            lote.Id,
            httpContext,
            JsonSerializer.Serialize(new { lote.CuentaId, lote.UsuarioCreadorId, lote.FilasTotal }, SnakeCaseJsonOptions),
            cancellationToken);

        if (tx is not null)
        {
            await tx.CommitAsync(cancellationToken);
        }

        return MapLote(lote, cuenta.Nombre, cuenta.Divisa);
    }

    public async Task<ImportacionLoteResponse> RevertirLoteAsync(
        Guid usuarioId,
        string rol,
        Guid id,
        ImportacionLoteRevertirRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var lote = await _dbContext.ImportacionLotes.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (lote is null)
        {
            // 404: el lote no existe. Distinto del 403 de abajo (el lote
            // existe pero el actor no tiene permiso para revertirlo).
            throw new ImportacionException("Lote no encontrado", StatusCodes.Status404NotFound);
        }

        // S-3: revertir un lote es un borrado masivo de los extractos del
        // lote, asi que exige `puede_eliminar_lineas` (no basta con
        // `puede_importar` ni con `puede_aprobar_importaciones`).
        var cuenta = await EnsureCuentaPermitidaAsync(usuarioId, rol, lote.CuentaId, UserAccessAction.EliminarLineas, cancellationToken);
        if (lote.Estado == "revertido")
        {
            throw new ImportacionException("El lote ya fue revertido", StatusCodes.Status409Conflict);
        }

        var now = DateTime.UtcNow;
        var isRelational = _dbContext.Database.IsRelational();
        IDbContextTransaction? tx = null;
        try
        {
            if (isRelational)
            {
                // B-4 (LOTE 5): el borrado de extractos y el guardado del lote van
                // en la misma transaccion; si algo falla, no queda medio borrado.
                // El advisory lock por cuenta serializa reversiones concurrentes
                // (y contra una confirmacion de la misma cuenta).
                tx = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
                var lockBytes = cuenta.Id.ToByteArray();
                var lockKey = BitConverter.ToInt64(lockBytes, 0) ^ BitConverter.ToInt64(lockBytes, 8);
                await _dbContext.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [lockKey], cancellationToken);

                // Relee el lote con el lock ya tomado: su estado pudo cambiar
                // entre la lectura inicial y ahora.
                await _dbContext.Entry(lote).ReloadAsync(cancellationToken);
            }

            // B-4: solo un lote confirmado es reversible. Cualquier otro estado es
            // un error de dominio (409), no un 500.
            if (lote.Estado != "confirmado")
            {
                throw new ImportacionException(
                    $"El lote esta en estado '{lote.Estado}' y no se puede revertir",
                    StatusCodes.Status409Conflict);
            }

            // B-4: conciliaciones de los extractos que se van a borrar. Se leen
            // ANTES del borrado, mientras los extractos siguen vivos.
            var conciliacionesAInvalidar = await _dbContext.Conciliaciones
                .Where(c => c.ExtractoId != null &&
                            c.Estado != "excepcion" &&
                            c.Estado != "resuelta" &&
                            _dbContext.Extractos.IgnoreQueryFilters().Any(e =>
                                e.Id == c.ExtractoId &&
                                e.ImportacionLoteId == lote.Id &&
                                e.CuentaId == cuenta.Id &&
                                e.DeletedAt == null))
                .ToListAsync(cancellationToken);

            // V-02-05 (MED-15): ExecuteUpdate en lugar de cargar 50k entidades a memoria
            // solo para marcarlas. Un UPDATE con WHERE filtro, sin materializacion.
            int updateCount;
            // V-02.07: el filtro lleva tambien CuentaId. Filtrar solo por
            // ImportacionLoteId permitia que una fila etiquetada con este lote desde
            // otra cuenta se borrase de rebote al revertir. EnsureLotePerteneceACuentaAsync
            // corta el origen del problema; esto acota el radio por si quedan filas
            // mal etiquetadas de antes del fix.
            var extractosARevertir = _dbContext.Extractos
                .IgnoreQueryFilters()
                .Where(x => x.ImportacionLoteId == lote.Id && x.CuentaId == cuenta.Id && x.DeletedAt == null);
            if (isRelational)
            {
                updateCount = await extractosARevertir.ExecuteUpdateAsync(
                    s => s.SetProperty(e => e.DeletedAt, now).SetProperty(e => e.DeletedById, (Guid?)usuarioId),
                    cancellationToken);
            }
            else
            {
                var extractos = await extractosARevertir.ToListAsync(cancellationToken);
                foreach (var extracto in extractos)
                {
                    extracto.DeletedAt = now;
                    extracto.DeletedById = usuarioId;
                }
                updateCount = extractos.Count;
            }

            // B-4: invalidar las conciliaciones de los extractos borrados. Se usa
            // el estado "excepcion" que ya existe en el dominio (ConciliacionService
            // lo usa para marcar una conciliacion que no cuadra): deja la
            // conciliacion visible y accionable en vez de borrarla, y el
            // movimiento esperado vuelve a "pendiente" para poder volver a
            // sugerirse cuando el extracto se reimporte.
            foreach (var conciliacion in conciliacionesAInvalidar)
            {
                conciliacion.Estado = "excepcion";
                conciliacion.Observacion = "Extracto revertido por la reversion del lote de importacion.";
                conciliacion.FechaModificacion = now;
            }

            var movimientoIds = conciliacionesAInvalidar
                .Select(c => c.MovimientoEsperadoId)
                .Distinct()
                .ToList();
            if (movimientoIds.Count > 0)
            {
                var movimientos = await _dbContext.MovimientosEsperados
                    .Where(m => movimientoIds.Contains(m.Id))
                    .ToListAsync(cancellationToken);
                foreach (var movimiento in movimientos)
                {
                    movimiento.Estado = "pendiente";
                    movimiento.FechaModificacion = now;
                    movimiento.UsuarioModificacionId = usuarioId;
                }
            }

            // Mismo criterio que la confirmacion: sin materializar las filas del
            // lote. El SaveChanges de abajo sigue guardando lote, conciliaciones
            // y movimientos esperados. InMemory no soporta ExecuteUpdate.
            if (isRelational)
            {
                await _dbContext.ImportacionLoteFilas
                    .Where(x => x.LoteId == lote.Id && x.Estado == "confirmada")
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.Estado, "revertida"), cancellationToken);
            }
            else
            {
                var filas = await _dbContext.ImportacionLoteFilas.Where(x => x.LoteId == lote.Id).ToListAsync(cancellationToken);
                foreach (var fila in filas.Where(x => x.Estado == "confirmada"))
                {
                    fila.Estado = "revertida";
                }
            }

            lote.Estado = "revertido";
            lote.FechaReversion = now;
            lote.RevertidoPorId = usuarioId;

            await _dbContext.SaveChangesAsync(cancellationToken);
            await _auditService.LogAsync(
                usuarioId,
                "importacion_lote_revertido",
                "IMPORTACION_LOTES",
                lote.Id,
                httpContext,
                JsonSerializer.Serialize(new
                {
                    lote.CuentaId,
                    extractos_revertidos = updateCount,
                    conciliaciones_invalidadas = conciliacionesAInvalidar.Count,
                    motivo = TextNormalization.NormalizeOptionalText(request.Motivo)
                }, SnakeCaseJsonOptions),
                cancellationToken);

            if (tx is not null)
            {
                await tx.CommitAsync(cancellationToken);
            }

            return MapLote(lote, cuenta.Nombre, cuenta.Divisa);
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync();
            }
        }
    }

    // V-03.04: sin lote previo, la misma llamada importa y confirma: exige los dos permisos.
    public async Task<ImportacionConfirmarResponse> ConfirmarAsync(Guid usuarioId, string rol, ImportacionConfirmarRequest request, HttpContext httpContext, CancellationToken cancellationToken)
    {
        await EnsureCuentaPermitidaAsync(usuarioId, rol, request.CuentaId ?? Guid.Empty, UserAccessAction.Importar, cancellationToken);
        return await ConfirmarCoreAsync(usuarioId, rol, request, httpContext, cancellationToken, null);
    }

    private async Task<ImportacionConfirmarResponse> ConfirmarCoreAsync(
        Guid usuarioId,
        string rol,
        ImportacionConfirmarRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken,
        IReadOnlyList<FilaValidacionResponse>? persistedValidationRows)
    {
        var cuenta = await EnsureCuentaPermitidaAsync(usuarioId, rol, request.CuentaId ?? Guid.Empty, UserAccessAction.AprobarImportacion, cancellationToken);
        await EnsureLotePerteneceACuentaAsync(request.LoteId, cuenta.Id, cancellationToken);
        EnsureNotPlazoFijoForFormattedImport(cuenta);
        var normalizedMap = NormalizeMap(request.Mapeo);
        var separator = persistedValidationRows is null
            ? ParseRows(request.RawData, request.Separador).Separator
            : ResolveSeparator(request.Separador);
        var validationRows = persistedValidationRows?.ToList() ??
            ValidateRows(ParseRows(request.RawData, request.Separador).Rows, normalizedMap);
        var allowedRowSet = request.FilasAImportar?.ToHashSet() ?? validationRows.Where(r => r.Valida).Select(r => r.Indice).ToHashSet();

        var selectedValidRows = validationRows
            .Where(r => r.Valida && allowedRowSet.Contains(r.Indice))
            .ToList();

        if (selectedValidRows.Count == 0)
        {
            return new ImportacionConfirmarResponse
            {
                FilasProcesadas = validationRows.Count,
                FilasImportadas = 0,
                FilasConError = validationRows.Count(r => !r.Valida),
                Errores = validationRows
                    .Where(r => !r.Valida)
                    .Select(r => new ErrorFilaResponse
                    {
                        FilaIndice = r.Indice,
                        Mensajes = r.Errores
                    })
                    .ToList()
            };
        }

        var now = DateTime.UtcNow;

        var isRelational = _dbContext.Database.IsRelational();
        IDbContextTransaction? tx = null;
        var ownsTransaction = isRelational && _dbContext.Database.CurrentTransaction is null;
        try
        {
            if (ownsTransaction)
            {
                tx = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
            }

            // H7 (Fase 7 del plan de duplicados): el lock por cuenta se toma
            // SIEMPRE en una base de datos relacional, no solo cuando esta
            // operacion abre su propia transaccion. Antes solo se tomaba con
            // ownsTransaction = true, de modo que al confirmar un lote (que
            // abre su transaccion en ConfirmarLoteAsync) la cuenta quedaba sin
            // serializar y dos lotes solapados de la misma cuenta se pisaban:
            // el segundo acababa con un 409 confuso en lugar de omitir las
            // filas ya importadas.
            //
            // pg_advisory_xact_lock es scoped a la transaccion en curso: si
            // esta operacion no es la duena de la transaccion, el lock se toma
            // dentro de la transaccion externa (la del lote) y se libera con
            // su commit o su rollback. El orden de locks es siempre LOTE y
            // despues CUENTA (ConfirmarLoteAsync toma el del lote antes de
            // llamar aqui), asi que no hay deadlock posible.
            if (isRelational)
            {
                var lockBytes = cuenta.Id.ToByteArray();
                var lockKey = BitConverter.ToInt64(lockBytes, 0) ^ BitConverter.ToInt64(lockBytes, 8);
                await _dbContext.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [lockKey], cancellationToken);
            }

        var maxFila = await _dbContext.Extractos
            .IgnoreQueryFilters()
            .Where(e => e.CuentaId == cuenta.Id)
            .Select(e => (int?)e.FilaNumero)
            .MaxAsync(cancellationToken) ?? 0;

        // Number from bottom to top so the upper line in the pasted statement remains the latest/highest row.
        var selectedValidRowsForFilaNumbering = selectedValidRows
            .OrderByDescending(row => row.Indice)
            .ToList();

        // H6 (Fase 5 del plan de duplicados): el contador de ocurrencia se
        // calcula sobre TODAS las filas validas del fichero, no solo sobre las
        // seleccionadas. Asi la huella de una fila no depende de que el usuario
        // la deseleccione, y coincide con CrearLoteAsync (que ya usaba todas
        // las validas). Con todas las filas seleccionadas (el caso normal) las
        // huellas no cambian: solo cambian en imports parciales con filas
        // repetidas, que es el riesgo asumido de esta fase.
        var allValidRows = validationRows.Where(r => r.Valida).ToList();
        var fingerprintsByIndex = BuildImportFingerprints(cuenta.Id, allValidRows);
        var loteHash = BuildImportBatchHash(selectedValidRows, fingerprintsByIndex);

        // H4 (Fase 3 del plan de duplicados): la vista previa y la confirmacion
        // usan el MISMO helper, asi que no pueden discrepar sobre que filas
        // estan repetidas.
        var indicesDuplicados = await DetectarIndicesDuplicadosAsync(cuenta.Id, allValidRows, cancellationToken);

        var rowsToImport = selectedValidRowsForFilaNumbering
            .Where(row => !indicesDuplicados.Contains(row.Indice))
            .Select(row => new ImportRowCandidate(row, fingerprintsByIndex[row.Indice]))
            .ToList();

        var duplicateRows = selectedValidRowsForFilaNumbering.Count - rowsToImport.Count;

        if (rowsToImport.Count == 0)
        {
            if (tx is not null)
            {
                await tx.CommitAsync(cancellationToken);
            }

            return new ImportacionConfirmarResponse
            {
                FilasProcesadas = validationRows.Count,
                FilasImportadas = 0,
                FilasDuplicadas = duplicateRows,
                FilasConError = validationRows.Count(r => !r.Valida),
                Errores = validationRows
                    .Where(r => !r.Valida)
                    .Select(r => new ErrorFilaResponse
                    {
                        FilaIndice = r.Indice,
                        Mensajes = r.Errores
                    })
                    .ToList()
            };
        }

        // R-7: los extractos (hasta 50.000) y sus columnas extra se insertan
        // por bloques, cada uno con su propio SaveChanges, dentro de la
        // transaccion ya abierta: mismo resultado, sin un comando gigante.
        var totalExtractos = 0;
        try
        {
            for (var inicio = 0; inicio < rowsToImport.Count; inicio += TamanoBloqueInsercion)
            {
                var fin = Math.Min(inicio + TamanoBloqueInsercion, rowsToImport.Count);
                var extractos = new List<Extracto>(fin - inicio);
                var extras = new List<ExtractoColumnaExtra>();

                for (var i = inicio; i < fin; i++)
                {
                    var candidate = rowsToImport[i];
                    var row = candidate.Row;
                    maxFila += 1;

                    var fecha = ParseDate(row.Datos["fecha"], out _, out var parsedDate)
                        ? parsedDate
                        : throw new InvalidOperationException("Fila validada sin fecha parseable.");

                    var monto = TryParseDecimalSmart(row.Datos["monto"], out var parsedMonto)
                        ? parsedMonto
                        : throw new InvalidOperationException("Fila validada sin monto parseable.");

                    var saldo = TryParseDecimalSmart(row.Datos["saldo"], out var parsedSaldo)
                        ? parsedSaldo
                        : throw new InvalidOperationException("Fila validada sin saldo parseable.");

                    var extracto = new Extracto
                    {
                        Id = Guid.NewGuid(),
                        CuentaId = cuenta.Id,
                        Fecha = fecha,
                        Concepto = string.IsNullOrWhiteSpace(row.Datos["concepto"]) ? null : row.Datos["concepto"]!.Trim(),
                        Monto = monto,
                        Saldo = saldo,
                        FilaNumero = maxFila,
                        ImportacionFingerprint = candidate.Fingerprint,
                        ImportacionLoteHash = loteHash,
                        ImportacionLoteId = request.LoteId,
                        ImportacionFilaOrigen = row.Indice,
                        FechaImportacion = now,
                        UsuarioCreacionId = usuarioId,
                        FechaCreacion = now
                    };
                    extractos.Add(extracto);

                    foreach (var pair in row.Datos.Where(d => d.Key.StartsWith("extra:", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (string.IsNullOrWhiteSpace(pair.Value))
                        {
                            continue;
                        }

                        var columnName = pair.Key["extra:".Length..];
                        extras.Add(new ExtractoColumnaExtra
                        {
                            Id = Guid.NewGuid(),
                            ExtractoId = extracto.Id,
                            NombreColumna = columnName,
                            Valor = pair.Value!.Trim()
                        });
                    }
                }

                _dbContext.Extractos.AddRange(extractos);
                _dbContext.ExtractosColumnasExtra.AddRange(extras);
                await _dbContext.SaveChangesAsync(cancellationToken);
                totalExtractos += extractos.Count;

                // El bloque ya esta en la BD: se suelta del ChangeTracker para
                // no tener las 50.000 filas vivas a la vez.
                foreach (var extra in extras)
                {
                    _dbContext.Entry(extra).State = EntityState.Detached;
                }

                foreach (var extracto in extractos)
                {
                    _dbContext.Entry(extracto).State = EntityState.Detached;
                }
            }
        }
        catch (DbUpdateException ex) when (IsFilaNumeroUniqueViolation(ex))
        {
            throw new ImportacionException(
                "Otra importacion o alta manual asigno los mismos numeros de fila. Vuelve a validar e importar.",
                StatusCodes.Status409Conflict);
        }
        catch (DbUpdateException ex) when (IsImportFingerprintUniqueViolation(ex))
        {
            throw new ImportacionException(
                "Otra importacion registro algunos de estos movimientos mientras confirmabas. Vuelve a validar: las filas ya importadas apareceran marcadas.",
                StatusCodes.Status409Conflict);
        }

        var auditDetails = JsonSerializer.Serialize(new
        {
            cuenta_id = cuenta.Id,
            cuenta = cuenta.Nombre,
            separador = HumanSeparator(separator),
            filas_procesadas = validationRows.Count,
            filas_importadas = totalExtractos,
            filas_duplicadas = duplicateRows,
            filas_con_error = validationRows.Count(r => !r.Valida),
            lote_hash = loteHash,
            primeras_filas = selectedValidRows.OrderBy(row => row.Indice).Take(5).Select(row => row.Indice).ToArray()
        });
        await _auditService.LogAsync(usuarioId, "importacion_confirmada", "EXTRACTOS", cuenta.Id, httpContext, auditDetails, cancellationToken);

        if (tx is not null)
        {
            await tx.CommitAsync(cancellationToken);
        }

        if (ownsTransaction || !isRelational)
        {
            await EvaluateSaldoAlertSafelyAsync(cuenta.Id, usuarioId, cancellationToken);
        }

        return new ImportacionConfirmarResponse
        {
            FilasProcesadas = validationRows.Count,
            FilasImportadas = totalExtractos,
            FilasDuplicadas = duplicateRows,
            FilasConError = validationRows.Count(r => !r.Valida),
            Errores = validationRows
                .Where(r => !r.Valida)
                .Select(r => new ErrorFilaResponse
                {
                    FilaIndice = r.Indice,
                    Mensajes = r.Errores
                })
                .ToList()
        };
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync();
            }
        }
    }

    public async Task<ImportacionPlazoFijoMovimientoResponse> RegistrarMovimientoPlazoFijoAsync(Guid usuarioId, string rol, ImportacionPlazoFijoMovimientoRequest request, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var cuenta = await EnsureCuentaPermitidaAsync(usuarioId, rol, request.CuentaId ?? Guid.Empty, UserAccessAction.Importar, cancellationToken);
        if (ResolveTipoCuenta(cuenta) != TipoCuenta.PLAZO_FIJO)
        {
            throw new ImportacionException("Esta operacion solo aplica a cuentas de plazo fijo", StatusCodes.Status400BadRequest);
        }

        if (request.Monto <= 0)
        {
            throw new ImportacionException("El monto debe ser mayor que cero", StatusCodes.Status400BadRequest);
        }

        if (request.Fecha == default)
        {
            throw new ImportacionException("La fecha es obligatoria", StatusCodes.Status400BadRequest);
        }

        var tipo = NormalizeMovimientoPlazoFijo(request.TipoMovimiento);
        var signedAmount = tipo == "EGRESO" ? -request.Monto : request.Monto;
        var now = DateTime.UtcNow;

        var isRelational = _dbContext.Database.IsRelational();
        IDbContextTransaction? tx = null;
        try
        {
            if (isRelational)
            {
                tx = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
                var lockBytes = cuenta.Id.ToByteArray();
                var lockKey = BitConverter.ToInt64(lockBytes, 0) ^ BitConverter.ToInt64(lockBytes, 8);
                await _dbContext.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [lockKey], cancellationToken);
            }

        // B-9 (LOTE 5): el saldo anterior se calcula sobre los extractos vivos.
        // Las filas con soft delete (revertidas) no cuentan como saldo vigente.
        var latest = await _dbContext.Extractos
            .Where(e => e.CuentaId == cuenta.Id)
            .OrderByDescending(e => e.FilaNumero)
            .ThenByDescending(e => e.Fecha)
            .Select(e => new { e.Saldo })
            .FirstOrDefaultAsync(cancellationToken);

        // El numero de fila SI sigue incluyendo las filas borradas: no se
        // reutiliza un FilaNumero de un extracto revertido.
        var maxFila = await _dbContext.Extractos
            .IgnoreQueryFilters()
            .Where(e => e.CuentaId == cuenta.Id)
            .Select(e => (int?)e.FilaNumero)
            .MaxAsync(cancellationToken) ?? 0;

        var saldoAnterior = latest?.Saldo ?? 0m;
        var saldoActual = saldoAnterior + signedAmount;
        var concepto = TextNormalization.NormalizeOptionalText(request.Concepto)
            ?? (tipo == "EGRESO" ? "Salida plazo fijo" : "Entrada plazo fijo");

        var extracto = new Extracto
        {
            Id = Guid.NewGuid(),
            CuentaId = cuenta.Id,
            Fecha = request.Fecha,
            Concepto = concepto,
            Monto = signedAmount,
            Saldo = saldoActual,
            FilaNumero = maxFila + 1,
            UsuarioCreacionId = usuarioId,
            FechaCreacion = now
        };

        _dbContext.Extractos.Add(extracto);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsFilaNumeroUniqueViolation(ex))
        {
            throw new ImportacionException(
                "Otra operacion asigno el mismo numero de fila. Vuelve a intentarlo.",
                StatusCodes.Status409Conflict);
        }

        var auditDetails = JsonSerializer.Serialize(new
        {
            cuenta_id = cuenta.Id,
            cuenta = cuenta.Nombre,
            tipo_movimiento = tipo,
            monto = signedAmount,
            saldo_anterior = saldoAnterior,
            saldo_actual = saldoActual
        });
        await _auditService.LogAsync(usuarioId, "importacion_plazo_fijo_movimiento", "EXTRACTOS", cuenta.Id, httpContext, auditDetails, cancellationToken);

        if (tx is not null)
        {
            await tx.CommitAsync(cancellationToken);
        }

        await EvaluateSaldoAlertSafelyAsync(cuenta.Id, usuarioId, cancellationToken);

        return new ImportacionPlazoFijoMovimientoResponse
        {
            ExtractoId = extracto.Id,
            FilaNumero = extracto.FilaNumero,
            Monto = Decimal.Round(signedAmount, 2),
            SaldoAnterior = Decimal.Round(saldoAnterior, 2),
            SaldoActual = Decimal.Round(saldoActual, 2)
        };
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync();
            }
        }
    }

    private async Task<Cuenta> EnsureCuentaPermitidaAsync(Guid usuarioId, string rol, Guid cuentaId, UserAccessAction accion, CancellationToken cancellationToken)
    {
        var cuenta = await _dbContext.Cuentas
            .AsNoTracking()
            .Where(c => c.Id == cuentaId && c.Activa)
            .Where(c => _dbContext.Titulares.Any(t => t.Id == c.TitularId && t.DeletedAt == null))
            .FirstOrDefaultAsync(cancellationToken);

        if (cuenta is null)
        {
            throw new ImportacionException("Cuenta no encontrada o inactiva", StatusCodes.Status404NotFound);
        }

        // S-9/M-3: la regla de cada accion vive en UserAccessService. El ADMIN
        // conserva su bypass (el scope lo marca como IsAdmin).
        var scope = await _userAccessService.GetScopeAsync(usuarioId, rol, cancellationToken);
        if (scope.IsAdmin)
        {
            return cuenta;
        }

        var hasPermission = await _userAccessService.CanCuentaAsync(accion, cuentaId, scope, cancellationToken);
        if (!hasPermission)
        {
            throw new ImportacionException(PermissionDeniedMessage(accion), StatusCodes.Status403Forbidden);
        }

        return cuenta;
    }

    private static string PermissionDeniedMessage(UserAccessAction accion) => accion switch
    {
        // S-3: revertir un lote borra masivamente los extractos del lote.
        UserAccessAction.EliminarLineas => "No tienes permisos para eliminar lineas en esta cuenta",
        UserAccessAction.AprobarImportacion => "No tienes permisos para confirmar importaciones en esta cuenta",
        _ => "No tienes permisos para importar en esta cuenta"
    };

    // V-02.07: request.LoteId llegaba del cliente y se escribia tal cual en
    // Extracto.ImportacionLoteId sin comprobar que el lote fuera de la cuenta
    // autorizada. Un id de lote de otra cuenta etiquetaba el extracto con un
    // lote ajeno, y RevertirLoteAsync borra por ImportacionLoteId: la reversion
    // legitima de ese lote arrastraba tambien las filas etiquetadas de rebote.
    // RLS frena el borrado cruzado para un usuario normal (el USING de
    // extractos_write excluye las cuentas sin permiso de escritura), pero no
    // para un admin, y en cualquier caso el rastro de importacion queda sucio.
    private async Task EnsureLotePerteneceACuentaAsync(Guid? loteId, Guid cuentaId, CancellationToken cancellationToken)
    {
        if (loteId is null)
        {
            return;
        }

        var perteneceALaCuenta = await _dbContext.ImportacionLotes
            .AsNoTracking()
            .AnyAsync(l => l.Id == loteId.Value && l.CuentaId == cuentaId, cancellationToken);

        if (!perteneceALaCuenta)
        {
            throw new ImportacionException("El lote no pertenece a la cuenta indicada", StatusCodes.Status403Forbidden);
        }
    }

    private async Task<ImportacionLoteDetalleResponse> BuildLoteDetalleAsync(ImportacionLote lote, string? cuentaNombre, string? cuentaDivisa, CancellationToken cancellationToken)
    {
        var filas = await _dbContext.ImportacionLoteFilas
            .AsNoTracking()
            .Where(x => x.LoteId == lote.Id)
            .OrderBy(x => x.Indice)
            .ToListAsync(cancellationToken);
        var filaResponses = filas.Select(MapLoteFila).ToList();
        var validationRows = filaResponses.Select(x => new FilaValidacionResponse
        {
            Indice = x.Indice,
            Valida = x.Valida,
            Datos = x.Datos,
            Errores = x.Errores,
            Advertencias = x.Advertencias
        }).ToList();

        // Un lote cerrado (confirmado o revertido) ya no se puede confirmar: sus
        // filas confirmadas estan en la cuenta y saldrian todas como "se
        // omitiran al importar", que es falso. Solo se conserva el aviso de
        // orden (B-17), como antes de H1/H4.
        var loteCerrado = lote.Estado is "confirmado" or "revertido" or "descartado";

        // H4 (Fase 3 del plan de duplicados): mismas reglas que en ValidarAsync,
        // con el mismo helper, para que la vista previa del lote no discrepe
        // de la confirmacion.
        var indicesDuplicados = loteCerrado
            ? new HashSet<int>()
            : await DetectarIndicesDuplicadosAsync(
                lote.CuentaId,
                validationRows.Where(x => x.Valida).ToList(),
                cancellationToken);

        // H1 (Fase 2) + H4 (Fase 3): mismas reglas que en ValidarAsync, con
        // el mismo helper, para que la vista previa del lote no discrepe de la
        // confirmacion.
        var advertencias = loteCerrado
            ? DetectarOrdenDeFilas(validationRows)
            : await ConstruirAdvertenciasFicheroAsync(
                lote.CuentaId,
                validationRows,
                indicesDuplicados,
                cancellationToken);

        return new ImportacionLoteDetalleResponse
        {
            Lote = MapLote(lote, cuentaNombre, cuentaDivisa),
            Mapeo = ParseMapeoJson(lote.MapeoJson) ?? new MapeoColumnasRequest(),
            Validacion = new ImportacionValidarResponse
            {
                FilasOk = filaResponses.Count(x => x.Valida),
                FilasError = filaResponses.Count(x => !x.Valida),
                SeparadorDetectado = lote.Separador,
                Advertencias = advertencias,
                IndicesDuplicados = indicesDuplicados.OrderBy(x => x).ToList(),
                Filas = validationRows,
                Errores = filaResponses
                    .Where(x => !x.Valida)
                    .Select(x => new ErrorFilaResponse
                    {
                        FilaIndice = x.Indice,
                        Mensajes = x.Errores
                    })
                    .ToList()
            }
        };
    }

    private static ImportacionLoteResponse MapLote(ImportacionLote lote, string? cuentaNombre, string? cuentaDivisa = null)
    {
        var resumen = ParseLoteResumen(lote.ResumenJson);
        // V-02-06 (HIGH-1): el resumen persistido por CrearLoteAsync ya trae
        // cuenta/esperada/mismatch; el parametro cuentaDivisa cubre el listado
        // paginado donde no queremos volver a la BD para rellenar el campo.
        var divisaCuenta = !string.IsNullOrWhiteSpace(cuentaDivisa)
            ? cuentaDivisa
            : resumen.DivisaCuenta;
        return new ImportacionLoteResponse
        {
            Id = lote.Id,
            CuentaId = lote.CuentaId,
            CuentaNombre = cuentaNombre,
            UsuarioCreadorId = lote.UsuarioCreadorId,
            TipoOrigen = lote.TipoOrigen,
            NombreArchivo = lote.NombreArchivo,
            TamanioBytes = lote.TamanioBytes,
            Sha256 = lote.Sha256,
            Separador = lote.Separador,
            LoteHash = lote.LoteHash,
            Estado = lote.Estado,
            FilasTotal = lote.FilasTotal,
            FilasValidas = lote.FilasValidas,
            FilasError = lote.FilasError,
            FilasAdvertencia = lote.FilasAdvertencia,
            AdvertenciasAceptadas = lote.AdvertenciasAceptadas,
            FechaCreacion = lote.FechaCreacion,
            FechaConfirmacion = lote.FechaConfirmacion,
            ConfirmadoPorId = lote.ConfirmadoPorId,
            FechaReversion = lote.FechaReversion,
            RevertidoPorId = lote.RevertidoPorId,
            // V-02.06 (HIGH-1, bloqueante): campos nuevos
            DivisaMismatch = resumen.DivisaMismatch,
            DivisaCuenta = divisaCuenta ?? string.Empty,
            DivisaEsperada = resumen.DivisaEsperada
        };
    }

    private readonly record struct LoteResumen(bool DivisaMismatch, string? DivisaCuenta, string? DivisaEsperada);

    private static LoteResumen ParseLoteResumen(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return default;
        }
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var mismatch = false;
            var cuenta = (string?)null;
            var esperada = (string?)null;
            if (root.TryGetProperty("divisa_mismatch", out var mismatchEl) &&
                (mismatchEl.ValueKind == JsonValueKind.True || mismatchEl.ValueKind == JsonValueKind.False))
            {
                mismatch = mismatchEl.GetBoolean();
            }
            if (root.TryGetProperty("divisa_cuenta", out var cuentaEl) && cuentaEl.ValueKind == JsonValueKind.String)
            {
                cuenta = cuentaEl.GetString();
            }
            if (root.TryGetProperty("divisa_esperada", out var esperadaEl) && esperadaEl.ValueKind == JsonValueKind.String)
            {
                esperada = esperadaEl.GetString();
            }
            return new LoteResumen(mismatch, cuenta, esperada);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static ImportacionLoteFilaResponse MapLoteFila(ImportacionLoteFila fila)
    {
        return new ImportacionLoteFilaResponse
        {
            Id = fila.Id,
            LoteId = fila.LoteId,
            Indice = fila.Indice,
            Valida = fila.Valida,
            SeleccionadaDefault = fila.SeleccionadaDefault,
            Estado = fila.Estado,
            Datos = ParseJsonDictionary(fila.DatosJson),
            Errores = ParseJsonList(fila.ErroresJson),
            Advertencias = ParseJsonList(fila.AdvertenciasJson),
            Fingerprint = fila.Fingerprint
        };
    }

    private static string ResolveLoteFilaEstado(FilaValidacionResponse row)
    {
        if (!row.Valida)
        {
            return "error";
        }

        return row.Advertencias.Count > 0 ? "advertencia" : "validada";
    }

    private static string NormalizeTipoOrigen(string? raw)
    {
        var normalized = (raw ?? "PEGADO").Trim().ToUpperInvariant();
        return normalized == "ARCHIVO" ? "ARCHIVO" : "PEGADO";
    }

    private static Dictionary<string, string?> ParseJsonDictionary(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string?>>(rawJson, SnakeCaseJsonOptions)
                   ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static IReadOnlyList<string> ParseJsonList(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(rawJson, SnakeCaseJsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static char ResolveSeparator(string? separator)
    {
        return separator?.Trim().ToLowerInvariant() switch
        {
            "tab" or "\\t" or "t" => '\t',
            "comma" or "," => ',',
            "semicolon" or ";" => ';',
            _ => '\t'
        };
    }

    private static string? NormalizeIdempotencyKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim();
        if (normalized.Length > 128 || normalized.Any(ch => char.IsControl(ch)))
        {
            throw new ImportacionException("Idempotency-Key no es valida", StatusCodes.Status400BadRequest);
        }
        return normalized;
    }

    private void AddAdminNotification(string tipo, string mensaje, object details)
    {
        _dbContext.NotificacionesAdmin.Add(new NotificacionAdmin
        {
            Id = Guid.NewGuid(),
            Tipo = tipo,
            Mensaje = mensaje,
            Fecha = DateTime.UtcNow,
            DetallesJson = JsonSerializer.Serialize(details, SnakeCaseJsonOptions)
        });
    }

    /// <summary>
    /// Clasifica el fallo de una confirmacion: true si la causa (la excepcion o
    /// cualquiera de sus InnerException) es un error interno de Npgsql/PostgreSQL
    /// distinto de un conflicto de unicidad (23505), que ya responde con su
    /// propio 409.
    /// </summary>
    internal static bool EsErrorDeBaseDeDatos(Exception exception)
    {
        for (Exception? actual = exception; actual is not null; actual = actual.InnerException)
        {
            if (actual is PostgresException postgresException)
            {
                if (postgresException.SqlState != PostgresErrorCodes.UniqueViolation)
                {
                    return true;
                }

                continue;
            }

            if (actual is NpgsqlException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFilaNumeroUniqueViolation(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException postgresException &&
               postgresException.SqlState == PostgresErrorCodes.UniqueViolation &&
               string.Equals(postgresException.ConstraintName, "ix_extractos_cuenta_id_fila_numero", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsImportFingerprintUniqueViolation(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException postgresException &&
               postgresException.SqlState == PostgresErrorCodes.UniqueViolation &&
               string.Equals(postgresException.ConstraintName, "ix_extractos_cuenta_id_importacion_fingerprint", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsImportacionIdempotencyUniqueViolation(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException postgresException &&
               postgresException.SqlState == PostgresErrorCodes.UniqueViolation &&
               string.Equals(
                   postgresException.ConstraintName,
                   "ix_importacion_lotes_usuario_creador_id_idempotency_key",
                   StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// H4 (Fase 3 del plan de duplicados): devuelve los indices de las filas
    /// que ya estan en la cuenta y se omitiran al importar.
    /// Las huellas se calculan sobre TODAS las filas validas (Fase 5), de modo
    /// que la deteccion no depende de que el usuario Seleccione la fila.
    /// La consulta de la base de datos va aqui dentro: la Fase 4 engancha en
    /// este mismo metodo la comparacion por contenido de las lineas sin huella.
    /// </summary>
    private async Task<HashSet<int>> DetectarIndicesDuplicadosAsync(
        Guid cuentaId,
        IReadOnlyList<FilaValidacionResponse> filasValidas,
        CancellationToken ct)
    {
        var indicesDuplicados = new HashSet<int>();
        if (filasValidas.Count == 0)
        {
            return indicesDuplicados;
        }

        var fingerprintsV3ByIndex = BuildImportFingerprints(cuentaId, filasValidas);
        // H5 (Fase 6 del plan de duplicados): durante la transicion se
        // comparan las DOS huellas de cada fila. La v3 es la que se inserta;
        // la v2 (la historica) solo sirve para reconocer las filas que ya
        // estaban guardadas antes de esta fase. Las huellas v2 ya guardadas
        // NO se recalculan ni se reescriben.
        var fingerprintsV2ByIndex = BuildLegacyImportFingerprintsV2(cuentaId, filasValidas);

        var candidates = filasValidas
            .OrderByDescending(row => row.Indice)
            .Select(row => (
                row.Indice,
                FingerprintV3: fingerprintsV3ByIndex[row.Indice],
                FingerprintV2: fingerprintsV2ByIndex[row.Indice]))
            .ToList();

        var candidateFingerprints = candidates
            .SelectMany(x => new[] { x.FingerprintV3, x.FingerprintV2 })
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // B-3 (LOTE 5): los extractos con soft delete NO cuentan como duplicados.
        // Sin IgnoreQueryFilters el filtro global de AppDbContext deja fuera las
        // filas revertidas, de modo que un lote revertido se puede reimportar.
        // El indice unico de huella tambien debe filtrar deleted_at (lo resuelve
        // la parte de base de datos de B-3, en AppDbContext + Migrations).
        // R2: la consulta va troceada en bloques de 1.000 (la doble comparacion
        // duplica la lista de candidatos). El conjunto de duplicados es el
        // mismo que con una sola consulta.
        var existingFingerprints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bloque in TrocearLista(candidateFingerprints, TamanoBloqueConsulta))
        {
            var encontrados = await _dbContext.Extractos
                .AsNoTracking()
                .Where(e => e.CuentaId == cuentaId &&
                            e.ImportacionFingerprint != null &&
                            bloque.Contains(e.ImportacionFingerprint))
                .Select(e => e.ImportacionFingerprint!)
                .ToListAsync(ct);

            existingFingerprints.UnionWith(encontrados);
        }

        var batchFingerprintSet = new HashSet<string>(StringComparer.Ordinal);

        foreach (var candidate in candidates)
        {
            // Repetidas dentro del propio fichero: la primera gana y las demas
            // se omiten, igual que hacia el batchFingerprintSet de antes.
            // El Add se hace siempre (sin cortocircuito): si la fila ya estaba
            // en la BD por su huella v2, su gemela del fichero (misma huella v3)
            // no debe colarse como nueva.
            var repetidaEnFichero = !batchFingerprintSet.Add(candidate.FingerprintV3);

            // H5: es duplicada si esta en la BD con la huella v3 O con la v2.
            var duplicadaEnBd = existingFingerprints.Contains(candidate.FingerprintV3) ||
                                existingFingerprints.Contains(candidate.FingerprintV2);

            if (duplicadaEnBd || repetidaEnFichero)
            {
                indicesDuplicados.Add(candidate.Indice);
            }
        }

        // H2 (Fase 4 del plan de duplicados): las lineas sin huella (creadas a
        // mano o importadas antes de la migracion) no se detectan por huella.
        // Se comparan por contenido contra las lineas vivas de la cuenta que
        // tampoco tienen huella (D3: sin backfill).
        await DetectarDuplicadosPorContenidoAsync(cuentaId, filasValidas, indicesDuplicados, ct);

        return indicesDuplicados;
    }

    /// <summary>
    /// H2 (Fase 4 del plan de duplicados): compara por contenido las filas del
    /// fichero que NO coincidieron por huella con las lineas vivas de la
    /// cuenta que tampoco tienen huella.
    /// La clave es (fecha, monto, saldo, concepto normalizado). El saldo
    /// forma parte de la clave porque una linea tecleada a mano puede tener un
    /// saldo distinto del del banco, y es preferible importar de mas y verlo
    /// en el aviso de continuidad que perder un movimiento (plan, 5.2).
    /// Las ocurrencias se consumen de una en una: si en la cuenta hay una
    /// linea sin huella con ese contenido y en el fichero hay dos iguales,
    /// solo la primera del fichero queda marcada como duplicada.
    /// </summary>
    private async Task DetectarDuplicadosPorContenidoAsync(
        Guid cuentaId,
        IReadOnlyList<FilaValidacionResponse> filasValidas,
        HashSet<int> indicesDuplicados,
        CancellationToken ct)
    {
        var candidatos = new List<(int Indice, DateOnly Fecha, decimal Monto, decimal Saldo, string Concepto)>();
        foreach (var row in filasValidas.OrderBy(row => row.Indice))
        {
            // Una fila ya marcada por huella no vuelve a compararse: no se
            // cuenta dos veces.
            if (indicesDuplicados.Contains(row.Indice))
            {
                continue;
            }

            if (!ParseDate(row.Datos.GetValueOrDefault("fecha"), out _, out var fecha) ||
                !TryParseDecimalSmart(row.Datos.GetValueOrDefault("monto"), out var monto) ||
                !TryParseDecimalSmart(row.Datos.GetValueOrDefault("saldo"), out var saldo))
            {
                continue;
            }

            // La columna es numeric(18,4) y la huella usa "0.####": se redondea
            // a 4 decimales para que un importe con mas decimales en el fichero
            // case con la linea guardada.
            candidatos.Add((
                row.Indice,
                fecha,
                Decimal.Round(monto, 4),
                Decimal.Round(saldo, 4),
                // H5 (Fase 6): el concepto se normaliza con la v3 (mayusculas
                // y sin diacriticos) en LOS DOS lados: fichero y base de datos.
                NormalizeConceptoForFingerprintV3(row.Datos.GetValueOrDefault("concepto"))));
        }

        if (candidatos.Count == 0)
        {
            return;
        }

        var fechas = candidatos.Select(x => x.Fecha).Distinct().ToList();

        // Una consulta por bloque de fechas: en SQL solo se acota por fecha;
        // monto, saldo y concepto se comparan en memoria. El filtro global de
        // soft delete ya deja fuera las lineas revertidas (AGENTS.md seccion 12).
        // R2: las fechas tambien van en un Contains, asi que se trocean; el
        // conjunto de duplicados es el mismo que con una sola consulta.
        var disponibles = new Dictionary<(DateOnly, decimal, decimal, string), int>();
        foreach (var bloque in TrocearLista(fechas, TamanoBloqueConsulta))
        {
            var lineasSinHuella = await _dbContext.Extractos
                .AsNoTracking()
                .Where(e => e.CuentaId == cuentaId &&
                            e.ImportacionFingerprint == null &&
                            bloque.Contains(e.Fecha))
                .Select(e => new { e.Fecha, e.Monto, e.Saldo, e.Concepto })
                .ToListAsync(ct);

            // Contador por clave de contenido: cada linea de la cuenta sin huella
            // consume una fila del fichero, y solo una.
            foreach (var linea in lineasSinHuella)
            {
                var clave = (linea.Fecha, Decimal.Round(linea.Monto, 4), Decimal.Round(linea.Saldo, 4), NormalizeConceptoForFingerprintV3(linea.Concepto));
                disponibles[clave] = disponibles.GetValueOrDefault(clave) + 1;
            }
        }

        foreach (var candidato in candidatos)
        {
            var clave = (candidato.Fecha, candidato.Monto, candidato.Saldo, candidato.Concepto);
            if (!disponibles.TryGetValue(clave, out var restantes) || restantes <= 0)
            {
                continue;
            }

            disponibles[clave] = restantes - 1;
            indicesDuplicados.Add(candidato.Indice);
        }
    }

    /// <summary>
    /// H5 (Fase 6 del plan de duplicados): huellas v3. El concepto se
    /// normaliza con mayusculas y sin diacriticos, de modo que "Comision" y
    /// "COMISION" dan la misma huella. Esta es la huella que se inserta y la
    /// que entra en el hash del lote.
    /// </summary>
    private static Dictionary<int, string> BuildImportFingerprints(Guid cuentaId, IEnumerable<FilaValidacionResponse> rows)
    {
        var result = new Dictionary<int, string>();
        var occurrenceByContent = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var row in rows.OrderBy(row => row.Indice))
        {
            var contentFingerprint = BuildImportContentFingerprint(cuentaId, row, conceptoV3: true);
            occurrenceByContent.TryGetValue(contentFingerprint, out var occurrence);
            occurrence += 1;
            occurrenceByContent[contentFingerprint] = occurrence;
            result[row.Indice] = BuildImportFingerprint(cuentaId, contentFingerprint, occurrence);
        }

        return result;
    }

    /// <summary>
    /// H5 (Fase 6): huellas v2, las historicas. Solo sirven para COMPARAR con
    /// las filas que ya estaban guardadas antes de esta fase; nunca se
    /// insertan. El contenido se calcula con la normalizacion antigua para
    /// que la huella coincida exactamente con la que se guardo.
    /// </summary>
    private static Dictionary<int, string> BuildLegacyImportFingerprintsV2(Guid cuentaId, IEnumerable<FilaValidacionResponse> rows)
    {
        var result = new Dictionary<int, string>();
        var occurrenceByContent = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var row in rows.OrderBy(row => row.Indice))
        {
            var contentFingerprint = BuildImportContentFingerprint(cuentaId, row, conceptoV3: false);
            occurrenceByContent.TryGetValue(contentFingerprint, out var occurrence);
            occurrence += 1;
            occurrenceByContent[contentFingerprint] = occurrence;
            result[row.Indice] = BuildLegacyImportFingerprintV2(cuentaId, contentFingerprint, occurrence);
        }

        return result;
    }

    private static string BuildImportBatchHash(IEnumerable<FilaValidacionResponse> rows, IReadOnlyDictionary<int, string> fingerprintsByIndex)
    {
        var canonicalRows = rows
            .OrderBy(row => row.Indice)
            .Select(row => fingerprintsByIndex[row.Indice]);
        return Sha256Hex(string.Join('\n', canonicalRows));
    }

    private static string BuildImportFingerprint(Guid cuentaId, string contentFingerprint, int occurrence)
    {
        return Sha256Hex($"v3|{cuentaId:N}|{contentFingerprint}|{occurrence.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// H5 (Fase 6): huella v2, la historica. Solo para comparar con lo que ya
    /// estaba guardado; no se inserta nunca.
    /// </summary>
    private static string BuildLegacyImportFingerprintV2(Guid cuentaId, string contentFingerprint, int occurrence)
    {
        return Sha256Hex($"v2|{cuentaId:N}|{contentFingerprint}|{occurrence.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// Contenido de la huella. El prefijo "content-v1|" se mantiene a proposito:
    /// el versionado va en la huella final ("v2|" / "v3|"), y cambiar el
    /// prefijo del contenido invalidaria TODAS las huellas ya guardadas, no
    /// solo las del concepto. Lo unico que cambia en la v3 es la normalizacion
    /// del concepto.
    /// </summary>
    private static string BuildImportContentFingerprint(Guid cuentaId, FilaValidacionResponse row, bool conceptoV3)
    {
        var builder = new StringBuilder();
        builder.Append("content-v1|");
        builder.Append(cuentaId.ToString("N"));
        builder.Append('|');
        builder.Append(NormalizeDateForFingerprint(row.Datos.GetValueOrDefault("fecha")));
        builder.Append('|');
        builder.Append(NormalizeDecimalForFingerprint(row.Datos.GetValueOrDefault("monto")));
        builder.Append('|');
        builder.Append(NormalizeDecimalForFingerprint(row.Datos.GetValueOrDefault("saldo")));
        builder.Append('|');
        builder.Append(conceptoV3
            ? NormalizeConceptoForFingerprintV3(row.Datos.GetValueOrDefault("concepto"))
            : NormalizeTextForFingerprint(row.Datos.GetValueOrDefault("concepto")));

        return Sha256Hex(builder.ToString());
    }

    private Task EvaluateSaldoAlertAsync(Guid cuentaId, Guid actorUserId, CancellationToken cancellationToken)
    {
        return _alertaService?.EvaluateSaldoPostAsync(cuentaId, actorUserId, cancellationToken) ?? Task.CompletedTask;
    }

    private async Task EvaluateSaldoAlertSafelyAsync(Guid cuentaId, Guid actorUserId, CancellationToken cancellationToken)
    {
        try
        {
            await EvaluateSaldoAlertAsync(cuentaId, actorUserId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // La importacion ya esta confirmada y, en PostgreSQL, su transaccion
            // ya se ha comprometido. Una alerta secundaria no puede convertir
            // un exito persistido en un falso fallo ni marcar el lote como error.
            _logger.LogError(ex, "Fallo la evaluacion de alerta posterior a importacion para cuenta {CuentaId}", cuentaId);
        }
    }

    private static string NormalizeDateForFingerprint(string? raw)
    {
        return ParseDate(raw, out _, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : NormalizeTextForFingerprint(raw);
    }

    private static string NormalizeDecimalForFingerprint(string? raw)
    {
        return TryParseDecimalSmart(raw, out var value)
            ? value.ToString("0.####", CultureInfo.InvariantCulture)
            : NormalizeTextForFingerprint(raw);
    }

    private static string NormalizeTextForFingerprint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var parts = raw.Trim()
            .Replace("\u00A0", " ", StringComparison.Ordinal)
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(' ', parts);
    }

    /// <summary>
    /// H5 (Fase 6 del plan de duplicados): normalizacion v3 del concepto.
    /// Trim, colapsa espacios, mayusculas (invariant) y sin diacriticos, de
    /// modo que "Comision mantenimiento" y "COMISION  MANTENIMIENTO" den la
    /// misma huella. La normalizacion antigua (NormalizeTextForFingerprint)
    /// se sigue usando para el fallback de fecha, monto y saldo no parseables.
    /// </summary>
    private static string NormalizeConceptoForFingerprintV3(string? raw)
    {
        var texto = NormalizeTextForFingerprint(raw).ToUpperInvariant();
        if (texto.Length == 0)
        {
            return string.Empty;
        }

        var descompuesto = texto.Normalize(NormalizationForm.FormD);
        var limpio = new StringBuilder(descompuesto.Length);
        foreach (var caracter in descompuesto)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(caracter) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            limpio.Append(caracter);
        }

        return limpio.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// R2: trocea una lista en bloques de tamano fijo. Se usa para las listas
    /// que van a un Contains en SQL (huellas candidatas y fechas), porque
    /// PostgreSQL admite como maximo 65.535 parametros por consulta.
    /// </summary>
    private static IEnumerable<List<T>> TrocearLista<T>(List<T> items, int tamano)
    {
        for (var inicio = 0; inicio < items.Count; inicio += tamano)
        {
            yield return items.GetRange(inicio, Math.Min(tamano, items.Count - inicio));
        }
    }

    private static string Sha256Hex(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private async Task<bool> TryAcquireAdvisoryXactLockAsync(string lockKey, CancellationToken cancellationToken)
    {
        // V-02-05 (MED-14): pg_advisory_xact_lock scoped a la transaccion actual.
        // Devuelve true si el lock se acquired inmediatamente, false si otro proceso lo tiene.
        // Usamos hashtext para convertir el string a bigint.
        try
        {
            // B-3 (LOTE 5): pg_try_advisory_xact_lock devuelve BOOLEAN. Leerlo
            // como int hacia que Npgsql lanzase InvalidCastException ("Reading
            // as 'System.Int32' is not supported for fields having DataTypeName
            // 'boolean'"), el catch fail-closed devolvia false y la
            // confirmacion de un lote respondia SIEMPRE 409 "El lote esta
            // siendo procesado por otra operacion" contra PostgreSQL real:
            // el camino de reimportar un lote revertido era inutilizable.
            var result = await _dbContext.Database
                .SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(hashtext({0})) AS \"Value\"", lockKey)
                .ToListAsync(cancellationToken);
            return result.Count > 0 && result[0];
        }
        catch (Exception ex)
        {
            // V-02.08: antes el catch devolvia true (fail-open) para no romper los
            // tests InMemory. En produccion eso desactivaba en silencio la
            // proteccion contra doble confirmacion ante cualquier error real de BD.
            // Ahora: fail-closed si la BD es relacional (no se confirma el lote) y
            // tolerante solo con providers en memoria.
            if (_dbContext.Database.IsRelational())
            {
                _logger.LogError(ex, "No se pudo adquirir el advisory lock de confirmacion para {LockKey}; se bloquea la confirmacion (fail-closed)", lockKey);
                return false;
            }

            return true; // provider InMemory: no hay advisory locks que adquirir
        }
    }

    private const int MaxContenidoOriginalBytes = 2 * 1024;

    internal static string TruncarContenidoOriginal(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;
        // Un char UTF-16 ocupa al menos un byte UTF-8, asi que recortando antes a
        // MaxContenidoOriginalBytes caracteres el ajuste fino ya no recorre los
        // 5 MB del fichero: antes recontaba y copiaba la cadena entera por cada
        // caracter quitado (O(n^2)) y la peticion se colgaba.
        var truncated = raw.Length > MaxContenidoOriginalBytes ? raw[..MaxContenidoOriginalBytes] : raw;
        if (truncated.Length == raw.Length && System.Text.Encoding.UTF8.GetByteCount(truncated) <= MaxContenidoOriginalBytes)
        {
            return raw;
        }

        // Truncar preservando el mayor numero de caracteres UTF-8 validos.
        while (System.Text.Encoding.UTF8.GetByteCount(truncated) > MaxContenidoOriginalBytes && truncated.Length > 0)
        {
            truncated = truncated[..^1];
        }

        // El corte puede caer en mitad de un par subrogado (emoji): un
        // subrogado suelto no es texto valido.
        if (truncated.Length > 0 && char.IsHighSurrogate(truncated[^1]))
        {
            truncated = truncated[..^1];
        }

        return truncated + $"... [truncado a {MaxContenidoOriginalBytes} bytes; ver hash en Notas]";
    }

    private static string? BuildDivisaMismatchNota(string cuentaDivisa, string? divisaEsperada)
    {
        if (string.IsNullOrWhiteSpace(divisaEsperada))
        {
            return null;
        }
        var normalized = divisaEsperada.Trim().ToUpperInvariant();
        if (string.Equals(normalized, cuentaDivisa, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return $"divisa_mismatch: archivo={normalized} cuenta={cuentaDivisa}";
    }

    private static void EnsureNotPlazoFijoForFormattedImport(Cuenta cuenta)
    {
        if (ResolveTipoCuenta(cuenta) == TipoCuenta.PLAZO_FIJO)
        {
            throw new ImportacionException("Las cuentas de plazo fijo solo permiten anadir o sacar dinero sin formato de importacion", StatusCodes.Status400BadRequest);
        }
    }

    private static TipoCuenta ResolveTipoCuenta(Cuenta cuenta) =>
        cuenta.TipoCuenta == TipoCuenta.NORMAL && cuenta.EsEfectivo
            ? TipoCuenta.EFECTIVO
            : cuenta.TipoCuenta;

    private static string NormalizeMovimientoPlazoFijo(string? raw)
    {
        var normalized = (raw ?? string.Empty).Trim().ToUpperInvariant();
        return normalized switch
        {
            "INGRESO" or "ENTRADA" or "ADD" or "ANADIR" => "INGRESO",
            "EGRESO" or "SALIDA" or "REMOVE" or "SACAR" => "EGRESO",
            _ => throw new ImportacionException("Tipo de movimiento invalido", StatusCodes.Status400BadRequest)
        };
    }

    private static MapeoColumnasRequest NormalizeMap(MapeoColumnasRequest? map)
    {
        if (map is null)
        {
            throw new ImportacionException("El mapeo de columnas es obligatorio", StatusCodes.Status400BadRequest);
        }

        var tipoMonto = NormalizeTipoMonto(map.TipoMonto);
        var normalized = new MapeoColumnasRequest
        {
            TipoMonto = tipoMonto,
            Fecha = map.Fecha,
            Concepto = map.Concepto,
            Monto = map.Monto,
            Ingreso = map.Ingreso,
            Egreso = map.Egreso,
            Saldo = map.Saldo,
            ColumnasExtra = (map.ColumnasExtra ?? [])
                .Select(extra => new MapeoColumnaExtraRequest
                {
                    Nombre = extra.Nombre?.Trim() ?? string.Empty,
                    Indice = extra.Indice,
                    Etiqueta = extra.Etiqueta?.Trim()
                })
                .ToList()
        };

        var baseFields = tipoMonto switch
        {
            "dos_columnas" => new[]
            {
                ("fecha", normalized.Fecha),
                ("concepto", normalized.Concepto),
                ("ingreso", RequireColumnIndex(normalized.Ingreso, "ingreso")),
                ("egreso", RequireColumnIndex(normalized.Egreso, "egreso")),
                ("saldo", normalized.Saldo)
            },
            "tres_columnas" => new[]
            {
                ("fecha", normalized.Fecha),
                ("concepto", normalized.Concepto),
                ("ingreso", RequireColumnIndex(normalized.Ingreso, "ingreso")),
                ("egreso", RequireColumnIndex(normalized.Egreso, "egreso")),
                ("monto", RequireColumnIndex(normalized.Monto, "monto")),
                ("saldo", normalized.Saldo)
            },
            _ => new[]
            {
                ("fecha", normalized.Fecha),
                ("concepto", normalized.Concepto),
                ("monto", RequireColumnIndex(normalized.Monto, "monto")),
                ("saldo", normalized.Saldo)
            }
        };

        var usedIndices = new Dictionary<int, string>();
        if (normalized.ColumnasExtra.Count > MaxExtraColumns)
        {
            throw new ImportacionException($"El mapeo no puede incluir mas de {MaxExtraColumns} columnas extra", StatusCodes.Status400BadRequest);
        }

        foreach (var (fieldName, index) in baseFields)
        {
            ValidateColumnIndex(index, fieldName);
            if (!usedIndices.TryAdd(index, fieldName))
            {
                throw new ImportacionException($"Índice de columna duplicado en mapeo ({index + 1})", StatusCodes.Status400BadRequest);
            }
        }

        var extraClaves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extra in normalized.ColumnasExtra)
        {
            if (string.IsNullOrWhiteSpace(extra.Nombre))
            {
                throw new ImportacionException("El nombre de columna extra es obligatorio", StatusCodes.Status400BadRequest);
            }

            if (extra.Nombre.Length > MaxExtraColumnNameLength)
            {
                throw new ImportacionException($"El nombre de columna extra no puede superar {MaxExtraColumnNameLength} caracteres", StatusCodes.Status400BadRequest);
            }

            if (!string.IsNullOrWhiteSpace(extra.Etiqueta) && extra.Etiqueta.Trim().Length > MaxExtraColumnNameLength)
            {
                throw new ImportacionException($"La etiqueta de columna extra no puede superar {MaxExtraColumnNameLength} caracteres", StatusCodes.Status400BadRequest);
            }

            ValidateColumnIndex(extra.Indice, $"extra:{extra.ClaveAlmacenamiento}");
            if (!usedIndices.TryAdd(extra.Indice, $"extra:{extra.ClaveAlmacenamiento}"))
            {
                throw new ImportacionException($"Índice de columna duplicado en mapeo ({extra.Indice + 1})", StatusCodes.Status400BadRequest);
            }

            if (!extraClaves.Add(extra.ClaveAlmacenamiento))
            {
                throw new ImportacionException(
                    $"Clave de columna extra duplicada ({extra.ClaveAlmacenamiento}). Dos columnas con la misma etiqueta generarían la misma columna en extractos.",
                    StatusCodes.Status400BadRequest);
            }
        }

        return normalized;
    }

    private static string NormalizeTipoMonto(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "una_columna";
        }

        var normalized = raw.Trim().ToLowerInvariant();
        if (normalized is "una_columna" or "dos_columnas" or "tres_columnas")
        {
            return normalized;
        }

        throw new ImportacionException("Tipo de monto invalido", StatusCodes.Status400BadRequest);
    }

    private static int RequireColumnIndex(int? index, string fieldName)
    {
        if (!index.HasValue)
        {
            throw new ImportacionException($"El indice de {fieldName} es obligatorio", StatusCodes.Status400BadRequest);
        }

        return index.Value;
    }

    private static void ValidateColumnIndex(int index, string fieldName)
    {
        if (index < 0)
        {
            throw new ImportacionException($"El índice de {fieldName} debe ser >= 0", StatusCodes.Status400BadRequest);
        }
    }

    private static (IReadOnlyList<string[]> Rows, char Separator) ParseRows(string rawData, string? separatorHint)
    {
        if (string.IsNullOrWhiteSpace(rawData))
        {
            throw new ImportacionException("El archivo no tiene filas importables.", StatusCodes.Status400BadRequest);
        }

        if (rawData.Length > MaxRawDataLength)
        {
            throw new ImportacionException("El archivo pegado supera el limite de 5 MB", StatusCodes.Status413PayloadTooLarge);
        }

        var normalizedRawData = rawData.TrimStart('\uFEFF');

        var lines = normalizedRawData
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();

        if (lines.Count == 0)
        {
            throw new ImportacionException("No hay filas válidas para importar", StatusCodes.Status400BadRequest);
        }

        if (lines.Count > MaxRows)
        {
            throw new ImportacionException($"La importacion supera el limite de {MaxRows} filas", StatusCodes.Status413PayloadTooLarge);
        }

        var separator = ParseSeparator(separatorHint, lines);
        var rows = lines.Select(line => ParseDelimitedLine(line, separator).ToArray()).ToList();
        return (rows, separator);
    }

    private static char ParseSeparator(string? separatorHint, IReadOnlyList<string> lines)
    {
        if (!string.IsNullOrWhiteSpace(separatorHint))
        {
            var normalized = separatorHint.Trim().ToLowerInvariant();
            return normalized switch
            {
                "tab" or "\\t" or "t" => '\t',
                "comma" or "," => ',',
                "semicolon" or ";" => ';',
                _ => DetectSeparator(lines)
            };
        }

        return DetectSeparator(lines);
    }

    private static char DetectSeparator(IReadOnlyList<string> lines)
    {
        var sample = lines.Take(5).ToList();
        var candidates = new[] { '\t', ';', ',' };

        var best = candidates
            .Select(c => new
            {
                Separator = c,
                Score = sample.Sum(line => line.Count(ch => ch == c)),
                NonZero = sample.Count(line => line.Contains(c))
            })
            .OrderByDescending(x => x.NonZero)
            .ThenByDescending(x => x.Score)
            .First();

        return best.NonZero == 0 ? '\t' : best.Separator;
    }

    private static List<string> ParseDelimitedLine(string line, char separator)
    {
        var values = new List<string>();
        var sb = new StringBuilder();
        var insideQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];

            if (ch == '"')
            {
                if (insideQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    EnsureImportedCellLength(sb.Length);
                    i++;
                    continue;
                }

                insideQuotes = !insideQuotes;
                continue;
            }

            if (ch == separator && !insideQuotes)
            {
                values.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }

            sb.Append(ch);
            EnsureImportedCellLength(sb.Length);
        }

        values.Add(sb.ToString().Trim());
        return values;
    }

    private static void EnsureImportedCellLength(int length)
    {
        if (length > MaxImportedCellLength)
        {
            throw new ImportacionException($"Una celda importada supera el limite de {MaxImportedCellLength} caracteres", StatusCodes.Status413PayloadTooLarge);
        }
    }

    private static List<FilaValidacionResponse> ValidateRows(IReadOnlyList<string[]> rows, MapeoColumnasRequest map)
    {
        var validation = new List<FilaValidacionResponse>(rows.Count);
        string? lastValidDateRaw = null;
        string? lastValidSaldoRaw = null;

        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var lineNumber = rowIndex + 1;
            var row = rows[rowIndex];
            var errors = new List<string>();
            var warnings = new List<string>();
            var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            data["fecha"] = GetCell(row, map.Fecha);
            data["concepto"] = GetCell(row, map.Concepto);
            data["saldo"] = GetCell(row, map.Saldo);
            var hasConcept = !string.IsNullOrWhiteSpace(data["concepto"]);
            var allowIncompleteConceptRow = false;

            if (map.TipoMonto is "dos_columnas" or "tres_columnas")
            {
                data["ingreso"] = GetCell(row, map.Ingreso!.Value);
                data["egreso"] = GetCell(row, map.Egreso!.Value);
                allowIncompleteConceptRow =
                    hasConcept &&
                    string.IsNullOrWhiteSpace(data["fecha"]) &&
                    IsBlankAmountRow(data["ingreso"], data["egreso"]);

                if (allowIncompleteConceptRow)
                {
                    data["monto"] = "0";
                    // H1 (Fase 2): marca de fila informativa. Viaja tambien en
                    // el lote persistido (DatosJson), que es lo que permite
                    // distinguirla mas tarde al comprobar la continuidad del
                    // saldo. La clave no se pinta en el frontend (solo se leen
                    // fecha, concepto, monto y saldo) ni entra en la huella.
                    data["_informativa"] = "1";
                    warnings.Add("Importe vacio; se importara como 0.");
                    if (map.TipoMonto == "tres_columnas")
                    {
                        data["monto_banco"] = GetCell(row, map.Monto!.Value);
                    }
                }
                else if (TryBuildSignedMonto(data["ingreso"], data["egreso"], errors, out var signedMonto))
                {
                    data["monto"] = signedMonto.ToString(CultureInfo.InvariantCulture);
                    AddAmbiguousAmountWarning(data["ingreso"], "Ingreso", warnings);
                    AddAmbiguousAmountWarning(data["egreso"], "Egreso", warnings);
                    if (map.TipoMonto == "tres_columnas")
                    {
                        data["monto_banco"] = GetCell(row, map.Monto!.Value);
                        ValidateMontoBanco(data["monto_banco"], signedMonto, errors);
                    }
                }
                else
                {
                    data["monto"] = null;
                    if (map.TipoMonto == "tres_columnas")
                    {
                        data["monto_banco"] = GetCell(row, map.Monto!.Value);
                    }
                }
            }
            else
            {
                data["monto"] = GetCell(row, map.Monto!.Value);
                allowIncompleteConceptRow =
                    hasConcept &&
                    string.IsNullOrWhiteSpace(data["fecha"]) &&
                    string.IsNullOrWhiteSpace(data["monto"]);

                if (allowIncompleteConceptRow)
                {
                    data["monto"] = "0";
                    // H1 (Fase 2): marca de fila informativa (ver arriba).
                    data["_informativa"] = "1";
                    warnings.Add("Monto vacio; se importara como 0.");
                }
                else if (!TryParseDecimalSmart(data["monto"], out _))
                {
                    errors.Add(BuildDecimalError("Monto", data["monto"]));
                }
                else
                {
                    AddAmbiguousAmountWarning(data["monto"], "Monto", warnings);
                }
            }

            foreach (var extra in map.ColumnasExtra)
            {
                data[$"extra:{extra.ClaveAlmacenamiento}"] = GetCell(row, extra.Indice);
            }

            if (!ParseDate(data["fecha"], out var dateError, out _))
            {
                if (allowIncompleteConceptRow && lastValidDateRaw is not null)
                {
                    data["fecha"] = lastValidDateRaw;
                    warnings.Add($"Fecha vacia; se usara la fecha anterior ({lastValidDateRaw}).");
                }
                else
                {
                    errors.Add(dateError!);
                }
            }
            else
            {
                lastValidDateRaw = data["fecha"];
            }

            if (!TryParseDecimalSmart(data["saldo"], out _))
            {
                if (allowIncompleteConceptRow && lastValidSaldoRaw is not null)
                {
                    data["saldo"] = lastValidSaldoRaw;
                    warnings.Add($"Saldo vacio; se usara el saldo anterior ({lastValidSaldoRaw}).");
                }
                else
                {
                    errors.Add(BuildDecimalError("Saldo", data["saldo"]));
                }
            }
            else
            {
                lastValidSaldoRaw = data["saldo"];
                AddAmbiguousAmountWarning(data["saldo"], "Saldo", warnings);
            }

            validation.Add(new FilaValidacionResponse
            {
                Indice = lineNumber,
                Valida = errors.Count == 0,
                Datos = data,
                Errores = errors,
                Advertencias = warnings
            });
        }

        return validation;
    }

    /// <summary>
    /// B-17 (LOTE 5): comprueba el ORDEN de las filas pegadas. Atlas Balance
    /// numera las filas de abajo arriba, de modo que la linea superior del
    /// bloque pegado es la ultima del lote (el `fila_numero` mas alto) y de ahi
    /// se toma el "saldo actual". Eso supone que el banco exporta de mas
    /// reciente a mas antiguo (la linea mas reciente va ARRIBA del todo).
    ///
    /// Si las fechas del fichero suben al bajar por el bloque, el usuario ha
    /// pegado el extracto del mas antiguo al mas reciente y el saldo actual se
    /// calcularia con la fila mas antigua. Se avisa, pero NO se cambia el
    /// criterio: eso es una decision de producto.
    ///
    /// Solo avisa cuando el orden es inequivoco (fechas estrictamente
    /// crecientes y al menos dos fechas distintas). Con una sola fecha, con
    /// fechas repetidas o con fechas mezcladas no se puede saber, y en ese
    /// caso no se dice nada para no meter ruido en cada importacion.
    /// </summary>
    private static IReadOnlyList<string> DetectarOrdenDeFilas(IReadOnlyList<FilaValidacionResponse> validationRows)
        => ConstruirAvisoDeOrden(validationRows.Select(x => (x.Indice, x.Valida, x.Datos?["fecha"])));

    /// <summary>
    /// H1 (Fase 2 del plan de duplicados): comprueba la CONTINUIDAD del saldo
    /// DENTRO del fichero. El banco exporta con la linea mas reciente ARRIBA
    /// (indice menor), asi que para dos filas de movimiento consecutivas i
    /// (arriba) e i+1 (abajo) se cumple:
    ///
    ///     saldo[i] == saldo[i+1] + monto[i]
    ///
    /// Si falta una linea en medio, el saldo de la fila de arriba no cuadra
    /// con lo que dice la de abajo, y la diferencia es justo el importe de la
    /// linea que falta.
    ///
    /// Las filas informativas (concepto sin fecha ni importe) se saltan y la
    /// cadena sigue: no aportan importe, asi que el saldo no cambia a su
    /// paso. Una fila INVALIDA en medio rompe la cadena: no se sabe su
    /// importe, y comparar el par que la cruza daria un aviso falso.
    /// </summary>
    internal static IReadOnlyList<DescuadreSaldo> DetectarDescuadresInternos(
        IEnumerable<(int Indice, bool Valida, IReadOnlyDictionary<string, string?> Datos, bool EsInformativa)> filas)
    {
        var descuadres = new List<DescuadreSaldo>();
        var anterior = (Indice: 0, Monto: 0m, Saldo: 0m, Comparable: false);

        foreach (var fila in filas.OrderBy(x => x.Indice))
        {
            if (!fila.Valida)
            {
                // La cadena se rompe: no se compara el par que la cruza.
                anterior = default;
                continue;
            }

            if (fila.EsInformativa)
            {
                continue;
            }

            if (!TryParseDecimalSmart(fila.Datos.GetValueOrDefault("monto"), out var monto) ||
                !TryParseDecimalSmart(fila.Datos.GetValueOrDefault("saldo"), out var saldo))
            {
                // Fila valida sin importe o saldo legible: no es comparable.
                continue;
            }

            var saldoFila = Decimal.Round(saldo, 2);

            if (anterior.Comparable)
            {
                var esperado = Decimal.Round(saldoFila + anterior.Monto, 2);
                var diferencia = Decimal.Round(anterior.Saldo - esperado, 2);
                if (Math.Abs(diferencia) > ToleranciaDescuadre)
                {
                    descuadres.Add(new DescuadreSaldo(
                        anterior.Indice,
                        fila.Indice,
                        esperado,
                        Decimal.Round(anterior.Saldo, 2),
                        diferencia));
                }
            }

            anterior = (fila.Indice, monto, saldoFila, true);
        }

        return descuadres;
    }

    /// <summary>
    /// H1 (Fase 2): descuadre de saldo entre dos filas del fichero. Diferencia
    /// es el importe que falta (SaldoFichero - SaldoEsperado).
    /// </summary>
    internal sealed record DescuadreSaldo(
        int IndiceSuperior,
        int IndiceInferior,
        decimal SaldoEsperado,
        decimal SaldoFichero,
        decimal Diferencia);

    /// <summary>
    /// H1 (Fase 2): marca de fila informativa. ValidateRows deja la marca
    /// "_informativa" en los datos de la fila, asi que viaja tambien en el lote
    /// ya persistido (DatosJson). Sin marca (lotes GUARDADOS ANTES de esta
    /// marca, o un movimiento real de importe 0) una fila con importe 0 tampoco
    /// es comparable: el saldo va copiado hacia delante y compararla daria un
    /// aviso falso. Es el criterio conservador: mejor no avisar que avisar en
    /// falso.
    /// </summary>
    private static bool EsFilaInformativa(IReadOnlyDictionary<string, string?> datos)
    {
        if (datos.GetValueOrDefault("_informativa") == "1")
        {
            return true;
        }

        return TryParseDecimalSmart(datos.GetValueOrDefault("monto"), out var monto) && monto == 0m;
    }

    private static IReadOnlyDictionary<string, string?> DatosDeFila(FilaValidacionResponse fila) =>
        fila.Datos ?? new Dictionary<string, string?>();

    /// <summary>
    /// H1 (Fase 2): convierte los descuadres en avisos para el usuario.
    ///Muchos descuadres casi siempre son un error de mapeo o de signo, no N
    /// lineas perdidas: en ese caso cabe un solo aviso.
    /// </summary>
    private static IReadOnlyList<string> ConstruirMensajesDescuadre(
        IReadOnlyList<DescuadreSaldo> descuadres,
        IReadOnlyDictionary<int, decimal> montosPorIndice)
    {
        if (descuadres.Count == 0)
        {
            return [];
        }

        // Si TODOS los descuadres cuadran con el importe del signo cambiado, el
        // error es el signo de los importes, no una linea que falte. Con un
        // solo descuadre no se dice nada: una coincidencia aislada puede ser
        // de verdad una linea que falta.
        if (descuadres.Count > 1 &&
            descuadres.All(d => montosPorIndice.TryGetValue(d.IndiceSuperior, out var monto) &&
                                d.Diferencia == -2m * monto))
        {
            return ["Parece que los importes tienen el signo invertido"];
        }

        if (descuadres.Count > 10)
        {
            return
            [
                $"El saldo no cuadra en {descuadres.Count} puntos del fichero. Revisa el orden de las filas, el signo de los importes o el mapeo de columnas."
            ];
        }

        return descuadres
            .Select(d => $"Posible linea omitida entre las filas {d.IndiceSuperior} y {d.IndiceInferior}: " +
                         $"el saldo esperado era {FormatearImporte(d.SaldoEsperado)} y el fichero dice {FormatearImporte(d.SaldoFichero)} " +
                         $"(diferencia {FormatearImporte(d.Diferencia)}).")
            .ToList();
    }

    /// <summary>
    /// H1 (Fase 2): comprueba la continuidad ENTRE el fichero y lo que ya hay
    /// en la cuenta. La fila frontera es la de movimiento valida mas ANTIGUA
    /// del fichero (indice mayor) que todavia NO esta en la cuenta: su saldo
    /// deberia ser el saldo actual de la cuenta mas su propio importe.
    /// </summary>
    private async Task<string?> DetectarDescuadreConCuentaAsync(
        Guid cuentaId,
        IReadOnlyList<FilaValidacionResponse> filas,
        ISet<int> indicesDuplicados,
        CancellationToken ct)
    {
        // El filtro global de soft delete ya deja fuera los extractos
        // borrados: no se anade WHERE deleted_at a mano (AGENTS.md seccion 12).
        var ultimo = await _dbContext.Extractos
            .AsNoTracking()
            .Where(e => e.CuentaId == cuentaId)
            .OrderByDescending(e => e.FilaNumero)
            .Select(e => new { e.Saldo, e.Fecha })
            .FirstOrDefaultAsync(ct);

        // Cuenta vacia: no hay contra que comparar. NO se asume saldo 0.
        if (ultimo is null)
        {
            return null;
        }

        // Fila frontera: la de movimiento mas antigua que no este ya en la
        // cuenta (las que ya estan se omiten al importar).
        var frontera = filas
            .Where(f => f.Valida &&
                        !indicesDuplicados.Contains(f.Indice) &&
                        !EsFilaInformativa(DatosDeFila(f)) &&
                        ParseDate(DatosDeFila(f).GetValueOrDefault("fecha"), out _, out _) &&
                        TryParseDecimalSmart(DatosDeFila(f).GetValueOrDefault("monto"), out _) &&
                        TryParseDecimalSmart(DatosDeFila(f).GetValueOrDefault("saldo"), out _))
            .OrderByDescending(f => f.Indice)
            .FirstOrDefault();

        if (frontera is null)
        {
            return null;
        }

        var datosFrontera = DatosDeFila(frontera);
        ParseDate(datosFrontera.GetValueOrDefault("fecha"), out _, out var fechaFrontera);
        TryParseDecimalSmart(datosFrontera.GetValueOrDefault("monto"), out var montoFrontera);
        TryParseDecimalSmart(datosFrontera.GetValueOrDefault("saldo"), out var saldoFrontera);

        // Si el fichero trae historico anterior a lo que ya hay en la cuenta,
        // la frontera no aplica.
        if (fechaFrontera < ultimo.Fecha)
        {
            return null;
        }

        var esperado = Decimal.Round(ultimo.Saldo + montoFrontera, 2);
        var diferencia = Decimal.Round(saldoFrontera - esperado, 2);
        if (Math.Abs(diferencia) <= ToleranciaDescuadre)
        {
            return null;
        }

        return $"La primera linea nueva no encaja con el saldo actual de la cuenta: " +
               $"saldo actual {FormatearImporte(ultimo.Saldo)}, mas el importe {FormatearImporte(montoFrontera)}, " +
               $"deberia dar {FormatearImporte(esperado)} y el fichero dice {FormatearImporte(saldoFrontera)}. " +
               "Puede faltar un tramo de movimientos entre la ultima importacion y este fichero.";
    }

    /// <summary>
    /// H1 (Fase 2) y H4 (Fase 3): los avisos del fichero entero: el aviso de
    /// orden (B-17), los descuadres de saldo dentro del fichero, la
    /// comprobacion contra el saldo actual de la cuenta y el aviso de filas
    /// ya importadas. No bloquean la confirmacion (D1): solo informan.
    /// </summary>
    private async Task<IReadOnlyList<string>> ConstruirAdvertenciasFicheroAsync(
        Guid cuentaId,
        IReadOnlyList<FilaValidacionResponse> filas,
        ISet<int> indicesDuplicados,
        CancellationToken ct)
    {
        var advertencias = new List<string>();

        // B-17: el aviso de orden de las filas pegadas.
        advertencias.AddRange(DetectarOrdenDeFilas(filas));

        // H1: con el orden ya dudoso, los descuadres serian ruido del mismo
        // problema. Tampoco se comprueba la frontera contra la cuenta: con el
        // orden invertido la fila mas antigua del fichero no es la de indice
        // mayor y el aviso seria falso.
        if (advertencias.Count == 0)
        {
            var montosPorIndice = new Dictionary<int, decimal>();
            foreach (var fila in filas)
            {
                if (TryParseDecimalSmart(DatosDeFila(fila).GetValueOrDefault("monto"), out var monto))
                {
                    montosPorIndice[fila.Indice] = monto;
                }
            }

            var descuadres = DetectarDescuadresInternos(filas.Select(f => (
                f.Indice,
                f.Valida,
                Datos: DatosDeFila(f),
                EsInformativa: EsFilaInformativa(DatosDeFila(f)))));

            advertencias.AddRange(ConstruirMensajesDescuadre(descuadres, montosPorIndice));

            var avisoFrontera = await DetectarDescuadreConCuentaAsync(cuentaId, filas, indicesDuplicados, ct);
            if (avisoFrontera is not null)
            {
                advertencias.Add(avisoFrontera);
            }
        }

        // H4 (Fase 3): las filas que ya estan en la cuenta.
        if (indicesDuplicados.Count > 0)
        {
            advertencias.Add($"{indicesDuplicados.Count} filas ya estan en la cuenta y se omitiran al importar.");
        }

        return advertencias;
    }

    private static string FormatearImporte(decimal valor) =>
        valor.ToString("0.##", CultureInfo.InvariantCulture);

    private static IReadOnlyList<string> ConstruirAvisoDeOrden(IEnumerable<(int Indice, bool Valida, string? Fecha)> filas)
    {
        var fechas = new List<DateOnly>();
        foreach (var fila in filas.Where(x => x.Valida).OrderBy(x => x.Indice))
        {
            if (ParseDate(fila.Fecha, out _, out var fecha))
            {
                fechas.Add(fecha);
            }
        }

        // Fechas repetidas no dicen nada del orden: se colapsan las consecutivas
        // iguales y se mira la secuencia de fechas distintas.
        var distintas = new List<DateOnly>();
        foreach (var fecha in fechas)
        {
            if (distintas.Count == 0 || distintas[^1] != fecha)
            {
                distintas.Add(fecha);
            }
        }

        if (distintas.Count < 2)
        {
            return [];
        }

        var sube = true;
        for (var i = 1; i < distintas.Count; i++)
        {
            if (distintas[i] <= distintas[i - 1])
            {
                sube = false;
                break;
            }
        }

        if (!sube)
        {
            return [];
        }

        return
        [
            "Las filas del fichero van de mas antiguo a mas reciente (la primera linea es la mas antigua). " +
            "Atlas Balance espera la linea mas reciente arriba del todo: si continues asi, el saldo actual de la cuenta se calculara con la fila mas antigua del fichero."
        ];
    }

    private static bool IsBlankAmountRow(params string?[] values) =>
        values.All(string.IsNullOrWhiteSpace);

    private static bool TryBuildSignedMonto(string? rawIngreso, string? rawEgreso, List<string> errors, out decimal monto)
    {
        monto = 0m;
        var hasIngreso = !string.IsNullOrWhiteSpace(rawIngreso);
        var hasEgreso = !string.IsNullOrWhiteSpace(rawEgreso);
        decimal ingreso = 0m;
        decimal egreso = 0m;
        var valid = true;

        if (hasIngreso && !TryParseDecimalSmart(rawIngreso, out ingreso))
        {
            errors.Add(BuildDecimalError("Ingreso", rawIngreso));
            valid = false;
        }

        if (hasEgreso && !TryParseDecimalSmart(rawEgreso, out egreso))
        {
            errors.Add(BuildDecimalError("Egreso", rawEgreso));
            valid = false;
        }

        if (!valid)
        {
            return false;
        }

        if (ingreso < 0)
        {
            errors.Add("Ingreso debe ser positivo");
            return false;
        }

        egreso = Math.Abs(egreso);

        if (ingreso > 0 && egreso > 0)
        {
            errors.Add("La fila tiene ingreso y egreso a la vez");
            return false;
        }

        if (ingreso == 0 && egreso == 0)
        {
            errors.Add("La fila no tiene importe");
            return false;
        }

        monto = ingreso > 0 ? ingreso : -egreso;
        return true;
    }

    private static void ValidateMontoBanco(string? rawMontoBanco, decimal signedMonto, List<string> errors)
    {
        if (!TryParseDecimalSmart(rawMontoBanco, out var montoBanco))
        {
            errors.Add(BuildDecimalError("Monto", rawMontoBanco));
            return;
        }

        var matchesSigned = montoBanco == signedMonto;
        var matchesAbsolute = montoBanco > 0 && montoBanco == Math.Abs(signedMonto);
        if (!matchesSigned && !matchesAbsolute)
        {
            errors.Add("Monto no coincide con ingreso/egreso");
        }
    }

    private static string? GetCell(IReadOnlyList<string> row, int index)
    {
        if (index < 0 || index >= row.Count)
        {
            return null;
        }

        return row[index];
    }

    private static bool ParseDate(string? raw, out string? error, out DateOnly date)
    {
        error = null;
        date = default;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Fecha vacía";
            return false;
        }

        var normalized = raw.Trim();

        if (DateOnly.TryParseExact(normalized, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return AcceptIfWithinRange(date, out error);
        }

        if (DateOnly.TryParse(normalized, CultureInfo.GetCultureInfo("es-ES"), DateTimeStyles.None, out date))
        {
            return AcceptIfWithinRange(date, out error);
        }

        if (DateOnly.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return AcceptIfWithinRange(date, out error);
        }

        // Serial de fecha de Excel. Se conserva porque los extractos pegados desde
        // una hoja de calculo traen la columna asi de verdad (hay test que lo fija
        // con 46025 -> 2026). El problema no era el fallback sino que no tenia
        // cota: `double.TryParse` acepta CUALQUIER numero suelto, asi que un "45"
        // en la columna de fecha se convertia en 1900-02-14 y entraba en la tabla
        // sin un solo aviso. La cota de anio lo corta.
        if (double.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var serial))
        {
            try
            {
                var dateTime = DateTime.FromOADate(serial);
                date = DateOnly.FromDateTime(dateTime);
                return AcceptIfWithinRange(date, out error);
            }
            catch
            {
                // ignored
            }
        }

        error = "Fecha inválida";
        return false;
    }

    /// <summary>
    /// V-02.07: antes ParseDate daba por buena cualquier fecha que consiguiera
    /// parsear. Una errata al teclear el anio ("01/01/0202") o un numero suelto
    /// interpretado como serial de Excel metian fechas absurdas en EXTRACTOS sin
    /// avisar, y en una tabla de tesoreria eso descuadra saldos y periodos.
    ///
    /// El rango es deliberadamente amplio: no es una regla de negocio, es un
    /// filtro de disparates. Un extracto bancario real no cae fuera de el.
    /// </summary>
    private static bool AcceptIfWithinRange(DateOnly value, out string? error)
    {
        if (value.Year < MinImportYear || value.Year > MaxImportYear)
        {
            error = $"Fecha fuera de rango ({MinImportYear}-{MaxImportYear})";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryParseDecimalSmart(string? raw, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var text = raw.Trim()
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("\u00A0", string.Empty, StringComparison.Ordinal);

        var negativeByParentheses = text.StartsWith('(') && text.EndsWith(')');
        if (negativeByParentheses)
        {
            text = text[1..^1];
        }

        text = text.Replace("MX$", string.Empty, StringComparison.Ordinal)
            .Replace("RD$", string.Empty, StringComparison.Ordinal)
            .Replace("\u20AC", string.Empty, StringComparison.Ordinal)
            .Replace("\u00E2\u201A\u00AC", string.Empty, StringComparison.Ordinal)
            .Replace("$", string.Empty, StringComparison.Ordinal);

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (text.Contains(',') && text.Contains('.'))
        {
            var lastComma = text.LastIndexOf(',');
            var lastDot = text.LastIndexOf('.');
            var decimalSep = lastComma > lastDot ? ',' : '.';
            var thousandSep = decimalSep == ',' ? '.' : ',';
            text = text.Replace(thousandSep.ToString(), string.Empty, StringComparison.Ordinal);
            text = text.Replace(decimalSep, '.');
        }
        else if (text.Contains(','))
        {
            text = NormalizeSingleSeparatorNumber(text, ',');
        }
        else if (text.Contains('.'))
        {
            text = NormalizeSingleSeparatorNumber(text, '.');
        }

        var parsed = decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
        if (parsed && negativeByParentheses)
        {
            value *= -1;
        }

        return parsed;
    }

    private static string HumanSeparator(char separator) =>
        separator switch
        {
            '\t' => "tab",
            ';' => "semicolon",
            ',' => "comma",
            _ => separator.ToString()
        };

    private static MapeoColumnasRequest? ParseMapeoJson(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MapeoColumnasRequest>(rawJson, SnakeCaseJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static string BuildDecimalError(string fieldLabel, string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return $"{fieldLabel} vacío";
        }

        return fieldLabel switch
        {
            "Monto" => "Monto no numerico",
            "Saldo" => "Saldo no numerico",
            "Ingreso" => "Ingreso no numerico",
            "Egreso" => "Egreso no numerico",
            _ => $"{fieldLabel} invalido"
        };
    }

    private static string NormalizeSingleSeparatorNumber(string text, char separator)
    {
        if (IsThousandsGrouped(text, separator))
        {
            return text.Replace(separator.ToString(), string.Empty, StringComparison.Ordinal);
        }

        var parts = text.Split(separator);
        if (parts.Length == 2 && HasDigitsOnlyIgnoringSign(parts[0]) && HasDigitsOnly(parts[1]) && parts[1].Length is 1 or 2 or 3 or 4)
        {
            return string.Concat(parts[0], ".", parts[1]);
        }

        if (parts.Length > 2 && parts[^1].Length is 1 or 2 && HasDigitsOnlyIgnoringSign(parts[0]) && parts.Skip(1).All(HasDigitsOnly))
        {
            return string.Concat(string.Join(string.Empty, parts[..^1]), ".", parts[^1]);
        }

        return text;
    }

    private static bool IsThousandsGrouped(string text, char separator)
    {
        var parts = text.Split(separator);
        if (parts.Length < 2)
        {
            return false;
        }

        if (!HasDigitsOnlyIgnoringSign(parts[0]) || parts[0].TrimStart('+', '-').Length is < 1 or > 3)
        {
            return false;
        }

        // B-13 (LOTE 5): una parte entera a cero no es una agrupacion de miles.
        // "0,500" es 0,5 (coma decimal), no 500. El resto ("1,500", "12,345")
        // conserva el comportamiento actual.
        var integerPart = parts[0].TrimStart('+', '-');
        if (int.TryParse(integerPart, NumberStyles.None, CultureInfo.InvariantCulture, out var integerValue) && integerValue == 0)
        {
            return false;
        }

        return parts.Skip(1).All(part => part.Length == 3 && HasDigitsOnly(part));
    }

    // V-02-04 (1.3): un valor con un unico separador y exactamente un grupo de 3
    // digitos (ej. "1,234") es ambiguo: puede ser 1234 (agrupacion de miles) o
    // 1.234 (decimal con 3 decimales). TryParseDecimalSmart elige miles, que suele
    // ser correcto para importes de 2 decimales, pero en modos una_columna/dos_columnas
    // no hay columna de control que lo verifique. Devolvemos un aviso (no bloqueante)
    // para que el usuario revise el formato antes de confirmar. Devuelve null si no
    // hay ambiguedad.
    private static string? BuildAmbiguousAmountWarning(string? raw, string fieldLabel)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim()
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);

        if (text.StartsWith('(') && text.EndsWith(')'))
        {
            text = text[1..^1];
        }

        text = text.Replace("MX$", string.Empty, StringComparison.Ordinal)
            .Replace("RD$", string.Empty, StringComparison.Ordinal)
            .Replace("€", string.Empty, StringComparison.Ordinal)
            .Replace("$", string.Empty, StringComparison.Ordinal);

        var hasComma = text.Contains(',');
        var hasDot = text.Contains('.');
        if (hasComma == hasDot)
        {
            // Ni un solo tipo de separador, o ambos presentes: en esos casos la
            // interpretacion es deterministica y no ambigua.
            return null;
        }

        var separator = hasComma ? ',' : '.';
        var parts = text.Split(separator);
        if (parts.Length != 2 || parts[1].Length != 3 || !IsThousandsGrouped(text, separator))
        {
            return null;
        }

        var comoMiles = text.Replace(separator.ToString(), string.Empty, StringComparison.Ordinal);
        var comoDecimal = text.Replace(separator, '.');
        return $"{fieldLabel} '{raw.Trim()}' es ambiguo: se importara como {comoMiles} (agrupacion de miles). " +
               $"Si el valor real es {comoDecimal}, ajusta el separador decimal del formato.";
    }

    private static void AddAmbiguousAmountWarning(string? raw, string fieldLabel, List<string> warnings)
    {
        var warning = BuildAmbiguousAmountWarning(raw, fieldLabel);
        if (warning is not null)
        {
            warnings.Add(warning);
        }
    }

    private static bool HasDigitsOnlyIgnoringSign(string value)
    {
        var normalized = value.TrimStart('+', '-');
        return normalized.Length > 0 && HasDigitsOnly(normalized);
    }

    private static bool HasDigitsOnly(string value) => value.All(char.IsDigit);

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private sealed record ImportRowCandidate(FilaValidacionResponse Row, string Fingerprint);
}

public sealed class ImportacionException : Exception
{
    public int StatusCode { get; }

    /// <summary>
    /// Codigo de maquina opcional devuelto al cliente para que pueda
    /// discriminar el caso sin parsear el mensaje. Usado por HIGH-1
    /// (<c>divisa_mismatch_requires_ack</c>), MED-14 (<c>lote_locked</c>)
    /// y errores futuros con semantica concreta.
    /// </summary>
    public string? Code { get; }

    public ImportacionException(string message, int statusCode) : base(message)
    {
        StatusCode = statusCode;
    }

    public ImportacionException(string message, int statusCode, string code) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }
}
