using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using PopCoop.Core;

namespace PopCoop.Net;

/// <summary>One player's replicated state. Sequence numbers let the receiver drop stale packets.</summary>
public readonly struct PlayerState
{
    public PlayerState(uint seq, float x, float y, float z, float yaw, float moveX = 0f, byte anim = 255)
    {
        Seq = seq;
        X = x;
        Y = y;
        Z = z;
        Yaw = yaw;
        MoveX = moveX;
        Anim = anim;
    }

    public uint Seq { get; }
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public float Yaw { get; }

    /// <summary>Local movement input on the -1..1 stick axis; drives the remote body's locomotion animation.</summary>
    public float MoveX { get; }

    /// <summary>Local player's current <c>EPlayerAnims</c> value (255 = unknown). Kept as a byte
    /// so the snapshot stays small; the receiver plays non-locomotion values on the clone.</summary>
    public byte Anim { get; }
}

/// <summary>A world interaction addressed by a stable entity key (door, lever, pickup).</summary>
public readonly struct InteractionState
{
    public InteractionState(ulong key, byte action, int value)
    {
        Key = key;
        Action = action;
        Value = value;
    }

    public ulong Key { get; }
    public byte Action { get; }
    public int Value { get; }
}

/// <summary>One AI/combat actor sample (position, facing, health fraction) for remote tracking.</summary>
public readonly struct ActorState
{
    public ActorState(ulong key, float x, float y, float z, float yaw, float hpRatio, byte flags)
    {
        Key = key;
        X = x;
        Y = y;
        Z = z;
        Yaw = yaw;
        HpRatio = hpRatio;
        Flags = flags;
    }

    public ulong Key { get; }
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public float Yaw { get; }
    public float HpRatio { get; }
    public byte Flags { get; }

    public bool Alive => (Flags & 1) != 0;
}

/// <summary>
/// One combat event (hit, damage application or death) for a stable actor key. <see cref="Seq"/>
/// is per actor and per sender, so a stale event for one actor can never hide a valid event for
/// another. <see cref="Epoch"/> is the sender's connection epoch; a new epoch resets sequencing.
/// </summary>
public readonly struct CombatEvent
{
    public CombatEvent(
        ulong key, ulong attackerKey, float x, float y, float z,
        float damage, float hpRatio, bool alive, uint epoch, uint seq)
    {
        Key = key;
        AttackerKey = attackerKey;
        X = x;
        Y = y;
        Z = z;
        Damage = damage;
        HpRatio = hpRatio;
        Alive = alive;
        Epoch = epoch;
        Seq = seq;
    }

    public ulong Key { get; }
    public ulong AttackerKey { get; }

    /// <summary>Actor world position at the time of the hit. Actor keys differ across peers, so the
    /// receiver position-matches the hit to its own copy of the body.</summary>
    public float X { get; }

    public float Y { get; }
    public float Z { get; }

    /// <summary>Raw damage the sender observed. Not clamped here; the authority rejects negative/NaN.</summary>
    public float Damage { get; }

    public float HpRatio { get; }
    public bool Alive { get; }
    public uint Epoch { get; }
    public uint Seq { get; }
}

/// <summary>
/// Minimal two-peer replication channel: UDP, hello handshake with a content fingerprint,
/// then unordered snapshots with sequence numbers. Deliberately small: it is the transport the
/// co-op layer will sit on, not the whole networking design.
/// </summary>
public sealed class NetPeer : IDisposable
{
    private const byte MsgHello = 1;
    private const byte MsgAck = 2;
    private const byte MsgReject = 3;
    private const byte MsgSnapshot = 4;
    private const byte MsgEnemies = 5;
    private const byte MsgInteraction = 6;
    private const byte MsgActors = 7;
    private const byte MsgCombat = 8;
    private const byte MsgStory = 9;
    private const byte MsgStoryReset = 10;
    private const byte MsgSaveMeta = 11;

    /// <summary>Framing: type u8, count u8, then fixed-size events. Event layout: key u64,
    /// attackerKey u64, X f32, Y f32, Z f32, damage f32, hpRatio f32, alive u8, epoch u32, seq u32.</summary>
    private const int CombatEventSize = 45;

    /// <summary>Packet stays well under a 576-byte MTU with room for UDP/IP headers.</summary>
    private const int MaxCombatEventsPerPacket = 16;

    private readonly UdpClient _udp;
    private readonly string _fingerprint;
    private readonly Action<PlayerState> _onRemote;
    private readonly bool _isHost;
    private readonly Thread _loop;
    private volatile bool _running = true;

    private IPEndPoint? _remote;
    private uint _seq;
    private int _connectionEpoch;

    public bool Connected { get; private set; }
    public bool Rejected { get; private set; }
    public int Port { get; }
    public bool IsHost => _isHost;

    /// <summary>Incremented every time a peer (re)completes the handshake; lets the session
    /// replay world state on join/reconnect.</summary>
    public int ConnectionEpoch => Volatile.Read(ref _connectionEpoch);

    /// <summary>Raised when an enemy frame arrives: sequence plus a flat x,y,z triple list.</summary>
    public event Action<uint, float[]>? EnemiesReceived;

    /// <summary>Raised when the peer asks us to apply an interaction.</summary>
    public event Action<InteractionState>? InteractionReceived;

    /// <summary>Raised when an AI actor frame arrives (stable entity keys + transforms/health).</summary>
    public event Action<uint, ActorState[]>? ActorsReceived;

    /// <summary>Raised when a combat frame arrives; events carry their own per-actor epoch and seq.</summary>
    public event Action<CombatEvent[]>? CombatReceived;

    /// <summary>Raised when a batch of story effects arrives.</summary>
    public event Action<StoryEffect[]>? StoryReceived;

    /// <summary>Raised when a story rewind marker arrives with the resume sequence number.</summary>
    public event Action<uint>? StoryResetReceived;

    /// <summary>Raised when a save authority metadata packet arrives.</summary>
    public event Action<byte[]>? SaveMetaReceived;

    private NetPeer(UdpClient udp, int port, bool isHost, string fingerprint, Action<PlayerState> onRemote)
    {
        _udp = udp;
        Port = port;
        _isHost = isHost;
        _fingerprint = fingerprint;
        _onRemote = onRemote;
        _loop = new Thread(ReceiveLoop) { IsBackground = true, Name = "PopCoop.Net" };
        _loop.Start();
    }

    public static NetPeer Host(int port, string fingerprint, Action<PlayerState> onRemote)
    {
        var udp = new UdpClient(port);
        return new NetPeer(udp, port, true, fingerprint, onRemote);
    }

    public static NetPeer Join(string host, int port, string fingerprint, Action<PlayerState> onRemote)
    {
        var udp = new UdpClient(0);
        var peer = new NetPeer(udp, ((IPEndPoint)udp.Client.LocalEndPoint!).Port, false, fingerprint, onRemote);
        peer._remote = new IPEndPoint(IPAddress.Parse(host), port);
        peer.SendHello();
        return peer;
    }

    private void SendHello()
    {
        var fp = Encoding.UTF8.GetBytes(_fingerprint);
        var packet = new byte[2 + fp.Length];
        packet[0] = MsgHello;
        packet[1] = (byte)fp.Length;
        Buffer.BlockCopy(fp, 0, packet, 2, fp.Length);
        Send(packet);
    }

    public void Send(PlayerState state)
    {
        if (_remote is null) return;
        var packet = new byte[26];
        packet[0] = MsgSnapshot;
        BitConverter.GetBytes(state.Seq == 0 ? ++_seq : state.Seq).CopyTo(packet, 1);
        BitConverter.GetBytes(state.X).CopyTo(packet, 5);
        BitConverter.GetBytes(state.Y).CopyTo(packet, 9);
        BitConverter.GetBytes(state.Z).CopyTo(packet, 13);
        BitConverter.GetBytes(state.Yaw).CopyTo(packet, 17);
        BitConverter.GetBytes(state.MoveX).CopyTo(packet, 21);
        packet[25] = state.Anim;
        Send(packet);
    }

    /// <summary>Send one enemy frame: sequence, count, then that many x,y,z triples.</summary>
    public void SendEnemyFrame(uint seq, float[] positions)
    {
        if (_remote is null || positions.Length % 3 != 0) return;
        var count = Math.Min(positions.Length / 3, 255);
        var packet = new byte[6 + count * 3 * 4];
        packet[0] = MsgEnemies;
        BitConverter.GetBytes(seq).CopyTo(packet, 1);
        packet[5] = (byte)count;
        for (var i = 0; i < count * 3; i++) BitConverter.GetBytes(positions[i]).CopyTo(packet, 6 + i * 4);
        Send(packet);
    }

    /// <summary>Send one actor frame: sequence, count, then key/pos/yaw/health samples.</summary>
    public void SendActorFrame(uint seq, ActorState[] actors)
    {
        if (_remote is null) return;
        var count = Math.Min(actors.Length, 12);
        var packet = new byte[6 + count * 29];
        packet[0] = MsgActors;
        BitConverter.GetBytes(seq).CopyTo(packet, 1);
        packet[5] = (byte)count;
        for (var i = 0; i < count; i++)
        {
            var a = actors[i];
            var o = 6 + i * 29;
            BitConverter.GetBytes(a.Key).CopyTo(packet, o);
            BitConverter.GetBytes(a.X).CopyTo(packet, o + 8);
            BitConverter.GetBytes(a.Y).CopyTo(packet, o + 12);
            BitConverter.GetBytes(a.Z).CopyTo(packet, o + 16);
            BitConverter.GetBytes(a.Yaw).CopyTo(packet, o + 20);
            BitConverter.GetBytes(a.HpRatio).CopyTo(packet, o + 24);
            packet[o + 28] = a.Flags;
        }
        Send(packet);
    }

    /// <summary>Send one combat event. Wraps <see cref="SendCombatFrame"/>.</summary>
    public void SendCombatEvent(CombatEvent combatEvent) => SendCombatFrame(new[] { combatEvent });

    /// <summary>Send one combat frame: type, count, then key/attacker/pos/damage/hp/alive/epoch/seq per event.</summary>
    public void SendCombatFrame(CombatEvent[] events)
    {
        if (_remote is null || events.Length == 0) return;
        var count = Math.Min(events.Length, MaxCombatEventsPerPacket);
        var packet = new byte[2 + count * CombatEventSize];
        packet[0] = MsgCombat;
        packet[1] = (byte)count;
        for (var i = 0; i < count; i++)
        {
            var e = events[i];
            var o = 2 + i * CombatEventSize;
            BitConverter.GetBytes(e.Key).CopyTo(packet, o);
            BitConverter.GetBytes(e.AttackerKey).CopyTo(packet, o + 8);
            BitConverter.GetBytes(e.X).CopyTo(packet, o + 16);
            BitConverter.GetBytes(e.Y).CopyTo(packet, o + 20);
            BitConverter.GetBytes(e.Z).CopyTo(packet, o + 24);
            BitConverter.GetBytes(e.Damage).CopyTo(packet, o + 28);
            BitConverter.GetBytes(e.HpRatio).CopyTo(packet, o + 32);
            packet[o + 36] = e.Alive ? (byte)1 : (byte)0;
            BitConverter.GetBytes(e.Epoch).CopyTo(packet, o + 37);
            BitConverter.GetBytes(e.Seq).CopyTo(packet, o + 41);
        }
        Send(packet);
    }

    /// <summary>Ask the peer to apply an interaction to the entity with this key. Copies above 1
    /// duplicate the same packet immediately; the receiver's key+10 s dedupe makes that safe and
    /// it covers one-shot UDP loss for player interactions.</summary>
    public void SendInteraction(ulong key, byte action, int value, int copies = 1)
    {
        if (_remote is null) return;
        var packet = new byte[14];
        packet[0] = MsgInteraction;
        BitConverter.GetBytes(key).CopyTo(packet, 1);
        packet[9] = action;
        BitConverter.GetBytes(value).CopyTo(packet, 10);
        var count = Math.Max(1, Math.Min(copies, 4));
        for (var i = 0; i < count; i++) Send(packet);
    }

    /// <summary>Send one or more story effects in batches of up to 16 per UDP packet.</summary>
    public void SendStoryEffects(StoryEffect[] effects, int copies = 1)
    {
        if (_remote is null || effects is null || effects.Length == 0) return;
        var dup = Math.Max(1, Math.Min(copies, 4));
        for (var offset = 0; offset < effects.Length; offset += StoryEffectBatchCodec.MaxBatchSize)
        {
            var chunkLen = Math.Min(StoryEffectBatchCodec.MaxBatchSize, effects.Length - offset);
            var encoded = StoryEffectBatchCodec.EncodeBatch(effects.AsSpan(offset, chunkLen));
            var packet = new byte[1 + encoded.Length];
            packet[0] = MsgStory;
            Buffer.BlockCopy(encoded, 0, packet, 1, encoded.Length);
            for (var c = 0; c < dup; c++) Send(packet);
        }
    }

    /// <summary>Send a story rewind marker carrying the host's resume sequence number.</summary>
    public void SendStoryReset(uint resumeSeq, int copies = 1)
    {
        if (_remote is null) return;
        var packet = new byte[5];
        packet[0] = MsgStoryReset;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(1, 4), resumeSeq);
        var dup = Math.Max(1, Math.Min(copies, 4));
        for (var c = 0; c < dup; c++) Send(packet);
    }

    /// <summary>Send save authority metadata payload (<see cref="SaveMetaCodec"/> bytes).</summary>
    public void SendSaveMeta(byte[] payload)
    {
        if (_remote is null || payload is null || payload.Length == 0) return;
        var packet = new byte[1 + payload.Length];
        packet[0] = MsgSaveMeta;
        Buffer.BlockCopy(payload, 0, packet, 1, payload.Length);
        Send(packet);
    }

    private void Send(byte[] packet)
    {
        if (_remote is null) return;
        try { _udp.Send(packet, packet.Length, _remote); }
        catch (SocketException) { /* peer went away; the loop keeps running */ }
    }

    private void ReceiveLoop()
    {
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (_running)
        {
            byte[] data;
            try { data = _udp.Receive(ref any); }
            catch (SocketException) { if (!_running) return; continue; }
            catch (ObjectDisposedException) { return; }

            if (data.Length == 0) continue;
            switch (data[0])
            {
                case MsgHello when _isHost:
                    HandleHello(any, data);
                    break;
                case MsgAck when !_isHost:
                    Connected = true;
                    Interlocked.Increment(ref _connectionEpoch);
                    break;
                case MsgReject when !_isHost:
                    Rejected = true;
                    break;
                case MsgSnapshot when data.Length >= 21:
                    if (_remote is null) break;
                    _onRemote(new PlayerState(
                        BitConverter.ToUInt32(data, 1),
                        BitConverter.ToSingle(data, 5),
                        BitConverter.ToSingle(data, 9),
                        BitConverter.ToSingle(data, 13),
                        BitConverter.ToSingle(data, 17),
                        data.Length >= 25 ? BitConverter.ToSingle(data, 21) : 0f,
                        data.Length >= 26 ? data[25] : (byte)255));
                    break;
                case MsgEnemies when data.Length >= 6:
                {
                    var count = data[5];
                    var need = 6 + count * 3 * 4;
                    if (data.Length < need) break;
                    var positions = new float[count * 3];
                    for (var i = 0; i < positions.Length; i++) positions[i] = BitConverter.ToSingle(data, 6 + i * 4);
                    EnemiesReceived?.Invoke(BitConverter.ToUInt32(data, 1), positions);
                    break;
                }
                case MsgInteraction when data.Length >= 14:
                    InteractionReceived?.Invoke(new InteractionState(
                        BitConverter.ToUInt64(data, 1), data[9], BitConverter.ToInt32(data, 10)));
                    break;
                case MsgActors when data.Length >= 6:
                {
                    var count = data[5];
                    if (data.Length < 6 + count * 29) break;
                    var actors = new ActorState[count];
                    for (var i = 0; i < count; i++)
                    {
                        var o = 6 + i * 29;
                        actors[i] = new ActorState(
                            BitConverter.ToUInt64(data, o),
                            BitConverter.ToSingle(data, o + 8),
                            BitConverter.ToSingle(data, o + 12),
                            BitConverter.ToSingle(data, o + 16),
                            BitConverter.ToSingle(data, o + 20),
                            BitConverter.ToSingle(data, o + 24),
                            data[o + 28]);
                    }
                    ActorsReceived?.Invoke(BitConverter.ToUInt32(data, 1), actors);
                    break;
                }
                case MsgCombat when data.Length >= 2:
                {
                    var count = data[1];
                    if (count == 0 || data.Length < 2 + count * CombatEventSize) break;
                    var events = new CombatEvent[count];
                    for (var i = 0; i < count; i++)
                    {
                        var o = 2 + i * CombatEventSize;
                        events[i] = new CombatEvent(
                            BitConverter.ToUInt64(data, o),
                            BitConverter.ToUInt64(data, o + 8),
                            BitConverter.ToSingle(data, o + 16),
                            BitConverter.ToSingle(data, o + 20),
                            BitConverter.ToSingle(data, o + 24),
                            BitConverter.ToSingle(data, o + 28),
                            BitConverter.ToSingle(data, o + 32),
                            data[o + 36] != 0,
                            BitConverter.ToUInt32(data, o + 37),
                            BitConverter.ToUInt32(data, o + 41));
                    }
                    CombatReceived?.Invoke(events);
                    break;
                }
                case MsgStory when data.Length >= 1 + 1 + StoryEffectCodec.EncodedSize:
                {
                    if (StoryEffectBatchCodec.TryDecodeBatch(data.AsSpan(1), out var storyEffects))
                        StoryReceived?.Invoke(storyEffects);
                    break;
                }
                case MsgStoryReset when data.Length == 5:
                {
                    StoryResetReceived?.Invoke(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4)));
                    break;
                }
                case MsgSaveMeta when data.Length >= 2:
                {
                    if (SaveMetaCodec.TryDecode(data.AsSpan(1), out _, out _))
                    {
                        var payload = new byte[data.Length - 1];
                        Buffer.BlockCopy(data, 1, payload, 0, payload.Length);
                        SaveMetaReceived?.Invoke(payload);
                    }
                    break;
                }
            }
        }
    }

    private void HandleHello(IPEndPoint from, byte[] data)
    {
        if (data.Length < 2) return;
        var length = data[1];
        if (data.Length < 2 + length) return;
        var theirs = Encoding.UTF8.GetString(data, 2, length);

        if (!string.Equals(theirs, _fingerprint, StringComparison.Ordinal))
        {
            var reject = new[] { MsgReject };
            try { _udp.Send(reject, reject.Length, from); } catch (SocketException) { }
            return;
        }

        _remote = from;
        Connected = true;
        Interlocked.Increment(ref _connectionEpoch);
        var ack = new[] { MsgAck };
        try { _udp.Send(ack, ack.Length, from); } catch (SocketException) { }
    }

    public void Dispose()
    {
        _running = false;
        try { _udp.Close(); } catch { /* shutting down */ }
        _loop.Join(500);
    }
}



