using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PopCoop.Launcher.Steam;

/// <summary>
/// End-to-end relay check with no Steam account: two RelayCore instances on a loopback transport,
/// plus fake "game" sockets. Run with <c>PopCoop.Launcher.exe --relay-selftest</c>.
/// </summary>
internal static class RelaySelfTest
{
    public static bool Run(out string detail)
    {
        UdpClient? hostGame = null;
        RelayCore? hostRelay = null;
        RelayCore? clientRelay = null;
        UdpClient? clientGame = null;

        try
        {
            var (transportA, transportB) = LoopbackTransport.CreatePair();

            hostGame = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            hostGame.Client.ReceiveTimeout = 4000;
            var hostPort = ((IPEndPoint)hostGame.Client.LocalEndPoint!).Port;

            hostRelay = RelayCore.Host(transportA, hostPort);
            clientRelay = RelayCore.Client(transportB, 0);
            clientGame = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            clientGame.Client.ReceiveTimeout = 4000;

            var ping = Encoding.ASCII.GetBytes("ping");
            clientGame.Send(ping, ping.Length, new IPEndPoint(IPAddress.Loopback, clientRelay.ListenPort));

            var fromHost = new IPEndPoint(IPAddress.Any, 0);
            var got = hostGame.Receive(ref fromHost);
            if (Encoding.ASCII.GetString(got) != "ping")
                { detail = "host fake game received '" + Encoding.ASCII.GetString(got) + "', expected ping"; return false; }

            var pong = Encoding.ASCII.GetBytes("pong");
            hostGame.Send(pong, pong.Length, fromHost);

            var fromClient = new IPEndPoint(IPAddress.Any, 0);
            var back = clientGame.Receive(ref fromClient);
            if (Encoding.ASCII.GetString(back) != "pong")
                { detail = "client fake game received '" + Encoding.ASCII.GetString(back) + "', expected pong"; return false; }

            detail = $"relay OK: client:{clientRelay.ListenPort} -> host:{hostPort}, " +
                     $"up={hostRelay.ToPeer} down={clientRelay.ToGame}";
            return true;
        }
        catch (Exception ex)
        {
            detail = "relay selftest failed: " + ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            try { clientGame?.Close(); } catch (Exception) { }
            try { clientRelay?.Dispose(); } catch (Exception) { }
            try { hostRelay?.Dispose(); } catch (Exception) { }
            try { hostGame?.Close(); } catch (Exception) { }
        }
    }

    public static int RunAndWrite()
    {
        var ok = Run(out var detail);
        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "popcoop-relay-selftest.txt"),
                (ok ? "OK " : "FAIL ") + detail);
        }
        catch (Exception) { }
        return ok ? 0 : 1;
    }
}
