using System;
using System.Collections.Generic;

namespace PopCoop.Core;

/// <summary>Outcome of applying one combat event to the local view.</summary>
public enum CombatApplyResult
{
    /// <summary>The event was newer than the last one for this actor and changed the state.</summary>
    Applied,

    /// <summary>The event replaced a differing local prediction with the host value.</summary>
    Corrected,

    /// <summary>Same or older seq, or a repeated death; nothing changed.</summary>
    Duplicate,

    /// <summary>NaN/infinite value or an unrepresentable event; nothing changed.</summary>
    Rejected,

    /// <summary>The event belongs to an older connection epoch; nothing changed.</summary>
    StaleEpoch
}

/// <summary>
/// Host-authoritative combat state. The host applies damage and publishes the resulting hp and
/// alive flag. A client predicts damage locally and reconciles when an authoritative event with a
/// newer per-actor seq arrives. Sequence numbers are tracked per actor, so a stale event for one
/// actor never blocks a valid event for another.
/// </summary>
/// <remarks>Thread-safe: the network receive thread and the game thread may both call it.</remarks>
public sealed class CombatAuthority
{
    private const float FullHp = 1f;

    /// <summary>Test-only mutation twin: when true the stale-epoch guard is skipped. The matching
    /// test asserts the guard is needed; production code never sets this.</summary>
    internal static bool MutationIgnoreEpoch;

    private readonly object _gate = new object();
    private readonly Dictionary<ulong, TrackedActor> _actors = new Dictionary<ulong, TrackedActor>();
    private uint _epoch;
    private int _applied;
    private int _dropped;

    /// <summary>Highest connection epoch seen so far. Starts at 0.</summary>
    public uint Epoch
    {
        get { lock (_gate) return _epoch; }
    }

    /// <summary>Number of authoritative events that changed state (including corrections).</summary>
    public int AppliedCount
    {
        get { lock (_gate) return _applied; }
    }

    /// <summary>Number of events ignored as stale, duplicate or malformed.</summary>
    public int DroppedCount
    {
        get { lock (_gate) return _dropped; }
    }

    /// <summary>
    /// Apply an authoritative combat event carrying the host's resulting hp and alive flag.
    /// Events are ordered per actor by <paramref name="seq"/>; a larger <paramref name="epoch"/>
    /// clears all per-actor seq tracking, and a smaller one is rejected outright.
    /// </summary>
    public CombatApplyResult Apply(ulong actorKey, uint epoch, uint seq, float hpRatio, bool alive)
    {
        lock (_gate)
        {
            if (!MutationIgnoreEpoch && epoch < _epoch)
            {
                _dropped++;
                return CombatApplyResult.StaleEpoch;
            }

            if (float.IsNaN(hpRatio) || float.IsInfinity(hpRatio))
            {
                _dropped++;
                return CombatApplyResult.Rejected;
            }

            if (epoch > _epoch)
            {
                _epoch = epoch;
                foreach (var tracked in _actors.Values) tracked.HasSeq = false;
            }

            var actor = Get(actorKey);
            // shortcut: plain seq comparison, uint wrap after 4G events per actor is not handled.
            if (actor.HasSeq && seq <= actor.LastSeq)
            {
                _dropped++;
                return CombatApplyResult.Duplicate;
            }

            var hp = ClampHp(hpRatio);
            var nowAlive = alive && hp > 0f;
            if (!nowAlive) hp = 0f;

            // Death is idempotent: consume the newer seq, change nothing, do not count again.
            if (actor.Seen && !actor.Alive && !nowAlive)
            {
                actor.LastSeq = seq;
                _dropped++;
                return CombatApplyResult.Duplicate;
            }

            var corrected = actor.HasPrediction;
            actor.Hp = hp;
            actor.Alive = nowAlive;
            actor.Seen = true;
            actor.HasSeq = true;
            actor.LastSeq = seq;
            actor.HasPrediction = false;
            _applied++;
            return corrected ? CombatApplyResult.Corrected : CombatApplyResult.Applied;
        }
    }

    /// <summary>
    /// Apply damage to the local copy. The host uses the result as the authoritative value it
    /// publishes; a client uses it as a prediction that <see cref="Apply"/> later overwrites.
    /// Rejects negative, NaN and infinite damage.
    /// </summary>
    public bool PredictDamage(ulong actorKey, float damage, out float hp)
    {
        lock (_gate)
        {
            if (float.IsNaN(damage) || float.IsInfinity(damage) || damage < 0f)
            {
                hp = HpOfLocked(actorKey);
                _dropped++;
                return false;
            }

            var actor = Get(actorKey);
            hp = actor.Alive ? ClampHp(actor.Hp - damage) : 0f;
            actor.Hp = hp;
            actor.Alive = hp > 0f;
            actor.Seen = true;
            actor.HasPrediction = true;
            return true;
        }
    }

    /// <summary>Current hp ratio for the actor; unknown actors report full health.</summary>
    public float HpOf(ulong actorKey)
    {
        lock (_gate) return HpOfLocked(actorKey);
    }

    /// <summary>Current alive flag for the actor; unknown actors are assumed alive.</summary>
    public bool IsAlive(ulong actorKey)
    {
        lock (_gate) return !_actors.TryGetValue(actorKey, out var actor) || actor.Alive;
    }

    private float HpOfLocked(ulong actorKey) =>
        _actors.TryGetValue(actorKey, out var actor) ? actor.Hp : FullHp;

    private TrackedActor Get(ulong actorKey)
    {
        if (!_actors.TryGetValue(actorKey, out var actor))
        {
            actor = new TrackedActor();
            _actors.Add(actorKey, actor);
        }
        return actor;
    }

    private static float ClampHp(float hp) => hp < 0f ? 0f : hp > FullHp ? FullHp : hp;

    private sealed class TrackedActor
    {
        public float Hp = FullHp;
        public bool Alive = true;
        public bool Seen;
        public bool HasSeq;
        public uint LastSeq;
        public bool HasPrediction;
    }
}
