using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using TwinSeat.Core.Abstractions;

namespace TwinSeat.Win32;

/// <summary>
/// Inspects local network interfaces for Tailscale IPv4 (CGNAT 100.64.0.0/10) and checks port availability.
/// </summary>
public sealed class WindowsNetworkInspector : INetworkInspector
{
    public string? DetectTailscaleIpv4()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                var isTailscaleName = nic.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
                                   || nic.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);

                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    var bytes = addr.Address.GetAddressBytes();
                    var inTailscaleRange = bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
                    if (isTailscaleName || inTailscaleRange)
                        return addr.Address.ToString();
                }
            }
        }
        catch
        {
            // Ignore adapter enumeration errors
        }

        return null;
    }

    public string? DetectLocalLanIpv4()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (nic.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)) continue;
                if (nic.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)) continue;

                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = addr.Address.GetAddressBytes();
                    if (b[0] == 192 && b[1] == 168 || b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31))
                        return addr.Address.ToString();
                }
            }
        }
        catch { }

        return null;
    }

    public bool IsPortAvailable(int port)
    {
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            if (props.GetActiveTcpListeners().Any(ep => ep.Port == port))
                return false;
            if (props.GetActiveUdpListeners().Any(ep => ep.Port == port))
                return false;

            using var tcp = new TcpListener(IPAddress.Loopback, port);
            tcp.Start();
            tcp.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
