using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class RemoteEnemyModelTests
{
    private static RemoteEnemySample Sample(ulong key, float x, float y, float z, float yaw,
        float hp = 1f, bool alive = true) => new(key, x, y, z, yaw, hp, alive);

    [Fact]
    public void Position_and_yaw_interpolate_between_two_samples()
    {
        var model = new RemoteEnemyModel();
        Assert.True(model.Apply(Sample(1, 0f, 0f, 0f, 350f), 0.0));
        Assert.False(model.Apply(Sample(1, 10f, 4f, -6f, 10f), 1.0));

        Assert.True(model.TryGetVisual(0, 0.0, out var start));
        Assert.Equal(0f, start.X, 3);
        Assert.Equal(350f, start.Yaw, 3);

        Assert.True(model.TryGetVisual(0, 0.5, out var mid));
        Assert.Equal(5f, mid.X, 3);
        Assert.Equal(2f, mid.Y, 3);
        Assert.Equal(-3f, mid.Z, 3);
        // 350 -> 10 takes the short way through 0, so the midpoint is 0 degrees.
        Assert.Equal(0f, mid.Yaw, 3);

        Assert.True(model.TryGetVisual(0, 1.0, out var end));
        Assert.Equal(10f, end.X, 3);
        Assert.Equal(10f, end.Yaw, 3);
    }

    [Fact]
    public void Pool_slot_is_reused_after_despawn()
    {
        var model = new RemoteEnemyModel(maxSlots: 2, despawnSeconds: 1.0);
        Assert.True(model.Apply(Sample(10, 0f, 0f, 0f, 0f), 0.0));
        Assert.True(model.Apply(Sample(20, 1f, 0f, 0f, 0f), 0.0));
        Assert.False(model.Apply(Sample(30, 0f, 0f, 0f, 0f), 0.0));   // pool full
        Assert.Equal(1, model.DroppedUpdates);

        Assert.False(model.Apply(Sample(20, 2f, 0f, 0f, 0f), 0.8));
        Assert.Equal(1, model.Expire(1.5));                          // key 10 timed out
        Assert.Equal(1, model.TrackCount);
        Assert.Equal(1, model.Despawns);

        Assert.True(model.Apply(Sample(30, 3f, 0f, 0f, 0f), 1.5));
        Assert.True(model.TryGetVisual(0, 1.5, out var reused));
        Assert.Equal(30UL, reused.Key);
        Assert.True(model.TryGetVisual(1, 1.5, out var kept));
        Assert.Equal(20UL, kept.Key);
    }

    [Fact]
    public void Track_times_out_after_despawn_seconds()
    {
        var model = new RemoteEnemyModel(despawnSeconds: 2.0);
        model.Apply(Sample(7, 0f, 0f, 0f, 0f), 10.0);

        Assert.Equal(0, model.Expire(11.9));
        Assert.Equal(1, model.TrackCount);

        Assert.Equal(1, model.Expire(12.01));
        Assert.Equal(0, model.TrackCount);
        Assert.Equal(1, model.Despawns);
        Assert.False(model.TryGetVisual(0, 12.01, out _));
    }

    [Fact]
    public void Key_mapping_is_stable_for_the_same_actor()
    {
        var key = EntityKey.StaticFor("KIN_BAT_02", "Root/AI_Actor_1#4711");
        var model = new RemoteEnemyModel();

        for (var i = 0; i < 20; i++) model.Apply(Sample(key, i, 0f, 0f, 0f), i * 0.1);

        Assert.Equal(1, model.TrackCount);
        Assert.Equal(1, model.LiveCount);
        Assert.Equal(1, model.Spawns);
        Assert.True(model.TryGetVisual(0, 1.9, out var visual));
        Assert.Equal(key, visual.Key);
        Assert.Equal(key, EntityKey.StaticFor("KIN_BAT_02", @"Root\AI_Actor_1#4711"));
    }

    [Fact]
    public void Bad_input_is_rejected_or_clamped()
    {
        var model = new RemoteEnemyModel();

        Assert.False(model.Apply(Sample(1, float.NaN, 0f, 0f, 0f), 0.0));
        Assert.False(model.Apply(Sample(2, 0f, float.PositiveInfinity, 0f, 0f), 0.0));
        Assert.False(model.Apply(Sample(3, RemoteEnemyModel.MaxCoordinate + 1f, 0f, 0f, 0f), 0.0));
        Assert.False(model.Apply(Sample(4, 0f, 0f, 0f, float.NaN), 0.0));
        Assert.False(model.Apply(Sample(5, 0f, 0f, 0f, 0f, float.NaN), 0.0));
        Assert.Equal(5, model.DroppedUpdates);
        Assert.Equal(0, model.TrackCount);

        Assert.True(model.Apply(Sample(6, 1f, 2f, 3f, -90f, 5f), 0.0));
        Assert.True(model.TryGetVisual(0, 0.0, out var clamped));
        Assert.Equal(1f, clamped.HpRatio, 3);
        Assert.Equal(270f, clamped.Yaw, 3);
        Assert.True(clamped.Alive);

        Assert.False(model.Apply(Sample(6, 1f, 2f, 3f, 720f, -2f, alive: false), 0.1));
        Assert.True(model.TryGetVisual(0, 0.1, out var second));
        Assert.Equal(0f, second.HpRatio, 3);
        Assert.Equal(0f, second.Yaw, 3);
        Assert.False(second.Alive);

        Assert.Equal(5, model.DroppedUpdates);
    }
}
