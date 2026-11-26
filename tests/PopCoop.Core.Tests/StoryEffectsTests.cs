using System;
using System.Collections.Generic;
using PopCoop.Core;

namespace PopCoop.Core.Tests;

public class StoryEffectCodecTests
{
    private static readonly ulong Key = StoryState.KeyOf("ability.vision");

    [Fact]
    public void RoundTripsEveryField()
    {
        var effect = new StoryEffect(StoryEffectKind.Flag, Key, 1, 7, 3);

        var bytes = StoryEffectCodec.Encode(effect);

        Assert.Equal(StoryEffectCodec.EncodedSize, bytes.Length);
        Assert.True(StoryEffectCodec.TryDecode(bytes, out var decoded));
        Assert.Equal(effect.Kind, decoded.Kind);
        Assert.Equal(effect.Key, decoded.Key);
        Assert.Equal(effect.Value, decoded.Value);
        Assert.Equal(effect.Seq, decoded.Seq);
        Assert.Equal(effect.Epoch, decoded.Epoch);
    }

    [Fact]
    public void RejectsEveryPrefixLength()
    {
        var bytes = StoryEffectCodec.Encode(new StoryEffect(StoryEffectKind.Stage, Key, 12, 1, 0));

        for (var length = 0; length < bytes.Length; length++)
            Assert.False(StoryEffectCodec.TryDecode(bytes.AsSpan(0, length), out _));

        Assert.False(StoryEffectCodec.TryDecode(new byte[bytes.Length + 1], out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RejectsCorruptedHeaderByte(int index)
    {
        var bytes = StoryEffectCodec.Encode(new StoryEffect(StoryEffectKind.Flag, Key, 1, 1, 0));
        bytes[index] ^= 0xFF;

        Assert.False(StoryEffectCodec.TryDecode(bytes, out _));
    }

    [Fact]
    public void RejectsAnyCorruptedPayloadByte()
    {
        var clean = StoryEffectCodec.Encode(new StoryEffect(StoryEffectKind.Flag, Key, 1, 9, 2));

        for (var i = 0; i < clean.Length; i++)
        {
            var bytes = (byte[])clean.Clone();
            bytes[i] ^= 0x01;
            Assert.False(StoryEffectCodec.TryDecode(bytes, out _));
        }
    }

    [Fact]
    public void RejectsUnknownKind()
    {
        var bytes = StoryEffectCodec.Encode(new StoryEffect(StoryEffectKind.Flag, Key, 1, 1, 0));
        bytes[2] = 99;
        // The checksum still covers the kind byte, so a hand-edit fails on the magic/kind or the
        // checksum whichever comes first; either way it must not decode.
        Assert.False(StoryEffectCodec.TryDecode(bytes, out _));
    }

    [Fact]
    public void RefusesZeroKeyAndZeroSeqAtConstruction()
    {
        Assert.Throws<ArgumentException>(() => new StoryEffect(StoryEffectKind.Flag, 0, 1, 1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StoryEffect(StoryEffectKind.Flag, Key, 1, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StoryEffect((StoryEffectKind)9, Key, 1, 1, 0));
    }

    [Fact]
    public void KeyIsStableAndNameDependent()
    {
        Assert.Equal(StoryState.KeyOf("ability.vision"), StoryState.KeyOf(" ability.vision "));
        Assert.NotEqual(StoryState.KeyOf("ability.vision"), StoryState.KeyOf("ability.minimap"));
        Assert.NotEqual(0UL, StoryState.KeyOf("ability.vision"));
        Assert.Throws<ArgumentException>(() => StoryState.KeyOf(" "));
    }
}

public class StoryStateTests
{
    private static readonly ulong Vision = StoryState.KeyOf("ability.vision");
    private static readonly ulong Stage = StoryState.KeyOf("quest.stage.test");

    private static StoryEffect Flag(ulong key, bool value, uint seq, uint epoch = 1) =>
        new StoryEffect(StoryEffectKind.Flag, key, value ? 1 : 0, seq, epoch);

    private static StoryEffect Number(StoryEffectKind kind, ulong key, int value, uint seq, uint epoch = 1) =>
        new StoryEffect(kind, key, value, seq, epoch);

    [Fact]
    public void AppliesInOrderAndStoresTheValue()
    {
        var state = new StoryState();

        Assert.Equal(StoryApplyResult.Applied, state.Accept(Flag(Vision, true, 1)));
        Assert.Equal(1u, state.LastAppliedSeq);
        Assert.True(state.TryGet(Vision, out var value));
        Assert.Equal(1, value);
        Assert.Equal(1, state.AppliedCount);
    }

    [Fact]
    public void IgnoresDuplicatesAndOlderSequenceNumbers()
    {
        var state = new StoryState();
        state.Accept(Flag(Vision, true, 1));

        Assert.Equal(StoryApplyResult.Duplicate, state.Accept(Flag(Vision, true, 1)));
        Assert.Equal(StoryApplyResult.Duplicate, state.Accept(Number(StoryEffectKind.Stage, Stage, 2, 1)));
        Assert.Equal(2, state.DuplicateCount);
        Assert.Equal(1u, state.LastAppliedSeq);
        Assert.False(state.TryGet(Stage, out _));
    }

    [Fact]
    public void BuffersAGapAndDrainsItInOrder()
    {
        var gap = new StoryState();
        Assert.Equal(StoryApplyResult.Buffered, gap.Accept(Number(StoryEffectKind.Stage, Stage, 30, 3)));
        Assert.Equal(1, gap.PendingCount);
        Assert.False(gap.TryGet(Stage, out _));

        Assert.Equal(StoryApplyResult.Applied, gap.Accept(Number(StoryEffectKind.Stage, Stage, 10, 1)));
        Assert.Equal(1, gap.PendingCount);
        Assert.Equal(1u, gap.LastAppliedSeq);

        Assert.Equal(StoryApplyResult.Applied, gap.Accept(Number(StoryEffectKind.Stage, Stage, 20, 2)));
        Assert.Equal(0, gap.PendingCount);
        Assert.Equal(3u, gap.LastAppliedSeq);
        Assert.True(gap.TryGet(Stage, out var stage));
        Assert.Equal(30, stage);
    }

    [Fact]
    public void FlagMergeIsOrAndNeverGoesBackToFalse()
    {
        var state = new StoryState();
        state.Accept(Flag(Vision, true, 1));

        Assert.Equal(StoryApplyResult.Merged, state.Accept(Flag(Vision, false, 2)));
        Assert.True(state.TryGet(Vision, out var value));
        Assert.Equal(1, value);
        Assert.Equal(1, state.MergedCount);
    }

    [Fact]
    public void StageMergeTakesTheMaximum()
    {
        var state = new StoryState();
        Assert.Equal(StoryApplyResult.Applied, state.Accept(Number(StoryEffectKind.Stage, Stage, 10, 1)));
        Assert.Equal(StoryApplyResult.Merged, state.Accept(Number(StoryEffectKind.Stage, Stage, 7, 2)));
        Assert.Equal(StoryApplyResult.Applied, state.Accept(Number(StoryEffectKind.Stage, Stage, 11, 3)));

        Assert.True(state.TryGet(Stage, out var value));
        Assert.Equal(11, value);
        Assert.Equal(3u, state.LastAppliedSeq);
    }

    [Fact]
    public void FirstCommittedOutcomeWins()
    {
        var state = new StoryState();
        Assert.Equal(StoryApplyResult.Applied, state.Accept(Number(StoryEffectKind.FirstWins, Stage, 1, 1)));
        Assert.Equal(StoryApplyResult.Merged, state.Accept(Number(StoryEffectKind.FirstWins, Stage, 2, 2)));

        Assert.True(state.TryGet(Stage, out var value));
        Assert.Equal(1, value);
    }

    [Fact]
    public void StaleEpochIsDropped()
    {
        var state = new StoryState(epoch: 5);
        state.Accept(Flag(Vision, true, 1, epoch: 5));

        Assert.Equal(StoryApplyResult.StaleEpoch, state.Accept(Flag(Vision, false, 2, epoch: 4)));
        Assert.Equal(1, state.StaleEpochCount);
        Assert.True(state.TryGet(Vision, out var value));
        Assert.Equal(1, value);
    }

    [Fact]
    public void NewerEpochResetsValuesAndSequence()
    {
        var state = new StoryState(epoch: 1);
        state.Accept(Flag(Vision, true, 1, epoch: 1));
        state.Accept(Flag(Vision, true, 2, epoch: 1));

        Assert.Equal(StoryApplyResult.Applied, state.Accept(Flag(Vision, false, 1, epoch: 2)));

        Assert.Equal(2u, state.Epoch);
        Assert.Equal(1u, state.LastAppliedSeq);
        Assert.True(state.TryGet(Vision, out var value));
        Assert.Equal(0, value);
    }

    [Fact]
    public void RebaseClearsValuesAndPendingWork()
    {
        var state = new StoryState(epoch: 1);
        state.Accept(Flag(Vision, true, 1));
        state.Accept(Flag(Vision, true, 3));

        state.Rebase(2);

        Assert.Equal(2u, state.Epoch);
        Assert.Equal(0u, state.LastAppliedSeq);
        Assert.Equal(0, state.Count);
        Assert.Equal(0, state.PendingCount);
    }

    [Fact]
    public void BufferIsBoundedAndDropsOldest()
    {
        var state = new StoryState(maxPending: 2);

        state.Accept(Number(StoryEffectKind.Stage, Stage, 10, 2));
        state.Accept(Number(StoryEffectKind.Stage, Stage, 11, 3));
        Assert.Equal(2, state.PendingCount);

        var overflow = state.Accept(Number(StoryEffectKind.Stage, Stage, 12, 4));
        Assert.Equal(StoryApplyResult.Buffered, overflow);
        Assert.Equal(2, state.PendingCount);
        Assert.Equal(1, state.RejectedCount);

        // Sequence 2 was dropped, so the rest can never drain; the state must stay empty and honest.
        state.Accept(Number(StoryEffectKind.Stage, Stage, 1, 1));
        Assert.True(state.TryGet(Stage, out var value));
        Assert.Equal(1, value);
        Assert.Equal(1u, state.LastAppliedSeq);
    }

    [Fact]
    public void ResumeFastForwardsSequenceAndClearsValues()
    {
        var state = new StoryState(epoch: 2);
        state.Accept(Flag(Vision, true, 4, epoch: 2));

        state.Resume(2, 9);

        Assert.Equal(9u, state.LastAppliedSeq);
        Assert.Equal(0, state.Count);
        Assert.False(state.TryGet(Vision, out _));
        Assert.Equal(StoryApplyResult.Applied, state.Accept(Flag(Vision, true, 10, epoch: 2)));
    }

    [Fact]
    public void LastWinsUpdatesWheneverValueDiffersAndMergesSameValue()
    {
        var state = new StoryState();

        Assert.Equal(StoryApplyResult.Applied, state.Accept(Number(StoryEffectKind.LastWins, Stage, 10, 1)));
        Assert.Equal(StoryApplyResult.Merged, state.Accept(Number(StoryEffectKind.LastWins, Stage, 10, 2)));
        Assert.Equal(StoryApplyResult.Applied, state.Accept(Number(StoryEffectKind.LastWins, Stage, 4, 3)));
        Assert.Equal(StoryApplyResult.Applied, state.Accept(Number(StoryEffectKind.LastWins, Stage, 25, 4)));

        Assert.True(state.TryGet(Stage, out var value));
        Assert.Equal(25, value);
        Assert.Equal(4u, state.LastAppliedSeq);
        Assert.Equal(3, state.AppliedCount);
        Assert.Equal(1, state.MergedCount);
    }

    [Fact]
    public void SnapshotListsCurrentValues()
    {
        var state = new StoryState();
        state.Accept(Flag(Vision, true, 1));
        state.Accept(Number(StoryEffectKind.Stage, Stage, 3, 2));

        var snapshot = state.Snapshot();

        Assert.Equal(2, snapshot.Length);
        var byKey = new Dictionary<ulong, int>(snapshot);
        Assert.Equal(1, byKey[Vision]);
        Assert.Equal(3, byKey[Stage]);
    }
}

public class StoryEffectBatchCodecTests
{
    private static readonly ulong Vision = StoryState.KeyOf("ability.vision");
    private static readonly ulong Quest = StoryState.KeyOf("quest.main.step1");
    private static readonly ulong Latest = StoryState.KeyOf("objective.hint");

    [Fact]
    public void RoundTripsSingleAndMaxBatch()
    {
        var single = new[] { new StoryEffect(StoryEffectKind.LastWins, Latest, -7, 1, 2) };
        var singleBytes = StoryEffectBatchCodec.EncodeBatch(single);
        Assert.Equal(1 + StoryEffectCodec.EncodedSize, singleBytes.Length);
        Assert.True(StoryEffectBatchCodec.TryDecodeBatch(singleBytes, out var singleDecoded));
        Assert.Single(singleDecoded);
        Assert.Equal(StoryEffectKind.LastWins, singleDecoded[0].Kind);
        Assert.Equal(-7, singleDecoded[0].Value);

        var max = new StoryEffect[StoryEffectBatchCodec.MaxBatchSize];
        for (var i = 0; i < max.Length; i++)
        {
            var kind = (StoryEffectKind)(1 + (i % 4));
            max[i] = new StoryEffect(kind, i % 2 == 0 ? Vision : Quest, i * 3, (uint)(i + 1), 5);
        }

        var maxBytes = StoryEffectBatchCodec.EncodeBatch(max);
        Assert.Equal(1 + max.Length * StoryEffectCodec.EncodedSize, maxBytes.Length);
        Assert.True(StoryEffectBatchCodec.TryDecodeBatch(maxBytes, out var maxDecoded));
        Assert.Equal(max.Length, maxDecoded.Length);
        for (var i = 0; i < max.Length; i++)
        {
            Assert.Equal(max[i].Kind, maxDecoded[i].Kind);
            Assert.Equal(max[i].Key, maxDecoded[i].Key);
            Assert.Equal(max[i].Value, maxDecoded[i].Value);
            Assert.Equal(max[i].Seq, maxDecoded[i].Seq);
            Assert.Equal(max[i].Epoch, maxDecoded[i].Epoch);
        }
    }

    [Fact]
    public void EncodeRejectsNullEmptyAndOversized()
    {
        Assert.Throws<ArgumentNullException>(() => StoryEffectBatchCodec.EncodeBatch((StoryEffect[])null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => StoryEffectBatchCodec.EncodeBatch(Array.Empty<StoryEffect>()));

        var tooMany = new StoryEffect[StoryEffectBatchCodec.MaxBatchSize + 1];
        for (var i = 0; i < tooMany.Length; i++)
            tooMany[i] = new StoryEffect(StoryEffectKind.Flag, Vision, 1, (uint)(i + 1), 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => StoryEffectBatchCodec.EncodeBatch(tooMany));
    }

    [Fact]
    public void TryDecodeRejectsEmptyZeroOversizedTruncatedAndTrailingInputs()
    {
        Assert.False(StoryEffectBatchCodec.TryDecodeBatch(ReadOnlySpan<byte>.Empty, out _));
        Assert.False(StoryEffectBatchCodec.TryDecodeBatch(new byte[] { 0 }, out _));
        Assert.False(StoryEffectBatchCodec.TryDecodeBatch(new byte[] { 1 }, out _));

        var validOne = StoryEffectBatchCodec.EncodeBatch(new[] { new StoryEffect(StoryEffectKind.Flag, Vision, 1, 1, 1) });

        // Count=0 with 1 record payload
        var countZero = (byte[])validOne.Clone();
        countZero[0] = 0;
        Assert.False(StoryEffectBatchCodec.TryDecodeBatch(countZero, out _));

        // Count > MaxBatchSize even with matching payload length
        var oversized = new byte[1 + (StoryEffectBatchCodec.MaxBatchSize + 1) * StoryEffectCodec.EncodedSize];
        oversized[0] = (byte)(StoryEffectBatchCodec.MaxBatchSize + 1);
        for (var i = 0; i <= StoryEffectBatchCodec.MaxBatchSize; i++)
        {
            var rec = StoryEffectCodec.Encode(new StoryEffect(StoryEffectKind.Stage, Quest, i, (uint)(i + 1), 1));
            Buffer.BlockCopy(rec, 0, oversized, 1 + i * StoryEffectCodec.EncodedSize, StoryEffectCodec.EncodedSize);
        }
        Assert.False(StoryEffectBatchCodec.TryDecodeBatch(oversized, out _));

        // Truncated
        Assert.False(StoryEffectBatchCodec.TryDecodeBatch(validOne.AsSpan(0, validOne.Length - 1), out _));

        // Trailing byte
        var withTrailing = new byte[validOne.Length + 1];
        Buffer.BlockCopy(validOne, 0, withTrailing, 0, validOne.Length);
        Assert.False(StoryEffectBatchCodec.TryDecodeBatch(withTrailing, out _));
    }

    [Fact]
    public void TryDecodeRejectsBatchWithCorruptedRecord()
    {
        var batch = StoryEffectBatchCodec.EncodeBatch(new[]
        {
            new StoryEffect(StoryEffectKind.Flag, Vision, 1, 1, 1),
            new StoryEffect(StoryEffectKind.Stage, Quest, 2, 2, 1),
            new StoryEffect(StoryEffectKind.LastWins, Latest, 99, 3, 1),
        });

        batch[1 + StoryEffectCodec.EncodedSize + 12] ^= 0x80;
        Assert.False(StoryEffectBatchCodec.TryDecodeBatch(batch, out var decoded));
        Assert.Empty(decoded);
    }
}

public class StoryWireTests
{
    [Theory]
    [InlineData(1u, true)]
    [InlineData(1u, false)]
    [InlineData(65535u, true)]
    [InlineData(300u, false)]
    public void PackFlagRoundTrips(uint seq, bool value)
    {
        var packed = StoryWire.PackFlag(seq, value);

        Assert.True(StoryWire.TryUnpackFlag(packed, out var decodedSeq, out var decodedValue));
        Assert.Equal(seq, decodedSeq);
        Assert.Equal(value, decodedValue);
    }

    [Fact]
    public void RejectsSeqZero()
    {
        Assert.False(StoryWire.TryUnpackFlag(StoryWire.PackFlag(0, true), out _, out _));
        Assert.False(StoryWire.TryUnpackFlag(0, out _, out _));
    }
}
