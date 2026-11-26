using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Steamworks;

namespace PopCoop.Launcher.Steam;

/// <summary>
/// Spacewar (AppID 480) lobby + SteamNetworkingMessages transport. The relay's UDP packets ride
/// Valve's relay network, so there are no IPs, no port forwarding and no NAT work. Follows the
/// coop-anything playbook: friends-only lobby, lobby data key for discovery, session accept on
/// the first request, keep the callbacks alive, and 6 s timeouts.
/// </summary>
internal sealed class SteamLobbyTransport : IRelayTransport
{
    public const string LobbyKey = "popcoop";
    public const string LobbyVersion = "0.1.0";

    private const int SendFlags =
        Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_NoNagle;

    private static readonly object InitGate = new();
    private static bool _steamReady;
    private static string _steamDetail = "Steam not initialised";
    private static IDisposable? _inviteCallback;

    /// <summary>
    /// Raised when the player accepts a Steam invite while the launcher is open. Registered in
    /// <see cref="InitSteam"/> so it works before any session has been started.
    /// </summary>
    public static event Action<ulong>? InviteReceived;

    /// <summary>Launcher log hook; set once by the window so Steam events appear in Activity.</summary>
    public static Action<string>? LogSink;

    private static void Log(string message)
    {
        try { LogSink?.Invoke(message); } catch (Exception) { }
    }

    /// <summary>Dispatch Steam callbacks; the launcher calls this from its UI timer.</summary>
    public static void PumpSteam()
    {
        if (!SteamReady) return;
        try { SteamAPI.RunCallbacks(); } catch (Exception) { }
    }

    private readonly bool _host;
    private readonly object _gate = new();
    private readonly List<IDisposable> _callbacks = new();
    private readonly IntPtr[] _messageBuffer = new IntPtr[32];
    private CallResult<LobbyMatchList_t>? _matchList;

    private CSteamID _lobby = CSteamID.Nil;
    private CSteamID _peer = CSteamID.Nil;
    private SteamNetworkingIdentity _peerIdentity;
    private string _status = "Steam idle";
    private int _sent;
    private int _received;

    public bool Connected
    {
        get { lock (_gate) return _lobby.m_SteamID != 0 && _peer.m_SteamID != 0; }
    }

    public string Status { get { lock (_gate) return _status; } }
    public int MessagesSent => _sent;
    public int MessagesReceived => _received;
    public CSteamID LobbyId { get { lock (_gate) return _lobby; } }

    public static bool SteamReady { get { lock (InitGate) return _steamReady; } }
    public static string SteamDetail { get { lock (InitGate) return _steamDetail; } }

    /// <summary>Initialises the Spacewar app once. Writes steam_appid.txt next to the exe.</summary>
    public static (bool Ok, string Detail) InitSteam()
    {
        lock (InitGate)
        {
            if (_steamReady) return (true, _steamDetail);
            try
            {
                var dir = AppContext.BaseDirectory;
                File.WriteAllText(Path.Combine(dir, "steam_appid.txt"), "480");
            }
            catch (Exception) { }

            if (!SteamAPI.Init())
            {
                _steamDetail = "SteamAPI.Init failed. Start Steam, sign in, then retry.";
                return (false, _steamDetail);
            }

            SteamNetworkingUtils.InitRelayNetworkAccess();
            _inviteCallback = Callback<GameLobbyJoinRequested_t>.Create(
                t => InviteReceived?.Invoke(t.m_steamIDLobby.m_SteamID));
            _steamReady = true;
            _steamDetail = "Steam initialised (Spacewar 480, " + SteamUser.GetSteamID().m_SteamID + ")";
            Log("[steam] " + _steamDetail);
            return (true, _steamDetail);
        }
    }

    public static void ShutdownSteam()
    {
        lock (InitGate)
        {
            if (!_steamReady) return;
            try { _inviteCallback?.Dispose(); } catch (Exception) { }
            _inviteCallback = null;
            try { SteamAPI.Shutdown(); } catch (Exception) { }
            _steamReady = false;
            _steamDetail = "Steam shut down";
        }
    }

    public SteamLobbyTransport(bool host)
    {
        _host = host;
        _callbacks.Add(Callback<LobbyCreated_t>.Create(OnLobbyCreated));
        _callbacks.Add(Callback<LobbyEnter_t>.Create(OnLobbyEnter));
        _callbacks.Add(Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest));
    }

    // ----- lobby ---------------------------------------------------------

    public void CreateLobby()
    {
        SetStatus("Creating Steam lobby…");
        try { SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 2); }
        catch (Exception ex) { SetStatus("Lobby create failed: " + ex.Message); }
    }

    public void JoinLobby(ulong lobbyId)
    {
        SetStatus("Joining Steam lobby " + lobbyId + "…");
        try { SteamMatchmaking.JoinLobby(new CSteamID(lobbyId)); }
        catch (Exception ex) { SetStatus("Lobby join failed: " + ex.Message); }
    }

    /// <summary>Join the first lobby that carries the PopCoop data key.</summary>
    public void FindLobby()
    {
        SetStatus("Searching for a friend's lobby…");
        try
        {
            SteamMatchmaking.AddRequestLobbyListStringFilter(
                LobbyKey, "1", ELobbyComparison.k_ELobbyComparisonEqual);
            var call = SteamMatchmaking.RequestLobbyList();
            _matchList = CallResult<LobbyMatchList_t>.Create(OnLobbyMatchList);
            _matchList.Set(call);
        }
        catch (Exception ex) { SetStatus("Lobby search failed: " + ex.Message); }
    }

    public void Invite()
    {
        var lobby = LobbyId;
        if (lobby.m_SteamID == 0) return;
        try { SteamFriends.ActivateGameOverlayInviteDialog(lobby); }
        catch (Exception ex) { SetStatus("Invite failed: " + ex.Message); }
    }

    private void OnLobbyCreated(LobbyCreated_t t)
    {
        if (t.m_eResult != EResult.k_EResultOK)
        {
            SetStatus("Lobby create failed: " + t.m_eResult);
            return;
        }

        lock (_gate)
        {
            _lobby = new CSteamID(t.m_ulSteamIDLobby);
            _status = "Lobby " + _lobby.m_SteamID + " — invite your friend";
        }

        try
        {
            // Explicitly joinable: a friends-only lobby that is not marked joinable rejects
            // JoinLobby by id, which looks like "the id does nothing".
            SteamMatchmaking.SetLobbyJoinable(_lobby, true);
            SteamMatchmaking.SetLobbyData(_lobby, LobbyKey, "1");
            SteamMatchmaking.SetLobbyData(_lobby, "version", LobbyVersion);
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + _lobby.m_SteamID);
            Log("[steam] lobby created " + _lobby.m_SteamID + " (joinable)");
        }
        catch (Exception ex) { Log("[steam] lobby setup failed: " + ex.Message); }
    }

    private void OnLobbyMatchList(LobbyMatchList_t t, bool ioFailure)
    {
        if (ioFailure || t.m_nLobbiesMatching == 0)
        {
            SetStatus("No PopCoop lobby found — ask the host for the lobby id.");
            return;
        }

        var lobby = SteamMatchmaking.GetLobbyByIndex(0);
        SetStatus("Found lobby " + lobby.m_SteamID + "; joining…");
        SteamMatchmaking.JoinLobby(lobby);
    }

    private void OnLobbyEnter(LobbyEnter_t t)
    {
        if (t.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
        {
            SetStatus("Lobby join failed: response " + t.m_EChatRoomEnterResponse);
            return;
        }

        lock (_gate)
        {
            _lobby = new CSteamID(t.m_ulSteamIDLobby);
            if (!_host)
            {
                _peer = SteamMatchmaking.GetLobbyOwner(_lobby);
                _peerIdentity.SetSteamID64(_peer.m_SteamID);
                _status = "In lobby; host " + _peer.m_SteamID;
            }
            else
            {
                _status = "Lobby ready; waiting for your friend";
            }
        }

        Log("[steam] entered lobby " + t.m_ulSteamIDLobby + " as " + (_host ? "host" : "client") +
            ", members=" + SteamMatchmaking.GetNumLobbyMembers(_lobby));
    }

    // ----- messages ------------------------------------------------------

    private void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t t)
    {
        var from = t.m_identityRemote.GetSteamID();
        var member = IsLobbyMember(from);
        Log("[steam] session request from " + from.m_SteamID + " member=" + member +
            " lobby=" + LobbyId.m_SteamID);

        if (_host)
        {
            // Accept the first requester even if the lobby member list has not caught up yet;
            // a friends-only lobby only admits the host's friends, and _peer is locked after this.
            lock (_gate)
            {
                if (_peer.m_SteamID == 0)
                {
                    _peer = from;
                    _peerIdentity.SetSteamID64(from.m_SteamID);
                    _status = "Friend connected (" + from.m_SteamID + ")";
                    Log("[steam] peer locked " + from.m_SteamID + (member ? "" : " (member list lag)"));
                }
            }

            if (from.m_SteamID == _peer.m_SteamID)
            {
                var accepted = SteamNetworkingMessages.AcceptSessionWithUser(ref t.m_identityRemote);
                Log("[steam] accept session " + from.m_SteamID + " -> " + accepted);
            }
        }
        else if (_peer.m_SteamID != 0 && from.m_SteamID == _peer.m_SteamID)
        {
            // The client only accepts the lobby owner.
            var accepted = SteamNetworkingMessages.AcceptSessionWithUser(ref t.m_identityRemote);
            Log("[steam] client accepted host session -> " + accepted);
        }
    }

    private bool IsLobbyMember(CSteamID id)
    {
        var lobby = LobbyId;
        if (lobby.m_SteamID == 0) return false;
        try
        {
            var count = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (var i = 0; i < count; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i).m_SteamID == id.m_SteamID)
                    return true;
            }
        }
        catch (Exception) { }
        return false;
    }

    public void Send(byte[] data)
    {
        if (data.Length == 0) return;
        SteamNetworkingIdentity identity;
        lock (_gate)
        {
            if (_peer.m_SteamID == 0) return;
            identity = _peerIdentity;
        }

        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var result = SteamNetworkingMessages.SendMessageToUser(
                ref identity, handle.AddrOfPinnedObject(), (uint)data.Length, SendFlags, 0);

            if (result == EResult.k_EResultLimitExceeded)
            {
                // The reliable send buffer is full; back off briefly and retry once.
                Thread.Sleep(5);
                result = SteamNetworkingMessages.SendMessageToUser(
                    ref identity, handle.AddrOfPinnedObject(), (uint)data.Length, SendFlags, 0);
            }

            if (result == EResult.k_EResultOK) Interlocked.Increment(ref _sent);
            else Log("[steam] send failed: " + result + " (" + data.Length + " bytes)");
        }
        catch (Exception ex)
        {
            SetStatus("Steam send failed: " + ex.Message);
            Log("[steam] send exception: " + ex.Message);
        }
        finally
        {
            handle.Free();
        }
    }

    public bool TryReceive(out byte[] data)
    {
        data = Array.Empty<byte>();
        int count;
        try { count = SteamNetworkingMessages.ReceiveMessagesOnChannel(0, _messageBuffer, _messageBuffer.Length); }
        catch (Exception) { return false; }

        for (var i = 0; i < count; i++)
        {
            var pointer = _messageBuffer[i];
            var message = SteamNetworkingMessage_t.FromIntPtr(pointer);
            try
            {
                var from = message.m_identityPeer.GetSteamID();
                if (_peer.m_SteamID != 0 && from.m_SteamID != _peer.m_SteamID) continue;
                if (message.m_cbSize <= 0) continue;

                var bytes = new byte[message.m_cbSize];
                Marshal.Copy(message.m_pData, bytes, 0, message.m_cbSize);
                data = bytes;
                Interlocked.Increment(ref _received);
                return true;
            }
            finally
            {
                SteamNetworkingMessage_t.Release(pointer);
            }
        }

        return false;
    }

    public void Pump()
    {
        try { SteamAPI.RunCallbacks(); }
        catch (Exception) { }
    }

    // ----- wait helpers --------------------------------------------------

    public async Task<bool> WaitForLobbyAsync(int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Pump();
            if (LobbyId.m_SteamID != 0) return true;
            await Task.Delay(50).ConfigureAwait(true);
        }
        return false;
    }

    public async Task<bool> WaitForPeerAsync(int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Pump();
            lock (_gate) { if (_peer.m_SteamID != 0) return true; }
            await Task.Delay(50).ConfigureAwait(true);
        }
        return false;
    }

    private void SetStatus(string status)
    {
        lock (_gate) _status = status;
    }

    public void Dispose()
    {
        CSteamID lobby;
        CSteamID peer;
        SteamNetworkingIdentity identity;
        lock (_gate)
        {
            lobby = _lobby;
            peer = _peer;
            identity = _peerIdentity;
        }

        try { if (lobby.m_SteamID != 0) SteamMatchmaking.LeaveLobby(lobby); } catch (Exception) { }
        try { if (peer.m_SteamID != 0) SteamNetworkingMessages.CloseSessionWithUser(ref identity); } catch (Exception) { }

        foreach (var callback in _callbacks)
        {
            try { callback.Dispose(); } catch (Exception) { }
        }
        _callbacks.Clear();
        _matchList?.Dispose();
    }
}
