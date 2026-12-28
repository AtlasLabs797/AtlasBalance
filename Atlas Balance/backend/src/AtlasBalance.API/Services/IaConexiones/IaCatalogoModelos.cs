using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AtlasBalance.API.Constants;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AtlasBalance.API.Services.IaConexiones;

public interface IIaCatalogoModelos
{
    Task<IReadOnlyList<IaModeloInfo>> DetectarAsync(IaProveedor proveedor, string? baseUrl, string credencial, CancellationToken ct);
}

public sealed class IaCatalogoModelos : IIaCatalogoModelos
{
    private const int MaxModelos = 1000;
    private const int MaxPaginasAnthropic = 5;
    private const int MaxCuerpoBytes = 10 * 1024 * 1024;
    private const string ClaveReferencia = "ia-catalogo-referencia-openrouter";
    private static readonly TimeSpan TtlReferencia = TimeSpan.FromHours(6);

    // Orden canonico: auto siempre el primero.
    private static readonly string[] OrdenCanonico =
        ["auto", "on", "off", "minimal", "low", "medium", "high", "xhigh", "max"];

    // Modelos que no sirven para chat: se filtran de los catalogos genericos.
    private static readonly string[] IdsExcluidos =
    [
        "embedding", "embed", "whisper", "tts", "dall-e", "moderation", "image", "audio",
        "realtime", "transcribe", "sora", "veo", "imagen", "lyria", "ocr", "rerank",
        "guard", "babbage", "davinci", "computer-use", "codex-mini"
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<IaCatalogoModelos> _logger;

    public IaCatalogoModelos(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<IaCatalogoModelos> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    // Niveles == null: el proveedor no declara nada y hay que ir a la referencia.
    private sealed record ModeloCrudo(
        string Id,
        string Nombre,
        int? ContextLength,
        List<string>? Niveles,
        string? NivelPredeterminado,
        bool? AdmiteTemperatura);

    public async Task<IReadOnlyList<IaModeloInfo>> DetectarAsync(
        IaProveedor proveedor,
        string? baseUrl,
        string credencial,
        CancellationToken ct)
    {
        var crudos = proveedor.Id switch
        {
            "OPENROUTER" => await DescargarOpenRouterAsync(proveedor, baseUrl, credencial, ct),
            "ANTHROPIC" => await DescargarAnthropicAsync(proveedor, baseUrl, credencial, ct),
            "CHATGPT" => await DescargarChatGptAsync(proveedor, baseUrl, credencial, ct),
            _ => await DescargarGenericoAsync(proveedor, baseUrl, credencial, ct)
        };

        return await CompletarConReferenciaAsync(proveedor, crudos, ct);
    }

    private async Task<List<ModeloCrudo>> DescargarOpenRouterAsync(
        IaProveedor proveedor,
        string? baseUrl,
        string credencial,
        CancellationToken ct)
    {
        var cuerpo = await DescargarAsync(proveedor, baseUrl, "models", credencial, ct);
        return cuerpo is null ? new List<ModeloCrudo>() : ParsearOpenRouter(cuerpo);
    }

    private async Task<List<ModeloCrudo>> DescargarChatGptAsync(
        IaProveedor proveedor,
        string? baseUrl,
        string credencial,
        CancellationToken ct)
    {
        var cuerpo = await DescargarAsync(proveedor, baseUrl, "models", credencial, ct);
        return cuerpo is null ? new List<ModeloCrudo>() : ParsearChatGpt(cuerpo);
    }

    private async Task<List<ModeloCrudo>> DescargarGenericoAsync(
        IaProveedor proveedor,
        string? baseUrl,
        string credencial,
        CancellationToken ct)
    {
        var cuerpo = await DescargarAsync(proveedor, baseUrl, "models", credencial, ct);
        return cuerpo is null ? new List<ModeloCrudo>() : ParsearGenerico(cuerpo);
    }

    private async Task<List<ModeloCrudo>> DescargarAnthropicAsync(
        IaProveedor proveedor,
        string? baseUrl,
        string credencial,
        CancellationToken ct)
    {
        var resultado = new List<ModeloCrudo>();
        string? afterId = null;

        for (var pagina = 0; pagina < MaxPaginasAnthropic; pagina++)
        {
            var ruta = afterId is null
                ? "models?limit=1000"
                : $"models?limit=1000&after_id={Uri.EscapeDataString(afterId)}";

            var cuerpo = await DescargarAsync(proveedor, baseUrl, ruta, credencial, ct);
            if (cuerpo is null)
            {
                break;
            }

            var (modelos, hayMas, ultimoId) = ParsearAnthropic(cuerpo);
            resultado.AddRange(modelos);

            if (!hayMas || string.IsNullOrWhiteSpace(ultimoId))
            {
                break;
            }

            afterId = ultimoId;
        }

        return resultado;
    }

    /// <summary>
    /// Devuelve null cuando el proveedor PERSONALIZADO no expone listado (404/405):
    /// el admin puede conectar sin catalogo.
    /// </summary>
    private async Task<string?> DescargarAsync(
        IaProveedor proveedor,
        string? baseUrl,
        string ruta,
        string? credencial,
        CancellationToken ct)
    {
        var cliente = _httpClientFactory.CreateClient(proveedor.HttpClientName ?? IaProveedores.ClienteGenerico);
        using var peticion = new HttpRequestMessage(HttpMethod.Get, IaProveedores.CrearUri(proveedor, baseUrl, ruta));
        peticion.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(credencial))
        {
            if (proveedor.Id == "ANTHROPIC")
            {
                peticion.Headers.TryAddWithoutValidation("x-api-key", credencial);
                peticion.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            }
            else
            {
                peticion.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credencial);
            }
        }

        HttpResponseMessage respuesta;
        try
        {
            respuesta = await cliente.SendAsync(peticion, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            throw new IaProviderException($"No se pudo conectar con {proveedor.Nombre}. Reintenta en unos segundos.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IaProviderException($"{proveedor.Nombre} tardo demasiado en responder. Reintenta en unos segundos.");
        }

        using (respuesta)
        {
            if (respuesta.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new IaCredencialRechazadaException($"{proveedor.Nombre} ha rechazado la credencial.");
            }

            if (proveedor.Id == "PERSONALIZADO" &&
                respuesta.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                return null;
            }

            if (!respuesta.IsSuccessStatusCode)
            {
                // El cuerpo no se vuelca nunca: podria incluir la clave o datos de la cuenta.
                throw new IaProviderException($"{proveedor.Nombre} no ha respondido correctamente ({(int)respuesta.StatusCode}).");
            }

            return await LeerCuerpoAsync(respuesta, proveedor.Nombre, ct);
        }
    }

    private static async Task<string> LeerCuerpoAsync(HttpResponseMessage respuesta, string nombre, CancellationToken ct)
    {
        await using var stream = await respuesta.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[8192];
        using var memoria = new MemoryStream();

        while (true)
        {
            var leidos = await stream.ReadAsync(buffer, ct);
            if (leidos == 0)
            {
                break;
            }

            if (memoria.Length + leidos > MaxCuerpoBytes)
            {
                throw new IaProviderException($"{nombre} devolvio un catalogo demasiado grande.");
            }

            memoria.Write(buffer, 0, leidos);
        }

        return Encoding.UTF8.GetString(memoria.ToArray());
    }

    // Un 200 que no es un catalogo (portal cautivo, URL equivocada) no puede darse
    // por una conexion valida sin modelos.
    private static IaProviderException CatalogoIlegible() =>
        new("La respuesta del proveedor no es un catalogo de modelos. Revisa la direccion.");

    private static List<ModeloCrudo> ParsearOpenRouter(string cuerpo)
    {
        var modelos = new List<ModeloCrudo>();
        JsonDocument documento;
        try
        {
            documento = JsonDocument.Parse(cuerpo);
        }
        catch (JsonException)
        {
            throw CatalogoIlegible();
        }

        using (documento)
        {
            var root = documento.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                throw CatalogoIlegible();
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !ObtenerTexto(item, "id", out var id) ||
                    string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var idModelo = id!.Trim();
                if (!EsSoloTexto(item))
                {
                    continue;
                }

                var nombre = ObtenerTexto(item, "name", out var nombreCrudo) && !string.IsNullOrWhiteSpace(nombreCrudo)
                    ? nombreCrudo!.Trim()
                    : idModelo;

                var niveles = new List<string> { "auto" };
                string? predeterminado = null;

                if (item.TryGetProperty("reasoning", out var reasoning) && reasoning.ValueKind == JsonValueKind.Object)
                {
                    var obligatorio = reasoning.TryGetProperty("mandatory", out var mandatory) &&
                                      mandatory.ValueKind == JsonValueKind.True;

                    if (reasoning.TryGetProperty("supported_efforts", out var efforts))
                    {
                        if (efforts.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var effort in efforts.EnumerateArray())
                            {
                                if (effort.ValueKind == JsonValueKind.String && effort.GetString() is { } valor)
                                {
                                    niveles.Add(valor);
                                }
                            }
                        }
                        else if (efforts.ValueKind == JsonValueKind.Null)
                        {
                            // Presente pero sin detalle: OpenRouter admite todo el rango.
                            niveles.AddRange(["xhigh", "high", "medium", "low", "minimal", "none"]);
                        }
                    }

                    if (obligatorio)
                    {
                        niveles.RemoveAll(x => x is "none" or "off");
                    }

                    if (ObtenerTexto(reasoning, "default_effort", out var porDefecto) && !string.IsNullOrWhiteSpace(porDefecto))
                    {
                        predeterminado = porDefecto;
                    }
                }

                bool? admiteTemperatura = null;
                if (item.TryGetProperty("supported_parameters", out var parametros) &&
                    parametros.ValueKind == JsonValueKind.Array)
                {
                    admiteTemperatura = parametros.EnumerateArray().Any(x =>
                        x.ValueKind == JsonValueKind.String &&
                        string.Equals(x.GetString(), "temperature", StringComparison.Ordinal));
                }

                modelos.Add(new ModeloCrudo(
                    idModelo,
                    nombre,
                    ObtenerEntero(item, "context_length"),
                    niveles,
                    predeterminado,
                    admiteTemperatura));
            }
        }

        return modelos;
    }

    private static bool EsSoloTexto(JsonElement item)
    {
        if (!item.TryGetProperty("architecture", out var arquitectura) ||
            arquitectura.ValueKind != JsonValueKind.Object ||
            !arquitectura.TryGetProperty("output_modalities", out var modalidades) ||
            modalidades.ValueKind != JsonValueKind.Array)
        {
            return true;
        }

        var lista = modalidades.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()!.Trim().ToLowerInvariant())
            .ToList();

        return lista.Count == 0 || lista.All(x => x == "text");
    }

    private static (List<ModeloCrudo> Modelos, bool HayMas, string? UltimoId) ParsearAnthropic(string cuerpo)
    {
        var modelos = new List<ModeloCrudo>();
        JsonDocument documento;
        try
        {
            documento = JsonDocument.Parse(cuerpo);
        }
        catch (JsonException)
        {
            throw CatalogoIlegible();
        }

        using (documento)
        {
            var root = documento.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw CatalogoIlegible();
            }

            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        !ObtenerTexto(item, "id", out var id) ||
                        string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    var idModelo = id!.Trim();
                    var nombre = ObtenerTexto(item, "display_name", out var nombreCrudo) && !string.IsNullOrWhiteSpace(nombreCrudo)
                        ? nombreCrudo!.Trim()
                        : idModelo;

                    List<string>? niveles = null;
                    if (item.TryGetProperty("capabilities", out var capacidades) &&
                        capacidades.ValueKind == JsonValueKind.Object)
                    {
                        niveles = ["auto"];

                        if (capacidades.TryGetProperty("effort", out var effort) &&
                            effort.ValueKind == JsonValueKind.Object &&
                            effort.TryGetProperty("supported", out var effortSoportado) &&
                            effortSoportado.ValueKind == JsonValueKind.True)
                        {
                            foreach (var nivel in new[] { "low", "medium", "high", "xhigh", "max" })
                            {
                                if (effort.TryGetProperty(nivel, out var sub) &&
                                    sub.ValueKind == JsonValueKind.Object &&
                                    sub.TryGetProperty("supported", out var subSoportado) &&
                                    subSoportado.ValueKind == JsonValueKind.True)
                                {
                                    niveles.Add(nivel);
                                }
                            }
                        }

                        if (capacidades.TryGetProperty("thinking", out var thinking) &&
                            thinking.ValueKind == JsonValueKind.Object &&
                            thinking.TryGetProperty("types", out var tipos) &&
                            tipos.ValueKind == JsonValueKind.Object &&
                            tipos.TryGetProperty("disabled", out var deshabilitado) &&
                            deshabilitado.ValueKind == JsonValueKind.Object &&
                            deshabilitado.TryGetProperty("supported", out var deshabilitadoSoportado) &&
                            deshabilitadoSoportado.ValueKind == JsonValueKind.True)
                        {
                            niveles.Add("off");
                        }
                    }

                    modelos.Add(new ModeloCrudo(
                        idModelo,
                        nombre,
                        ObtenerEntero(item, "max_input_tokens"),
                        niveles,
                        null,
                        false));
                }
            }

            var hayMas = root.TryGetProperty("has_more", out var mas) && mas.ValueKind == JsonValueKind.True;
            var ultimoId = ObtenerTexto(root, "last_id", out var lastId) ? lastId?.Trim() : null;
            return (modelos, hayMas, ultimoId);
        }
    }

    private static List<ModeloCrudo> ParsearChatGpt(string cuerpo)
    {
        var modelos = new List<ModeloCrudo>();
        JsonDocument documento;
        try
        {
            documento = JsonDocument.Parse(cuerpo);
        }
        catch (JsonException)
        {
            throw CatalogoIlegible();
        }

        using (documento)
        {
            var root = documento.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("models", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                throw CatalogoIlegible();
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!ObtenerTexto(item, "visibility", out var visibilidad) ||
                    !string.Equals(visibilidad?.Trim(), "list", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!ObtenerTexto(item, "slug", out var slug) || string.IsNullOrWhiteSpace(slug))
                {
                    continue;
                }

                var idModelo = slug!.Trim();
                var nombre = ObtenerTexto(item, "display_name", out var nombreCrudo) && !string.IsNullOrWhiteSpace(nombreCrudo)
                    ? nombreCrudo!.Trim()
                    : idModelo;

                List<string>? niveles = null;
                if (item.TryGetProperty("supported_reasoning_levels", out var nivelesJson) &&
                    nivelesJson.ValueKind == JsonValueKind.Array)
                {
                    niveles = ["auto"];
                    foreach (var entrada in nivelesJson.EnumerateArray())
                    {
                        if (entrada.ValueKind == JsonValueKind.String && entrada.GetString() is { } texto)
                        {
                            niveles.Add(texto);
                        }
                        else if (entrada.ValueKind == JsonValueKind.Object &&
                                 ObtenerTexto(entrada, "effort", out var effort) &&
                                 effort is not null)
                        {
                            niveles.Add(effort!);
                        }
                    }
                }

                var predeterminado = ObtenerTexto(item, "default_reasoning_level", out var porDefecto) ? porDefecto : null;

                modelos.Add(new ModeloCrudo(
                    idModelo,
                    nombre,
                    ObtenerEntero(item, "context_window"),
                    niveles,
                    predeterminado,
                    false));
            }
        }

        return modelos;
    }

    private static List<ModeloCrudo> ParsearGenerico(string cuerpo)
    {
        var modelos = new List<ModeloCrudo>();
        JsonDocument documento;
        try
        {
            documento = JsonDocument.Parse(cuerpo);
        }
        catch (JsonException)
        {
            throw CatalogoIlegible();
        }

        using (documento)
        {
            var root = documento.RootElement;
            JsonElement data;
            if (root.ValueKind == JsonValueKind.Array)
            {
                data = root;
            }
            else if (root.ValueKind == JsonValueKind.Object &&
                     root.TryGetProperty("data", out var propiedad) &&
                     propiedad.ValueKind == JsonValueKind.Array)
            {
                data = propiedad;
            }
            else
            {
                throw CatalogoIlegible();
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !ObtenerTexto(item, "id", out var id) ||
                    string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var idModelo = id!.Trim();
                if (idModelo.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                {
                    idModelo = idModelo["models/".Length..];
                }

                if (idModelo.Length == 0 ||
                    IdsExcluidos.Any(x => idModelo.Contains(x, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var nombre = ObtenerTexto(item, "name", out var nombreCrudo) && !string.IsNullOrWhiteSpace(nombreCrudo)
                    ? nombreCrudo!.Trim()
                    : idModelo;

                modelos.Add(new ModeloCrudo(idModelo, nombre, null, null, null, null));
            }
        }

        return modelos;
    }

    private async Task<IReadOnlyList<IaModeloInfo>> CompletarConReferenciaAsync(
        IaProveedor proveedor,
        List<ModeloCrudo> crudos,
        CancellationToken ct)
    {
        Dictionary<string, IaModeloInfo>? indice = null;
        if (crudos.Any(x => x.Niveles is null))
        {
            var referencia = await ObtenerReferenciaAsync(ct);
            if (referencia is not null)
            {
                indice = new Dictionary<string, IaModeloInfo>(StringComparer.Ordinal);
                foreach (var modelo in referencia)
                {
                    indice.TryAdd(modelo.Id.ToLowerInvariant(), modelo);
                }
            }
        }

        var resultado = new List<IaModeloInfo>();
        var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var crudo in crudos)
        {
            if (resultado.Count >= MaxModelos)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(crudo.Id) || !vistos.Add(crudo.Id))
            {
                continue;
            }

            if (crudo.Niveles is not null)
            {
                resultado.Add(new IaModeloInfo
                {
                    Id = crudo.Id,
                    Nombre = crudo.Nombre,
                    ContextLength = crudo.ContextLength,
                    NivelesPensamiento = NormalizarNiveles(crudo.Niveles),
                    NivelPredeterminado = NormalizarNivel(crudo.NivelPredeterminado),
                    OrigenNiveles = IaOrigenNiveles.Proveedor,
                    AdmiteTemperatura = crudo.AdmiteTemperatura
                });
                continue;
            }

            var fijos = NivelesFijos(crudo.Id);
            if (fijos is not null)
            {
                resultado.Add(new IaModeloInfo
                {
                    Id = crudo.Id,
                    Nombre = crudo.Nombre,
                    ContextLength = crudo.ContextLength,
                    NivelesPensamiento = fijos,
                    OrigenNiveles = IaOrigenNiveles.Referencia,
                    AdmiteTemperatura = crudo.AdmiteTemperatura
                });
                continue;
            }

            var coincidencia = indice is null ? null : BuscarReferencia(indice, proveedor, crudo.Id);
            if (coincidencia is not null)
            {
                resultado.Add(new IaModeloInfo
                {
                    Id = crudo.Id,
                    Nombre = crudo.Nombre,
                    ContextLength = crudo.ContextLength ?? coincidencia.ContextLength,
                    NivelesPensamiento = NormalizarNiveles(coincidencia.NivelesPensamiento),
                    NivelPredeterminado = NormalizarNivel(coincidencia.NivelPredeterminado),
                    OrigenNiveles = IaOrigenNiveles.Referencia,
                    AdmiteTemperatura = crudo.AdmiteTemperatura ?? coincidencia.AdmiteTemperatura
                });
                continue;
            }

            resultado.Add(new IaModeloInfo
            {
                Id = crudo.Id,
                Nombre = crudo.Nombre,
                ContextLength = crudo.ContextLength,
                NivelesPensamiento = ["auto"],
                OrigenNiveles = IaOrigenNiveles.Desconocido,
                AdmiteTemperatura = crudo.AdmiteTemperatura
            });
        }

        return resultado;
    }

    // Modelos de MiniMax que no aparecen en el catalogo publico de OpenRouter.
    private static List<string>? NivelesFijos(string id)
    {
        if (string.Equals(id, AiConfiguration.MiniMaxM3Model, StringComparison.Ordinal))
        {
            return ["auto", "on", "off"];
        }

        if (string.Equals(id, AiConfiguration.MiniMaxM27Model, StringComparison.Ordinal))
        {
            return ["auto"];
        }

        return null;
    }

    private static IaModeloInfo? BuscarReferencia(
        Dictionary<string, IaModeloInfo> indice,
        IaProveedor proveedor,
        string id)
    {
        var baseMinusculas = id.ToLowerInvariant();
        var sinFecha = QuitarSufijoFecha(baseMinusculas);

        var candidatos = new List<string>();
        if (proveedor.PrefijoReferencia is { } prefijo)
        {
            candidatos.Add($"{prefijo}/{baseMinusculas}");
            if (sinFecha != baseMinusculas)
            {
                candidatos.Add($"{prefijo}/{sinFecha}");
            }
        }

        candidatos.Add(baseMinusculas);
        if (sinFecha != baseMinusculas)
        {
            candidatos.Add(sinFecha);
        }

        foreach (var candidato in candidatos)
        {
            if (indice.TryGetValue(candidato, out var modelo))
            {
                return modelo;
            }
        }

        return null;
    }

    private static string QuitarSufijoFecha(string id)
    {
        var resultado = id;
        if (resultado.EndsWith("-latest", StringComparison.Ordinal))
        {
            resultado = resultado[..^"-latest".Length];
        }

        resultado = Regex.Replace(resultado, @"-\d{4}-\d{2}-\d{2}$", string.Empty);
        resultado = Regex.Replace(resultado, @"-\d{8}$", string.Empty);

        if (resultado.EndsWith("-latest", StringComparison.Ordinal))
        {
            resultado = resultado[..^"-latest".Length];
        }

        return resultado;
    }

    /// <summary>
    /// Catalogo publico de OpenRouter, sin credencial. Si falla no rompe nada:
    /// los modelos se quedan sin niveles (origen desconocido).
    /// </summary>
    private async Task<IReadOnlyList<IaModeloInfo>?> ObtenerReferenciaAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(ClaveReferencia, out IReadOnlyList<IaModeloInfo>? cacheada) && cacheada is not null)
        {
            return cacheada;
        }

        try
        {
            var cliente = _httpClientFactory.CreateClient("openrouter");
            using var peticion = new HttpRequestMessage(HttpMethod.Get, "models");
            peticion.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var respuesta = await cliente.SendAsync(peticion, ct);
            if (!respuesta.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "El catalogo de referencia de OpenRouter respondio {Estado}.",
                    (int)respuesta.StatusCode);
                return null;
            }

            var cuerpo = await LeerCuerpoAsync(respuesta, "OpenRouter", ct);
            var modelos = ParsearOpenRouter(cuerpo)
                .Where(x => !string.IsNullOrWhiteSpace(x.Id))
                .Select(x => new IaModeloInfo
                {
                    Id = x.Id,
                    Nombre = x.Nombre,
                    ContextLength = x.ContextLength,
                    NivelesPensamiento = NormalizarNiveles(x.Niveles ?? ["auto"]),
                    NivelPredeterminado = NormalizarNivel(x.NivelPredeterminado),
                    OrigenNiveles = IaOrigenNiveles.Proveedor,
                    AdmiteTemperatura = x.AdmiteTemperatura
                })
                .ToList();

            _cache.Set(ClaveReferencia, (IReadOnlyList<IaModeloInfo>)modelos, TtlReferencia);
            return modelos;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IaProviderException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning(
                "No se pudo consultar el catalogo de referencia de OpenRouter ({Tipo}).",
                ex.GetType().Name);
            return null;
        }
    }

    private static List<string> NormalizarNiveles(IEnumerable<string> niveles)
    {
        var aceptados = new HashSet<string>(StringComparer.Ordinal);
        foreach (var nivel in niveles)
        {
            if (NormalizarNivel(nivel) is { } normalizado)
            {
                aceptados.Add(normalizado);
            }
        }

        aceptados.Add("auto");
        return OrdenCanonico.Where(aceptados.Contains).ToList();
    }

    private static string? NormalizarNivel(string? nivel)
    {
        if (string.IsNullOrWhiteSpace(nivel))
        {
            return null;
        }

        var normalizado = nivel.Trim().ToLowerInvariant();
        if (normalizado == "none")
        {
            normalizado = "off";
        }

        return OrdenCanonico.Contains(normalizado, StringComparer.Ordinal) ? normalizado : null;
    }

    private static bool ObtenerTexto(JsonElement elemento, string propiedad, out string? valor)
    {
        valor = null;
        if (elemento.ValueKind != JsonValueKind.Object ||
            !elemento.TryGetProperty(propiedad, out var propiedadElemento) ||
            propiedadElemento.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        valor = propiedadElemento.GetString();
        return true;
    }

    private static int? ObtenerEntero(JsonElement elemento, string propiedad)
    {
        if (elemento.ValueKind != JsonValueKind.Object ||
            !elemento.TryGetProperty(propiedad, out var propiedadElemento) ||
            propiedadElemento.ValueKind != JsonValueKind.Number ||
            !propiedadElemento.TryGetInt32(out var valor))
        {
            return null;
        }

        return valor;
    }
}
