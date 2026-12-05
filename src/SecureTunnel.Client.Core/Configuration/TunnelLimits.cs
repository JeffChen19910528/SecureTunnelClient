using System.Net;
using System.Net.Sockets;

namespace SecureTunnel.Client.Core.Configuration;

/// <summary>Bounds on imported values that end up in the machine-wide routing table and netsh.</summary>
public static class TunnelLimits
{
    public const int MaxAllowedIps = 256;
    public const int MaxDnsServers = 8;
    public const int MinMtu = 576;
    public const int MaxMtu = 65535;

    /// <summary>
    /// "0.0.0.0/0" is an explicit full tunnel and is left to the tunnel engine to accept or refuse. Prefixes just
    /// short of it (0.0.0.0/1 + 128.0.0.0/1, ...) capture all traffic while avoiding that check, so they are refused.
    /// </summary>
    public static bool IsAcceptableRoutePrefix(AddressFamily family, int prefixLength) =>
        prefixLength == 0 || prefixLength >= (family == AddressFamily.InterNetwork ? 8 : 16);

    /// <summary>IPv4 must be written as a full dotted quad: IPAddress.TryParse also accepts forms such as "1".</summary>
    public static bool TryParseAddress(string text, out IPAddress address)
    {
        if (IPAddress.TryParse(text, out var parsed) &&
            (parsed.AddressFamily != AddressFamily.InterNetwork || parsed.ToString() == text))
        {
            address = parsed;
            return true;
        }

        address = IPAddress.None;
        return false;
    }
}
