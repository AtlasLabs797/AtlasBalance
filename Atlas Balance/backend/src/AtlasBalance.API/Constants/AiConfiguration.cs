using System.Runtime.CompilerServices;

namespace AtlasBalance.API.Constants;

public static class AiConfiguration
{
    public const int MaxQuestionLength = 500;
    public const string OpenRouterAutoModel = "openrouter/auto";
    public const string OpenRouterFreeModel = "openrouter/free";
    public const string OpenRouterDefaultModel = OpenRouterAutoModel;
    public const string OpenRouterGptOss120BModel = "openai/gpt-oss-120b:free";
    public const string MiniMaxM31FlashModel = "MiniMax-M3.1-Flash";
    public const int MiniMaxM31ContextWindow = 1_000_000;
    public const string MiniMaxM3Model = "MiniMax-M3";
    public const string MiniMaxM27Model = "MiniMax-M2.7";

    public const string ThinkingModeAuto = "auto";

    public static string ResolveOpenRouterRuntimeModel(string? model)
    {
        var normalized = model?.Trim() ?? string.Empty;
        return IsValidOpenRouterModelId(normalized) ? normalized : OpenRouterDefaultModel;
    }

    public static bool IsOpenRouterFreeModel(string? model)
    {
        var normalized = model?.Trim() ?? string.Empty;
        return string.Equals(normalized, OpenRouterFreeModel, StringComparison.Ordinal) ||
               normalized.EndsWith(":free", StringComparison.OrdinalIgnoreCase);
    }

    // A-5: bloque de privacidad de OpenRouter (retencion cero de datos y
    // rechazo de la recogida de datos). Vive aqui para que TODAS las llamadas
    // a OpenRouter usen el MISMO constructor.
    // Devuelve null cuando el modelo es gratuito: los endpoints `openrouter/free`
    // y `*:free` no garantizan rutas compatibles con ZDR/data_collection=deny y
    // OpenRouter responde 404.
    public static IReadOnlyDictionary<string, object?>? OpenRouterPrivacyProvider(string? provider, string? runtimeModel)
    {
        if (NormalizeProvider(provider) != "OPENROUTER" || IsOpenRouterFreeModel(runtimeModel))
        {
            return null;
        }

        return new Dictionary<string, object?>
        {
            ["zdr"] = true,
            ["data_collection"] = "deny"
        };
    }

    public static string NormalizeProvider(string? provider)
    {
        var normalized = provider?.Trim().ToUpperInvariant();
        return string.IsNullOrWhiteSpace(normalized) ? "OPENROUTER" : normalized;
    }

    public static bool IsValidOpenRouterModelId(string? model)
    {
        var normalized = model?.Trim() ?? string.Empty;
        if (normalized.Length is < 3 or > 160)
        {
            return false;
        }

        if (normalized.Contains("..", StringComparison.Ordinal) ||
            normalized.Contains("//", StringComparison.Ordinal) ||
            normalized.StartsWith("/", StringComparison.Ordinal) ||
            normalized.EndsWith("/", StringComparison.Ordinal))
        {
            return false;
        }

        return normalized.All(ch =>
            char.IsAsciiLetterOrDigit(ch) ||
            ch is '/' or '-' or '_' or '.' or ':' or '+');
    }
}

// R-2: snapshot de CONFIGURACIONES compartido dentro de la misma peticion.
//
// Se cachea por instancia del DbContext (scoped): AtlasAiService y
// SemanticPlannerClient reciben el MISMO contexto scoped, asi que la tabla
// CONFIGURACIONES se lee una sola vez por pregunta en vez de dos.
//
// Se eligio el snapshot por contexto y no un cache de proceso con TTL porque
// el TTL dejaria una ventana de configuracion obsoleta (el admin cambia el
// modelo y el servicio sigue sirviendo el anterior hasta que caduque). Aqui
// el snapshot caduca con el scope: no hay contenido obsoleto posible.
public static class AiConfigSnapshot
{
    private sealed class Holder
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public IReadOnlyDictionary<string, string>? Valores;
    }

    private static readonly ConditionalWeakTable<object, Holder> Holders = new();

    public static async Task<IReadOnlyDictionary<string, string>> GetAsync(
        object cacheKey,
        Func<Task<IReadOnlyDictionary<string, string>>> loader,
        CancellationToken cancellationToken)
    {
        var holder = Holders.GetValue(cacheKey, _ => new Holder());
        await holder.Gate.WaitAsync(cancellationToken);
        try
        {
            if (holder.Valores is not null)
            {
                return holder.Valores;
            }

            var valores = await loader();
            holder.Valores = valores;
            return valores;
        }
        finally
        {
            holder.Gate.Release();
        }
    }
}
