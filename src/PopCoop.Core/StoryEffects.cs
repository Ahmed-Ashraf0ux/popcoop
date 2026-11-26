using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace PopCoop.Core;

/// <summary>
/// Kind of primitive story change. The vocabulary is deliberately small: it covers what the
/// story scripts of this game write, and each kind has one written merge rule. Append new kinds
/// at the end and bump <see cref="StoryEffectCodec.Version"/>.
/// </summary>
public enum StoryEffectKind : byte
{
    /// <summary>Boolean flag. Merge rule: OR, so once true it can never be cleared by a later effect.</summary>
    Flag = 1,

    /// <summary>Monotonic story stage or counter. Merge rule: maximum wins.</summary>
    Stage = 2,

    /// <summary>Mutually exclusive outcome. Merge rule: first committed value wins.</summary>
    FirstWins = 3,

    /// <summary>Latest host value wins. Updates whenever incoming value differs from current.</summary>
    LastWins = 4,
}

/// <summary>Outcome of feeding one effect to <see cref="StoryState"/>.</summary>
public enum StoryApplyResult
{
    /// <summary>The value changed and was stored.</summary>
    Applied = 0,

    /// <summary>The effect was accepted in order but the merge rule kept the existing value.</summary>
    Merged,

    /// <summary>Same or older sequence number; nothing changed.</summary>
    Duplicate,

    /// <summary>Sequence gap: buffered until the missing effects arrive.</summary>
    Buffered,

    /// <summary>The effect belongs to an older epoch; nothing changed.</summary>
    StaleEpoch,

    /// <summary>Malformed or out of buffer space; nothing changed.</summary>
    Rejected,
}

/// <summary>
/// One primitive change to shared story state. Immutable and transport independent: the caller
/// numbers (<see cref="Seq"/>, <see cref="Epoch"/>) the effect, and the wire adapter decides how
/// to carry it. See docs/story-sync.md for the design and the game symbols behind each key.
/// </summary>
public readonly struct StoryEffect
{
    /// <summary>Sequence numbers start at 1; 0 means "unnumbered" and is rejected.</summary>
    public const uint MinSeq = 1;

    public StoryEffect(StoryEffectKind kind, ulong key, int value, uint seq, uint epoch)
    {
        if (kind < StoryEffectKind.Flag || kind > StoryEffectKind.LastWins)
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (key == 0)
            throw new ArgumentException("key is required", nameof(key));
        if (seq < MinSeq)
            throw new ArgumentOutOfRangeException(nameof(seq));

        Kind = kind;
        Key = key;
        Value = value;
        Seq = seq;
        Epoch = epoch;
    }

    public StoryEffectKind Kind { get; }

    /// <summary>Stable key, see <see cref="StoryState.KeyOf"/>. Never a load-order index.</summary>
    public ulong Key { get; }

    /// <summary>Typed payload: 0/1 for <see cref="StoryEffectKind.Flag"/>, the number otherwise.</summary>
    public int Value { get; }

    /// <summary>Dense, growing transaction number inside one epoch.</summary>
    public uint Seq { get; }

    /// <summary>World epoch: changes when the world is replaced (load, reconnect, level change).</summary>
    public uint Epoch { get; }

    public override string ToString() =>
        Kind + "(key=0x" + Key.ToString("X16") + ", value=" + Value + ", seq=" + Seq + ", epoch=" + Epoch + ")";
}

/// <summary>
/// Wire form of one effect: magic, version, kind, then key/value/seq/epoch little endian, then an
/// FNV-1a 32 checksum. Pure bytes so it can be tested without an engine or a socket.
/// </summary>
public static class StoryEffectCodec
{
    public const byte Magic = 0x53; // 'S'

    /// <summary>Bump for any incompatible byte change, including a new or reordered effect kind.</summary>
    public const byte Version = 1;

    /// <summary>4 header bytes + 8 key + 4 value + 4 seq + 4 epoch + 4 checksum.</summary>
    public const int EncodedSize = 28;

    private const int BodySize = EncodedSize - 4;

    public static byte[] Encode(StoryEffect effect)
    {
        var bytes = new byte[EncodedSize];
        Encode(effect, bytes);
        return bytes;
    }

    public static void Encode(StoryEffect effect, Span<byte> destination)
    {
        if (destination.Length < EncodedSize)
            throw new ArgumentException("destination must be at least " + EncodedSize + " bytes", nameof(destination));

        var body = destination.Slice(0, BodySize);
        body[0] = Magic;
        body[1] = Version;
        body[2] = (byte)effect.Kind;
        body[3] = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(body.Slice(4, 8), effect.Key);
        BinaryPrimitives.WriteInt32LittleEndian(body.Slice(12, 4), effect.Value);
        BinaryPrimitives.WriteUInt32LittleEndian(body.Slice(16, 4), effect.Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(body.Slice(20, 4), effect.Epoch);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(BodySize, 4), Fnv1a32(body));
    }

    /// <summary>
    /// Decodes one effect. Every hostile input path (wrong length, magic, version, kind, key,
    /// seq, checksum) returns false instead of throwing or producing a half-read effect.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> bytes, out StoryEffect effect)
    {
        effect = default;
        if (bytes.Length != EncodedSize) return false;

        var body = bytes.Slice(0, BodySize);
        if (body[0] != Magic) return false;
        if (body[1] != Version) return false;

        var kindByte = body[2];
        if (kindByte < (byte)StoryEffectKind.Flag || kindByte > (byte)StoryEffectKind.LastWins) return false;

        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(BodySize, 4)) != Fnv1a32(body)) return false;

        var key = BinaryPrimitives.ReadUInt64LittleEndian(body.Slice(4, 8));
        var value = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(12, 4));
        var seq = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(16, 4));
        var epoch = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(20, 4));
        if (key == 0 || seq < StoryEffect.MinSeq) return false;

        effect = new StoryEffect((StoryEffectKind)kindByte, key, value, seq, epoch);
        return true;
    }

    private static uint Fnv1a32(ReadOnlySpan<byte> data)
    {
        var hash = 2166136261u;
        foreach (var b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return hash;
    }
}

/// <summary>
/// Batch wire form carrying 1..16 <see cref="StoryEffect"/> records: <c>[count: u8][record_0..record_n-1]</c>.
/// </summary>
public static class StoryEffectBatchCodec
{
    public const int MaxBatchSize = 16;

    public static byte[] EncodeBatch(StoryEffect[] effects)
    {
        if (effects is null) throw new ArgumentNullException(nameof(effects));
        return EncodeBatch((ReadOnlySpan<StoryEffect>)effects);
    }

    public static byte[] EncodeBatch(ReadOnlySpan<StoryEffect> effects)
    {
        if (effects.Length < 1 || effects.Length > MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(effects), "batch must contain 1.." + MaxBatchSize + " effects");

        var bytes = new byte[1 + effects.Length * StoryEffectCodec.EncodedSize];
        bytes[0] = (byte)effects.Length;
        for (var i = 0; i < effects.Length; i++)
            StoryEffectCodec.Encode(effects[i], bytes.AsSpan(1 + i * StoryEffectCodec.EncodedSize, StoryEffectCodec.EncodedSize));
        return bytes;
    }

    public static bool TryDecodeBatch(ReadOnlySpan<byte> bytes, out StoryEffect[] effects)
    {
        effects = Array.Empty<StoryEffect>();
        if (bytes.Length < 1 + StoryEffectCodec.EncodedSize) return false;

        var count = (int)bytes[0];
        if (count < 1 || count > MaxBatchSize) return false;
        if (bytes.Length != 1 + count * StoryEffectCodec.EncodedSize) return false;

        var decoded = new StoryEffect[count];
        for (var i = 0; i < count; i++)
        {
            var slice = bytes.Slice(1 + i * StoryEffectCodec.EncodedSize, StoryEffectCodec.EncodedSize);
            if (!StoryEffectCodec.TryDecode(slice, out decoded[i])) return false;
        }

        effects = decoded;
        return true;
    }
}

/// <summary>
/// Receiving side of the story log: applies effects strictly in sequence order, buffers gaps,
/// ignores duplicates, drops a stale epoch, and applies the merge rule of each kind. Thread safe;
/// the network thread and the game thread may both touch it.
/// </summary>
public sealed class StoryState
{
    private readonly object _gate = new object();
    private readonly Dictionary<ulong, int> _values = new Dictionary<ulong, int>();
    private readonly SortedDictionary<uint, StoryEffect> _pending = new SortedDictionary<uint, StoryEffect>();
    private readonly int _maxPending;

    private uint _epoch;
    private uint _lastSeq;
    private int _applied;
    private int _merged;
    private int _duplicate;
    private int _buffered;
    private int _staleEpoch;
    private int _rejected;

    public StoryState(uint epoch = 0, int maxPending = 256)
    {
        if (maxPending < 1) throw new ArgumentOutOfRangeException(nameof(maxPending));
        _epoch = epoch;
        _maxPending = maxPending;
    }

    public uint Epoch
    {
        get { lock (_gate) return _epoch; }
    }

    /// <summary>Highest sequence number applied without a gap.</summary>
    public uint LastAppliedSeq
    {
        get { lock (_gate) return _lastSeq; }
    }

    public int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>Number of tracked keys in the current epoch.</summary>
    public int Count
    {
        get { lock (_gate) return _values.Count; }
    }

    public int AppliedCount
    {
        get { lock (_gate) return _applied; }
    }

    public int MergedCount
    {
        get { lock (_gate) return _merged; }
    }

    public int DuplicateCount
    {
        get { lock (_gate) return _duplicate; }
    }

    public int BufferedCount
    {
        get { lock (_gate) return _buffered; }
    }

    public int StaleEpochCount
    {
        get { lock (_gate) return _staleEpoch; }
    }

    public int RejectedCount
    {
        get { lock (_gate) return _rejected; }
    }

    /// <summary>Stable key from a symbolic name; identical on every machine that runs the same build.</summary>
    public static ulong KeyOf(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("effect name is required", nameof(name));

        var key = EntityKey.Fnv1a64(Encoding.UTF8.GetBytes(name.Trim()));
        // Key 0 is reserved for "no key" in the wire format.
        return key == 0 ? 1UL : key;
    }

    /// <summary>Current value for a key, if this epoch has one.</summary>
    public bool TryGet(ulong key, out int value)
    {
        lock (_gate) return _values.TryGetValue(key, out value);
    }

    /// <summary>Copy of the current values, used as the late-join baseline.</summary>
    public KeyValuePair<ulong, int>[] Snapshot()
    {
        lock (_gate)
        {
            var copy = new KeyValuePair<ulong, int>[_values.Count];
            var i = 0;
            foreach (var pair in _values) copy[i++] = pair;
            return copy;
        }
    }

    /// <summary>
    /// Replaces the world: drops every value and buffered effect and restarts sequence numbering.
    /// The host calls this when it loads a save or a level; a client calls it when the host says
    /// so, or when its own world is replaced.
    /// </summary>
    public void Rebase(uint epoch)
    {
        lock (_gate)
        {
            _epoch = epoch;
            _lastSeq = 0;
            _values.Clear();
            _pending.Clear();
        }
    }

    /// <summary>
    /// Drops every value and fast-forwards the sequence high-water mark, so the effects that
    /// follow a host rewind apply instead of looking like duplicates. A client calls this when the
    /// host says "I rewound: resume from my sequence number".
    /// </summary>
    public void Resume(uint epoch, uint lastAppliedSeq)
    {
        lock (_gate)
        {
            _epoch = epoch;
            _lastSeq = lastAppliedSeq;
            _values.Clear();
            _pending.Clear();
        }
    }

    /// <summary>
    /// Feeds one effect. In-order effects apply immediately and then drain any buffered run; an
    /// effect past a gap is buffered (bounded, oldest is dropped at the limit); a duplicate or an
    /// older epoch is counted and ignored.
    /// </summary>
    public StoryApplyResult Accept(StoryEffect effect)
    {
        lock (_gate)
        {
            if (effect.Epoch < _epoch)
            {
                _staleEpoch++;
                return StoryApplyResult.StaleEpoch;
            }

            if (effect.Epoch > _epoch) RebaseLocked(effect.Epoch);

            if (effect.Seq <= _lastSeq)
            {
                _duplicate++;
                return StoryApplyResult.Duplicate;
            }

            if (effect.Seq == _lastSeq + 1)
            {
                var result = ApplyLocked(effect);
                DrainLocked();
                return result;
            }

            if (_pending.ContainsKey(effect.Seq))
            {
                _duplicate++;
                return StoryApplyResult.Duplicate;
            }

            // shortcut: full buffer drops the oldest effect and counts it as rejected;
            // upgrade to a per-sender resend/ack when the transport stops being lossy.
            if (_pending.Count >= _maxPending)
            {
                foreach (var oldest in _pending.Keys)
                {
                    _pending.Remove(oldest);
                    break;
                }
                _rejected++;
            }

            _pending.Add(effect.Seq, effect);
            _buffered++;
            return StoryApplyResult.Buffered;
        }
    }

    private void RebaseLocked(uint epoch)
    {
        _epoch = epoch;
        _lastSeq = 0;
        _values.Clear();
        _pending.Clear();
    }

    private void DrainLocked()
    {
        while (_pending.TryGetValue(_lastSeq + 1, out var next))
        {
            _pending.Remove(next.Seq);
            ApplyLocked(next);
        }
    }

    private StoryApplyResult ApplyLocked(StoryEffect effect)
    {
        _lastSeq = effect.Seq;

        if (!_values.TryGetValue(effect.Key, out var current))
        {
            _values[effect.Key] = Normalise(effect);
            _applied++;
            return StoryApplyResult.Applied;
        }

        switch (effect.Kind)
        {
            case StoryEffectKind.Flag:
                // OR: true stays true, false never overrides true.
                if (current != 0 || effect.Value == 0)
                {
                    _merged++;
                    return StoryApplyResult.Merged;
                }
                _values[effect.Key] = 1;
                _applied++;
                return StoryApplyResult.Applied;

            case StoryEffectKind.Stage:
                if (effect.Value <= current)
                {
                    _merged++;
                    return StoryApplyResult.Merged;
                }
                _values[effect.Key] = effect.Value;
                _applied++;
                return StoryApplyResult.Applied;

            case StoryEffectKind.FirstWins:
                _merged++;
                return StoryApplyResult.Merged;

            case StoryEffectKind.LastWins:
                if (effect.Value == current)
                {
                    _merged++;
                    return StoryApplyResult.Merged;
                }
                _values[effect.Key] = effect.Value;
                _applied++;
                return StoryApplyResult.Applied;

            default:
                _rejected++;
                return StoryApplyResult.Rejected;
        }
    }

    private static int Normalise(StoryEffect effect) =>
        effect.Kind == StoryEffectKind.Flag ? (effect.Value != 0 ? 1 : 0) : effect.Value;
}

/// <summary>
/// Transport adapter for the existing interaction packet, which carries one 64-bit key, one byte
/// action and one 32-bit value. A flag effect fits in 17 bits, so the sequence number rides in the
/// high half. Only flags use this shape.
/// </summary>
public static class StoryWire
{
    /// <summary>
    /// Packs a flag effect: bits 16..31 sequence (low 16 bits), bit 0 the value.
    /// shortcut: 16-bit sequence and a one-bit payload; widen this (and bump the action) before
    /// sending stage numbers, counters or ids through the interaction packet.
    /// </summary>
    public static int PackFlag(uint seq, bool value) =>
        unchecked((int)(((seq & 0xFFFFu) << 16) | (value ? 1u : 0u)));

    public static bool TryUnpackFlag(int packed, out uint seq, out bool value)
    {
        seq = unchecked((uint)(packed >> 16)) & 0xFFFFu;
        value = (packed & 1) != 0;
        return seq >= StoryEffect.MinSeq;
    }
}
