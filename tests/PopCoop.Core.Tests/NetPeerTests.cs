using System;
using System.Threading;
using PopCoop.Net;
using Xunit;

namespace PopCoop.Core.Tests;

public class NetPeerTests
{
    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.UdpClient(0);
        return ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    private static NetPeer Host(string fingerprint, Action<PlayerState> onRemote, out int port)
    {
        port = FreePort();
        return NetPeer.Host(port, fingerprint, onRemote);
    }

    [Fact]
    public void Handshake_accepts_matching_fingerprint()
    {
        var received = new ManualResetEventSlim(false);
        using var host = Host("v1-abc", _ => received.Set(), out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });

        Assert.True(SpinWait.SpinUntil(() => host.Connected, 3000), "host never accepted the peer");
        Assert.True(SpinWait.SpinUntil(() => client.Connected, 3000), "client never saw the ack");
    }

    [Fact]
    public void Handshake_rejects_mismatched_fingerprint()
    {
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-DIFFERENT", _ => { });

        Assert.True(SpinWait.SpinUntil(() => client.Rejected, 3000), "client was not told about the mismatch");
        Assert.False(host.Connected, "host accepted a mismatched peer");
    }

    [Fact]
    public void Snapshot_from_client_reaches_host()
    {
        PlayerState seen = default;
        using var host = Host("v1-abc", s => seen = s, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        client.Send(new PlayerState(1, 12.5f, 3.25f, -7f, 90f, 0.75f));

        Assert.True(SpinWait.SpinUntil(() => seen.Seq == 1, 3000), "snapshot never arrived");
        Assert.Equal(12.5f, seen.X);
        Assert.Equal(3.25f, seen.Y);
        Assert.Equal(-7f, seen.Z);
        Assert.Equal(90f, seen.Yaw);
        Assert.Equal(0.75f, seen.MoveX);
    }

    [Fact]
    public void Snapshot_carries_animation()
    {
        PlayerState seen = default;
        using var host = Host("v1-abc", s => seen = s, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        client.Send(new PlayerState(2, 1f, 2f, 3f, 0f, 0f, 65)); // AttackCombo01

        Assert.True(SpinWait.SpinUntil(() => seen.Seq == 2, 3000), "snapshot never arrived");
        Assert.Equal((byte)65, seen.Anim);
    }

    [Fact]
    public void Snapshot_from_host_reaches_client()
    {
        PlayerState seen = default;
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", s => seen = s);
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        host.Send(new PlayerState(7, 1f, 2f, 3f, 45f, -1f));

        Assert.True(SpinWait.SpinUntil(() => seen.Seq == 7, 3000), "host snapshot never arrived");
        Assert.Equal(45f, seen.Yaw);
        Assert.Equal(-1f, seen.MoveX);
    }

    [Fact]
    public void Snapshot_without_movex_still_parses_as_idle()
    {
        PlayerState seen = default;
        using var host = Host("v1-abc", s => seen = s, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        // 21-byte snapshot from an older build: no locomotion input byte block.
        var packet = new byte[21];
        packet[0] = 4;
        BitConverter.GetBytes(9u).CopyTo(packet, 1);
        BitConverter.GetBytes(1.5f).CopyTo(packet, 5);
        BitConverter.GetBytes(2f).CopyTo(packet, 9);
        BitConverter.GetBytes(3f).CopyTo(packet, 13);
        BitConverter.GetBytes(10f).CopyTo(packet, 17);
        using (var udp = new System.Net.Sockets.UdpClient())
            udp.Send(packet, packet.Length, "127.0.0.1", port);

        Assert.True(SpinWait.SpinUntil(() => seen.Seq == 9, 3000), "legacy snapshot never arrived");
        Assert.Equal(0f, seen.MoveX);
    }
    [Fact]
    public void Interaction_reaches_host_with_key_action_and_value()
    {
        InteractionState seen = default;
        using var host = Host("v1-abc", _ => { }, out var port);
        host.InteractionReceived += s => seen = s;
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        client.SendInteraction(0x1122334455667788UL, 2, 42);

        Assert.True(SpinWait.SpinUntil(() => seen.Key == 0x1122334455667788UL, 3000), "interaction never arrived");
        Assert.Equal((byte)2, seen.Action);
        Assert.Equal(42, seen.Value);
    }

    [Fact]
    public void Interaction_from_host_reaches_client()
    {
        InteractionState seen = default;
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        client.InteractionReceived += s => seen = s;
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        host.SendInteraction(7, 1, -5);

        Assert.True(SpinWait.SpinUntil(() => seen.Key == 7, 3000), "host interaction never arrived");
        Assert.Equal((byte)1, seen.Action);
        Assert.Equal(-5, seen.Value);
    }

    [Fact]
    public void Truncated_interaction_packet_is_ignored()
    {
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        using (var udp = new System.Net.Sockets.UdpClient())
            udp.Send(new byte[] { 6, 1, 2, 3 }, 4, "127.0.0.1", port);

        Thread.Sleep(200);
        Assert.True(host.Connected, "host dropped the connection because of a truncated interaction packet");
    }

    [Fact]
    public void Garbage_packet_does_not_break_the_peer()
    {
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        using (var udp = new System.Net.Sockets.UdpClient())
            udp.Send(new byte[] { 0xFF, 0x00, 0x13 }, 3, "127.0.0.1", port);

        Thread.Sleep(200);
        Assert.True(host.Connected, "host dropped the connection because of a garbage packet");
    }

    [Fact]
    public void Story_batch_and_reset_reach_client()
    {
        StoryEffect[]? receivedBatch = null;
        uint receivedReset = 0;
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        client.StoryReceived += batch => receivedBatch = batch;
        client.StoryResetReceived += seq => receivedReset = seq;
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        var effects = new[]
        {
            new StoryEffect(StoryEffectKind.Flag, StoryState.KeyOf("ability.vision"), 1, 1, 1000),
            new StoryEffect(StoryEffectKind.Stage, StoryState.KeyOf("quest.main.step1"), 2, 2, 1000),
            new StoryEffect(StoryEffectKind.LastWins, StoryState.KeyOf("objective.active"), 99, 3, 1000)
        };
        host.SendStoryEffects(effects);
        host.SendStoryReset(42u);

        Assert.True(SpinWait.SpinUntil(() => receivedBatch != null && receivedReset == 42u, 3000), "story batch or reset never arrived");
        Assert.Equal(3, receivedBatch!.Length);
        Assert.Equal(effects[0], receivedBatch[0]);
        Assert.Equal(effects[1], receivedBatch[1]);
        Assert.Equal(effects[2], receivedBatch[2]);
    }

    [Fact]
    public void Save_meta_reaches_peer_and_ignores_corrupt_packet()
    {
        byte[]? receivedMeta = null;
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        client.SaveMetaReceived += payload => receivedMeta = payload;
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        using (var udp = new System.Net.Sockets.UdpClient())
            udp.Send(new byte[] { 11, 0x01, 0x02, 0x03 }, 4, "127.0.0.1", port);

        var snap = new SaveSnapshot(
            "data001Slot.bin",
            1024,
            638000000000000000L,
            "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210",
            5,
            638000000000000000L,
            SnapshotRole.Host);
        var encoded = SaveMetaCodec.Encode(snap, "v1-abc");
        host.SendSaveMeta(encoded);

        Assert.True(SpinWait.SpinUntil(() => receivedMeta != null, 3000), "save meta never arrived");
        Assert.True(SaveMetaCodec.TryDecode(receivedMeta, out var decoded, out var fp));
        Assert.Equal(snap.Sha256, decoded.Sha256);
        Assert.Equal(5, decoded.ProgressionEpoch);
        Assert.Equal("v1-abc", fp);
    }
}

