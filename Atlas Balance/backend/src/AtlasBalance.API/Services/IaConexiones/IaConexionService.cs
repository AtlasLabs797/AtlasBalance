using System.Collections.Concurrent;
using AtlasBalance.API.Constants;
using AtlasBalance.API.Data;
using AtlasBalance.API.DTOs;
using AtlasBalance.API.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AtlasBalance.API.Services.IaConexiones;

public sealed record IaConexionEfectiva(
    Guid Id,
    string Nombre,
    IaProveedor Proveedor,
    string? BaseUrl,
    string? ModeloInicial,
    IReadOnlyList<IaModeloInfo> Modelos,
    EstadoIaConexion Estado)
{
    /// <summary>
    /// Modelos que se pueden pedir junto a la caja del chat: el catalogo
    /// detectado y, si el catalogo esta vacio, el modelo que traia la
    /// configuracion anterior. En OpenRouter sin autorizacion de retencion
    /// los gratuitos dejan de ser elegibles.
    /// </summary>
    public IReadOnlyList<IaModeloInfo> ModelosElegibles(bool permiteRetencion)
    {
        IReadOnlyList<IaModeloInfo> modelos = Modelos.Count > 0
            ? Modelos
            : string.IsNullOrWhiteSpace(ModeloInicial)
                ? Array.Empty<IaModeloInfo>()
                : new[]
                {
                    new IaModeloInfo
                    {
                        Id = ModeloInicial!,
                        Nombre = ModeloInicial!,
                        NivelesPensamiento = new List<string> { AiConfiguration.ThinkingModeAuto }
                    }
                };

        if (permiteRetencion || Proveedor.Id != "OPENROUTER")
        {
            return modelos;
        }

        return modelos.Where(x => !AiConfiguration.IsOpenRouterFreeModel(x.Id)).ToList();
    }

    /// <summary>Info del modelo pedido si esta entre los elegibles; null si no.</summary>
    public IaModeloInfo? BuscarModelo(string? id, bool permiteRetencion) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : ModelosElegibles(permiteRetencion)
                .FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
}

public sealed record EliminacionIaConexion(IaConexionResponse Conexion, string? Aviso);

public interface IIaConexionService
{
    Task<IaConexionListadoResponse> ListarAsync(CancellationToken ct);
    Task<IaConexionResponse> CrearAsync(Guid usuarioId, CrearIaConexionRequest request, CancellationToken ct);
    Task<IaConexionResponse?> DetectarModelosAsync(Guid id, CancellationToken ct);
    Task<IaConexionResponse?> ActivarAsync(Guid id, CancellationToken ct);
    Task<IaConexionResponse?> DesactivarAsync(Guid id, CancellationToken ct);
    Task<IaConexionResponse?> ReautenticarAsync(Guid id, string apiKey, CancellationToken ct);
    Task<EliminacionIaConexion?> EliminarAsync(Guid id, CancellationToken ct);
    Task<IniciarChatGptResponse?> IniciarChatGptAsync(Guid usuarioId, Guid? conexionId, CancellationToken ct);
    Task<IaConexionResponse> CompletarChatGptAsync(Guid usuarioId, string callbackUrl, CancellationToken ct);
    Task<IaConexionEfectiva?> ResolverAsync(CancellationToken ct);
    Task<string> ObtenerCredencialAsync(Guid conexionId, CancellationToken ct);
    Task MarcarErrorAsync(Guid conexionId, bool requiereReautenticacion, string mensaje, CancellationToken ct);
    Task LimpiarErrorAsync(Guid conexionId, CancellationToken ct);
}

public sealed class IaConexionService : IIaConexionService
{
    private const string IdChatGpt = "CHATGPT";
    private const int MaxUltimoError = 300;

    // Un refresco por conexion: dos consultas simultaneas no pueden rotar el
    // refresh token dos veces (OpenAI invalida el token reutilizado).
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Refrescos = new();

    private readonly AppDbContext _db;
    private readonly IIaCatalogoModelos _catalogo;
    private readonly IChatGptOAuthService _oauth;
    private readonly ISecretProtector _secretProtector;
    private readonly IServiceScopeFactory? _scopeFactory;

    public IaConexionService(
        AppDbContext dbContext,
        IIaCatalogoModelos catalogo,
        IChatGptOAuthService oauth,
        ISecretProtector secretProtector,
        IServiceScopeFactory? scopeFactory = null)
    {
        _db = dbContext;
        _catalogo = catalogo;
        _oauth = oauth;
        _secretProtector = secretProtector;
        _scopeFactory = scopeFactory;
    }

    public async Task<IaConexionListadoResponse> ListarAsync(CancellationToken ct)
    {
        var filas = await _db.IaConexiones
            .AsNoTracking()
            .OrderByDescending(x => x.FechaCreacion)
            .ToListAsync(ct);

        return new IaConexionListadoResponse
        {
            Conexiones = filas.Select(Mapear).ToList(),
            Proveedores = IaProveedores.Todos
                .Select(x => new IaProveedorDto
                {
                    Id = x.Id,
                    Nombre = x.Nombre,
                    TipoAutenticacion = x.Id == IdChatGpt ? "oauth" : "api_key",
                    RequiereUrl = x.Id == "PERSONALIZADO"
                })
                .ToList()
        };
    }

    public async Task<IaConexionResponse> CrearAsync(
        Guid usuarioId,
        CrearIaConexionRequest request,
        CancellationToken ct)
    {
        var proveedor = IaProveedores.Buscar(request.Proveedor)
                        ?? throw new IaConfigurationException("Proveedor de IA no soportado.");

        if (proveedor.Id == IdChatGpt)
        {
            throw new IaConfigurationException("ChatGPT se conecta con el inicio de sesion de ChatGPT, no con una clave API.");
        }

        var apiKey = ValidarClave(proveedor, request.ApiKey);

        string? baseUrl = null;
        if (proveedor.Id == "PERSONALIZADO")
        {
            if (string.IsNullOrWhiteSpace(request.BaseUrl))
            {
                throw new IaConfigurationException("Este proveedor necesita una URL base.");
            }

            baseUrl = IaProveedores.ValidarBaseUrl(request.BaseUrl);
        }
        else if (!string.IsNullOrWhiteSpace(request.BaseUrl))
        {
            throw new IaConfigurationException("Este proveedor no admite una URL base propia.");
        }

        // Si la clave esta mal, la deteccion lanza IaCredencialRechazadaException y
        // la conexion no llega a guardarse.
        var modelos = await _catalogo.DetectarAsync(proveedor, baseUrl, apiKey, ct);

        var conexion = new IaConexion
        {
            Id = Guid.NewGuid(),
            Nombre = string.IsNullOrWhiteSpace(request.Nombre) ? proveedor.Nombre : request.Nombre.Trim(),
            Proveedor = proveedor.Id,
            BaseUrl = baseUrl,
            CredencialProtegida = _secretProtector.ProtectForStorage(apiKey),
            Estado = EstadoIaConexion.Conectada,
            Activa = false,
            Modelo = null,
            ModelosJson = IaModelosJson.Serializar(modelos),
            ModelosActualizadosEn = DateTime.UtcNow,
            FechaCreacion = DateTime.UtcNow,
            CreadoPorId = usuarioId
        };

        _db.IaConexiones.Add(conexion);
        await _db.SaveChangesAsync(ct);

        return Mapear(conexion);
    }

    public async Task<IaConexionResponse?> DetectarModelosAsync(Guid id, CancellationToken ct)
    {
        var conexion = await CargarEditableAsync(id, ct);
        if (conexion is null)
        {
            return null;
        }

        var proveedor = ObtenerProveedor(conexion.Proveedor);
        // El token de ChatGPT dura una hora: hay que pasar por el refresco.
        var credencial = await ObtenerCredencialAsync(id, ct);
        IReadOnlyList<IaModeloInfo> modelos;
        try
        {
            modelos = await _catalogo.DetectarAsync(proveedor, conexion.BaseUrl, credencial, ct);
        }
        catch (IaCredencialRechazadaException)
        {
            await MarcarErrorAsync(id, true, "El proveedor ha rechazado la credencial.", ct);
            throw;
        }

        // El refresco puede haber escrito la fila desde otro contexto.
        await _db.Entry(conexion).ReloadAsync(ct);
        conexion.Estado = EstadoIaConexion.Conectada;
        conexion.UltimoError = null;
        conexion.ModelosJson = IaModelosJson.Serializar(modelos);
        conexion.ModelosActualizadosEn = DateTime.UtcNow;

        // Si el modelo inicial ya no esta en un catalogo no vacio, se olvida:
        // el chat lo pedira explicito.
        if (conexion.Modelo is not null &&
            modelos.Count > 0 &&
            !modelos.Any(x => string.Equals(x.Id, conexion.Modelo, StringComparison.OrdinalIgnoreCase)))
        {
            conexion.Modelo = null;
        }

        conexion.FechaModificacion = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        return Mapear(conexion);
    }

    public async Task<IaConexionResponse?> ActivarAsync(Guid id, CancellationToken ct)
    {
        var conexion = await CargarEditableAsync(id, ct);
        if (conexion is null)
        {
            return null;
        }

        var relacional = _db.Database.IsRelational();
        await using var transaccion = relacional ? await _db.Database.BeginTransactionAsync(ct) : null;

        // Como mucho hay una conexion activa para toda la aplicacion.
        var otras = await _db.IaConexiones
            .Where(x => x.Id != conexion.Id && x.Activa)
            .ToListAsync(ct);

        foreach (var otra in otras)
        {
            otra.Activa = false;
        }

        await _db.SaveChangesAsync(ct);

        conexion.Activa = true;
        conexion.FechaModificacion = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        if (transaccion is not null)
        {
            await transaccion.CommitAsync(ct);
        }

        return Mapear(conexion);
    }

    public async Task<IaConexionResponse?> DesactivarAsync(Guid id, CancellationToken ct)
    {
        var conexion = await CargarEditableAsync(id, ct);
        if (conexion is null)
        {
            return null;
        }

        conexion.Activa = false;
        conexion.FechaModificacion = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        return Mapear(conexion);
    }

    public async Task<IaConexionResponse?> ReautenticarAsync(
        Guid id,
        string apiKey,
        CancellationToken ct)
    {
        var conexion = await CargarEditableAsync(id, ct);
        if (conexion is null)
        {
            return null;
        }

        if (conexion.Proveedor == IdChatGpt)
        {
            throw new IaConfigurationException("ChatGPT se reautentica con el inicio de sesion de ChatGPT.");
        }

        var proveedor = ObtenerProveedor(conexion.Proveedor);
        apiKey = ValidarClave(proveedor, apiKey);
        var modelos = await _catalogo.DetectarAsync(proveedor, conexion.BaseUrl, apiKey, ct);

        conexion.CredencialProtegida = _secretProtector.ProtectForStorage(apiKey);
        conexion.Estado = EstadoIaConexion.Conectada;
        conexion.UltimoError = null;
        conexion.ModelosJson = IaModelosJson.Serializar(modelos);
        conexion.ModelosActualizadosEn = DateTime.UtcNow;
        if (conexion.Modelo is not null &&
            modelos.Count > 0 &&
            !modelos.Any(x => string.Equals(x.Id, conexion.Modelo, StringComparison.OrdinalIgnoreCase)))
        {
            conexion.Modelo = null;
        }

        conexion.FechaModificacion = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        return Mapear(conexion);
    }

    public async Task<EliminacionIaConexion?> EliminarAsync(Guid id, CancellationToken ct)
    {
        var conexion = await _db.IaConexiones.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (conexion is null)
        {
            return null;
        }

        var ficha = Mapear(conexion);

        string? aviso = null;
        if (conexion.Proveedor == IdChatGpt)
        {
            var revocado = await _oauth.RevocarAsync(conexion, ct);
            if (!revocado)
            {
                aviso = "No se pudo confirmar la revocacion del acceso en OpenAI. Revisa tu cuenta de ChatGPT.";
            }
        }

        // La fila se borra siempre: los secretos no pueden quedarse en la base.
        _db.IaConexiones.Remove(conexion);
        await _db.SaveChangesAsync(ct);

        return new EliminacionIaConexion(ficha, aviso);
    }

    public async Task<IniciarChatGptResponse?> IniciarChatGptAsync(
        Guid usuarioId,
        Guid? conexionId,
        CancellationToken ct)
    {
        IaConexion? conexion = null;
        if (conexionId is not null)
        {
            conexion = await _db.IaConexiones
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == conexionId, ct);

            if (conexion is null)
            {
                return null;
            }

            if (conexion.Proveedor != IdChatGpt)
            {
                throw new IaConfigurationException("Esa conexion no es de ChatGPT.");
            }
        }

        var inicio = await _oauth.IniciarAsync(usuarioId, conexion, ct);
        return new IniciarChatGptResponse { Url = inicio.Url, ExpiraEn = inicio.ExpiraEn };
    }

    public async Task<IaConexionResponse> CompletarChatGptAsync(
        Guid usuarioId,
        string callbackUrl,
        CancellationToken ct)
    {
        var tokens = await _oauth.CompletarAsync(usuarioId, callbackUrl, ct);
        var proveedor = ObtenerProveedor(IdChatGpt);

        IaConexion conexion;
        if (tokens.ConexionId is null)
        {
            // La conexion es general: se reutiliza la de la misma cuenta de ChatGPT
            // la haya iniciado quien la haya iniciado.
            var existente = await _db.IaConexiones.FirstOrDefaultAsync(
                x => x.Proveedor == IdChatGpt &&
                     x.OauthClientId == tokens.ClientId &&
                     x.OauthSub == tokens.Sub,
                ct);

            if (existente is not null)
            {
                conexion = existente;
            }
            else
            {
                conexion = new IaConexion
                {
                    Id = Guid.NewGuid(),
                    Nombre = string.IsNullOrWhiteSpace(tokens.Email)
                        ? proveedor.Nombre
                        : $"ChatGPT ({tokens.Email})",
                    Proveedor = IdChatGpt,
                    Activa = false,
                    Modelo = null,
                    ModelosJson = "[]",
                    FechaCreacion = DateTime.UtcNow,
                    CreadoPorId = usuarioId
                };

                _db.IaConexiones.Add(conexion);
            }
        }
        else
        {
            conexion = await _db.IaConexiones.FirstOrDefaultAsync(x => x.Id == tokens.ConexionId, ct)
                       ?? throw new IaConfigurationException("La conexion ya no existe.");

            if (!string.Equals(conexion.OauthSub, tokens.Sub, StringComparison.Ordinal))
            {
                throw new IaConfigurationException("Has entrado con otra cuenta de ChatGPT. Usa la misma o conecta una nueva.");
            }
        }

        conexion.OauthClientId = tokens.ClientId;
        conexion.OauthSub = tokens.Sub;
        conexion.CuentaEmail = tokens.Email;
        conexion.CredencialProtegida = _secretProtector.ProtectForStorage(tokens.AccessToken);
        conexion.RefreshTokenProtegido = _secretProtector.ProtectForStorage(tokens.RefreshToken);
        conexion.IdTokenProtegido = _secretProtector.ProtectForStorage(tokens.IdToken);
        conexion.TokenExpiraEn = tokens.ExpiraEn;
        conexion.Estado = EstadoIaConexion.Conectada;
        conexion.UltimoError = null;
        conexion.FechaModificacion = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        // La conexion queda guardada aunque la deteccion de modelos falle.
        try
        {
            var modelos = await _catalogo.DetectarAsync(proveedor, null, tokens.AccessToken, ct);
            conexion.ModelosJson = IaModelosJson.Serializar(modelos);
            conexion.ModelosActualizadosEn = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is IaProviderException or IaCredencialRechazadaException)
        {
            conexion.UltimoError = "No se pudo detectar el catalogo de modelos de ChatGPT.";
            await _db.SaveChangesAsync(ct);
        }

        return Mapear(conexion);
    }

    public async Task<IaConexionEfectiva?> ResolverAsync(CancellationToken ct)
    {
        var fila = await _db.IaConexiones
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Activa, ct);

        if (fila is null)
        {
            return null;
        }

        var proveedor = IaProveedores.Buscar(fila.Proveedor);
        if (proveedor is null)
        {
            return null;
        }

        // Una conexion sin modelo inicial es valida: el chat lo pide por consulta.
        return new IaConexionEfectiva(
            fila.Id,
            fila.Nombre,
            proveedor,
            fila.BaseUrl,
            fila.Modelo,
            IaModelosJson.Deserializar(fila.ModelosJson),
            fila.Estado);
    }

    public async Task<string> ObtenerCredencialAsync(Guid conexionId, CancellationToken ct)
    {
        var conexion = await EjecutarEnContextoAsync(
            db => db.IaConexiones.AsNoTracking().FirstOrDefaultAsync(x => x.Id == conexionId, ct),
            ct) ?? throw new IaConfigurationException("La conexion de IA no existe.");

        if (conexion.Proveedor != IdChatGpt)
        {
            return Desproteger(conexion.CredencialProtegida);
        }

        var semaforo = Refrescos.GetOrAdd(conexionId, _ => new SemaphoreSlim(1, 1));
        await semaforo.WaitAsync(ct);
        try
        {
            // Se relee dentro del lock: otra peticion puede haber refrescado ya.
            var actual = await EjecutarEnContextoAsync(
                db => db.IaConexiones.AsNoTracking().FirstOrDefaultAsync(x => x.Id == conexionId, ct),
                ct) ?? throw new IaConfigurationException("La conexion de IA no existe.");

            if (actual.Estado == EstadoIaConexion.RequiereReautenticacion)
            {
                throw new IaReautenticacionRequeridaException("La conexion con ChatGPT necesita volver a iniciar sesion.");
            }

            if (!CaducaPronto(actual.TokenExpiraEn))
            {
                return Desproteger(actual.CredencialProtegida);
            }

            ChatGptTokens tokens;
            try
            {
                // Sin cancelacion: OpenAI rota el refresh token en cuanto responde. Si
                // el usuario cancelara antes de guardarlo, se perderia la sesion.
                tokens = await _oauth.RefrescarAsync(actual, CancellationToken.None);
            }
            catch (IaReautenticacionRequeridaException ex)
            {
                await MarcarErrorAsync(conexionId, true, ex.Message, CancellationToken.None);
                throw;
            }

            await EjecutarEnContextoAsync(async db =>
            {
                var fila = await db.IaConexiones.FirstOrDefaultAsync(x => x.Id == conexionId, CancellationToken.None);
                if (fila is null)
                {
                    return false;
                }

                fila.CredencialProtegida = _secretProtector.ProtectForStorage(tokens.AccessToken);
                if (!string.IsNullOrWhiteSpace(tokens.RefreshToken))
                {
                    fila.RefreshTokenProtegido = _secretProtector.ProtectForStorage(tokens.RefreshToken);
                }

                if (!string.IsNullOrWhiteSpace(tokens.IdToken))
                {
                    fila.IdTokenProtegido = _secretProtector.ProtectForStorage(tokens.IdToken);
                }

                fila.TokenExpiraEn = tokens.ExpiraEn;
                fila.Estado = EstadoIaConexion.Conectada;
                fila.UltimoError = null;
                fila.FechaModificacion = DateTime.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
                return true;
            }, CancellationToken.None);

            return tokens.AccessToken;
        }
        finally
        {
            semaforo.Release();
        }
    }

    public async Task MarcarErrorAsync(
        Guid conexionId,
        bool requiereReautenticacion,
        string mensaje,
        CancellationToken ct)
    {
        await EjecutarEnContextoAsync(async db =>
        {
            var fila = await db.IaConexiones.FirstOrDefaultAsync(x => x.Id == conexionId, ct);
            if (fila is null)
            {
                return false;
            }

            fila.Estado = requiereReautenticacion
                ? EstadoIaConexion.RequiereReautenticacion
                : EstadoIaConexion.Error;
            fila.UltimoError = Truncar(mensaje, MaxUltimoError);
            fila.FechaModificacion = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    public async Task LimpiarErrorAsync(Guid conexionId, CancellationToken ct)
    {
        await EjecutarEnContextoAsync(async db =>
        {
            var fila = await db.IaConexiones.FirstOrDefaultAsync(x => x.Id == conexionId, ct);
            // Solo se escribe si habia error: un UPDATE por consulta correcta no aporta nada.
            if (fila is null ||
                (fila.UltimoError is null && fila.Estado == EstadoIaConexion.Conectada))
            {
                return false;
            }

            fila.UltimoError = null;
            fila.Estado = EstadoIaConexion.Conectada;
            fila.FechaModificacion = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    /// <summary>
    /// Escribe en un contexto propio cuando hay IServiceScopeFactory: el scope de
    /// la peticion puede estar ocupado por otra operacion. IA_CONEXIONES si tiene
    /// RLS: un usuario la lee y la actualiza; crear y borrar es de admin/sistema.
    /// </summary>
    private async Task<T> EjecutarEnContextoAsync<T>(
        Func<AppDbContext, Task<T>> accion,
        CancellationToken ct)
    {
        if (_scopeFactory is null)
        {
            return await accion(_db);
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await accion(db);
    }

    private async Task<IaConexion?> CargarEditableAsync(Guid id, CancellationToken ct) =>
        await _db.IaConexiones.FirstOrDefaultAsync(x => x.Id == id, ct);

    private static IaConexionResponse Mapear(IaConexion conexion)
    {
        var proveedor = IaProveedores.Buscar(conexion.Proveedor);

        return new IaConexionResponse
        {
            Id = conexion.Id,
            Nombre = conexion.Nombre,
            Proveedor = conexion.Proveedor,
            ProveedorNombre = proveedor?.Nombre ?? conexion.Proveedor,
            TipoAutenticacion = conexion.Proveedor == IdChatGpt ? "oauth" : "api_key",
            BaseUrl = conexion.BaseUrl,
            Estado = conexion.Estado switch
            {
                EstadoIaConexion.RequiereReautenticacion => "requiere_reautenticacion",
                EstadoIaConexion.Error => "error",
                _ => "conectada"
            },
            UltimoError = conexion.UltimoError,
            CuentaEmail = conexion.CuentaEmail,
            Activa = conexion.Activa,
            Modelos = IaModelosJson.Deserializar(conexion.ModelosJson)
                .Select(x => new IaModeloDto
                {
                    Id = x.Id,
                    Nombre = x.Nombre,
                    ContextLength = x.ContextLength,
                    NivelesPensamiento = x.NivelesPensamiento,
                    NivelPredeterminado = x.NivelPredeterminado,
                    OrigenNiveles = x.OrigenNiveles
                })
                .ToList(),
            ModelosActualizadosEn = conexion.ModelosActualizadosEn,
            FechaCreacion = conexion.FechaCreacion
        };
    }

    private static IaProveedor ObtenerProveedor(string id) =>
        IaProveedores.Buscar(id) ?? throw new IaConfigurationException("Proveedor de IA no soportado.");

    private string Desproteger(string? valor)
    {
        try
        {
            return _secretProtector.UnprotectFromStorage(valor) ?? string.Empty;
        }
        catch (InvalidOperationException)
        {
            throw new IaConfigurationException("No se pudo leer la credencial guardada. Revisa las claves de Data Protection.");
        }
    }

    // Solo un servidor propio compatible con OpenAI puede funcionar sin clave. Los
    // espacios y caracteres no ASCII romperian la cabecera HTTP.
    private static string ValidarClave(IaProveedor proveedor, string? clave)
    {
        var limpia = clave?.Trim() ?? string.Empty;
        if (limpia.Length == 0 && proveedor.Id != "PERSONALIZADO")
        {
            throw new IaConfigurationException("La clave API es obligatoria.");
        }

        if (limpia.Any(ch => ch is <= ' ' or > '~'))
        {
            throw new IaConfigurationException("La clave API contiene espacios o caracteres no validos.");
        }

        return limpia;
    }

    private static bool CaducaPronto(DateTime? expira) =>
        expira is null || expira < DateTime.UtcNow.AddMinutes(5);

    private static string Truncar(string? mensaje, int max) =>
        string.IsNullOrEmpty(mensaje) ? string.Empty : mensaje.Length > max ? mensaje[..max] : mensaje;
}
