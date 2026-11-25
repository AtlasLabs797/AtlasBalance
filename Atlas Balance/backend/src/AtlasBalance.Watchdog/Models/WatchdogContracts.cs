using System.ComponentModel.DataAnnotations;

namespace AtlasBalance.Watchdog.Models;

public sealed class RestaurarBackupRequest
{
    [Required]
    [StringLength(1024)]
    [RegularExpression(@"^[^\u0000-\u001F]+$")]
    public string BackupPath { get; set; } = string.Empty;

    [Required]
    public Guid? OperationId { get; set; }
}

public sealed class ActualizarAppRequest
{
    [Required]
    [StringLength(1024)]
    [RegularExpression(@"^[^\u0000-\u001F]+$")]
    public string? SourcePath { get; set; }

    [Required]
    [StringLength(1024)]
    [RegularExpression(@"^[^\u0000-\u001F]+$")]
    public string? TargetPath { get; set; }

    [Required]
    [StringLength(1024)]
    [RegularExpression(@"(?i)^[^\u0000-\u001F]+\.zip$")]
    public string? PackageZipPath { get; set; }
}

/// <summary>
/// Codigos estables (contrato maquina) que devuelve el Watchdog cuando rechaza
/// una operacion de actualizacion. La API los mapea a mensajes concretos.
/// </summary>
public static class WatchdogUpdateCodes
{
    public const string OperationInProgress = "operation_in_progress";
    public const string InvalidRequest = "invalid_request";
    public const string InvalidPaths = "invalid_paths";
    public const string IntegrityFailed = "integrity_failed";
    public const string SigningKeyMissing = "signing_key_missing";
    public const string SigningKeyInvalid = "signing_key_invalid";
    public const string UpdaterModeIncompatible = "updater_mode_incompatible";
    public const string PrepareFailed = "update_prepare_failed";
}

public sealed record UpdateStartResult(bool Accepted, string? Code, string? Message)
{
    public static UpdateStartResult Ok { get; } = new(true, null, null);

    public static UpdateStartResult Fail(string code, string message) => new(false, code, message);
}

/// <summary>
/// Preparacion para actualizar, expuesta en GET /watchdog/estado. Solo booleanos,
/// huella y codigos: nunca la clave publica en si ni rutas.
/// </summary>
public sealed class UpdateReadiness
{
    [System.Text.Json.Serialization.JsonPropertyName("ready")]
    public bool Ready { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("signing_key_configured")]
    public bool SigningKeyConfigured { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("signing_key_valid")]
    public bool SigningKeyValid { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("signing_key_fingerprint")]
    public string? SigningKeyFingerprint { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("update_source_root_exists")]
    public bool UpdateSourceRootExists { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("update_install_path_exists")]
    public bool UpdateInstallPathExists { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("use_external_package_updater")]
    public bool UseExternalPackageUpdater { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("problems")]
    public List<string> Problems { get; set; } = new();
}

/// <summary>
/// Respuesta de GET /watchdog/estado: los campos historicos de <see cref="WatchdogState"/>
/// (camelCase, sin cambios) mas el bloque aditivo <c>update_readiness</c>.
/// </summary>
public sealed class WatchdogEstadoResponse
{
    public string Estado { get; set; } = "IDLE";
    public string? Operacion { get; set; }
    public Guid? OperationId { get; set; }
    public string? Mensaje { get; set; }
    public DateTime UpdatedAt { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("update_readiness")]
    public UpdateReadiness? UpdateReadiness { get; set; }
}

public sealed class WatchdogState
{
    public string Estado { get; set; } = "IDLE";
    public string? Operacion { get; set; }
    public Guid? OperationId { get; set; }
    public string? Mensaje { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
