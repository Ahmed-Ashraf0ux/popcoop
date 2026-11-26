using System;
using System.Collections.Generic;

namespace PopCoop.Core;

/// <summary>
/// One actor position on the wire or in the local scene. Keys are local identity only; the matcher
/// pairs a remote sample with the local actor that is most likely the same body.
/// </summary>
public readonly struct ActorPoint
{
    public ActorPoint(ulong key, float x, float y, float z)
    {
        Key = key;
        X = x;
        Y = y;
        Z = z;
    }

    public ulong Key { get; }
    public float X { get; }
    public float Y { get; }
    public float Z { get; }
}

/// <summary>A remote actor paired with the local actor it should drive.</summary>
public readonly struct ActorMatch
{
    public ActorMatch(ulong remoteKey, ulong localKey, float distance)
    {
        RemoteKey = remoteKey;
        LocalKey = localKey;
        Distance = distance;
    }

    public ulong RemoteKey { get; }
    public ulong LocalKey { get; }
    public float Distance { get; }
}

/// <summary>
/// Pairs remote actor samples with local actors by nearest position, one-to-one and greedily by
/// shortest distance. Cross-peer actor keys cannot be trusted for spawned enemies (the current
/// wire appends GetInstanceID, which differs between machines), so position is the only stable
/// signal both peers share.
/// </summary>
public static class ActorMatcher
{
    public const float DefaultMaxDistance = 3f;

    public static IReadOnlyList<ActorMatch> Match(
        IReadOnlyList<ActorPoint> remote,
        IReadOnlyList<ActorPoint> local,
        float maxDistance = DefaultMaxDistance)
    {
        if (remote is null) throw new ArgumentNullException(nameof(remote));
        if (local is null) throw new ArgumentNullException(nameof(local));
        if (maxDistance <= 0f) throw new ArgumentOutOfRangeException(nameof(maxDistance));

        var pairs = new List<(int Remote, int Local, float Distance)>();
        var maxSq = maxDistance * maxDistance;
        for (var r = 0; r < remote.Count; r++)
        {
            for (var l = 0; l < local.Count; l++)
            {
                var dx = remote[r].X - local[l].X;
                var dy = remote[r].Y - local[l].Y;
                var dz = remote[r].Z - local[l].Z;
                var sq = dx * dx + dy * dy + dz * dz;
                if (sq > maxSq) continue;
                pairs.Add((r, l, (float)Math.Sqrt(sq)));
            }
        }

        pairs.Sort((a, b) =>
        {
            var byDistance = a.Distance.CompareTo(b.Distance);
            if (byDistance != 0) return byDistance;
            // Stable tie-break so the same inputs always produce the same result.
            var byRemote = a.Remote.CompareTo(b.Remote);
            return byRemote != 0 ? byRemote : a.Local.CompareTo(b.Local);
        });

        var usedRemote = new bool[remote.Count];
        var usedLocal = new bool[local.Count];
        var result = new List<ActorMatch>();
        foreach (var pair in pairs)
        {
            if (usedRemote[pair.Remote] || usedLocal[pair.Local]) continue;
            usedRemote[pair.Remote] = true;
            usedLocal[pair.Local] = true;
            result.Add(new ActorMatch(remote[pair.Remote].Key, local[pair.Local].Key, pair.Distance));
        }
        return result;
    }
}
