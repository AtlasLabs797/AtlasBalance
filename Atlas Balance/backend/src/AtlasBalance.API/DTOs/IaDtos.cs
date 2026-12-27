using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace AtlasBalance.API.DTOs;

public sealed class IaConfigResponse
{
    // V-03.04: provider y model salen de la conexion activa; cadena vacia
    // cuando no hay ninguna o el modelo inicial ya no es elegible.
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public bool Habilitada { get; set; }
    public bool UsuarioPuedeUsar { get; set; }
    // S-4: los campos globales son nulables. Para un usuario que no es ADMIN
    // se devuelven en null y la API los OMITE del JSON (DefaultIgnoreCondition
    // = WhenWritingNull). Para ADMIN se devuelven con su valor.
    public string? ConexionNombre { get; set; }
    // Sin el nombre explicito saldria usa_plan_chat_gpt y el chat no lo leeria.
    [JsonPropertyName("usa_plan_chatgpt")]
    public bool UsaPlanChatGpt { get; set; }
    public bool Configurada { get; set; }
    public string MensajeEstado { get; set; } = string.Empty;
    // P2 V-03.01: opt-in explicito del admin para permitir modelos gratuitos de
    // OpenRouter, que no garantizan retencion cero de datos financieros.
    public bool PermiteRetencionDatos { get; set; }
    // V-03.04: modelos que el usuario puede elegir junto a la caja del chat.
    // Siempre presente: lista vacia si no hay conexion, la IA esta apagada o
    // el usuario no tiene permiso.
    [JsonPropertyName("modelos")]
    public IReadOnlyList<IaModeloChatDto> Modelos { get; set; } = Array.Empty<IaModeloChatDto>();
    public int? RequestsPorMinuto { get; set; }
    public int? RequestsPorHora { get; set; }
    public int? RequestsPorDia { get; set; }
    public int? RequestsGlobalesPorDia { get; set; }
    public decimal? PresupuestoMensualEur { get; set; }
    public decimal? PresupuestoMensualUsuarioEur { get; set; }
    public decimal? PresupuestoTotalEur { get; set; }
    public decimal? CosteMesEstimadoEur { get; set; }
    public decimal CosteMesUsuarioEstimadoEur { get; set; }
    public decimal? CosteTotalEstimadoEur { get; set; }
    public int RequestsMesUsuario { get; set; }
    public long TokensEntradaMesUsuario { get; set; }
    public long TokensSalidaMesUsuario { get; set; }
    public int? PorcentajeAvisoPresupuesto { get; set; }
    public decimal? InputCostPerMillionTokensEur { get; set; }
    public decimal? OutputCostPerMillionTokensEur { get; set; }
    public int? MaxInputTokens { get; set; }
    public int? MaxOutputTokens { get; set; }
    public int? MaxContextRows { get; set; }
}

// V-03.04: un modelo detectado de la conexion activa, tal y como se ofrece
// en el selector del chat.
public sealed class IaModeloChatDto
{
    public string Id { get; set; } = string.Empty;
    public string Nombre { get; set; } = string.Empty;
    public IReadOnlyList<string> NivelesPensamiento { get; set; } = Array.Empty<string>();
    public string? NivelPredeterminado { get; set; }
    // Gratuito solo tiene sentido en OpenRouter: no garantiza retencion cero.
    public bool Gratuito { get; set; }
}

public sealed class UpdateIaConfigRequest
{
    // V-03.04: proveedor, modelo y claves ya no viven aqui (van en /api/ia/conexiones).
    // Un cliente antiguo que las envie no rompe: el JSON desconocido se ignora.
    public bool Habilitada { get; set; }
    // P2 V-03.01: opt-in explicito del admin para permitir modelos gratuitos de
    // OpenRouter, que no garantizan retencion cero de datos financieros.
    public bool PermiteRetencionDatos { get; set; }
    public int RequestsPorMinuto { get; set; } = AiConfigurationDefaults.RequestsPerMinute;
    public int RequestsPorHora { get; set; } = AiConfigurationDefaults.RequestsPerHour;
    public int RequestsPorDia { get; set; } = AiConfigurationDefaults.RequestsPerDay;
    public int RequestsGlobalesPorDia { get; set; } = AiConfigurationDefaults.GlobalRequestsPerDay;
    public decimal PresupuestoMensualEur { get; set; }
    public decimal PresupuestoMensualUsuarioEur { get; set; }
    public decimal PresupuestoTotalEur { get; set; }
    public int PorcentajeAvisoPresupuesto { get; set; } = AiConfigurationDefaults.BudgetWarningPercent;
    public decimal InputCostPerMillionTokensEur { get; set; }
    public decimal OutputCostPerMillionTokensEur { get; set; }
    public int MaxInputTokens { get; set; } = AiConfigurationDefaults.MaxInputTokens;
    public int MaxOutputTokens { get; set; } = AiConfigurationDefaults.MaxOutputTokens;
    public int MaxContextRows { get; set; } = AiConfigurationDefaults.MaxContextRows;
}

public sealed class IaChatRequest
{
    // V-02.09: tope declarativo para espejar el limite de negocio
    // (AiConfiguration.MaxQuestionLength = 500).
    [Required, MaxLength(500)]
    public string Pregunta { get; set; } = string.Empty;
    // V-03.04: se puede pedir cualquiera de los modelos detectados en la conexion
    // activa; acotamos a 256 para que un payload gigante no llegue al proveedor.
    [MaxLength(256)]
    public string? Model { get; set; }
    public Guid? PaisId { get; set; }
    [JsonPropertyName("thinking_mode")]
    [MaxLength(16)]
    public string? ThinkingMode { get; set; }
}

public sealed class IaChatResponse
{
    public string Respuesta { get; set; } = string.Empty;
    public string Provider { get; set; } = "OPENROUTER";
    public string Model { get; set; } = string.Empty;
    public int MovimientosAnalizados { get; set; }
    public int TokensEntradaEstimados { get; set; }
    public int TokensSalidaEstimados { get; set; }
    public decimal CosteEstimadoEur { get; set; }
    public bool AvisoPresupuesto { get; set; }
    public string? Aviso { get; set; }
    public string Origen { get; set; } = "proveedor";
    public IReadOnlyList<IaClarificationOptionResponse>? OpcionesAclaracion { get; set; }
    // V-02.09 (Fase UI): modo de pensamiento que finalmente se ha aplicado
    // (puede diferir del pedido si el modelo no lo soporta).
    [JsonPropertyName("thinking_mode_aplicado")]
    public string? ThinkingModeAplicado { get; set; }
}

public sealed class IaClarificationOptionResponse
{
    public string Etiqueta { get; set; } = string.Empty;
    public string Valor { get; set; } = string.Empty;
}

public static class AiConfigurationDefaults
{
    public const int RequestsPerMinute = 6;
    public const int RequestsPerHour = 30;
    public const int RequestsPerDay = 60;
    public const int GlobalRequestsPerDay = 300;
    public const int BudgetWarningPercent = 80;
    public const int MaxInputTokens = 6000;
    public const int MaxOutputTokens = 700;
    public const int MaxContextRows = 80;
    public const int MaxContextYears = 3;
    public const int MaxContextCharacters = 24000;
}
