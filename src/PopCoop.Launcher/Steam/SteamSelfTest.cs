using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Steamworks;

namespace PopCoop.Launcher.Steam;

/// <summary>
/// One-account SteamNetworkingMessages check: send a datagram to our own SteamID and see whether
/// Steam delivers it. A second account is still required for a true two-peer relay, but this
/// proves init, the messaging interface, send, receive and release on real Steam.
/// </summary>
internal static class SteamSelfTest
{
    public static bool Run(out string detail)
    {
        var init = SteamLobbyTransport.InitSteam();
        if (!init.Ok) { detail = init.Detail; return false; }

        var me = SteamUser.GetSteamID();
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID64(me.m_SteamID);

        try { SteamNetworkingMessages.AcceptSessionWithUser(ref identity); }
        catch (Exception) { }

        var payload = Encoding.ASCII.GetBytes("popcoop-steam-self");
        var handle = GCHandle.Alloc(payload, GCHandleType.Pinned);
        var buffer = new IntPtr[16];
        try
        {
            var sent = SteamNetworkingMessages.SendMessageToUser(
                ref identity, handle.AddrOfPinnedObject(), (uint)payload.Length,
                Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_NoNagle, 0);

            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                SteamAPI.RunCallbacks();
                var count = SteamNetworkingMessages.ReceiveMessagesOnChannel(0, buffer, buffer.Length);
                for (var i = 0; i < count; i++)
                {
                    var pointer = buffer[i];
                    var message = SteamNetworkingMessage_t.FromIntPtr(pointer);
                    try
                    {
                        if (message.m_cbSize <= 0) continue;
                        var bytes = new byte[message.m_cbSize];
                        Marshal.Copy(message.m_pData, bytes, 0, message.m_cbSize);
                        if (Encoding.ASCII.GetString(bytes) == "popcoop-steam-self")
                        {
                            detail = $"Steam relayed a message to self (send={sent}, from={message.m_identityPeer.GetSteamID().m_SteamID})";
                            return true;
                        }
                    }
                    finally
                    {
                        SteamNetworkingMessage_t.Release(pointer);
                    }
                }
                Thread.Sleep(50);
            }

            detail = "Steam accepted the send (" + sent + ") but did not loop it back to self; " +
                     "a two-account test is required.";
            return false;
        }
        catch (Exception ex)
        {
            detail = "Steam self test failed: " + ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            handle.Free();
        }
    }

    public static int RunAndWrite()
    {
        var ok = Run(out var detail);
        try
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "popcoop-steam-relay-test.txt"),
                (ok ? "OK " : "FAIL ") + detail);
        }
        catch (Exception) { }
        SteamLobbyTransport.ShutdownSteam();
        return ok ? 0 : 1;
    }
}
