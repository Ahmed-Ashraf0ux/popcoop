using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PopCoop.Core;

/// <summary>
/// Wire format for the save-content transfer: a tiny request/response protocol over a TCP
/// side channel. The payload is the raw save slot; the receiver verifies its SHA-256 before it
/// becomes a staged import, and the existing <see cref="SaveImporter"/> applies it at the next
/// plugin load with a timestamped backup.
///
/// Request  (21 bytes): <c>PULL</c> | version (1) | content fingerprint (16 ASCII bytes, zero padded)
/// Response (45 bytes + payload):
///   <c>PCSV</c> | version (1) | length (int64 LE) | sha256 (32 raw bytes) | payload
/// Denial: <c>DENY</c> | version (1) | reason length (int32 LE) | reason (UTF-8)
/// </summary>
public static class SaveTransferProtocol
{
    public const byte Version = 1;
    public const int ChunkSize = 64 * 1024;
    public const int FingerprintLength = 24;
    public const int RequestSize = 4 + 1 + FingerprintLength;
    public const int HeaderSize = 4 + 1 + 8 + 32;
    public const int DenyHeaderSize = 4 + 1 + 4;

    private static readonly byte[] PullMagic = { (byte)'P', (byte)'U', (byte)'L', (byte)'L' };
    private static readonly byte[] DataMagic = { (byte)'P', (byte)'C', (byte)'S', (byte)'V' };
    private static readonly byte[] DenyMagic = { (byte)'D', (byte)'E', (byte)'N', (byte)'Y' };

    /// <summary>Builds a pull request carrying the caller's content fingerprint.</summary>
    public static byte[] BuildRequest(string? fingerprint)
    {
        var request = new byte[RequestSize];
        Array.Copy(PullMagic, request, PullMagic.Length);
        request[4] = Version;

        var text = (fingerprint ?? string.Empty).Trim();
        if (text.Length > FingerprintLength) text = text.Substring(0, FingerprintLength);
        var ascii = Encoding.ASCII.GetBytes(text);
        Array.Copy(ascii, 0, request, 5, Math.Min(ascii.Length, FingerprintLength));
        return request;
    }

    /// <summary>Parses and validates a pull request; returns the caller's fingerprint.</summary>
    public static bool TryParseRequest(ReadOnlySpan<byte> request, out string fingerprint)
    {
        fingerprint = string.Empty;
        if (request.Length != RequestSize) return false;
        if (!request.Slice(0, 4).SequenceEqual(PullMagic)) return false;
        if (request[4] != Version) return false;

        var raw = request.Slice(5, FingerprintLength);
        var end = raw.IndexOf((byte)0);
        if (end < 0) end = raw.Length;
        fingerprint = Encoding.ASCII.GetString(raw.Slice(0, end).ToArray());
        return true;
    }

    /// <summary>Builds the data response header for a payload.</summary>
    public static byte[] BuildHeader(long length, byte[] sha256)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (sha256 is null || sha256.Length != 32) throw new ArgumentException("sha256 must be 32 bytes", nameof(sha256));

        var header = new byte[HeaderSize];
        Array.Copy(DataMagic, header, DataMagic.Length);
        header[4] = Version;
        BitConverter.GetBytes(length).CopyTo(header, 5);
        Array.Copy(sha256, 0, header, 13, 32);
        return header;
    }

    /// <summary>Parses and validates a data response header.</summary>
    public static bool TryParseHeader(ReadOnlySpan<byte> header, out long length, out byte[] sha256)
    {
        length = 0;
        sha256 = Array.Empty<byte>();
        if (header.Length != HeaderSize) return false;
        if (!header.Slice(0, 4).SequenceEqual(DataMagic)) return false;
        if (header[4] != Version) return false;

        length = BitConverter.ToInt64(header.Slice(5, 8).ToArray(), 0);
        if (length < 0) return false;

        sha256 = header.Slice(13, 32).ToArray();
        return true;
    }

    /// <summary>Builds a denial response with a human-readable reason.</summary>
    public static byte[] BuildDeny(string? reason)
    {
        var text = Encoding.UTF8.GetBytes(reason ?? "denied");
        var packet = new byte[DenyHeaderSize + text.Length];
        Array.Copy(DenyMagic, packet, DenyMagic.Length);
        packet[4] = Version;
        BitConverter.GetBytes(text.Length).CopyTo(packet, 5);
        Array.Copy(text, 0, packet, DenyHeaderSize, text.Length);
        return packet;
    }

    /// <summary>Tries to parse a denial response head; used for a clearer client error.</summary>
    public static bool TryParseDeny(ReadOnlySpan<byte> head, out string reason)
    {
        reason = string.Empty;
        if (head.Length < DenyHeaderSize) return false;
        if (!head.Slice(0, 4).SequenceEqual(DenyMagic)) return false;
        if (head[4] != Version) return false;

        var length = BitConverter.ToInt32(head.Slice(5, 4).ToArray(), 0);
        if (length < 0 || length > 4096) return false;
        if (head.Length < DenyHeaderSize + length) return false;

        reason = Encoding.UTF8.GetString(head.Slice(DenyHeaderSize, length).ToArray());
        return true;
    }

    /// <summary>Lowercase hex, the form the save manifest uses.</summary>
    public static string ToHex(byte[] hash)
    {
        var sb = new StringBuilder(hash.Length * 2);
        for (var i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
        return sb.ToString();
    }

    public static byte[] Sha256(byte[] data)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(data);
    }

    /// <summary>Hashes a stream from its current position to the end, then restores nothing
    /// (callers that need the position reset must seek).</summary>
    public static byte[] Sha256(Stream stream)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(stream);
    }

    /// <summary>Reads exactly <paramref name="length"/> bytes or returns false at EOF.</summary>
    public static bool TryReadExactly(Stream stream, byte[] buffer, int offset, int length)
    {
        var read = 0;
        while (read < length)
        {
            var got = stream.Read(buffer, offset + read, length - read);
            if (got <= 0) return false;
            read += got;
        }
        return true;
    }

    /// <summary>Copies exactly <paramref name="length"/> bytes between streams.</summary>
    public static bool TryCopyExactly(Stream source, Stream destination, long length)
    {
        var buffer = new byte[ChunkSize];
        var remaining = length;
        while (remaining > 0)
        {
            var want = (int)Math.Min(buffer.Length, remaining);
            if (!TryReadExactly(source, buffer, 0, want)) return false;
            destination.Write(buffer, 0, want);
            remaining -= want;
        }
        return true;
    }
}
