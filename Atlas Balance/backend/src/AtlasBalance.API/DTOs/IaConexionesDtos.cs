using System.ComponentModel.DataAnnotations;

namespace AtlasBalance.API.DTOs;

public sealed class CrearIaConexionRequest
{
    [Required, MaxLength(32)]
    public string Proveedor { get; set; } = string.Empty;

    [MaxLength(120)]
    public string? Nombre { get; set; }

    [MaxLength(4096)]
    public string ApiKey { get; set; } = string.Empty;

    [MaxLength(512)]
    public string? BaseUrl { get; set; }
}

public sealed class ReautenticarIaConexionRequest
{
    [MaxLength(4096)]
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class IniciarChatGptRequest
{
    public Guid? ConexionId { get; set; }
}

public sealed class CompletarChatGptRequest
{
    [Required, MaxLength(8192)]
    public string CallbackUrl { get; set; } = string.Empty;
}

public sealed class IaModeloDto
{
    public string Id { get; set; } = string.Empty;
    public string Nombre { get; set; } = string.Empty;
    public int? ContextLength { get; set; }
    public List<string> NivelesPensamiento { get; set; } = new();
    public string? NivelPredeterminado { get; set; }
    public string OrigenNiveles { get; set; } = "desconocido";
}

public sealed class IaConexionResponse
{
    public Guid Id { get; set; }
    public string Nombre { get; set; } = string.Empty;
    public string Proveedor { get; set; } = string.Empty;
    public string ProveedorNombre { get; set; } = string.Empty;
    public string TipoAutenticacion { get; set; } = "api_key";
    public string? BaseUrl { get; set; }
    public string Estado { get; set; } = "conectada";
    public string? UltimoError { get; set; }
    public string? CuentaEmail { get; set; }
    public bool Activa { get; set; }
    public List<IaModeloDto> Modelos { get; set; } = new();
    public DateTime? ModelosActualizadosEn { get; set; }
    public DateTime FechaCreacion { get; set; }
}

public sealed class IaProveedorDto
{
    public string Id { get; set; } = string.Empty;
    public string Nombre { get; set; } = string.Empty;
    public string TipoAutenticacion { get; set; } = "api_key";
    public bool RequiereUrl { get; set; }
}

public sealed class IaConexionListadoResponse
{
    public List<IaConexionResponse> Conexiones { get; set; } = new();
    public List<IaProveedorDto> Proveedores { get; set; } = new();
}

public sealed class IniciarChatGptResponse
{
    public string Url { get; set; } = string.Empty;
    public DateTime ExpiraEn { get; set; }
}

public sealed class EliminarIaConexionResponse
{
    public string? Aviso { get; set; }
}
