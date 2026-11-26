using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class HpMergeTests
{
    [Fact]
    public void Lower_remote_value_wins()
    {
        Assert.Equal(10, HpMerge.Pick(40, 10));
        Assert.Equal(10, HpMerge.Pick(10, 40));
    }

    [Fact]
    public void Higher_remote_value_never_heals()
    {
        Assert.Equal(10, HpMerge.Pick(10, 40));
        Assert.Equal(10, HpMerge.Pick(10, 40, overwrite: false));
    }

    [Fact]
    public void Mutation_twin_accepts_the_higher_value()
    {
        // This is the POPCOOP_MUTANT_HP_OVERWRITE twin: if the guard is disabled the same call
        // heals the actor, which is exactly what the twin must make visible.
        Assert.Equal(40, HpMerge.Pick(10, 40, overwrite: true));
    }

    [Fact]
    public void Ratio_form_converges_to_the_smaller_sample()
    {
        Assert.Equal(0.25f, HpMerge.Pick(0.25f, 1f), 3);
        Assert.Equal(0.25f, HpMerge.Pick(1f, 0.25f), 3);
    }
}
