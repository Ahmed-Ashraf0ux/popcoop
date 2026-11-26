using System;
using System.Collections.Generic;

// Test-only hook: the mutation twin in CombatAuthorityTests flips one guard off and the matching
// test must go red.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("PopCoop.Core.Tests")]

namespace PopCoop.Core;

/// <summary>Outcome of applying one peer-reported hit to the local view.</summary>
public enum ReportedHitOutcome
{
    /// <summary>The hit matched one local actor and the authority accepted it.</summary>
    Applied,

    /// <summary>The hit replaced a differing local prediction with the reported value.</summary>
    Corrected,

    /// <summary>Same or older seq, or a repeated death; nothing changed.</summary>
    Duplicate,

    /// <summary>The hit belongs to an older connection epoch; nothing changed.</summary>
    StaleEpoch,

    /// <summary>NaN/infinite/negative damage; nothing changed.</summary>
    Rejected,

    /// <summary>No local actor inside <see cref="HitEventAuthority.MatchRadius"/>.</summary>
    NoMatch,

    /// <summary>Two local actors were equally plausible; nothing changed.</summary>
    Ambiguous,

    /// <summary>The hit carries our own attacker key: we already applied it locally.</summary>
    OwnEcho,

    /// <summary>No attacker key, or a key that is neither ours nor the known peer's.</summary>
    NonOwner
}

/// <summary>Result of applying a reported hit, including the local state after the apply.</summary>
public readonly struct ReportedHitResult
{
    public ReportedHitResult(ReportedHitOutcome outcome, ulong localKey, float hpRatio, bool alive)
    {
        Outcome = outcome;
        LocalKey = localKey;
        HpRatio = hpRatio;
        Alive = alive;
    }

    public ReportedHitOutcome Outcome { get; }

    /// <summary>Matched local actor key, or 0 when nothing matched.</summary>
    public ulong LocalKey { get; }

    /// <summary>Local hp after the apply; only meaningful for Applied/Corrected.</summary>
    public float HpRatio { get; }

    /// <summary>Local alive flag after the apply; only meaningful for Applied/Corrected.</summary>
    public bool Alive { get; }
}

/// <summary>One hit as the receiving peer sees it, detached from the wire type.</summary>
public readonly struct ReportedHit
{
    public ReportedHit(
        ulong attackerKey, float x, float y, float z,
        float damage, float hpRatio, bool alive, uint epoch, uint seq)
    {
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

    public ulong AttackerKey { get; }
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public float Damage { get; }
    public float HpRatio { get; }
    public bool Alive { get; }
    public uint Epoch { get; }
    public uint Seq { get; }
}

/// <summary>
/// Turns a peer-reported hit into a local actor change. The hit carries the sender's actor key,
/// which never matches across peers for spawned enemies, so the target is found by position
/// (<see cref="ActorMatcher"/>, 4 m).
/// </summary>
/// <remarks>
/// Ownership and epoch rules (playbook: actor-ownership.md, fuzzing-coop-sync.md):
/// <list type="table">
/// <item><term>AI simulation</term><description>The host owns AI. A client hit is a request the
/// host applies to its copy. Health only goes down, so the two copies merge without an owner
/// handoff (actor-ownership.md, "Health that only goes down merges without any owner").</description></item>
/// <item><term>Attacker</term><description>A player owns their own hit: only the hitter stamps
/// <c>attackerKey</c>, with that player's entity key.</description></item>
/// <item><term>Own echo</term><description><c>attackerKey == localAttackerKey</c> is our own hit
/// coming back; it was already applied locally, so it is dropped.</description></item>
/// <item><term>Non-owner</term><description><c>attackerKey == 0</c> (nobody) or a key that is
/// neither ours nor the learned peer key is dropped.</description></item>
/// <item><term>Epoch</term><description>Lower epoch than the authority has seen is stale and
/// dropped. A higher epoch means the peer reconnected, so it is accepted and clears per-actor
/// seq tracking.</description></item>
/// <item><term>Sequence</term><description>Per actor. Same or older seq is a duplicate; a race
/// between actors never blocks a valid event for another.</description></item>
/// <item><term>Death</term><description>Idempotent: a dead actor stays dead, and a hit can never
/// revive it because the result is min(local hp, reported hp).</description></item>
/// <item><term>Follower</term><description>Not modelled in this lane: no recruiter/companion state
/// exists here, so no follower exception is invented. Normal rules apply.</description></item>
/// </list>
/// </remarks>
public static class HitEventAuthority
{
    public const float MatchRadius = 4f;

    /// <summary>Two candidates closer than this in distance are treated as ambiguous: picking the
    /// nearer one could hit the wrong body in a crowd.</summary>
    public const float AmbiguousTieMargin = 1f;

    /// <summary>
    /// Apply one reported hit. <paramref name="localHp"/> holds the current hp ratio of each local
    /// actor; only the matched actor's value is used, so a hit can lower hp and never heal it.
    /// <paramref name="peerAttackerKey"/> is the key learned from the peer (0 before the first
    /// valid event).
    /// </summary>
    public static ReportedHitResult Apply(
        CombatAuthority authority,
        ReportedHit hit,
        IReadOnlyList<ActorPoint> local,
        IReadOnlyDictionary<ulong, float> localHp,
        ulong localAttackerKey,
        ulong peerAttackerKey)
    {
        if (authority is null) throw new ArgumentNullException(nameof(authority));
        if (local is null) throw new ArgumentNullException(nameof(local));
        if (localHp is null) throw new ArgumentNullException(nameof(localHp));

        // Ownership first: a hit nobody owns, or our own echo, must never reach the actor logic.
        if (hit.AttackerKey == 0UL)
            return new ReportedHitResult(ReportedHitOutcome.NonOwner, 0, 0f, false);
        if (localAttackerKey != 0UL && hit.AttackerKey == localAttackerKey)
            return new ReportedHitResult(ReportedHitOutcome.OwnEcho, 0, 0f, false);
        if (peerAttackerKey != 0UL && hit.AttackerKey != peerAttackerKey)
            return new ReportedHitResult(ReportedHitOutcome.NonOwner, 0, 0f, false);

        if (float.IsNaN(hit.Damage) || float.IsInfinity(hit.Damage) || hit.Damage < 0f)
            return new ReportedHitResult(ReportedHitOutcome.Rejected, 0, 0f, false);

        var point = new ActorPoint(hit.AttackerKey, hit.X, hit.Y, hit.Z);
        var matches = ActorMatcher.Match(new[] { point }, local, MatchRadius);
        if (matches.Count == 0)
            return new ReportedHitResult(ReportedHitOutcome.NoMatch, 0, 0f, false);

        var nearest = matches[0];
        foreach (var candidate in local)
        {
            if (candidate.Key == nearest.LocalKey) continue;
            var distance = Distance(point, candidate);
            if (distance > MatchRadius) continue;
            if (distance - nearest.Distance < AmbiguousTieMargin)
                return new ReportedHitResult(ReportedHitOutcome.Ambiguous, 0, 0f, false);
        }

        var current = localHp.TryGetValue(nearest.LocalKey, out var localValue) ? ClampHp(localValue) : 1f;
        // Take the lower hp: a hit can damage, it can never heal the body back up.
        var hp = ClampHp(Math.Min(current, hit.HpRatio));
        var nowAlive = hit.Alive && hp > 0f;
        var applied = authority.Apply(nearest.LocalKey, hit.Epoch, hit.Seq, hp, nowAlive);
        return new ReportedHitResult(
            Map(applied), nearest.LocalKey,
            authority.HpOf(nearest.LocalKey), authority.IsAlive(nearest.LocalKey));
    }

    private static ReportedHitOutcome Map(CombatApplyResult result) => result switch
    {
        CombatApplyResult.Applied => ReportedHitOutcome.Applied,
        CombatApplyResult.Corrected => ReportedHitOutcome.Corrected,
        CombatApplyResult.Duplicate => ReportedHitOutcome.Duplicate,
        CombatApplyResult.StaleEpoch => ReportedHitOutcome.StaleEpoch,
        _ => ReportedHitOutcome.Rejected
    };

    private static float Distance(ActorPoint a, ActorPoint b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        var dz = a.Z - b.Z;
        return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static float ClampHp(float hp) => hp < 0f ? 0f : hp > 1f ? 1f : hp;
}
