using AtlasBalance.API.Constants;
using AtlasBalance.API.Data;
using AtlasBalance.API.Models;
using AtlasBalance.API.Services.IaConexiones;

namespace AtlasBalance.API.Tests;

/// <summary>
/// V-03.04: las siembras de IA ya no usan claves en CONFIGURACION. Este helper
/// anade una conexion ACTIVA con la credencial en claro (los tests usan
/// PlainTextSecretProtector) y su catalogo de modelos.
/// </summary>
internal static class IaConexionTestSeed
{
    public static IaConexion Agregar(
        AppDbContext db,
        string proveedor,
        string? modelo,
        string? apiKey = "test-key",
        bool activa = true,
        IReadOnlyList<string>? niveles = null,
        int? contextLength = null,
        string? baseUrl = null,
        string? nombre = null,
        IReadOnlyList<IaModeloInfo>? catalogo = null,
        string? cuentaEmail = null)
    {
        IReadOnlyList<IaModeloInfo> modelos;
        if (catalogo is not null)
        {
            modelos = catalogo;
        }
        else if (modelo is null)
        {
            modelos = Array.Empty<IaModeloInfo>();
        }
        else
        {
            modelos =
            [
                new IaModeloInfo
                {
                    Id = modelo,
                    Nombre = modelo,
                    ContextLength = contextLength,
                    NivelesPensamiento = (niveles ?? NivelesPorDefecto(proveedor, modelo)).ToList(),
                    OrigenNiveles = IaOrigenNiveles.Proveedor
                }
            ];
        }

        var conexion = new IaConexion
        {
            Id = Guid.NewGuid(),
            Nombre = nombre ?? proveedor,
            Proveedor = proveedor,
            BaseUrl = baseUrl,
            // En claro: los tests usan PlainTextSecretProtector.
            CredencialProtegida = apiKey ?? string.Empty,
            Estado = EstadoIaConexion.Conectada,
            Activa = activa,
            CuentaEmail = cuentaEmail,
            Modelo = modelo,
            ModelosJson = IaModelosJson.Serializar(modelos),
            ModelosActualizadosEn = DateTime.UtcNow,
            FechaCreacion = DateTime.UtcNow
        };

        db.IaConexiones.Add(conexion);
        return conexion;
    }

    /// <summary>Niveles que declara el proveedor para ese modelo en los tests.</summary>
    public static IReadOnlyList<string> NivelesPorDefecto(string proveedor, string modelo) => proveedor switch
    {
        "MINIMAX" when modelo == AiConfiguration.MiniMaxM3Model => ["auto", "on", "off"],
        "MINIMAX" when modelo == AiConfiguration.MiniMaxM31FlashModel => ["auto", "low", "medium", "high", "xhigh", "max"],
        "MINIMAX" => ["auto"],
        "OPENAI" or "OPENROUTER" or "ANTHROPIC" or "CHATGPT" => ["auto", "low", "medium", "high"],
        _ => ["auto"]
    };
}
