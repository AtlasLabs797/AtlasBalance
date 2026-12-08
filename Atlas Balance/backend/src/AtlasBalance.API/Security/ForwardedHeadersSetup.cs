using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;

namespace AtlasBalance.API.Security;

/// <summary>
/// V-03.03: configuracion de <see cref="ForwardedHeadersOptions"/> extraida de
/// Program.cs a una clase propia para que sea testeable sin levantar el host.
/// La logica es la misma que habia en la funcion local
/// <c>ConfigureForwardedHeaders</c>: mismas excepciones y mismos mensajes.
/// </summary>
internal static class ForwardedHeadersSetup
{
    internal static void ConfigureForwardedHeadersOptions(
        ForwardedHeadersOptions options,
        IConfiguration configuration)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;

        // V-03.03: sin proxy configurado no se confia en ninguno, ni siquiera loopback.
        // Los defaults del framework (KnownProxies=[::1], KnownIPNetworks=[127.0.0.0/8])
        // dejaban que cualquier proceso local falseara X-Forwarded-For, que alimenta la
        // IP de auditoria y los cubos de rate limit.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (var rawProxy in configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(rawProxy))
            {
                continue;
            }

            if (!IPAddress.TryParse(rawProxy.Trim(), out var proxyAddress))
            {
                throw new InvalidOperationException($"ForwardedHeaders:KnownProxies contiene una IP invalida: {rawProxy}");
            }

            options.KnownProxies.Add(proxyAddress);
        }

        foreach (var rawNetwork in configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(rawNetwork))
            {
                continue;
            }

            var parts = rawNetwork.Trim().Split('/', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 ||
                !IPAddress.TryParse(parts[0], out var prefix) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefixLength) ||
                !IsValidPrefixLength(prefix, prefixLength))
            {
                throw new InvalidOperationException($"ForwardedHeaders:KnownNetworks contiene una red CIDR invalida: {rawNetwork}");
            }

            // V-03.01: KnownNetworks/Microsoft.AspNetCore.HttpOverrides.IPNetwork quedaron
            // obsoletos (ASPDEPR005) en .NET 10 a favor de KnownIPNetworks/System.Net.IPNetwork.
            // System.Net.IPNetwork exige los bits de host a cero; el IPNetwork antiguo aceptaba
            // p. ej. 10.0.0.5/24, asi que se normaliza a la direccion base de la red.
            options.KnownIPNetworks.Add(new System.Net.IPNetwork(MaskToNetworkAddress(prefix, prefixLength), prefixLength));
        }

        // V-03.03: con las dos listas vacias el middleware de .NET 10 no rechaza
        // nada: aplica X-Forwarded-For/X-Forwarded-Proto venga de donde venga la
        // peticion (comprobado con el host real en ForwardedHeadersSetupTests).
        // Sin proxy declarado se desactiva el procesado entero, que es lo que
        // significa "no confiar en ninguno".
        if (options.KnownProxies.Count == 0 && options.KnownIPNetworks.Count == 0)
        {
            options.ForwardedHeaders = ForwardedHeaders.None;
        }
    }

    private static IPAddress MaskToNetworkAddress(IPAddress address, int prefixLength)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var bitsInByte = Math.Clamp(prefixLength - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - bitsInByte));
        }

        return new IPAddress(bytes);
    }

    private static bool IsValidPrefixLength(IPAddress prefix, int prefixLength)
    {
        return prefix.AddressFamily switch
        {
            AddressFamily.InterNetwork => prefixLength is >= 0 and <= 32,
            AddressFamily.InterNetworkV6 => prefixLength is >= 0 and <= 128,
            _ => false
        };
    }
}
