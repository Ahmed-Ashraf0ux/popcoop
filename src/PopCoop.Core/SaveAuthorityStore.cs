using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PopCoop.Core;

/// <summary>
/// Persisted per-(slot, fingerprint) shared baseline and ordering state stored outside the game's
/// GSE Saves directory (see docs/save-authority.md §5).
/// </summary>
public sealed class SaveBaselineRecord
{
    public SaveBaselineRecord(
        string slotId,
        string contentFingerprint,
        long progressionEpoch,
        string baselineSha256,
        long baselineSize,
        long baselineModifiedUtcTicks,
        long baselineCapturedUtcTicks,
        string? lastHostSha256,
        long lastHostEpoch,
        bool localDirty,
        long updatedUtcTicks)
    {
        if (string.IsNullOrWhiteSpace(slotId))
            throw new ArgumentException("slot id is required", nameof(slotId));
        if (string.IsNullOrWhiteSpace(contentFingerprint))
            throw new ArgumentException("content fingerprint is required", nameof(contentFingerprint));
        if (progressionEpoch < 0)
            throw new ArgumentOutOfRangeException(nameof(progressionEpoch));
        if (baselineSize < 0)
            throw new ArgumentOutOfRangeException(nameof(baselineSize));
        if (baselineModifiedUtcTicks < 0)
            throw new ArgumentOutOfRangeException(nameof(baselineModifiedUtcTicks));
        if (baselineCapturedUtcTicks < 0)
            throw new ArgumentOutOfRangeException(nameof(baselineCapturedUtcTicks));
        if (lastHostEpoch < 0)
            throw new ArgumentOutOfRangeException(nameof(lastHostEpoch));
        if (updatedUtcTicks < 0)
            throw new ArgumentOutOfRangeException(nameof(updatedUtcTicks));

        SlotId = slotId;
        ContentFingerprint = contentFingerprint;
        ProgressionEpoch = progressionEpoch;
        BaselineSha256 = SaveAuthority.NormaliseSha256(baselineSha256);
        BaselineSize = baselineSize;
        BaselineModifiedUtcTicks = baselineModifiedUtcTicks;
        BaselineCapturedUtcTicks = baselineCapturedUtcTicks;
        LastHostSha256 = lastHostSha256 is null ? null : SaveAuthority.NormaliseSha256(lastHostSha256);
        LastHostEpoch = lastHostEpoch;
        LocalDirty = localDirty;
        UpdatedUtcTicks = updatedUtcTicks;
    }

    public string SlotId { get; }
    public string ContentFingerprint { get; }
    public long ProgressionEpoch { get; }
    public string BaselineSha256 { get; }
    public long BaselineSize { get; }
    public long BaselineModifiedUtcTicks { get; }
    public long BaselineCapturedUtcTicks { get; }
    public string? LastHostSha256 { get; }
    public long LastHostEpoch { get; }
    public bool LocalDirty { get; }
    public long UpdatedUtcTicks { get; }

    public SaveSnapshot ToSnapshot(SnapshotRole role, long capturedUtcTicks) => new(
        SlotId,
        BaselineSize,
        BaselineModifiedUtcTicks,
        BaselineSha256,
        ProgressionEpoch,
        capturedUtcTicks,
        role);
}

/// <summary>
/// Sidecar baseline and backup store under <c>%LOCALAPPDATA%\PopCoop\save-authority</c> (or a
/// caller-supplied root). Never writes inside <c>%APPDATA%\GSE Saves</c>, and opens live save
/// slots strictly read-only with <see cref="FileShare.ReadWrite"/>.
/// </summary>
public sealed class SaveAuthorityStore
{
    public const string DefaultSlotId = SaveImporter.SlotFileName;

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    public SaveAuthorityStore(string? rootDirectory = null)
    {
        var resolved = string.IsNullOrWhiteSpace(rootDirectory) ? DefaultRoot() : rootDirectory!;
        var fullRoot = Path.GetFullPath(resolved);

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            var gseRoot = EnsureTrailingSep(Path.GetFullPath(Path.Combine(appData, "GSE Saves")));
            var candidate = EnsureTrailingSep(fullRoot);
            if (candidate.StartsWith(gseRoot, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Save authority store must never reside inside GSE Saves.", nameof(rootDirectory));
        }

        RootDirectory = fullRoot;
    }

    public string RootDirectory { get; }

    public string BackupsDirectory => Path.Combine(RootDirectory, "backups");

    public static string DefaultRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PopCoop",
        "save-authority");

    public string SidecarPath(string slotId, string contentFingerprint)
    {
        ValidateFileToken(slotId, nameof(slotId));
        ValidateFileToken(contentFingerprint, nameof(contentFingerprint));
        return Path.Combine(RootDirectory, $"{slotId}-{contentFingerprint}.json");
    }

    /// <summary>
    /// Reads and validates the sidecar for <paramref name="slotId"/> and
    /// <paramref name="contentFingerprint"/>. Missing or corrupt files degrade cleanly to
    /// <see langword="null"/>.
    /// </summary>
    public SaveBaselineRecord? ReadBaseline(string slotId, string contentFingerprint)
    {
        var path = SidecarPath(slotId, contentFingerprint);
        if (!File.Exists(path)) return null;

        try
        {
            var text = File.ReadAllText(path, Utf8NoBom);
            if (!SaveBaselineJson.TryDeserialize(text, out var record) || record is null)
                return null;

            if (!string.Equals(record.SlotId, slotId, StringComparison.Ordinal) ||
                !string.Equals(record.ContentFingerprint, contentFingerprint, StringComparison.Ordinal))
            {
                return null;
            }

            return record;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the highest stored <see cref="SaveBaselineRecord.ProgressionEpoch"/> across any
    /// fingerprint sidecar for <paramref name="slotId"/>, or 0 if none exist.
    /// </summary>
    public long FindMaxEpochForSlot(string slotId)
    {
        ValidateFileToken(slotId, nameof(slotId));
        if (!Directory.Exists(RootDirectory)) return 0;

        long maxEpoch = 0;
        try
        {
            foreach (var file in Directory.GetFiles(RootDirectory, slotId + "-*.json"))
            {
                try
                {
                    var text = File.ReadAllText(file, Utf8NoBom);
                    if (!SaveBaselineJson.TryDeserialize(text, out var record) || record is null)
                        continue;
                    if (!string.Equals(record.SlotId, slotId, StringComparison.Ordinal))
                        continue;
                    if (record.ProgressionEpoch > maxEpoch)
                        maxEpoch = record.ProgressionEpoch;
                }
                catch (Exception)
                {
                    // Ignore unreadable or corrupt sidecar files.
                }
            }
        }
        catch (Exception)
        {
            return maxEpoch;
        }

        return maxEpoch;
    }

    /// <summary>Atomically writes the sidecar baseline via a temp file and replace/move.</summary>
    public void WriteBaseline(SaveBaselineRecord record)
    {
        if (record is null) throw new ArgumentNullException(nameof(record));
        var targetPath = SidecarPath(record.SlotId, record.ContentFingerprint);
        Directory.CreateDirectory(RootDirectory);

        var tempPath = Path.Combine(
            RootDirectory,
            $"{record.SlotId}-{record.ContentFingerprint}.json.tmp-{Guid.NewGuid():N}");
        try
        {
            var json = SaveBaselineJson.Serialize(record);
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(true);
            }

            MoveReplacing(tempPath, targetPath);
            tempPath = null!;
        }
        finally
        {
            if (tempPath != null) TryDeleteFile(tempPath);
        }
    }

    /// <summary>
    /// Captures a snapshot of <paramref name="liveSlotPath"/> by opening it read-only with
    /// <see cref="FileShare.ReadWrite"/> and verifying size/mtime stability across the hash pass.
    /// Returns <see langword="null"/> if the slot is missing, locked, or unstable.
    /// </summary>
    public SaveSnapshot? CaptureLiveSnapshot(
        string liveSlotPath,
        string slotId,
        long baselineEpoch,
        SnapshotRole role,
        long utcNowTicks)
    {
        ValidateFileToken(slotId, nameof(slotId));
        if (baselineEpoch < 0) throw new ArgumentOutOfRangeException(nameof(baselineEpoch));
        if (utcNowTicks < 0) throw new ArgumentOutOfRangeException(nameof(utcNowTicks));
        if (string.IsNullOrWhiteSpace(liveSlotPath)) return null;

        try
        {
            if (!File.Exists(liveSlotPath)) return null;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var before = new FileInfo(liveSlotPath);
                if (!before.Exists) return null;
                var mtimeBefore = Math.Max(0L, before.LastWriteTimeUtc.Ticks);

                long size;
                string sha256;
                using (var stream = new FileStream(liveSlotPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    size = stream.Length;
                    sha256 = SaveAuthority.ComputeSha256(stream);
                }

                var after = new FileInfo(liveSlotPath);
                var mtimeAfter = Math.Max(0L, after.LastWriteTimeUtc.Ticks);
                if (after.Exists && after.Length == size && mtimeAfter == mtimeBefore)
                    return new SaveSnapshot(slotId, size, mtimeBefore, sha256, baselineEpoch, utcNowTicks, role);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Host-only session/save commit: increments the stored progression epoch for
    /// (<paramref name="slotId"/>, <paramref name="contentFingerprint"/>), hashes the live slot,
    /// clears <see cref="SaveBaselineRecord.LocalDirty"/>, and writes the sidecar atomically.
    /// </summary>
    public SaveBaselineRecord? CommitHostSession(
        string liveSlotPath,
        string slotId,
        string contentFingerprint,
        long utcNowTicks)
    {
        ValidateFileToken(slotId, nameof(slotId));
        ValidateFileToken(contentFingerprint, nameof(contentFingerprint));
        if (utcNowTicks < 0) throw new ArgumentOutOfRangeException(nameof(utcNowTicks));

        var existing = ReadBaseline(slotId, contentFingerprint);
        var nextEpoch = existing != null
            ? existing.ProgressionEpoch + 1
            : FindMaxEpochForSlot(slotId) + 1;

        var snapshot = CaptureLiveSnapshot(liveSlotPath, slotId, nextEpoch, SnapshotRole.Host, utcNowTicks);
        if (snapshot is null) return null;

        var snap = snapshot.Value;
        var record = new SaveBaselineRecord(
            slotId,
            contentFingerprint,
            nextEpoch,
            snap.Sha256,
            snap.Size,
            snap.ModifiedUtcTicks,
            utcNowTicks,
            snap.Sha256,
            nextEpoch,
            localDirty: false,
            utcNowTicks);

        WriteBaseline(record);
        return record;
    }

    /// <summary>
    /// Updates the peer's sidecar state after observing <paramref name="localSnapshot"/> and
    /// optionally <paramref name="remoteHostSnapshot"/>. Peers never increment the progression epoch
    /// on their own; <c>lastHostEpoch</c> only advances when the handshake verdict is
    /// <see cref="SnapshotVerdict.Accept"/>, and <c>localDirty</c> clears only on <c>InSync</c>.
    /// </summary>
    public SaveBaselineRecord RecordPeerObservation(
        SaveSnapshot localSnapshot,
        SaveSnapshot? remoteHostSnapshot,
        string contentFingerprint,
        long utcNowTicks)
    {
        ValidateFileToken(localSnapshot.SlotId, nameof(localSnapshot));
        ValidateFileToken(contentFingerprint, nameof(contentFingerprint));
        if (utcNowTicks < 0) throw new ArgumentOutOfRangeException(nameof(utcNowTicks));

        var existing = ReadBaseline(localSnapshot.SlotId, contentFingerprint);

        var baselineSha = existing?.BaselineSha256 ?? localSnapshot.Sha256;
        var baselineSize = existing?.BaselineSize ?? localSnapshot.Size;
        var baselineMtime = existing?.BaselineModifiedUtcTicks ?? localSnapshot.ModifiedUtcTicks;
        var baselineCaptured = existing?.BaselineCapturedUtcTicks ?? utcNowTicks;
        var progressionEpoch = existing?.ProgressionEpoch ?? 0L;
        var lastHostEpoch = existing?.LastHostEpoch ?? 0L;
        var lastHostSha = existing?.LastHostSha256;

        var localDirty = existing != null &&
            (existing.LocalDirty || !string.Equals(localSnapshot.Sha256, existing.BaselineSha256, StringComparison.Ordinal));

        if (remoteHostSnapshot is SaveSnapshot remote)
        {
            var verdict = EvaluatePeerHandshake(localSnapshot, remote, localDirty);
            if (verdict == SnapshotVerdict.Accept)
            {
                var inSync = string.Equals(localSnapshot.Sha256, remote.Sha256, StringComparison.Ordinal);
                if (inSync)
                {
                    localDirty = false;
                    baselineSha = localSnapshot.Sha256;
                    baselineSize = localSnapshot.Size;
                    baselineMtime = localSnapshot.ModifiedUtcTicks;
                    baselineCaptured = utcNowTicks;
                }

                if (remote.ProgressionEpoch >= lastHostEpoch)
                    lastHostSha = remote.Sha256;

                progressionEpoch = Math.Max(progressionEpoch, remote.ProgressionEpoch);
                lastHostEpoch = Math.Max(lastHostEpoch, remote.ProgressionEpoch);
            }
        }

        var record = new SaveBaselineRecord(
            localSnapshot.SlotId,
            contentFingerprint,
            progressionEpoch,
            baselineSha,
            baselineSize,
            baselineMtime,
            baselineCaptured,
            lastHostSha,
            lastHostEpoch,
            localDirty,
            utcNowTicks);

        WriteBaseline(record);
        return record;
    }

    /// <summary>
    /// Copies <paramref name="liveSlotPath"/> into <c>backups\&lt;slotId&gt;-&lt;utc&gt;-&lt;sha8&gt;.bin</c>,
    /// opening the source read-only with <see cref="FileShare.ReadWrite"/>. Deduplicates if a
    /// backup with the exact full <paramref name="sha256"/> already exists for <paramref name="slotId"/>.
    /// </summary>
    public string BackupSlot(string liveSlotPath, string slotId, string sha256, long utcNowTicks)
    {
        if (string.IsNullOrWhiteSpace(liveSlotPath))
            throw new ArgumentException("live slot path is required", nameof(liveSlotPath));
        ValidateFileToken(slotId, nameof(slotId));
        if (utcNowTicks < 0) throw new ArgumentOutOfRangeException(nameof(utcNowTicks));

        var normalisedSha = SaveAuthority.NormaliseSha256(sha256);
        var sha8 = normalisedSha.Substring(0, 8);

        if (!File.Exists(liveSlotPath))
            throw new FileNotFoundException("Live save slot not found.", liveSlotPath);

        if (Directory.Exists(BackupsDirectory))
        {
            var pattern = $"{slotId}-*-{sha8}.bin";
            foreach (var existing in Directory.GetFiles(BackupsDirectory, pattern))
            {
                try
                {
                    using var stream = new FileStream(existing, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (string.Equals(SaveAuthority.ComputeSha256(stream), normalisedSha, StringComparison.Ordinal))
                        return existing;
                }
                catch (Exception)
                {
                    // Skip unreadable candidates and proceed with creating a fresh backup.
                }
            }
        }

        Directory.CreateDirectory(BackupsDirectory);
        var stamp = new DateTime(utcNowTicks, DateTimeKind.Utc).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var targetPath = UniqueBackupTarget(slotId, stamp, sha8);
        var tempPath = Path.Combine(BackupsDirectory, $"{slotId}-{stamp}-{sha8}.tmp-{Guid.NewGuid():N}");

        try
        {
            using (var src = new FileStream(liveSlotPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[81920];
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    dst.Write(buffer, 0, read);
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                dst.Flush();

                var copiedSha = ToHex(sha.Hash!);
                if (!string.Equals(copiedSha, normalisedSha, StringComparison.Ordinal))
                {
                    throw new IOException(
                        $"Live slot hash {copiedSha} changed while backing up (expected {normalisedSha}).");
                }
            }

            MoveReplacing(tempPath, targetPath);
            tempPath = null!;
            return targetPath;
        }
        finally
        {
            if (tempPath != null) TryDeleteFile(tempPath);
        }
    }

    /// <summary>
    /// Evaluates a peer handshake between <paramref name="localSnapshot"/> and
    /// <paramref name="remoteSnapshot"/>, enforcing the dirty-both -> <see cref="SnapshotVerdict.Diverged"/>
    /// override before epoch ordering (docs/save-authority.md §4 table row 7).
    /// </summary>
    public SnapshotVerdict EvaluatePeerHandshake(
        SaveSnapshot? localSnapshot,
        SaveSnapshot? remoteSnapshot,
        bool localDirty)
    {
        if (localSnapshot is null || remoteSnapshot is null)
            return SnapshotVerdict.Unknown;

        var local = localSnapshot.Value;
        var remote = remoteSnapshot.Value;

        if (!string.Equals(local.SlotId, remote.SlotId, StringComparison.Ordinal))
            return SnapshotVerdict.Reject;

        if (string.Equals(local.Sha256, remote.Sha256, StringComparison.Ordinal))
            return SnapshotVerdict.Accept;

        if (localDirty && remote.IsHost && remote.ProgressionEpoch >= local.ProgressionEpoch)
            return SnapshotVerdict.Diverged;

        return SaveAuthority.Decide(localSnapshot, remoteSnapshot);
    }

    private string UniqueBackupTarget(string slotId, string stamp, string sha8)
    {
        var candidate = Path.Combine(BackupsDirectory, $"{slotId}-{stamp}-{sha8}.bin");
        if (!File.Exists(candidate)) return candidate;
        for (var i = 2; ; i++)
        {
            candidate = Path.Combine(
                BackupsDirectory,
                $"{slotId}-{stamp}-{i.ToString(CultureInfo.InvariantCulture)}-{sha8}.bin");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static void ValidateFileToken(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("value is required", paramName);
        if (value == "." || value == ".." ||
            value.IndexOf('/') >= 0 || value.IndexOf('\\') >= 0 ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("invalid file name token: " + value, paramName);
        }
    }

    private static string EnsureTrailingSep(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    private static void MoveReplacing(string source, string destination)
    {
        if (File.Exists(destination)) File.Replace(source, destination, null);
        else File.Move(source, destination);
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception) { }
    }

    private static string ToHex(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}

/// <summary>
/// Compact binary wire codec for save metadata handshakes:
/// magic <c>0x5053</c>, version 1, role u8, epoch i64, size i64, modifiedTicks i64, 32-byte sha256,
/// length-prefixed UTF-8 slotId, length-prefixed UTF-8 contentFingerprint.
/// </summary>
public static class SaveMetaCodec
{
    public const ushort Magic = 0x5053;
    public const byte Version = 1;
    public const int FixedHeaderSize = 60; // 2 magic + 1 ver + 1 role + 8 epoch + 8 size + 8 mtime + 32 sha256
    public const int MinEncodedSize = FixedHeaderSize + 4; // + 2 u16 string lengths

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static byte[] Encode(SaveSnapshot snapshot, string contentFingerprint)
    {
        if (string.IsNullOrWhiteSpace(contentFingerprint))
            throw new ArgumentException("content fingerprint is required", nameof(contentFingerprint));

        var slotBytes = StrictUtf8.GetBytes(snapshot.SlotId);
        var fpBytes = StrictUtf8.GetBytes(contentFingerprint);
        if (slotBytes.Length > ushort.MaxValue)
            throw new ArgumentException("slotId too long for wire packet", nameof(snapshot));
        if (fpBytes.Length > ushort.MaxValue)
            throw new ArgumentException("contentFingerprint too long for wire packet", nameof(contentFingerprint));

        var buffer = new byte[FixedHeaderSize + 2 + slotBytes.Length + 2 + fpBytes.Length];
        var span = buffer.AsSpan();

        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0, 2), Magic);
        span[2] = Version;
        span[3] = (byte)snapshot.Role;
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(4, 8), snapshot.ProgressionEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(12, 8), snapshot.Size);
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(20, 8), snapshot.ModifiedUtcTicks);
        WriteHexBytes32(snapshot.Sha256, span.Slice(28, 32));

        var offset = FixedHeaderSize;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)slotBytes.Length);
        offset += 2;
        slotBytes.CopyTo(span.Slice(offset, slotBytes.Length));
        offset += slotBytes.Length;

        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)fpBytes.Length);
        offset += 2;
        fpBytes.CopyTo(span.Slice(offset, fpBytes.Length));

        return buffer;
    }

    public static bool TryDecode(
        byte[]? data,
        out SaveSnapshot snapshot,
        out string contentFingerprint,
        long capturedUtcTicks = 0)
    {
        if (data is null)
        {
            snapshot = default;
            contentFingerprint = "";
            return false;
        }
        return TryDecode(data.AsSpan(), out snapshot, out contentFingerprint, capturedUtcTicks);
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> data,
        out SaveSnapshot snapshot,
        out string contentFingerprint,
        long capturedUtcTicks = 0)
    {
        snapshot = default;
        contentFingerprint = "";

        if (capturedUtcTicks < 0) return false;
        if (data.Length < MinEncodedSize) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0, 2)) != Magic) return false;
        if (data[2] != Version) return false;

        var roleByte = data[3];
        if (roleByte != (byte)SnapshotRole.Peer && roleByte != (byte)SnapshotRole.Host)
            return false;

        var epoch = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(4, 8));
        var size = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(12, 8));
        var modifiedTicks = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(20, 8));
        if (epoch < 0 || size < 0 || modifiedTicks < 0) return false;

        var shaHex = ToHex(data.Slice(28, 32));

        var offset = FixedHeaderSize;
        var slotLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;
        if (slotLen == 0 || offset + slotLen + 2 > data.Length) return false;

        string slotId;
        try
        {
            slotId = StrictUtf8.GetString(data.Slice(offset, slotLen));
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(slotId)) return false;
        offset += slotLen;

        var fpLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
        offset += 2;
        if (fpLen == 0 || offset + fpLen != data.Length) return false;

        string fp;
        try
        {
            fp = StrictUtf8.GetString(data.Slice(offset, fpLen));
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(fp)) return false;

        snapshot = new SaveSnapshot(
            slotId,
            size,
            modifiedTicks,
            shaHex,
            epoch,
            capturedUtcTicks,
            (SnapshotRole)roleByte);
        contentFingerprint = fp;
        return true;
    }

    private static void WriteHexBytes32(string hex64, Span<byte> destination)
    {
        for (var i = 0; i < 32; i++)
        {
            destination[i] = (byte)((ParseNibble(hex64[i * 2]) << 4) | ParseNibble(hex64[i * 2 + 1]));
        }
    }

    private static int ParseNibble(char c) =>
        c >= '0' && c <= '9' ? c - '0' : c - 'a' + 10;

    private static string ToHex(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length * 2);
        for (var i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }
}

/// <summary>
/// Minimal, reflection-free JSON serializer and strict parser for <see cref="SaveBaselineRecord"/>,
/// compatible with netstandard2.1 and IL2CPP trimming.
/// </summary>
internal static class SaveBaselineJson
{
    public static string Serialize(SaveBaselineRecord r)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine("{");
        AppendStringField(sb, "slotId", r.SlotId, true);
        AppendStringField(sb, "contentFingerprint", r.ContentFingerprint, true);
        AppendLongField(sb, "progressionEpoch", r.ProgressionEpoch, true);
        AppendStringField(sb, "baselineSha256", r.BaselineSha256, true);
        AppendLongField(sb, "baselineSize", r.BaselineSize, true);
        AppendLongField(sb, "baselineModifiedUtcTicks", r.BaselineModifiedUtcTicks, true);
        AppendLongField(sb, "baselineCapturedUtcTicks", r.BaselineCapturedUtcTicks, true);
        if (r.LastHostSha256 is null)
            sb.Append("  \"lastHostSha256\": null,").AppendLine();
        else
            AppendStringField(sb, "lastHostSha256", r.LastHostSha256, true);
        AppendLongField(sb, "lastHostEpoch", r.LastHostEpoch, true);
        sb.Append("  \"localDirty\": ").Append(r.LocalDirty ? "true" : "false").AppendLine(",");
        AppendLongField(sb, "updatedUtcTicks", r.UpdatedUtcTicks, false);
        sb.AppendLine("}");
        return sb.ToString();
    }

    public static bool TryDeserialize(string json, out SaveBaselineRecord? record)
    {
        record = null;
        if (string.IsNullOrWhiteSpace(json)) return false;

        var parser = new Parser(json);
        if (!parser.TryParseObject(out var map) || map is null) return false;
        if (!parser.AtEnd) return false;

        if (!TryGetString(map, "slotId", out var slotId) || string.IsNullOrWhiteSpace(slotId)) return false;
        if (!TryGetString(map, "contentFingerprint", out var fp) || string.IsNullOrWhiteSpace(fp)) return false;
        if (!TryGetLong(map, "progressionEpoch", out var epoch) || epoch < 0) return false;
        if (!TryGetString(map, "baselineSha256", out var baselineSha) || !SaveAuthority.IsSha256Hex(baselineSha)) return false;
        if (!TryGetLong(map, "baselineSize", out var baselineSize) || baselineSize < 0) return false;
        if (!TryGetLong(map, "baselineModifiedUtcTicks", out var baselineMtime) || baselineMtime < 0) return false;
        if (!TryGetLong(map, "baselineCapturedUtcTicks", out var baselineCaptured) || baselineCaptured < 0) return false;
        if (!TryGetNullableString(map, "lastHostSha256", out var lastHostSha)) return false;
        if (lastHostSha != null && !SaveAuthority.IsSha256Hex(lastHostSha)) return false;
        if (!TryGetLong(map, "lastHostEpoch", out var lastHostEpoch) || lastHostEpoch < 0) return false;
        if (!TryGetBool(map, "localDirty", out var localDirty)) return false;
        if (!TryGetLong(map, "updatedUtcTicks", out var updatedTicks) || updatedTicks < 0) return false;

        try
        {
            record = new SaveBaselineRecord(
                slotId!,
                fp!,
                epoch,
                baselineSha!,
                baselineSize,
                baselineMtime,
                baselineCaptured,
                lastHostSha,
                lastHostEpoch,
                localDirty,
                updatedTicks);
            return true;
        }
        catch (Exception)
        {
            record = null;
            return false;
        }
    }

    private static bool TryGetString(Dictionary<string, object?> map, string key, out string? value)
    {
        value = null;
        if (!map.TryGetValue(key, out var raw) || raw is not string s) return false;
        value = s;
        return true;
    }

    private static bool TryGetNullableString(Dictionary<string, object?> map, string key, out string? value)
    {
        value = null;
        if (!map.TryGetValue(key, out var raw)) return false;
        if (raw is null) return true;
        if (raw is string s) { value = s; return true; }
        return false;
    }

    private static bool TryGetLong(Dictionary<string, object?> map, string key, out long value)
    {
        value = 0;
        if (!map.TryGetValue(key, out var raw) || raw is not long l) return false;
        value = l;
        return true;
    }

    private static bool TryGetBool(Dictionary<string, object?> map, string key, out bool value)
    {
        value = false;
        if (!map.TryGetValue(key, out var raw) || raw is not bool b) return false;
        value = b;
        return true;
    }

    private static void AppendStringField(StringBuilder sb, string name, string value, bool comma)
    {
        sb.Append("  \"").Append(name).Append("\": \"");
        AppendEscaped(sb, value);
        sb.Append('"');
        if (comma) sb.Append(',');
        sb.AppendLine();
    }

    private static void AppendLongField(StringBuilder sb, string name, long value, bool comma)
    {
        sb.Append("  \"").Append(name).Append("\": ")
          .Append(value.ToString(CultureInfo.InvariantCulture));
        if (comma) sb.Append(',');
        sb.AppendLine();
    }

    private static void AppendEscaped(StringBuilder sb, string value)
    {
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ')
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
    }

    private ref struct Parser
    {
        private readonly string _s;
        private int _pos;

        public Parser(string s)
        {
            _s = s;
            _pos = 0;
        }

        public bool AtEnd
        {
            get
            {
                SkipWs();
                return _pos == _s.Length;
            }
        }

        public bool TryParseObject(out Dictionary<string, object?>? map)
        {
            map = null;
            SkipWs();
            if (!Consume('{')) return false;

            map = new Dictionary<string, object?>(StringComparer.Ordinal);
            SkipWs();
            if (Peek('}')) { _pos++; return true; }

            while (true)
            {
                SkipWs();
                if (!TryParseString(out var key) || key is null) return false;
                SkipWs();
                if (!Consume(':')) return false;
                SkipWs();
                if (!TryParseValue(out var value)) return false;

                map[key] = value;
                SkipWs();
                if (Consume(',')) continue;
                if (Consume('}')) return true;
                return false;
            }
        }

        private bool TryParseValue(out object? value)
        {
            value = null;
            SkipWs();
            if (_pos >= _s.Length) return false;

            var c = _s[_pos];
            if (c == '"')
            {
                if (!TryParseString(out var str)) return false;
                value = str;
                return true;
            }
            if (c == '{')
            {
                if (!TryParseObject(out var obj)) return false;
                value = obj;
                return true;
            }
            if (c == '[')
            {
                return TrySkipArray();
            }
            if (c == 't' && MatchLiteral("true")) { value = true; return true; }
            if (c == 'f' && MatchLiteral("false")) { value = false; return true; }
            if (c == 'n' && MatchLiteral("null")) { value = null; return true; }
            if (c == '-' || (c >= '0' && c <= '9')) return TryParseNumber(out value);

            return false;
        }

        private bool TrySkipArray()
        {
            if (!Consume('[')) return false;
            SkipWs();
            if (Consume(']')) return true;
            while (true)
            {
                if (!TryParseValue(out _)) return false;
                SkipWs();
                if (Consume(',')) continue;
                if (Consume(']')) return true;
                return false;
            }
        }

        private bool TryParseNumber(out object? value)
        {
            value = null;
            var start = _pos;
            if (_pos < _s.Length && _s[_pos] == '-') _pos++;
            if (_pos >= _s.Length || _s[_pos] < '0' || _s[_pos] > '9') return false;
            while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;

            var isFloat = false;
            if (_pos < _s.Length && _s[_pos] == '.')
            {
                isFloat = true;
                _pos++;
                if (_pos >= _s.Length || _s[_pos] < '0' || _s[_pos] > '9') return false;
                while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
            }
            if (_pos < _s.Length && (_s[_pos] == 'e' || _s[_pos] == 'E'))
            {
                isFloat = true;
                _pos++;
                if (_pos < _s.Length && (_s[_pos] == '+' || _s[_pos] == '-')) _pos++;
                if (_pos >= _s.Length || _s[_pos] < '0' || _s[_pos] > '9') return false;
                while (_pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '9') _pos++;
            }

            var slice = _s.Substring(start, _pos - start);
            if (!isFloat && long.TryParse(slice, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
            {
                value = l;
                return true;
            }
            if (double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                value = d;
                return true;
            }
            return false;
        }

        private bool TryParseString(out string? result)
        {
            result = null;
            if (!Consume('"')) return false;

            var sb = new StringBuilder();
            while (_pos < _s.Length)
            {
                var c = _s[_pos++];
                if (c == '"')
                {
                    result = sb.ToString();
                    return true;
                }
                if (c < ' ') return false;
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (_pos >= _s.Length) return false;
                var esc = _s[_pos++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (_pos + 4 > _s.Length) return false;
                        if (!ushort.TryParse(_s.Substring(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                            return false;
                        sb.Append((char)code);
                        _pos += 4;
                        break;
                    default:
                        return false;
                }
            }

            return false;
        }

        private void SkipWs()
        {
            while (_pos < _s.Length)
            {
                var c = _s[_pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') _pos++;
                else break;
            }
        }

        private bool Peek(char expected) => _pos < _s.Length && _s[_pos] == expected;

        private bool Consume(char expected)
        {
            if (_pos < _s.Length && _s[_pos] == expected)
            {
                _pos++;
                return true;
            }
            return false;
        }

        private bool MatchLiteral(string literal)
        {
            if (_pos + literal.Length > _s.Length) return false;
            if (string.CompareOrdinal(_s, _pos, literal, 0, literal.Length) != 0) return false;
            _pos += literal.Length;
            return true;
        }
    }
}
