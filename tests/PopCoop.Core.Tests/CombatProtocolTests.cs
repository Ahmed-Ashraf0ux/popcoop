using System;
using System.Net.Sockets;
using System.Threading;
using PopCoop.Net;
using Xunit;

namespace PopCoop.Core.Tests;

public class CombatProtocolTests
{
    private static int FreePort()
    {
        using var probe = new UdpClient(0);
        return ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    private static NetPeer Host(string fingerprint, Action<PlayerState> onRemote, out int port)
    {
        port = FreePort();
        return NetPeer.Host(port, fingerprint, onRemote);
    }

    [Fact]
    public void Combat_frame_round_trips_multiple_events()
    {
        CombatEvent[]? seen = null;
        using var received = new ManualResetEventSlim(false);
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        client.CombatReceived += events =>
        {
            seen = events;
            received.Set();
        };
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        host.SendCombatFrame(new[]
        {
            new CombatEvent(0x1122334455667788UL, 0x99UL, 12.5f, 6.25f, -3.5f, 12.5f, 0.75f, true, 3, 100),
            new CombatEvent(0x2233UL, 0UL, 0f, 0f, 0f, 0f, 1f, true, 3, 101),
            new CombatEvent(0x1122334455667788UL, 0x99UL, -8f, 1f, 2f, 99f, 0f, false, 3, 102)
        });

        Assert.True(received.Wait(3000), "combat frame never arrived");
        var got = seen!;
        Assert.Equal(3, got.Length);

        Assert.Equal(0x1122334455667788UL, got[0].Key);
        Assert.Equal(0x99UL, got[0].AttackerKey);
        Assert.Equal(12.5f, got[0].X);
        Assert.Equal(6.25f, got[0].Y);
        Assert.Equal(-3.5f, got[0].Z);
        Assert.Equal(12.5f, got[0].Damage);
        Assert.Equal(0.75f, got[0].HpRatio);
        Assert.True(got[0].Alive);
        Assert.Equal(3u, got[0].Epoch);
        Assert.Equal(100u, got[0].Seq);

        Assert.Equal(0x2233UL, got[1].Key);
        Assert.Equal(0f, got[1].Z);
        Assert.Equal(101u, got[1].Seq);
        Assert.True(got[1].Alive);

        Assert.Equal(-8f, got[2].X);
        Assert.Equal(2f, got[2].Z);
        Assert.Equal(0.0f, got[2].HpRatio);
        Assert.False(got[2].Alive);
        Assert.Equal(102u, got[2].Seq);
    }

    [Fact]
    public void Single_combat_event_round_trips()
    {
        CombatEvent? seen = null;
        using var received = new ManualResetEventSlim(false);
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        client.CombatReceived += events =>
        {
            seen = events[0];
            received.Set();
        };
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        host.SendCombatEvent(new CombatEvent(7, 8, 1f, 2f, 3f, 1.5f, 0.5f, true, 1, 42));

        Assert.True(received.Wait(3000), "combat event never arrived");
        var evt = seen!.Value;
        Assert.Equal(7UL, evt.Key);
        Assert.Equal(8UL, evt.AttackerKey);
        Assert.Equal(1f, evt.X);
        Assert.Equal(2f, evt.Y);
        Assert.Equal(3f, evt.Z);
        Assert.Equal(1.5f, evt.Damage);
        Assert.Equal(0.5f, evt.HpRatio);
        Assert.True(evt.Alive);
        Assert.Equal(1u, evt.Epoch);
        Assert.Equal(42u, evt.Seq);
    }

    [Fact]
    public void Negative_and_NaN_damage_round_trip_unchanged()
    {
        CombatEvent[]? seen = null;
        using var received = new ManualResetEventSlim(false);
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        client.CombatReceived += events =>
        {
            seen = events;
            received.Set();
        };
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        // The wire is raw: validation belongs to the authority, not the codec.
        host.SendCombatFrame(new[]
        {
            new CombatEvent(1, 2, 0f, 0f, 0f, -4.5f, 0.5f, true, 1, 1),
            new CombatEvent(3, 4, 0f, 0f, 0f, float.NaN, 0.5f, true, 1, 2)
        });

        Assert.True(received.Wait(3000), "combat frame never arrived");
        Assert.Equal(-4.5f, seen![0].Damage);
        Assert.True(float.IsNaN(seen![1].Damage));
    }

    [Fact]
    public void Wire_layout_is_stable()
    {
        CombatEvent? seen = null;
        using var received = new ManualResetEventSlim(false);
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        host.CombatReceived += events =>
        {
            seen = events[0];
            received.Set();
        };
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        // Little-endian, hand-built packet: type 8 at 0, count at 1, 45-byte event at 2.
        var packet = new byte[47];
        packet[0] = 8;
        packet[1] = 1;
        BitConverter.GetBytes(0x0102030405060708UL).CopyTo(packet, 2);
        BitConverter.GetBytes(0x1112131415161718UL).CopyTo(packet, 10);
        BitConverter.GetBytes(-1.5f).CopyTo(packet, 18);
        BitConverter.GetBytes(2.5f).CopyTo(packet, 22);
        BitConverter.GetBytes(3.5f).CopyTo(packet, 26);
        BitConverter.GetBytes(6.5f).CopyTo(packet, 30);
        BitConverter.GetBytes(0.375f).CopyTo(packet, 34);
        packet[38] = 1;
        BitConverter.GetBytes(77u).CopyTo(packet, 39);
        BitConverter.GetBytes(1234u).CopyTo(packet, 43);
        using (var udp = new UdpClient())
            udp.Send(packet, packet.Length, "127.0.0.1", port);

        Assert.True(received.Wait(3000), "hand-built combat packet never arrived");
        var evt = seen!.Value;
        Assert.Equal(0x0102030405060708UL, evt.Key);
        Assert.Equal(0x1112131415161718UL, evt.AttackerKey);
        Assert.Equal(-1.5f, evt.X);
        Assert.Equal(2.5f, evt.Y);
        Assert.Equal(3.5f, evt.Z);
        Assert.Equal(6.5f, evt.Damage);
        Assert.Equal(0.375f, evt.HpRatio);
        Assert.True(evt.Alive);
        Assert.Equal(77u, evt.Epoch);
        Assert.Equal(1234u, evt.Seq);
    }

    [Fact]
    public void Truncated_combat_packet_is_ignored()
    {
        CombatEvent? seen = null;
        using var received = new ManualResetEventSlim(false);
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        host.CombatReceived += events =>
        {
            seen = events[0];
            received.Set();
        };
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        // Type 8, count 2, but only 10 bytes of event body: must be ignored, never throw.
        using (var udp = new UdpClient())
            udp.Send(new byte[] { 8, 2, 1, 2, 3, 4, 5, 6, 7, 8 }, 10, "127.0.0.1", port);

        // One byte short of a 45-byte event (type + count + 44): also ignored.
        using (var udp = new UdpClient())
        {
            var shortEvent = new byte[46];
            shortEvent[0] = 8;
            shortEvent[1] = 1;
            udp.Send(shortEvent, shortEvent.Length, "127.0.0.1", port);
        }

        client.SendCombatEvent(new CombatEvent(11, 12, 4f, 5f, 6f, 2f, 0.5f, true, 1, 1));

        Assert.True(received.Wait(3000), "valid combat event did not arrive after a truncated one");
        Assert.Equal(11UL, seen!.Value.Key);
        Assert.True(host.Connected);
    }

    [Fact]
    public void Garbage_combat_bytes_do_not_break_the_peer()
    {
        CombatEvent? seen = null;
        using var received = new ManualResetEventSlim(false);
        using var host = Host("v1-abc", _ => { }, out var port);
        using var client = NetPeer.Join("127.0.0.1", port, "v1-abc", _ => { });
        host.CombatReceived += events =>
        {
            seen = events[0];
            received.Set();
        };
        Assert.True(SpinWait.SpinUntil(() => host.Connected && client.Connected, 3000));

        using (var udp = new UdpClient())
        {
            udp.Send(new byte[] { 8, 255, 0, 0, 0 }, 5, "127.0.0.1", port);
            udp.Send(new byte[] { 8, 0 }, 2, "127.0.0.1", port);
        }

        client.SendCombatEvent(new CombatEvent(21, 22, 1f, 1f, 1f, 3f, 0.25f, false, 2, 9));

        Assert.True(received.Wait(3000), "valid combat event did not arrive after garbage combat bytes");
        Assert.Equal(21UL, seen!.Value.Key);
        Assert.False(seen!.Value.Alive);
        Assert.True(host.Connected);
    }
}
