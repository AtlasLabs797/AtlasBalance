using System.Text.Json;

namespace AtlasBalance.API.Services;

internal static class JsonArrayParser
{
    /// <summary>
    /// Deserializa un array JSON de strings. null, vacio o JSON invalido devuelven null.
    /// </summary>
    public static IReadOnlyList<string>? ParseStringArray(string? rawJson)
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
}
