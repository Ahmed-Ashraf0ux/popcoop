using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class CharacterSnapshotTests
{
    [Fact]
    public void Round_trips_items_in_sorted_order()
    {
        var snapshot = new CharacterSnapshot();
        snapshot.Set(3, 5);
        snapshot.Set(1, 10);
        snapshot.Set(1028, 1);

        var text = snapshot.Encode();
        Assert.Equal("item=1:10\nitem=3:5\nitem=1028:1\n", text);

        Assert.True(CharacterSnapshot.TryDecode(text, out var decoded, out var error), error);
        Assert.Equal(3, decoded.Count);
        Assert.Equal(5, decoded.Items[3]);
        Assert.Equal(10, decoded.Items[1]);
        Assert.Equal(1, decoded.Items[1028]);
    }

    [Fact]
    public void Zero_and_negative_counts_are_dropped()
    {
        var snapshot = new CharacterSnapshot();
        snapshot.Set(3, 5);
        snapshot.Set(4, 0);
        snapshot.Set(5, -2);
        Assert.Single(snapshot.Items);
        Assert.Equal(5, snapshot.Items[3]);
        Assert.False(snapshot.Items.ContainsKey(4));
        Assert.False(snapshot.Items.ContainsKey(5));
    }

    [Fact]
    public void Empty_text_decodes_to_an_empty_snapshot()
    {
        Assert.True(CharacterSnapshot.TryDecode("", out var snapshot, out _));
        Assert.Empty(snapshot.Items);

        Assert.True(CharacterSnapshot.TryDecode(null, out var nullSnapshot, out _));
        Assert.Empty(nullSnapshot.Items);
    }

    [Fact]
    public void Unknown_lines_are_ignored()
    {
        Assert.True(CharacterSnapshot.TryDecode("version=1\nitem=3:2\nfuture=x\n", out var snapshot, out _));
        Assert.Single(snapshot.Items);
        Assert.Equal(2, snapshot.Items[3]);
    }

    [Fact]
    public void Malformed_item_lines_are_rejected()
    {
        Assert.False(CharacterSnapshot.TryDecode("item=3\n", out _, out _));
        Assert.False(CharacterSnapshot.TryDecode("item=:2\n", out _, out _));
        Assert.False(CharacterSnapshot.TryDecode("item=x:2\n", out _, out _));
        Assert.False(CharacterSnapshot.TryDecode("item=-1:2\n", out _, out _));
    }
}
