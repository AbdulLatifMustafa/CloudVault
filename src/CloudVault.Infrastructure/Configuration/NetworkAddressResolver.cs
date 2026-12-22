namespace CloudVault.Infrastructure.Configuration;

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

/// <summary>
/// Shared helper for discovering the primary active IPv4 LAN address without duplicating interface enumeration.
/// </summary>
public static class NetworkAddressResolver
{
    public static string GetPrimaryLanIpv4()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                            && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .OrderByDescending(n => n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet);

            foreach (var ni in candidates)
            {
                var addr = ni.GetIPProperties().UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork
                                         && !IPAddress.IsLoopback(u.Address)
                                         && !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal));
                if (addr is not null)
                    return addr.Address.ToString();
            }
        }
        catch { }

        return "127.0.0.1";
    }
}
