using System.Collections.Generic;
using System.Text;
using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class EntityKeyTests
{
    [Fact]
    public void Fnv1a64_matches_published_vector_for_single_byte()
    {
        Assert.Equal(0xaf63dc4c8601ec8cUL, EntityKey.Fnv1a64(Encoding.UTF8.GetBytes("a")));
    }

    [Fact]
    public void Fnv1a64_matches_published_vector_for_empty_input()
    {
        Assert.Equal(0xcbf29ce484222325UL, EntityKey.Fnv1a64(new byte[0]));
    }

    [Fact]
    public void Path_separators_do_not_change_key()
    {
        Assert.Equal(EntityKey.StaticFor("lvl01", "/Root/Door_A"),
                     EntityKey.StaticFor("lvl01", @"Root\Door_A"));
    }

    [Fact]
    public void Duplicate_and_trailing_slashes_do_not_change_key()
    {
        Assert.Equal(EntityKey.StaticFor("lvl01", "Root/Door_A"),
                     EntityKey.StaticFor("lvl01", "//Root//Door_A/"));
    }

    [Fact]
    public void Same_path_in_different_levels_differs()
    {
        Assert.NotEqual(EntityKey.StaticFor("lvl01", "Root/Door_A"),
                        EntityKey.StaticFor("lvl02", "Root/Door_A"));
    }

    [Fact]
    public void Different_paths_in_same_level_differ()
    {
        Assert.NotEqual(EntityKey.StaticFor("lvl01", "Root/Door_A"),
                        EntityKey.StaticFor("lvl01", "Root/Door_B"));
    }

    [Fact]
    public void Missing_level_key_is_rejected()
    {
        Assert.Throws<System.ArgumentException>(() => EntityKey.StaticFor("", "Root/Door_A"));
    }

    [Fact]
    public void No_collision_over_100k_generated_paths()
    {
        var seen = new HashSet<ulong>();
        for (var level = 0; level < 100; level++)
        for (var obj = 0; obj < 1000; obj++)
            Assert.True(seen.Add(EntityKey.StaticFor($"lvl{level:000}", $"Root/Group{obj % 17}/Object{obj}")),
                        $"collision at lvl{level} obj{obj}");

        Assert.Equal(100_000, seen.Count);
    }
}
