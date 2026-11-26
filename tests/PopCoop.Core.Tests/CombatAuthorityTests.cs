using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class CombatAuthorityTests
{
    private const ulong Actor = 0xA1UL;
    private const ulong Other = 0xB2UL;

    [Fact]
    public void Unknown_actor_reports_full_health_and_alive()
    {
        var authority = new CombatAuthority();

        Assert.Equal(1f, authority.HpOf(Actor));
        Assert.True(authority.IsAlive(Actor));
        Assert.Equal(0u, authority.Epoch);
    }

    [Fact]
    public void Authority_event_applies_hp_and_alive()
    {
        var authority = new CombatAuthority();

        var result = authority.Apply(Actor, 1, 7, 0.4f, true);

        Assert.Equal(CombatApplyResult.Applied, result);
        Assert.Equal(0.4f, authority.HpOf(Actor));
        Assert.True(authority.IsAlive(Actor));
        Assert.Equal(1, authority.AppliedCount);
        Assert.Equal(0, authority.DroppedCount);
        Assert.Equal(1u, authority.Epoch);
    }

    [Fact]
    public void Stale_sequence_is_dropped()
    {
        var authority = new CombatAuthority();
        authority.Apply(Actor, 1, 5, 0.4f, true);

        var result = authority.Apply(Actor, 1, 4, 0.1f, true);

        Assert.Equal(CombatApplyResult.Duplicate, result);
        Assert.Equal(0.4f, authority.HpOf(Actor));
        Assert.Equal(1, authority.AppliedCount);
        Assert.Equal(1, authority.DroppedCount);
    }

    [Fact]
    public void Newer_sequence_applies()
    {
        var authority = new CombatAuthority();
        authority.Apply(Actor, 1, 5, 0.4f, true);

        var result = authority.Apply(Actor, 1, 6, 0.25f, true);

        Assert.Equal(CombatApplyResult.Applied, result);
        Assert.Equal(0.25f, authority.HpOf(Actor));
        Assert.Equal(2, authority.AppliedCount);
    }

    [Fact]
    public void Out_of_order_actor_does_not_block_a_valid_event_for_another()
    {
        var authority = new CombatAuthority();
        authority.Apply(Actor, 1, 10, 0.2f, true);

        Assert.Equal(CombatApplyResult.Applied, authority.Apply(Other, 1, 1, 0.9f, true));
        Assert.Equal(CombatApplyResult.Duplicate, authority.Apply(Actor, 1, 9, 0.1f, true));
        Assert.Equal(CombatApplyResult.Applied, authority.Apply(Other, 1, 2, 0.8f, true));

        Assert.Equal(0.2f, authority.HpOf(Actor));
        Assert.Equal(0.8f, authority.HpOf(Other));
        Assert.Equal(3, authority.AppliedCount);
        Assert.Equal(1, authority.DroppedCount);
    }

    [Fact]
    public void Death_is_idempotent()
    {
        var authority = new CombatAuthority();
        Assert.Equal(CombatApplyResult.Applied, authority.Apply(Actor, 1, 1, 0.3f, false));

        Assert.Equal(0f, authority.HpOf(Actor));
        Assert.False(authority.IsAlive(Actor));

        Assert.Equal(CombatApplyResult.Duplicate, authority.Apply(Actor, 1, 2, 0f, false));
        Assert.Equal(CombatApplyResult.Duplicate, authority.Apply(Actor, 1, 3, 0.2f, false));

        Assert.Equal(0f, authority.HpOf(Actor));
        Assert.False(authority.IsAlive(Actor));
        Assert.Equal(1, authority.AppliedCount);
        Assert.Equal(2, authority.DroppedCount);
    }

    [Fact]
    public void Hp_clamps_at_both_ends()
    {
        var authority = new CombatAuthority();

        authority.Apply(Actor, 1, 1, 9f, true);
        authority.Apply(Other, 1, 1, -3f, true);

        Assert.Equal(1f, authority.HpOf(Actor));
        Assert.True(authority.IsAlive(Actor));
        Assert.Equal(0f, authority.HpOf(Other));
        Assert.False(authority.IsAlive(Other));
    }

    [Fact]
    public void NaN_health_is_rejected()
    {
        var authority = new CombatAuthority();

        Assert.Equal(CombatApplyResult.Rejected, authority.Apply(Actor, 1, 1, float.NaN, true));
        Assert.Equal(CombatApplyResult.Rejected, authority.Apply(Actor, 1, 1, float.PositiveInfinity, true));

        Assert.Equal(1f, authority.HpOf(Actor));
        Assert.Equal(0, authority.AppliedCount);
        Assert.Equal(2, authority.DroppedCount);
    }

    [Fact]
    public void NaN_and_negative_damage_are_rejected()
    {
        var authority = new CombatAuthority();

        Assert.False(authority.PredictDamage(Actor, float.NaN, out var nanHp));
        Assert.Equal(1f, nanHp);
        Assert.False(authority.PredictDamage(Actor, -0.5f, out _));
        Assert.False(authority.PredictDamage(Actor, float.PositiveInfinity, out _));
        Assert.Equal(1f, authority.HpOf(Actor));

        Assert.True(authority.PredictDamage(Actor, 0.25f, out var hp));
        Assert.Equal(0.75f, hp);
        Assert.Equal(0.75f, authority.HpOf(Actor));
    }

    [Fact]
    public void Prediction_reconciles_to_newer_authoritative_value()
    {
        var authority = new CombatAuthority();
        authority.Apply(Actor, 1, 1, 0.8f, true);

        Assert.True(authority.PredictDamage(Actor, 0.5f, out var predicted));
        Assert.Equal(0.3f, predicted);

        var result = authority.Apply(Actor, 1, 2, 0.55f, true);

        Assert.Equal(CombatApplyResult.Corrected, result);
        Assert.Equal(0.55f, authority.HpOf(Actor));
        Assert.Equal(2, authority.AppliedCount);
    }

    [Fact]
    public void Predicted_damage_can_kill()
    {
        var authority = new CombatAuthority();

        Assert.True(authority.PredictDamage(Actor, 2f, out var hp));
        Assert.Equal(0f, hp);
        Assert.False(authority.IsAlive(Actor));
    }

    [Fact]
    public void New_epoch_clears_sequence_tracking()
    {
        var authority = new CombatAuthority();
        authority.Apply(Actor, 3, 50, 0.8f, true);

        var result = authority.Apply(Actor, 4, 1, 0.6f, true);

        Assert.Equal(CombatApplyResult.Applied, result);
        Assert.Equal(0.6f, authority.HpOf(Actor));
        Assert.Equal(4u, authority.Epoch);
    }

    [Fact]
    public void Lower_epoch_is_rejected_entirely()
    {
        var authority = new CombatAuthority();
        authority.Apply(Actor, 5, 10, 0.8f, true);

        var result = authority.Apply(Actor, 4, 99, 0.2f, true);

        Assert.Equal(CombatApplyResult.StaleEpoch, result);
        Assert.Equal(0.8f, authority.HpOf(Actor));
        Assert.Equal(5u, authority.Epoch);
        Assert.Equal(1, authority.DroppedCount);
        // The rejected epoch must not have disturbed tracking for the current epoch.
        Assert.Equal(CombatApplyResult.Duplicate, authority.Apply(Actor, 5, 9, 0.1f, true));
    }
}


public class HitEventAuthorityTests
{
    private const ulong Actor = 0xA1UL;
    private const ulong Other = 0xB2UL;
    private const ulong Own = 0x0AAUL;
    private const ulong Peer = 0x0BBUL;
    private const ulong Stranger = 0x0CCUL;

    private static readonly ActorPoint[] OneActor = { new(Actor, 10f, 0f, 0f) };

    private static ReportedHit Mark(
        float damage = 0.25f, float hpRatio = 0.6f, bool alive = true,
        uint epoch = 1, uint seq = 5, ulong attacker = Peer,
        float x = 10f, float y = 0f, float z = 0f) =>
        new(attacker, x, y, z, damage, hpRatio, alive, epoch, seq);

    private static ReportedHitResult Apply(
        CombatAuthority authority, ActorPoint[] local, float localHp, ReportedHit? hit = null,
        ulong localAttacker = Own, ulong peerAttacker = Peer)
    {
        var hp = new Dictionary<ulong, float>(local.Length);
        foreach (var point in local) hp[point.Key] = localHp;
        return HitEventAuthority.Apply(
            authority, hit ?? Mark(), local, hp, localAttacker, peerAttacker);
    }

    [Fact]
    public void Reported_hit_applies_to_the_position_matched_local_actor()
    {
        var authority = new CombatAuthority();

        var result = Apply(authority, OneActor, 0.9f);

        Assert.Equal(ReportedHitOutcome.Applied, result.Outcome);
        Assert.Equal(Actor, result.LocalKey);
        Assert.Equal(0.6f, result.HpRatio);
        Assert.True(result.Alive);
        Assert.Equal(0.6f, authority.HpOf(Actor));
        Assert.Equal(1, authority.AppliedCount);
    }

    [Fact]
    public void Matched_hp_never_heals_above_the_local_value()
    {
        var authority = new CombatAuthority();

        var result = Apply(authority, OneActor, 0.4f, Mark(hpRatio: 0.9f));

        Assert.Equal(ReportedHitOutcome.Applied, result.Outcome);
        Assert.Equal(0.4f, result.HpRatio);
        Assert.Equal(0.4f, authority.HpOf(Actor));
    }

    [Fact]
    public void Duplicate_sequence_is_ignored()
    {
        var authority = new CombatAuthority();
        Assert.Equal(ReportedHitOutcome.Applied, Apply(authority, OneActor, 0.9f).Outcome);

        var duplicate = Apply(authority, OneActor, authority.HpOf(Actor), Mark(damage: 0.1f, hpRatio: 0.1f));

        Assert.Equal(ReportedHitOutcome.Duplicate, duplicate.Outcome);
        Assert.Equal(0.6f, duplicate.HpRatio);
        Assert.Equal(0.6f, authority.HpOf(Actor));
        Assert.Equal(1, authority.DroppedCount);
    }

    [Fact]
    public void Stale_epoch_is_ignored()
    {
        var authority = new CombatAuthority();
        Assert.Equal(ReportedHitOutcome.Applied,
            Apply(authority, OneActor, 0.9f, Mark(epoch: 3, seq: 1)).Outcome);

        var stale = Apply(authority, OneActor, authority.HpOf(Actor), Mark(hpRatio: 0.1f, epoch: 2, seq: 99));

        Assert.Equal(ReportedHitOutcome.StaleEpoch, stale.Outcome);
        Assert.Equal(0.6f, stale.HpRatio);
        Assert.Equal(0.6f, authority.HpOf(Actor));
    }

    [Fact]
    public void Own_echo_is_rejected()
    {
        var authority = new CombatAuthority();

        var result = Apply(authority, OneActor, 0.9f, Mark(attacker: Own));

        Assert.Equal(ReportedHitOutcome.OwnEcho, result.Outcome);
        Assert.Equal(1f, authority.HpOf(Actor));
        Assert.Equal(0, authority.AppliedCount);
        Assert.Equal(0, authority.DroppedCount);
    }

    [Fact]
    public void Unstamped_attacker_is_a_non_owner()
    {
        var authority = new CombatAuthority();

        var result = Apply(authority, OneActor, 0.9f, Mark(attacker: 0UL));

        Assert.Equal(ReportedHitOutcome.NonOwner, result.Outcome);
        Assert.Equal(1f, authority.HpOf(Actor));
        Assert.Equal(0, authority.AppliedCount);
    }

    [Fact]
    public void Third_party_attacker_is_a_non_owner_once_the_peer_key_is_known()
    {
        var authority = new CombatAuthority();

        var result = Apply(authority, OneActor, 0.9f, Mark(attacker: Stranger));

        Assert.Equal(ReportedHitOutcome.NonOwner, result.Outcome);
        Assert.Equal(1f, authority.HpOf(Actor));
        Assert.Equal(0, authority.AppliedCount);
    }

    [Fact]
    public void First_event_adopts_the_peer_key_when_none_is_known()
    {
        var authority = new CombatAuthority();

        var result = Apply(authority, OneActor, 0.9f, peerAttacker: 0UL);

        Assert.Equal(ReportedHitOutcome.Applied, result.Outcome);
        Assert.Equal(0.6f, authority.HpOf(Actor));
    }

    [Fact]
    public void Hit_without_a_local_actor_in_range_matches_nothing()
    {
        var authority = new CombatAuthority();

        var result = Apply(authority, OneActor, 0.9f, Mark(x: 40f)); // 30 m away, outside the 4 m radius

        Assert.Equal(ReportedHitOutcome.NoMatch, result.Outcome);
        Assert.Equal(0UL, result.LocalKey);
        Assert.Equal(0f, result.HpRatio);
        Assert.Equal(0, authority.AppliedCount);
        Assert.Equal(0, authority.DroppedCount);
    }

    [Fact]
    public void Two_local_actors_at_the_same_distance_are_ambiguous()
    {
        var authority = new CombatAuthority();
        var local = new[] { new ActorPoint(Actor, 10f, 0f, 0f), new ActorPoint(Other, 10.5f, 0f, 0f) };

        var result = Apply(authority, local, 0.9f);

        Assert.Equal(ReportedHitOutcome.Ambiguous, result.Outcome);
        Assert.Equal(0UL, result.LocalKey);
        Assert.Equal(0f, result.HpRatio);
        Assert.Equal(0, authority.AppliedCount);
    }

    [Fact]
    public void Death_is_idempotent_and_cannot_revive()
    {
        var authority = new CombatAuthority();
        Assert.Equal(ReportedHitOutcome.Applied,
            Apply(authority, OneActor, 0.3f, Mark(damage: 0.3f, hpRatio: 0f, alive: false, seq: 1)).Outcome);
        Assert.False(authority.IsAlive(Actor));

        var repeat = Apply(authority, OneActor, authority.HpOf(Actor), Mark(hpRatio: 0.9f, alive: true, seq: 2));

        Assert.Equal(ReportedHitOutcome.Duplicate, repeat.Outcome);
        Assert.Equal(0f, repeat.HpRatio);
        Assert.False(repeat.Alive);
        Assert.Equal(0f, authority.HpOf(Actor));
    }

    [Fact]
    public void Malformed_damage_is_rejected()
    {
        var authority = new CombatAuthority();

        Assert.Equal(ReportedHitOutcome.Rejected,
            Apply(authority, OneActor, 0.9f, Mark(damage: float.NaN)).Outcome);
        Assert.Equal(ReportedHitOutcome.Rejected,
            Apply(authority, OneActor, 0.9f, Mark(damage: -1f, seq: 6)).Outcome);
        Assert.Equal(ReportedHitOutcome.Rejected,
            Apply(authority, OneActor, 0.9f, Mark(damage: float.PositiveInfinity, seq: 7)).Outcome);

        Assert.Equal(1f, authority.HpOf(Actor));
        Assert.Equal(0, authority.AppliedCount);
        Assert.Equal(0, authority.DroppedCount);
    }
}

public class CombatTraceTests
{
    [Fact]
    public void Ring_keeps_the_newest_records_up_to_capacity()
    {
        var trace = new CombatTrace(3);
        for (var i = 1; i <= 5; i++) trace.Record(Record((ulong)i));

        var snapshot = trace.Snapshot();

        Assert.Equal(3, trace.Count);
        Assert.Equal(new ulong[] { 3, 4, 5 }, snapshot.Select(r => r.ActorKey).ToArray());
    }

    [Fact]
    public void Rejected_stale_event_is_visible_with_hp_before_and_after()
    {
        var authority = new CombatAuthority();
        authority.Apply(0xA1UL, 3, 1, 0.8f, true);
        var trace = new CombatTrace();

        var result = HitEventAuthority.Apply(
            authority,
            new ReportedHit(0x0BBUL, 10f, 0f, 0f, 0.2f, 0.1f, true, 2, 9),
            new[] { new ActorPoint(0xA1UL, 10f, 0f, 0f) },
            new Dictionary<ulong, float> { [0xA1UL] = 0.8f },
            0x0AAUL, 0x0BBUL);
        trace.Record(new CombatTraceRecord(
            0xA1UL, 0x0BBUL, 2, 9, 10f, 0f, 0f, 0.8f, result.HpRatio, result.Outcome));

        var record = trace.Snapshot()[0];
        Assert.Equal(ReportedHitOutcome.StaleEpoch, record.Outcome);
        Assert.Equal(0.8f, record.HpBefore);
        Assert.Equal(0.8f, record.HpAfter);
        Assert.Equal(2u, record.Epoch);
        Assert.Equal(9u, record.Seq);
    }

    private static CombatTraceRecord Record(ulong actorKey) =>
        new(actorKey, 0x0BBUL, 1, 1, 0f, 0f, 0f, 1f, 1f, ReportedHitOutcome.Applied);
}

public class CombatAuthorityMutationTests
{
    [Fact]
    public void Epoch_guard_twin_makes_the_stale_check_fail()
    {
        var guarded = new CombatAuthority();
        guarded.Apply(0xA1UL, 3, 1, 0.8f, true);
        Assert.Equal(CombatApplyResult.StaleEpoch, guarded.Apply(0xA1UL, 2, 2, 0.1f, true));
        Assert.Equal(0.8f, guarded.HpOf(0xA1UL));

        var twin = new CombatAuthority();
        twin.Apply(0xA1UL, 3, 1, 0.8f, true);
        CombatAuthority.MutationIgnoreEpoch = true;
        try
        {
            // Twin: the stale event wins, so any test asserting StaleEpoch goes red.
            Assert.Equal(CombatApplyResult.Applied, twin.Apply(0xA1UL, 2, 2, 0.1f, true));
            Assert.Equal(0.1f, twin.HpOf(0xA1UL));
        }
        finally
        {
            CombatAuthority.MutationIgnoreEpoch = false;
        }
    }
}

public class HitEventFuzzTests
{
    private const ulong Own = 0x0AAUL;
    private const ulong Peer = 0x0BBUL;
    private const int Seed = 0x5EED0421;
    private const int Iterations = 2000;

    [Fact]
    public void Seeded_event_core_holds_the_invariants()
    {
        var random = new Random(Seed);
        var authority = new CombatAuthority();
        var local = new[]
        {
            new ActorPoint(0x11UL, 0f, 0f, 0f),
            new ActorPoint(0x22UL, 10f, 0f, 0f),
            new ActorPoint(0x33UL, 20f, 0f, 0f)
        };
        var hp = new Dictionary<ulong, float> { [0x11UL] = 1f, [0x22UL] = 1f, [0x33UL] = 1f };
        var lastAppliedSeq = new Dictionary<ulong, uint>();
        var lastAppliedHp = new Dictionary<ulong, float> { [0x11UL] = 1f, [0x22UL] = 1f, [0x33UL] = 1f };
        var dead = new HashSet<ulong>();
        uint modelEpoch = 0;
        int applied = 0, stale = 0, duplicates = 0, echoes = 0, noMatch = 0, rejected = 0;

        for (var i = 0; i < Iterations; i++)
        {
            var index = random.Next(local.Length);
            // Respawn a dead slot under a fresh key: health only goes down, so without this the
            // fuzz would spend most of its budget on a dead world.
            if (dead.Contains(local[index].Key) && random.Next(3) == 0)
            {
                var replacement = new ActorPoint(0x1000UL + (ulong)i, local[index].X, 0f, 0f);
                local[index] = replacement;
                hp[replacement.Key] = 1f;
                lastAppliedHp[replacement.Key] = 1f;
                lastAppliedSeq.Remove(replacement.Key);
            }
            var target = local[index];
            var x = target.X + (float)(random.NextDouble() * 7.0 - 3.5);
            var y = (float)(random.NextDouble() * 7.0 - 3.5);
            var z = (float)(random.NextDouble() * 7.0 - 3.5);
            if (random.Next(10) == 0) y += 100f; // far enough to match nothing

            var attacker = random.Next(20) == 0 ? Own : Peer;
            var damageRoll = random.Next(20);
            var damage = damageRoll < 1 ? float.NaN
                : damageRoll < 2 ? -1f
                : damageRoll < 3 ? float.PositiveInfinity
                : (float)random.NextDouble() * 0.5f;

            var epoch = modelEpoch == 0 ? 1u : modelEpoch;
            var epochRoll = random.Next(20);
            if (epochRoll == 0 && epoch > 1) epoch -= 1;
            else if (epochRoll == 1) epoch += 1;

            var seq = (uint)random.Next(1, 41);
            if (random.Next(15) == 0 && lastAppliedSeq.TryGetValue(target.Key, out var previousSeq)) seq = previousSeq;

            var hit = new ReportedHit(
                attacker, x, y, z, damage, (float)random.NextDouble(), random.Next(10) != 0, epoch, seq);
            var before = hp[target.Key];

            var result = HitEventAuthority.Apply(authority, hit, local, hp, Own, Peer);

            // A newer epoch is adopted even when the event later loses on seq or death idempotence;
            // adopting it clears per-actor seq tracking, exactly like CombatAuthority.
            if ((result.Outcome == ReportedHitOutcome.Applied ||
                 result.Outcome == ReportedHitOutcome.Duplicate) && epoch > modelEpoch)
            {
                modelEpoch = epoch;
                lastAppliedSeq.Clear();
            }

            switch (result.Outcome)
            {
                case ReportedHitOutcome.Applied:
                    applied++;
                    Assert.True(epoch >= modelEpoch, $"stale epoch applied at iteration {i}");
                    if (lastAppliedSeq.TryGetValue(target.Key, out var lastSeq))
                        Assert.True(seq > lastSeq, $"double apply at iteration {i}");
                    lastAppliedSeq[target.Key] = seq;
                    var expected = hit.Alive ? Math.Min(before, Clamp(hit.HpRatio)) : 0f;
                    if (expected <= 0f) expected = 0f;
                    Assert.Equal(expected, result.HpRatio, 3);
                    Assert.True(before <= 1f && result.HpRatio <= before + 1e-5f, "hp increased");
                    hp[target.Key] = result.HpRatio;
                    lastAppliedHp[target.Key] = result.HpRatio;
                    if (result.HpRatio <= 0f) dead.Add(target.Key);
                    break;
                case ReportedHitOutcome.Duplicate:
                    duplicates++;
                    Assert.Equal(before, result.HpRatio);
                    break;
                case ReportedHitOutcome.StaleEpoch:
                    stale++;
                    Assert.True(epoch < modelEpoch, $"stale verdict for epoch {epoch} at iteration {i}");
                    Assert.Equal(before, result.HpRatio);
                    break;
                case ReportedHitOutcome.OwnEcho:
                    echoes++;
                    Assert.Equal(Own, attacker);
                    break;
                case ReportedHitOutcome.NoMatch:
                    noMatch++;
                    break;
                case ReportedHitOutcome.Rejected:
                    rejected++;
                    break;
                default:
                    Assert.Fail($"unexpected {result.Outcome} at iteration {i}");
                    break;
            }

            if (dead.Contains(target.Key))
                Assert.False(result.Alive || authority.HpOf(target.Key) > 0f, "death revived");
        }

        Assert.True(applied > 100 && stale > 20 && duplicates > 20 && echoes > 20 &&
                    noMatch > 20 && rejected > 20,
            $"defence coverage applied={applied} stale={stale} dup={duplicates} echo={echoes} " +
            $"nomatch={noMatch} rejected={rejected}");
        // No double apply and no silent loss: every accepted hit is counted once.
        Assert.Equal(applied, authority.AppliedCount);
        Assert.Equal(stale + duplicates, authority.DroppedCount);
        foreach (var point in local)
        {
            Assert.Equal(lastAppliedHp[point.Key], authority.HpOf(point.Key), 3);
            Assert.Equal(!dead.Contains(point.Key), authority.IsAlive(point.Key));
        }
    }

    private static float Clamp(float hp) => hp < 0f ? 0f : hp > 1f ? 1f : hp;
}
