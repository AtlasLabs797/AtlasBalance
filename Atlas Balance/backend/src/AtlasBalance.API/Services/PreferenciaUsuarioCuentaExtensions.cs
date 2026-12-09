using AtlasBalance.API.Models;

namespace AtlasBalance.API.Services;

internal static class PreferenciaUsuarioCuentaExtensions
{
    /// <summary>
    /// Una preferencia y un permiso comparten alcance cuando coinciden las tres
    /// dimensiones (pais/titular/cuenta), con null significando "todas".
    /// </summary>
    public static bool SameScope(this PreferenciaUsuarioCuenta preferencia, PermisoUsuario permiso)
    {
        return preferencia.PaisId == permiso.PaisId &&
               preferencia.TitularId == permiso.TitularId &&
               preferencia.CuentaId == permiso.CuentaId;
    }
}
