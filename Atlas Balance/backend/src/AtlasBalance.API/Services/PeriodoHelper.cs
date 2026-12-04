namespace AtlasBalance.API.Services;

/// <summary>
/// Periodos de los resumenes (evolucion de saldo y desglose). La tabla de
/// periodos vive aqui; cada llamador aporta el valor por defecto que quiere
/// cuando el periodo recibido no es valido.
/// </summary>
internal static class PeriodoHelper
{
    public static string? Normalize(string? periodo, string? fallback)
    {
        var normalized = (periodo ?? "1m").Trim().ToLowerInvariant();
        return normalized switch
        {
            "1m" => "1m",
            "3m" => "3m",
            "6m" => "6m",
            "9m" => "9m",
            "12m" => "12m",
            "18m" => "18m",
            "24m" => "24m",
            _ => fallback
        };
    }

    public static int GetMeses(string periodo)
    {
        return periodo switch
        {
            "1m" => 1,
            "3m" => 3,
            "6m" => 6,
            "9m" => 9,
            "12m" => 12,
            "18m" => 18,
            "24m" => 24,
            _ => 1
        };
    }

    public static DateOnly GetStart(string periodo, DateOnly today)
    {
        return today.AddMonths(-GetMeses(periodo));
    }
}
