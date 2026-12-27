using System.Text.Json;
using System.Text.Json.Serialization;

namespace AtlasBalance.API.Services.IaConexiones;

public static class IaOrigenNiveles
{
    public const string Proveedor = "proveedor";
    public const string Referencia = "referencia";
    public const string Desconocido = "desconocido";
}

public sealed record IaModeloInfo
{
    public string Id { get; init; } = string.Empty;
    public string Nombre { get; init; } = string.Empty;
    public int? ContextLength { get; init; }
    public List<string> NivelesPensamiento { get; init; } = new();
    public string? NivelPredeterminado { get; init; }
    public string OrigenNiveles { get; init; } = IaOrigenNiveles.Desconocido;
    // null = el proveedor no lo declara; no se envia temperatura ni se omite por defecto.
    public bool? AdmiteTemperatura { get; init; }
}

/// <summary>
/// Catalogo de modelos serializado en IA_CONEXIONES.MODELOS_JSON. Deserializar
/// es tolerante: un JSON invalido devuelve lista vacia en vez de romper la ficha.
/// </summary>
public static class IaModelosJson
{
    private static readonly JsonSerializerOptions Opciones = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serializar(IEnumerable<IaModeloInfo>? modelos) =>
        JsonSerializer.Serialize(modelos ?? Array.Empty<IaModeloInfo>(), Opciones);

    public static List<IaModeloInfo> Deserializar(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<IaModeloInfo>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<IaModeloInfo>>(json, Opciones) ?? new List<IaModeloInfo>();
        }
        catch (JsonException)
        {
            return new List<IaModeloInfo>();
        }
    }
}
