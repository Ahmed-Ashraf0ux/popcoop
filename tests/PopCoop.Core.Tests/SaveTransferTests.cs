using System;
using System.IO;
using System.Text;
using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class SaveTransferTests
{
    [Fact]
    public void Request_round_trips_the_content_fingerprint()
    {
        var request = SaveTransferProtocol.BuildRequest("v1-ca349433644ad8c5");
        Assert.Equal(SaveTransferProtocol.RequestSize, request.Length);
        Assert.True(SaveTransferProtocol.TryParseRequest(request, out var fingerprint));
        Assert.Equal("v1-ca349433644ad8c5", fingerprint);
    }

    [Fact]
    public void Request_pads_and_truncates_to_the_fingerprint_field()
    {
        var request = SaveTransferProtocol.BuildRequest("short");
        Assert.True(SaveTransferProtocol.TryParseRequest(request, out var fingerprint));
        Assert.Equal("short", fingerprint);

        var longRequest = SaveTransferProtocol.BuildRequest("0123456789abcdef-0123456789");
        Assert.True(SaveTransferProtocol.TryParseRequest(longRequest, out var longFingerprint));
        Assert.Equal("0123456789abcdef-0123456", longFingerprint);
    }

    [Fact]
    public void Request_rejects_a_bad_magic_or_version()
    {
        var request = SaveTransferProtocol.BuildRequest("v1-ca349433644ad8c5");
        request[0] = (byte)'X';
        Assert.False(SaveTransferProtocol.TryParseRequest(request, out _));

        var wrongVersion = SaveTransferProtocol.BuildRequest("v1-ca349433644ad8c5");
        wrongVersion[4] = 9;
        Assert.False(SaveTransferProtocol.TryParseRequest(wrongVersion, out _));
    }

    [Fact]
    public void Header_round_trips_length_and_hash()
    {
        var hash = SaveTransferProtocol.Sha256(Encoding.UTF8.GetBytes("prince of persia"));
        var header = SaveTransferProtocol.BuildHeader(3317100, hash);

        Assert.Equal(SaveTransferProtocol.HeaderSize, header.Length);
        Assert.True(SaveTransferProtocol.TryParseHeader(header, out var length, out var parsed));
        Assert.Equal(3317100, length);
        Assert.Equal(hash, parsed);
    }

    [Fact]
    public void Header_rejects_a_bad_magic_version_or_negative_length()
    {
        var hash = new byte[32];
        var header = SaveTransferProtocol.BuildHeader(10, hash);
        header[3] = (byte)'Z';
        Assert.False(SaveTransferProtocol.TryParseHeader(header, out _, out _));

        var wrongVersion = SaveTransferProtocol.BuildHeader(10, hash);
        wrongVersion[4] = 7;
        Assert.False(SaveTransferProtocol.TryParseHeader(wrongVersion, out _, out _));

        var negative = SaveTransferProtocol.BuildHeader(10, hash);
        BitConverter.GetBytes(-1L).CopyTo(negative, 5);
        Assert.False(SaveTransferProtocol.TryParseHeader(negative, out _, out _));
    }

    [Fact]
    public void Deny_round_trips_reason()
    {
        var deny = SaveTransferProtocol.BuildDeny("content fingerprint mismatch");
        Assert.True(SaveTransferProtocol.TryParseDeny(deny, out var reason));
        Assert.Equal("content fingerprint mismatch", reason);
    }

    [Fact]
    public void Sha256_matches_the_known_empty_and_abc_vectors()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                     SaveTransferProtocol.ToHex(SaveTransferProtocol.Sha256(Array.Empty<byte>())));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                     SaveTransferProtocol.ToHex(SaveTransferProtocol.Sha256(Encoding.UTF8.GetBytes("abc"))));
    }

    [Fact]
    public void TryReadExactly_fails_on_a_short_stream()
    {
        using var stream = new MemoryStream(new byte[] { 1, 2, 3 });
        var buffer = new byte[5];
        Assert.True(SaveTransferProtocol.TryReadExactly(stream, buffer, 0, 3));
        Assert.False(SaveTransferProtocol.TryReadExactly(stream, buffer, 0, 2));
    }

    [Fact]
    public void TryCopyExactly_copies_only_the_requested_length()
    {
        var payload = new byte[SaveTransferProtocol.ChunkSize * 2 + 17];
        new Random(7).NextBytes(payload);
        using var source = new MemoryStream(payload);
        using var destination = new MemoryStream();

        Assert.True(SaveTransferProtocol.TryCopyExactly(source, destination, payload.Length));
        Assert.Equal(payload, destination.ToArray());
        Assert.Equal(payload.Length, source.Position);
    }

    [Fact]
    public void TryCopyExactly_fails_when_the_source_is_short()
    {
        using var source = new MemoryStream(new byte[10]);
        using var destination = new MemoryStream();
        Assert.False(SaveTransferProtocol.TryCopyExactly(source, destination, 11));
        // All-or-nothing for a chunk that cannot be filled: nothing partial is written.
        Assert.Equal(0, destination.Length);
    }
}
