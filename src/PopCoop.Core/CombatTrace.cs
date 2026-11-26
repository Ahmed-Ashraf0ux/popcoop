using System;
using System.Collections.Generic;

namespace PopCoop.Core;

/// <summary>One combat decision as it was applied or rejected, for the first-divergence trace.</summary>
public readonly struct CombatTraceRecord
{
    public CombatTraceRecord(
        ulong actorKey, ulong attackerKey, uint epoch, uint seq,
        float x, float y, float z, float hpBefore, float hpAfter, ReportedHitOutcome outcome)
    {
        ActorKey = actorKey;
        AttackerKey = attackerKey;
        Epoch = epoch;
        Seq = seq;
        X = x;
        Y = y;
        Z = z;
        HpBefore = hpBefore;
        HpAfter = hpAfter;
        Outcome = outcome;
    }

    /// <summary>Matched local actor key, or the wire key when nothing matched.</summary>
    public ulong ActorKey { get; }

    public ulong AttackerKey { get; }
    public uint Epoch { get; }
    public uint Seq { get; }
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public float HpBefore { get; }
    public float HpAfter { get; }
    public ReportedHitOutcome Outcome { get; }
}

/// <summary>
/// Fixed-size ring of combat decisions (playbook: desync-hunting.md). Every event, applied or
/// rejected, leaves one record, so a later dump can show the first accepted-stale or double-apply.
/// Oldest records are overwritten. Thread-safe: the main thread writes, a command reads.
/// </summary>
public sealed class CombatTrace
{
    public const int DefaultCapacity = 128;

    private readonly object _gate = new object();
    private readonly CombatTraceRecord[] _ring;
    private int _next;
    private int _count;

    public CombatTrace(int capacity = DefaultCapacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _ring = new CombatTraceRecord[capacity];
    }

    public int Capacity => _ring.Length;

    /// <summary>Records currently held, at most <see cref="Capacity"/>.</summary>
    public int Count
    {
        get { lock (_gate) return _count; }
    }

    public void Record(in CombatTraceRecord record)
    {
        lock (_gate)
        {
            _ring[_next] = record;
            _next = (_next + 1) % _ring.Length;
            if (_count < _ring.Length) _count++;
        }
    }

    /// <summary>Oldest to newest copy of the ring.</summary>
    public CombatTraceRecord[] Snapshot()
    {
        lock (_gate)
        {
            var result = new CombatTraceRecord[_count];
            var start = _count == _ring.Length ? _next : 0;
            for (var i = 0; i < _count; i++) result[i] = _ring[(start + i) % _ring.Length];
            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_ring, 0, _ring.Length);
            _next = 0;
            _count = 0;
        }
    }
}
