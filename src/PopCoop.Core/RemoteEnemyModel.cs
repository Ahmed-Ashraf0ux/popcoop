using System;
using System.Collections.Generic;

namespace PopCoop.Core;

/// <summary>
/// One remote actor sample, decoupled from the wire type so the model stays free of
/// PopCoop.Net, UnityEngine and Il2Cpp. The loader maps <c>ActorState</c> onto this.
/// </summary>
public readonly struct RemoteEnemySample
{
    public RemoteEnemySample(ulong key, float x, float y, float z, float yaw, float hpRatio, bool alive)
    {
        Key = key;
        X = x;
        Y = y;
        Z = z;
        Yaw = yaw;
        HpRatio = hpRatio;
        Alive = alive;
    }

    public ulong Key { get; }
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public float Yaw { get; }
    public float HpRatio { get; }
    public bool Alive { get; }
}

/// <summary>Interpolated state of one pooled proxy slot, ready to drive a transform.</summary>
public readonly struct RemoteEnemyVisual
{
    public RemoteEnemyVisual(ulong key, int slot, float x, float y, float z, float yaw,
        float hpRatio, bool alive, double ageSeconds)
    {
        Key = key;
        Slot = slot;
        X = x;
        Y = y;
        Z = z;
        Yaw = yaw;
        HpRatio = hpRatio;
        Alive = alive;
        AgeSeconds = ageSeconds;
    }

    public ulong Key { get; }
    public int Slot { get; }
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
    public float Yaw { get; }
    public float HpRatio { get; }
    public bool Alive { get; }
    public double AgeSeconds { get; }
}

/// <summary>
/// Pooled remote-enemy tracking: one slot per actor key, time-based spawn/despawn, and linear
/// position/yaw interpolation between the last two samples. Deterministic and clock-injected:
/// the caller passes elapsed time in, nothing here reads a clock. No Unity types, so the whole
/// behaviour is unit-testable.
/// </summary>
public sealed class RemoteEnemyModel
{
    public const int DefaultMaxSlots = 48;
    public const double DefaultDespawnSeconds = 3.0;

    /// <summary>Samples further out than this are treated as garbage, not teleports.</summary>
    public const float MaxCoordinate = 20000f;

    private struct Track
    {
        public int Slot;
        public float FromX;
        public float FromY;
        public float FromZ;
        public float FromYaw;
        public float ToX;
        public float ToY;
        public float ToZ;
        public float ToYaw;
        public double FromAt;
        public double ToAt;
        public double LastSeen;
        public double SpawnedAt;
        public float HpRatio;
        public bool Alive;
    }

    private readonly Dictionary<ulong, Track> _tracks = new();
    private readonly bool[] _slotUsed;
    private readonly ulong[] _slotKeys;

    public RemoteEnemyModel(int maxSlots = DefaultMaxSlots, double despawnSeconds = DefaultDespawnSeconds)
    {
        if (maxSlots <= 0) throw new ArgumentOutOfRangeException(nameof(maxSlots));
        if (!(despawnSeconds > 0)) throw new ArgumentOutOfRangeException(nameof(despawnSeconds));

        SlotCount = maxSlots;
        DespawnSeconds = despawnSeconds;
        _slotUsed = new bool[maxSlots];
        _slotKeys = new ulong[maxSlots];
    }

    public int SlotCount { get; }
    public double DespawnSeconds { get; set; }

    public int TrackCount => _tracks.Count;
    public int LiveCount => _tracks.Count;
    public long Spawns { get; private set; }
    public long Despawns { get; private set; }
    public long DroppedUpdates { get; private set; }

    /// <summary>
    /// Feed one sample. Returns true when the sample created a new track (a spawn the renderer
    /// must back with a visual). Bad input and a full pool are counted and ignored.
    /// </summary>
    public bool Apply(RemoteEnemySample sample, double now)
    {
        if (!Sanitise(sample.X, sample.Y, sample.Z, sample.Yaw, sample.HpRatio,
                out var x, out var y, out var z, out var yaw, out var hp))
        {
            DroppedUpdates++;
            return false;
        }

        if (_tracks.TryGetValue(sample.Key, out var track))
        {
            var since = track.ToAt;
            track.FromX = track.ToX;
            track.FromY = track.ToY;
            track.FromZ = track.ToZ;
            track.FromYaw = track.ToYaw;
            track.ToX = x;
            track.ToY = y;
            track.ToZ = z;
            track.ToYaw = yaw;
            track.FromAt = since;
            track.ToAt = now < since ? since : now;
            track.LastSeen = now;
            track.HpRatio = hp;
            track.Alive = sample.Alive;
            _tracks[sample.Key] = track;
            return false;
        }

        var slot = AllocateSlot();
        if (slot < 0)
        {
            DroppedUpdates++;
            return false;
        }

        _slotKeys[slot] = sample.Key;
        _tracks[sample.Key] = new Track
        {
            Slot = slot,
            FromX = x,
            FromY = y,
            FromZ = z,
            FromYaw = yaw,
            ToX = x,
            ToY = y,
            ToZ = z,
            ToYaw = yaw,
            FromAt = now,
            ToAt = now,
            LastSeen = now,
            SpawnedAt = now,
            HpRatio = hp,
            Alive = sample.Alive,
        };
        Spawns++;
        return true;
    }

    /// <summary>Drop tracks that have not been refreshed within <see cref="DespawnSeconds"/>.</summary>
    public int Expire(double now)
    {
        if (_tracks.Count == 0) return 0;

        List<ulong>? dead = null;
        foreach (var pair in _tracks)
        {
            if (now - pair.Value.LastSeen > DespawnSeconds)
                (dead ??= new List<ulong>()).Add(pair.Key);
        }
        if (dead == null) return 0;

        foreach (var key in dead)
        {
            var track = _tracks[key];
            _slotUsed[track.Slot] = false;
            _slotKeys[track.Slot] = 0;
            _tracks.Remove(key);
            Despawns++;
        }
        return dead.Count;
    }

    /// <summary>Interpolated slot state; false when the slot holds no live track.</summary>
    public bool TryGetVisual(int slot, double now, out RemoteEnemyVisual visual)
    {
        if (slot < 0 || slot >= SlotCount || !_slotUsed[slot]) return Fail(out visual);

        var key = _slotKeys[slot];
        if (!_tracks.TryGetValue(key, out var track)) return Fail(out visual);

        var span = track.ToAt - track.FromAt;
        var t = span > 0 ? (now - track.FromAt) / span : 1.0;
        if (t < 0) t = 0;
        else if (t > 1) t = 1;

        var yawDelta = Normalise180(track.ToYaw - track.FromYaw);
        visual = new RemoteEnemyVisual(
            key,
            slot,
            track.FromX + (track.ToX - track.FromX) * (float)t,
            track.FromY + (track.ToY - track.FromY) * (float)t,
            track.FromZ + (track.ToZ - track.FromZ) * (float)t,
            Normalise360(track.FromYaw + yawDelta * (float)t),
            track.HpRatio,
            track.Alive,
            now - track.SpawnedAt);
        return true;
    }

    /// <summary>Free every track and slot. Cumulative counters are kept for status reporting.</summary>
    public void Clear()
    {
        _tracks.Clear();
        for (var i = 0; i < SlotCount; i++)
        {
            _slotUsed[i] = false;
            _slotKeys[i] = 0;
        }
    }

    private static bool Fail(out RemoteEnemyVisual visual)
    {
        visual = default;
        return false;
    }

    private int AllocateSlot()
    {
        // Lowest free index: deterministic, and a reused slot keeps the renderer's pool warm.
        for (var i = 0; i < SlotCount; i++)
        {
            if (_slotUsed[i]) continue;
            _slotUsed[i] = true;
            return i;
        }
        return -1;
    }

    private static bool Sanitise(float inX, float inY, float inZ, float inYaw, float inHp,
        out float x, out float y, out float z, out float yaw, out float hp)
    {
        x = inX;
        y = inY;
        z = inZ;
        yaw = inYaw;
        hp = inHp;

        if (!Finite(x) || !Finite(y) || !Finite(z) || !Finite(yaw) || !Finite(hp)) return false;
        if (Math.Abs(x) > MaxCoordinate || Math.Abs(y) > MaxCoordinate || Math.Abs(z) > MaxCoordinate)
            return false;

        if (hp < 0f) hp = 0f;
        else if (hp > 1f) hp = 1f;
        yaw = Normalise360(yaw);
        return true;
    }

    private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    public static float Normalise360(float degrees)
    {
        var d = degrees % 360f;
        if (d < 0f) d += 360f;
        return d;
    }

    public static float Normalise180(float degrees)
    {
        var d = Normalise360(degrees);
        return d > 180f ? d - 360f : d;
    }
}

/// <summary>
/// Filters remote enemy samples against active local AI actors using <see cref="ActorMatcher"/>
/// so visual proxies are only spawned for unmatched remote-only enemies by default, while
/// <c>showAll</c> renders every remote sample.
/// </summary>
public static class RemoteEnemyFilter
{
    public const float DefaultMatchRadius = 4f;

    public static RemoteEnemySample[] FilterUnmatched(
        IReadOnlyList<RemoteEnemySample> remoteSamples,
        IReadOnlyList<ActorPoint>? localActors,
        bool showAll = false,
        float matchRadius = DefaultMatchRadius)
    {
        if (remoteSamples is null) throw new ArgumentNullException(nameof(remoteSamples));
        if (float.IsNaN(matchRadius) || float.IsInfinity(matchRadius) || matchRadius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(matchRadius));

        if (remoteSamples.Count == 0) return Array.Empty<RemoteEnemySample>();

        if (showAll || localActors is null || localActors.Count == 0)
        {
            var all = new RemoteEnemySample[remoteSamples.Count];
            for (var i = 0; i < remoteSamples.Count; i++) all[i] = remoteSamples[i];
            return all;
        }

        var remotePoints = new List<ActorPoint>(remoteSamples.Count);
        for (var i = 0; i < remoteSamples.Count; i++)
        {
            var s = remoteSamples[i];
            if (!IsFinite(s.X) || !IsFinite(s.Y) || !IsFinite(s.Z)) continue;
            remotePoints.Add(new ActorPoint(s.Key, s.X, s.Y, s.Z));
        }

        var localPoints = new List<ActorPoint>(localActors.Count);
        for (var i = 0; i < localActors.Count; i++)
        {
            var l = localActors[i];
            if (!IsFinite(l.X) || !IsFinite(l.Y) || !IsFinite(l.Z)) continue;
            localPoints.Add(l);
        }

        if (remotePoints.Count == 0 || localPoints.Count == 0)
        {
            var all = new RemoteEnemySample[remoteSamples.Count];
            for (var i = 0; i < remoteSamples.Count; i++) all[i] = remoteSamples[i];
            return all;
        }

        var matches = ActorMatcher.Match(remotePoints, localPoints, matchRadius);
        if (matches.Count == 0)
        {
            var all = new RemoteEnemySample[remoteSamples.Count];
            for (var i = 0; i < remoteSamples.Count; i++) all[i] = remoteSamples[i];
            return all;
        }

        var matchedKeys = new HashSet<ulong>(matches.Count);
        for (var i = 0; i < matches.Count; i++) matchedKeys.Add(matches[i].RemoteKey);

        var unmatched = new List<RemoteEnemySample>(remoteSamples.Count);
        for (var i = 0; i < remoteSamples.Count; i++)
        {
            var s = remoteSamples[i];
            if (!matchedKeys.Contains(s.Key)) unmatched.Add(s);
        }
        return unmatched.ToArray();
    }

    private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
}

