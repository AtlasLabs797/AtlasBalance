namespace AtlasBalance.API.Constants;

public static class SecurityConfigurationDefaults
{
    public const string MfaRememberDeviceEnabledKey = "mfa_remember_device_enabled";
    public const string MfaRequireForNonAdminUsersKey = "require_mfa_for_non_admin_users";
    // V-03.03: la confianza en el dispositivo pasa de 90 a 60 dias para acotar la
    // ventana en la que un portatil o movil robado permite saltarse el MFA.
    public const int MfaRememberDeviceDays = 60;
}
