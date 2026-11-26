using System.IO;

namespace PopCoop.Launcher.Steam;

/// <summary>
/// Checks the join-by-id path: create a lobby with one transport, join it by id with a second
/// transport on the same account. One account cannot complete P2P, but this catches a lobby that
/// is not joinable or an id that does not parse.
/// </summary>
internal static class SteamJoinTest
{
    public static bool Run(out string detail)
    {
        var init = SteamLobbyTransport.InitSteam();
        if (!init.Ok) { detail = init.Detail; return false; }

        var host = new SteamLobbyTransport(host: true);
        SteamLobbyTransport? client = null;
        try
        {
            host.CreateLobby();
            if (!WaitUntil(() => host.LobbyId.m_SteamID != 0, 10000))
            {
                detail = "lobby not created: " + host.Status;
                return false;
            }

            var lobbyId = host.LobbyId.m_SteamID;
            client = new SteamLobbyTransport(host: false);
            client.JoinLobby(lobbyId);
            if (!WaitUntil(() => client.LobbyId.m_SteamID != 0, 15000))
            {
                detail = "join by id " + lobbyId + " failed: " + client.Status;
                return false;
            }

            if (client.LobbyId.m_SteamID != lobbyId)
            {
                detail = "joined the wrong lobby: " + client.LobbyId.m_SteamID + " != " + lobbyId;
                return false;
            }

            detail = "join by id OK: " + lobbyId + " (" + client.Status + ")";
            return true;
        }
        catch (Exception ex)
        {
            detail = "join test failed: " + ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            client?.Dispose();
            host.Dispose();
        }
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            SteamLobbyTransport.PumpSteam();
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    public static int RunAndWrite()
    {
        var ok = Run(out var detail);
        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "popcoop-steam-join-test.txt"),
                (ok ? "OK " : "FAIL ") + detail);
        }
        catch (Exception) { }
        SteamLobbyTransport.ShutdownSteam();
        return ok ? 0 : 1;
    }
}
