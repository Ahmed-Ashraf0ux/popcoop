using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PopCoop.Launcher;

internal static class NetworkInfo
{
    /// <summary>First usable LAN IPv4 address (not loopback, not link-local, not Tailscale).</summary>
    public static string? LocalIPv4()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = address.Address;
                    if (IPAddress.IsLoopback(ip)) continue;
                    var bytes = ip.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254) continue;
                    if (IsTailscale(ip)) continue;
                    return ip.ToString();
                }
            }
        }
        catch (Exception) { }
        return null;
    }

    /// <summary>Tailscale address: ask the CLI first, then fall back to the 100.64/10 range.</summary>
    public static string? TailscaleIPv4()
    {
        var cli = Run("tailscale", "ip -4", 2500);
        if (!string.IsNullOrWhiteSpace(cli))
        {
            foreach (var line in cli.Split('\n'))
            {
                var text = line.Trim();
                if (IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                    return ip.ToString();
            }
        }

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork && IsTailscale(address.Address))
                        return address.Address.ToString();
                }
            }
        }
        catch (Exception) { }
        return null;
    }

    /// <summary>ZeroTier address: its virtual adapter is named "ZeroTier One [network]".</summary>
    public static string? ZeroTierIPv4()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                var label = nic.Name + " " + nic.Description;
                if (!label.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)) continue;

                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = address.Address;
                    var bytes = ip.GetAddressBytes();
                    if (IPAddress.IsLoopback(ip)) continue;
                    if (bytes[0] == 169 && bytes[1] == 254) continue;
                    return ip.ToString();
                }
            }
        }
        catch (Exception) { }
        return null;
    }

    public static async Task<string?> PublicIpAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            var text = await http.GetStringAsync("https://api.ipify.org");
            text = text.Trim();
            return IPAddress.TryParse(text, out _) ? text : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsTailscale(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127;
    }

    private static string? Run(string file, string args, int timeoutMs)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process is null) return null;

            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                return null;
            }
            return output.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
