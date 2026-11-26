using System.Collections.Generic;
using System.Linq;
using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class ActorMatcherTests
{
    private static ActorPoint P(ulong key, float x, float z, float y = 0f) => new(key, x, y, z);

    [Fact]
    public void ExactPositionsMatchOneToOne()
    {
        var remote = new List<ActorPoint> { P(1, 10, 10), P(2, 20, 20) };
        var local = new List<ActorPoint> { P(100, 20, 20), P(101, 10, 10) };

        var matches = ActorMatcher.Match(remote, local);

        Assert.Equal(2, matches.Count);
        Assert.Contains(matches, m => m.RemoteKey == 1 && m.LocalKey == 101);
        Assert.Contains(matches, m => m.RemoteKey == 2 && m.LocalKey == 100);
        Assert.All(matches, m => Assert.Equal(0f, m.Distance));
    }

    [Fact]
    public void ActorsBeyondRadiusAreNotMatched()
    {
        var remote = new List<ActorPoint> { P(1, 0, 0) };
        var local = new List<ActorPoint> { P(100, 5, 0) };

        var matches = ActorMatcher.Match(remote, local, maxDistance: 3f);

        Assert.Empty(matches);
    }

    [Fact]
    public void NearestCandidateWinsWhenTwoRemotesShareOneLocal()
    {
        var remote = new List<ActorPoint> { P(1, 0.5f, 0), P(2, 2.5f, 0) };
        var local = new List<ActorPoint> { P(100, 0, 0) };

        var matches = ActorMatcher.Match(remote, local, maxDistance: 3f);

        var match = Assert.Single(matches);
        Assert.Equal(1ul, match.RemoteKey);
        Assert.Equal(100ul, match.LocalKey);
    }

    [Fact]
    public void MatchingIsIndependentOfInputOrder()
    {
        var remote = new List<ActorPoint> { P(1, 0, 0), P(2, 10, 0), P(3, 20, 0) };
        var local = new List<ActorPoint> { P(100, 20.2f, 0), P(101, 0.1f, 0), P(102, 9.9f, 0) };

        var forward = ActorMatcher.Match(remote, local);
        var reversed = ActorMatcher.Match(
            remote.AsEnumerable().Reverse().ToList(),
            local.AsEnumerable().Reverse().ToList());

        Assert.Equal(
            forward.OrderBy(m => m.RemoteKey).Select(m => (m.RemoteKey, m.LocalKey)).ToList(),
            reversed.OrderBy(m => m.RemoteKey).Select(m => (m.RemoteKey, m.LocalKey)).ToList());
    }

    [Fact]
    public void YAxisCountsTowardsDistance()
    {
        var remote = new List<ActorPoint> { new(1, 0, 4, 0) };
        var local = new List<ActorPoint> { new(100, 0, 0, 0) };

        Assert.Empty(ActorMatcher.Match(remote, local, maxDistance: 3f));
    }

    [Fact]
    public void EmptyInputsReturnNoMatches()
    {
        Assert.Empty(ActorMatcher.Match(new List<ActorPoint>(), new List<ActorPoint>()));
        Assert.Empty(ActorMatcher.Match(new List<ActorPoint> { P(1, 0, 0) }, new List<ActorPoint>()));
        Assert.Empty(ActorMatcher.Match(new List<ActorPoint>(), new List<ActorPoint> { P(1, 0, 0) }));
    }

    [Fact]
    public void InvalidRadiusThrows()
    {
        Assert.Throws<System.ArgumentOutOfRangeException>(() =>
            ActorMatcher.Match(new List<ActorPoint>(), new List<ActorPoint>(), 0f));
    }
}
