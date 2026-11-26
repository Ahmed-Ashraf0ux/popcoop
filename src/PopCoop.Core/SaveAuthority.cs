using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PopCoop.Core;

/// <summary>Which side of a session produced a save snapshot.</summary>
public enum SnapshotRole
{
    Peer = 0,
    Host = 1,
}

/// <summary>Result of comparing two snapshots of the same save slot.</summary>
public enum SaveComparison
{
    /// <summary>A snapshot is missing, or the two snapshots describe different slots.</summary>
    Unknown = 0,
    InSync,
    LocalAhead,
    RemoteAhead,
    Diverged,
}

/// <summary>What a peer should do with an incoming snapshot.</summary>
public enum SnapshotVerdict
{
    /// <summary>No usable input; the caller must capture a baseline or ask the user.</summary>
    Unknown = 0,
    Accept,
    Reject,
    /// <summary>Same epoch, different bytes: never pick a side automatically.</summary>
    Diverged,
}

/// <summary>
/// Metadata for one capture of a save slot. Pure data: the caller supplies the clock values
/// and the hash, so the decision functions stay deterministic.
/// </summary>
public readonly struct SaveSnapshot
{
    public SaveSnapshot(
        string slotId,
        long size,
        long modifiedUtcTicks,
        string sha256,
        long progressionEpoch,
        long capturedUtcTicks,
        SnapshotRole role)
    {
        if (string.IsNullOrWhiteSpace(slotId))
            throw new ArgumentException("slot id is required", nameof(slotId));
        if (size < 0)
            throw new ArgumentOutOfRangeException(nameof(size));
        if (modifiedUtcTicks < 0)
            throw new ArgumentOutOfRangeException(nameof(modifiedUtcTicks));
        if (progressionEpoch < 0)
            throw new ArgumentOutOfRangeException(nameof(progressionEpoch));
        if (capturedUtcTicks < 0)
            throw new ArgumentOutOfRangeException(nameof(capturedUtcTicks));

        SlotId = slotId;
        Size = size;
        ModifiedUtcTicks = modifiedUtcTicks;
        Sha256 = SaveAuthority.NormaliseSha256(sha256);
        ProgressionEpoch = progressionEpoch;
        CapturedUtcTicks = capturedUtcTicks;
        Role = role;
    }

    /// <summary>Save slot file name, for example <c>data001Slot.bin</c>.</summary>
    public string SlotId { get; }

    /// <summary>Slot file length in bytes.</summary>
    public long Size { get; }

    /// <summary>File modification time as UTC ticks.</summary>
    public long ModifiedUtcTicks { get; }

    /// <summary>Lowercase SHA-256 of the whole slot file, 64 hex characters.</summary>
    public string Sha256 { get; }

    /// <summary>Monotonic progression epoch described in docs/save-authority.md.</summary>
    public long ProgressionEpoch { get; }

    /// <summary>When this snapshot was taken, as UTC ticks. Supplied by the caller.</summary>
    public long CapturedUtcTicks { get; }

    public SnapshotRole Role { get; }

    public bool IsHost => Role == SnapshotRole.Host;
}

/// <summary>
/// Pure decisions for shared save/progression authority. No file I/O, no clock reads, and no
/// knowledge of the game: callers hash the slot and pass snapshots in. The rules match
/// docs/save-authority.md.
/// </summary>
public static class SaveAuthority
{
    /// <summary>
    /// SHA-256 over the raw slot file bytes, lowercase hex. The header is hashed too; there is
    /// no parsing, trimming or normalisation.
    /// </summary>
    public static string ComputeSha256(byte[] bytes)
    {
        if (bytes is null) throw new ArgumentNullException(nameof(bytes));
        using var sha = SHA256.Create();
        return ToHex(sha.ComputeHash(bytes));
    }

    /// <summary>Streaming variant for large slots (the current slot is about 3.3 MB).</summary>
    public static string ComputeSha256(Stream stream)
    {
        if (stream is null) throw new ArgumentNullException(nameof(stream));
        using var sha = SHA256.Create();
        return ToHex(sha.ComputeHash(stream));
    }

    /// <summary>
    /// Compares two snapshots of the same slot. Identical bytes are always <see cref="SaveComparison.InSync"/>;
    /// otherwise the higher epoch is ahead, and equal epochs with different bytes are
    /// <see cref="SaveComparison.Diverged"/>.
    /// </summary>
    public static SaveComparison Compare(SaveSnapshot? local, SaveSnapshot? remote)
    {
        if (local is null || remote is null) return SaveComparison.Unknown;

        var mine = local.Value;
        var theirs = remote.Value;
        if (!string.Equals(mine.SlotId, theirs.SlotId, StringComparison.Ordinal))
            return SaveComparison.Unknown;

        if (string.Equals(mine.Sha256, theirs.Sha256, StringComparison.Ordinal))
            return SaveComparison.InSync;

        if (mine.ProgressionEpoch > theirs.ProgressionEpoch) return SaveComparison.LocalAhead;
        if (mine.ProgressionEpoch < theirs.ProgressionEpoch) return SaveComparison.RemoteAhead;
        return SaveComparison.Diverged;
    }

    /// <summary>
    /// Decides whether <paramref name="incoming"/> may replace <paramref name="current"/>.
    /// Identical bytes always win (idempotent re-apply). A lower epoch never overwrites a higher
    /// one. Only a host snapshot may win by a higher epoch; a peer that claims a higher epoch is
    /// rejected. Equal epochs with different bytes diverge and require the user.
    /// </summary>
    public static SnapshotVerdict Decide(SaveSnapshot? current, SaveSnapshot? incoming)
    {
        if (incoming is null) return SnapshotVerdict.Unknown;

        var next = incoming.Value;
        if (current is null) return SnapshotVerdict.Accept;

        var mine = current.Value;
        if (!string.Equals(mine.SlotId, next.SlotId, StringComparison.Ordinal))
            return SnapshotVerdict.Reject;

        if (string.Equals(mine.Sha256, next.Sha256, StringComparison.Ordinal))
            return SnapshotVerdict.Accept;

        if (next.ProgressionEpoch < mine.ProgressionEpoch) return SnapshotVerdict.Reject;
        if (next.ProgressionEpoch > mine.ProgressionEpoch)
            return next.IsHost ? SnapshotVerdict.Accept : SnapshotVerdict.Reject;

        return SnapshotVerdict.Diverged;
    }

    /// <summary>Lowercases a SHA-256 hex string and rejects anything that is not 64 hex chars.</summary>
    public static string NormaliseSha256(string sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
            throw new ArgumentException("sha256 is required", nameof(sha256));

        var value = sha256.Trim().ToLowerInvariant();
        if (value.Length != 64) throw new ArgumentException("sha256 must be 64 hex characters", nameof(sha256));
        foreach (var c in value)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                throw new ArgumentException("sha256 must contain only hex characters", nameof(sha256));
        }
        return value;
    }

    /// <summary>True when <paramref name="value"/> is exactly 64 hex characters (either case).</summary>
    public static bool IsSha256Hex(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (var c in value)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    private static string ToHex(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}
