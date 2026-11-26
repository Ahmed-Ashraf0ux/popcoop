using System;
using System.Collections.Generic;
using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class RemoteEnemyTests
{
    private static RemoteEnemySample Sample(
        ulong key,
        float x,
        float y,
        float z,
        float yaw = 0f,
        float hpRatio = 1f,
        bool alive = true) => new(key, x, y, z, yaw, hpRatio, alive);

    [Fact]
    public void Slot_allocation_is_deterministic_and_reuses_lowest_freed_slot()
    {
        var model = new RemoteEnemyModel(maxSlots: 3, despawnSeconds: 1.0);

        Assert.True(model.Apply(Sample(101, 1f, 0f, 0f), 0.0));
        Assert.True(model.Apply(Sample(102, 2f, 0f, 0f), 0.2));
        Assert.True(model.Apply(Sample(103, 3f, 0f, 0f), 0.5));
        // Pool is now full; a 4th key is dropped.
        Assert.False(model.Apply(Sample(104, 4f, 0f, 0f), 0.5));
        Assert.Equal(1, model.DroppedUpdates);
        Assert.Equal(3, model.TrackCount);

        // Keep 101 and 103 alive past 102's expiry.
        Assert.False(model.Apply(Sample(101, 1f, 0f, 0f), 1.0));
        Assert.False(model.Apply(Sample(103, 3f, 0f, 0f), 1.0));
        Assert.Equal(1, model.Expire(1.3)); // 102 expired (last seen 0.2, 1.3 - 0.2 = 1.1 > 1.0)
        Assert.Equal(1, model.Despawns);
        Assert.Equal(2, model.TrackCount);
        Assert.False(model.TryGetVisual(1, 1.3, out _));

        // Slot 1 must be reused for key 104.
        Assert.True(model.Apply(Sample(104, 4f, 0f, 0f), 1.3));
        Assert.True(model.TryGetVisual(1, 1.3, out var reused));
        Assert.Equal(104UL, reused.Key);
        Assert.Equal(1, reused.Slot);
    }

    [Fact]
    public void Position_interpolates_and_clamps_time_between_samples()
    {
        var model = new RemoteEnemyModel();
        Assert.True(model.Apply(Sample(1, 0f, 10f, -4f, 0f, hpRatio: 1f), 1.0));
        Assert.False(model.Apply(Sample(1, 20f, 14f, 4f, 90f, hpRatio: 0.4f), 3.0));

        Assert.True(model.TryGetVisual(0, 0.5, out var clampedLow));
        Assert.Equal(0f, clampedLow.X, 3);
        Assert.Equal(10f, clampedLow.Y, 3);
        Assert.Equal(-4f, clampedLow.Z, 3);

        Assert.True(model.TryGetVisual(0, 1.5, out var quarter));
        Assert.Equal(5f, quarter.X, 3);
        Assert.Equal(11f, quarter.Y, 3);
        Assert.Equal(-2f, quarter.Z, 3);
        Assert.Equal(22.5f, quarter.Yaw, 3);
        Assert.Equal(0.4f, quarter.HpRatio, 3);
        Assert.Equal(0.5, quarter.AgeSeconds, 3);

        Assert.True(model.TryGetVisual(0, 5.0, out var clampedHigh));
        Assert.Equal(20f, clampedHigh.X, 3);
        Assert.Equal(14f, clampedHigh.Y, 3);
        Assert.Equal(4f, clampedHigh.Z, 3);
        Assert.Equal(90f, clampedHigh.Yaw, 3);
    }

    [Fact]
    public void Yaw_wraps_across_zero_using_shortest_arc_in_both_directions()
    {
        var model = new RemoteEnemyModel();

        // Forward across 360 -> 0: 350 -> 10 (midpoint 0)
        model.Apply(Sample(1, 0f, 0f, 0f, 350f), 0.0);
        model.Apply(Sample(1, 0f, 0f, 0f, 10f), 1.0);
        Assert.True(model.TryGetVisual(0, 0.25, out var fwdQuarter));
        Assert.Equal(355f, fwdQuarter.Yaw, 3);
        Assert.True(model.TryGetVisual(0, 0.5, out var fwdMid));
        Assert.Equal(0f, fwdMid.Yaw, 3);
        Assert.True(model.TryGetVisual(0, 0.75, out var fwdThreeQuarter));
        Assert.Equal(5f, fwdThreeQuarter.Yaw, 3);

        // Backward across 0 -> 360: 10 -> 350 (midpoint 0)
        model.Apply(Sample(2, 0f, 0f, 0f, 10f), 0.0);
        model.Apply(Sample(2, 0f, 0f, 0f, 350f), 1.0);
        Assert.True(model.TryGetVisual(1, 0.25, out var backQuarter));
        Assert.Equal(5f, backQuarter.Yaw, 3);
        Assert.True(model.TryGetVisual(1, 0.75, out var backThreeQuarter));
        Assert.Equal(355f, backThreeQuarter.Yaw, 3);
    }

    [Fact]
    public void Despawn_expiry_drops_stale_tracks_and_preserves_cumulative_counters()
    {
        var model = new RemoteEnemyModel(despawnSeconds: 3.0);
        model.Apply(Sample(10, 1f, 2f, 3f), 5.0);

        // Exactly at boundary (8.0 - 5.0 == 3.0) is still live.
        Assert.Equal(0, model.Expire(8.0));
        Assert.Equal(1, model.TrackCount);
        Assert.True(model.TryGetVisual(0, 8.0, out _));

        // Past boundary expires and frees slot.
        Assert.Equal(1, model.Expire(8.01));
        Assert.Equal(0, model.TrackCount);
        Assert.Equal(1, model.Spawns);
        Assert.Equal(1, model.Despawns);
        Assert.False(model.TryGetVisual(0, 8.01, out _));

        // Clear frees remaining slots while preserving cumulative counters.
        model.Apply(Sample(11, 2f, 2f, 2f), 9.0);
        model.Clear();
        Assert.Equal(0, model.TrackCount);
        Assert.Equal(2, model.Spawns);
        Assert.Equal(1, model.Despawns);
    }

    [Fact]
    public void Invalid_coordinates_and_non_finite_values_are_dropped()
    {
        var model = new RemoteEnemyModel();
        var limit = RemoteEnemyModel.MaxCoordinate;

        Assert.False(model.Apply(Sample(1, float.NaN, 0f, 0f), 0.0));
        Assert.False(model.Apply(Sample(2, 0f, float.NegativeInfinity, 0f), 0.0));
        Assert.False(model.Apply(Sample(3, 0f, 0f, float.PositiveInfinity), 0.0));
        Assert.False(model.Apply(Sample(4, limit + 0.1f, 0f, 0f), 0.0));
        Assert.False(model.Apply(Sample(5, 0f, -(limit + 0.1f), 0f), 0.0));
        Assert.False(model.Apply(Sample(6, 0f, 0f, limit + 100f), 0.0));
        Assert.False(model.Apply(Sample(7, 0f, 0f, 0f, yaw: float.PositiveInfinity), 0.0));
        Assert.False(model.Apply(Sample(8, 0f, 0f, 0f, hpRatio: float.NaN), 0.0));

        Assert.Equal(8, model.DroppedUpdates);
        Assert.Equal(0, model.TrackCount);
        Assert.Equal(0, model.Spawns);
    }

    [Fact]
    public void FilterUnmatched_drops_remote_enemies_matched_to_local_actors_within_default_radius()
    {
        var remote = new[]
        {
            Sample(1, 10f, 0f, 0f),   // within 4m of local 100 (dist 2.0) -> matched & filtered out
            Sample(2, 25f, 0f, 0f),   // far from all local actors (dist 13.0) -> kept
            Sample(3, 10f, 3.5f, 0f), // Y delta 3.5, X delta 0 -> dist 3.5 <= 4.0 -> matched to local 101? no local 101, check local 102
        };
        var local = new List<ActorPoint>
        {
            new(100, 12f, 0f, 0f),
            new(102, 10f, 0f, 3.5f),
        };

        // Note: remote[0] is at (10,0,0), dist to local 100 is 2.0, dist to local 102 is 3.5.
        // remote[2] is at (10,3.5,0), dist to local 102 is sqrt(3.5^2 + 3.5^2) = 4.95 > 4.0!
        var unmatched = RemoteEnemyFilter.FilterUnmatched(remote, local);

        Assert.Equal(2, unmatched.Length);
        Assert.Equal(2UL, unmatched[0].Key);
        Assert.Equal(3UL, unmatched[1].Key);
    }

    [Fact]
    public void FilterUnmatched_respects_one_to_one_matching_and_configurable_radius()
    {
        // Two remote samples near one local actor: only the closer one is matched,
        // so the second remote-only actor still renders as a proxy.
        var remote = new[]
        {
            Sample(1, 0.5f, 0f, 0f),
            Sample(2, 1.5f, 0f, 0f),
        };
        var local = new List<ActorPoint> { new(10, 0f, 0f, 0f) };

        var filteredDefault = RemoteEnemyFilter.FilterUnmatched(remote, local);
        var single = Assert.Single(filteredDefault);
        Assert.Equal(2UL, single.Key);

        // With tighter radius 0.25f, neither matches so both are returned.
        var filteredTight = RemoteEnemyFilter.FilterUnmatched(remote, local, showAll: false, matchRadius: 0.25f);
        Assert.Equal(2, filteredTight.Length);
    }

    [Fact]
    public void FilterUnmatched_returns_all_in_showAll_mode_or_when_no_local_actors()
    {
        var remote = new[]
        {
            Sample(1, 0f, 0f, 0f),
            Sample(2, 1f, 0f, 0f),
        };
        var local = new List<ActorPoint>
        {
            new(10, 0f, 0f, 0f),
            new(11, 1f, 0f, 0f),
        };

        var allMode = RemoteEnemyFilter.FilterUnmatched(remote, local, showAll: true);
        Assert.Equal(2, allMode.Length);

        var noLocal = RemoteEnemyFilter.FilterUnmatched(remote, Array.Empty<ActorPoint>());
        Assert.Equal(2, noLocal.Length);

        var nullLocal = RemoteEnemyFilter.FilterUnmatched(remote, null);
        Assert.Equal(2, nullLocal.Length);
    }

    [Fact]
    public void FilterUnmatched_handles_non_finite_coordinates_and_validates_radius()
    {
        var remote = new[]
        {
            Sample(1, float.NaN, 0f, 0f),
            Sample(2, 50f, 0f, 0f),
        };
        var local = new List<ActorPoint> { new(10, 0f, 0f, 0f) };

        var filtered = RemoteEnemyFilter.FilterUnmatched(remote, local);
        Assert.Equal(2, filtered.Length);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RemoteEnemyFilter.FilterUnmatched(remote, local, matchRadius: 0f));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RemoteEnemyFilter.FilterUnmatched(remote, local, matchRadius: float.NaN));
    }
}
