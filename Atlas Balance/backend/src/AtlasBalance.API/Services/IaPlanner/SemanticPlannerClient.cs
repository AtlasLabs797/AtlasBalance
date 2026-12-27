using System.Text.Json;
using AtlasBalance.API.Data;
using AtlasBalance.API.Services;
using AtlasBalance.API.Services.IaConexiones;

namespace AtlasBalance.API.Services.IaPlanner;

// El proveedor recibe solo la pregunta saneada y el contrato cerrado. Nunca
// recibe contexto financiero, entidades locales ni resultados de herramientas.
public sealed class SemanticPlannerClient : ISemanticPlannerClient
{
    private readonly AppDbContext _dbContext;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISecretProtector _secretProtector;
    private readonly IIaConexionService _conexiones;

    public SemanticPlannerClient(
        AppDbContext dbContext,
        IHttpClientFactory httpClientFactory,
        ISecretProtector secretProtector,
        IIaConexionService? conexiones = null)
    {
        _dbContext = dbContext;
        _httpClientFactory = httpClientFactory;
        _secretProtector = secretProtector;
        _conexiones = conexiones ?? IaConexionServiceFactory.Crear(dbContext, httpClientFactory, secretProtector);
    }

    public async Task<SemanticPlanResponse> PlanToJsonAsync(
        string pregunta,
        IReadOnlyList<string> allowedOperations,
        CancellationToken cancellationToken,
        string? modelo = null,
        AiPseudonymMap? pseudonyms = null)
    {
        // El modelo llega ya validado desde la consulta: no se lee de otro sitio.
        if (string.IsNullOrWhiteSpace(modelo))
        {
            return new SemanticPlanResponse(null, false);
        }

        var conexion = await _conexiones.ResolverAsync(cancellationToken);
        if (conexion is null ||
            conexion.Estado == Models.EstadoIaConexion.RequiereReautenticacion)
        {
            return new SemanticPlanResponse(null, false);
        }

        string credencial;
        try
        {
            credencial = await _conexiones.ObtenerCredencialAsync(conexion.Id, cancellationToken);
        }
        catch (Exception ex) when (ex is IaReautenticacionRequeridaException or InvalidOperationException)
        {
            return new SemanticPlanResponse(null, false);
        }

        if (string.IsNullOrWhiteSpace(credencial) && conexion.Proveedor.Id != "PERSONALIZADO")
        {
            return new SemanticPlanResponse(null, false);
        }

        // V-02.08: el mapa de seudonimos lo construye el caller (mismas
        // entidades que ve el resto del flujo de IA, dentro del scope del
        // usuario) y se pasa aqui para redactar tambien nombres de cuenta y
        // de titular, no solo los patrones regex (IBAN, email) que ya
        // cubria DlpScrubber. Si no llega mapa (p.ej. tests), se mantiene
        // el comportamiento anterior con un mapa vacio.
        var safeQuestion = new DlpScrubber(pseudonyms ?? new AiPseudonymMap(Array.Empty<(string Nombre, string Tipo)>()))
            .Escanear(pregunta, "planificador");
        if (safeQuestion.FalloCerrado) return new SemanticPlanResponse(null, false);

        var info = conexion.Modelos.FirstOrDefault(x => string.Equals(x.Id, modelo, StringComparison.Ordinal));

        var peticion = new IaPeticion(
            conexion.Proveedor,
            conexion.BaseUrl,
            modelo,
            info,
            credencial,
            BuildSystemInstruction(allowedOperations),
            new[] { JsonSerializer.Serialize(safeQuestion.Texto) },
            NivelPlanner(info),
            MaxTokensRespuesta: 500,
            Temperatura: 0);

        var cliente = _httpClientFactory.CreateClient(conexion.Proveedor.HttpClientName ?? IaProveedores.ClienteGenerico);
        using var request = IaPeticiones.Crear(peticion);

        // V-02.08: a partir de aqui la llamada de red se dispatcha de verdad
        // (es facturable), asi que Dispatched=true incluso si la respuesta
        // HTTP falla o el contenido no se puede extraer.
        using var response = await cliente.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Un 400 con nivel o temperatura: se reintenta una vez sin ajustes.
            if ((int)response.StatusCode == 400 && !peticion.SinAjustes)
            {
                using var reintento = IaPeticiones.Crear(peticion with { SinAjustes = true });
                using var respuestaReintento = await cliente.SendAsync(reintento, cancellationToken);
                if (!respuestaReintento.IsSuccessStatusCode) return new SemanticPlanResponse(null, true);
                return new SemanticPlanResponse(
                    ExtractContent(IaPeticiones.NormalizarRespuesta(
                        conexion.Proveedor.Protocolo,
                        await respuestaReintento.Content.ReadAsStringAsync(cancellationToken))),
                    true);
            }

            return new SemanticPlanResponse(null, true);
        }

        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        return new SemanticPlanResponse(
            ExtractContent(IaPeticiones.NormalizarRespuesta(conexion.Proveedor.Protocolo, payload)),
            true);
    }

    // El planificador no debe razonar: el nivel mas bajo que el modelo declare.
    private static string NivelPlanner(IaModeloInfo? info)
    {
        var niveles = info?.NivelesPensamiento;
        if (niveles is null)
        {
            return "auto";
        }

        if (niveles.Contains("off", StringComparer.Ordinal))
        {
            return "off";
        }

        return niveles.Contains("low", StringComparer.Ordinal) ? "low" : "auto";
    }

    private static string BuildSystemInstruction(IReadOnlyList<string> operations) =>
        "Devuelve exclusivamente un objeto JSON sin markdown con operacion, metrica y filtros. " +
        "No uses SQL, tablas, expresiones ni campos no listados. Operaciones permitidas: " +
        string.Join(", ", operations) + ". " +
        "filtros solo puede tener divisas (array de strings), concepto (texto libre), " +
        "importe_minimo e importe_maximo (numeros, importes en valor absoluto) y periodo. " +
        "periodo es {\"tipo\": \"mes_actual|mes_anterior|trimestre_actual|ano_actual|ultimos_30_dias\"} " +
        "o, para un rango explicito, {\"desde\": \"YYYY-MM-DD\", \"hasta\": \"YYYY-MM-DD\"}.";

    private static string? ExtractContent(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content))
            {
                return content.GetString();
            }
            return root.TryGetProperty("output_text", out var output) ? output.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
