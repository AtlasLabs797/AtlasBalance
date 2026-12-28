namespace AtlasBalance.API.Services.IaConexiones;

// IaProviderException e IaConfigurationException son sealed: estas dos no pueden
// heredar de ellas y cuelgan directamente de Exception.
public sealed class IaCredencialRechazadaException : Exception
{
    public IaCredencialRechazadaException(string message) : base(message) { }
}

public sealed class IaReautenticacionRequeridaException : Exception
{
    public IaReautenticacionRequeridaException(string message) : base(message) { }
}
