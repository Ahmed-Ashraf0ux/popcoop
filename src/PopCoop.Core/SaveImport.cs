using System;
using System.Globalization;
using System.IO;

namespace PopCoop.Core;

/// <summary>Outcome of inspecting or applying a staged save import.</summary>
public enum SaveImportStatus
{
    /// <summary>Nothing staged: neither the slot copy nor the manifest is present.</summary>
    NoStaging = 0,
    /// <summary>The manifest is missing, unreadable, or does not follow the format below.</summary>
    BadManifest,
    /// <summary>The staged slot file does not hash to the manifest hash.</summary>
    HashMismatch,
    /// <summary>The manifest names a different save slot.</summary>
    SlotNameMismatch,
    /// <summary>The live slot changed after the export, so the import is stale.</summary>
    BaselineMismatch,
    /// <summary>The live slot file does not exist; there is nothing to replace.</summary>
    MissingLiveSlot,
    /// <summary>Every check passed; <see cref="SaveImporter.Apply"/> may replace the live slot.</summary>
    Ready,
    /// <summary>The staged slot replaced the live slot and the staging files were deleted.</summary>
    Applied,
    /// <summary>The live slot was copied into the staging directory for a peer.</summary>
    Exported,
    /// <summary>An I/O step failed. The live slot is untouched and staging is left in place.</summary>
    Failed,
}

/// <summary>Result of <see cref="SaveImporter.Inspect"/>, <see cref="SaveImporter.Apply"/> or
/// <see cref="SaveImporter.Export"/>. Hashes are lowercase SHA-256 hex.</summary>
public sealed class SaveImportResult
{
    internal SaveImportResult(SaveImportStatus status, string detail)
    {
        Status = status;
        Detail = detail;
    }

    public SaveImportStatus Status { get; internal set; }

    /// <summary>Human-readable reason, including old/new hashes and the backup path after an apply.</summary>
    public string Detail { get; internal set; }

    public string LivePath { get; internal set; } = "";
    public string StagingPath { get; internal set; } = "";
    public string ManifestPath { get; internal set; } = "";

    /// <summary>Hash the manifest expects the staged slot to have.</summary>
    public string? ExpectedSha256 { get; internal set; }

    /// <summary>Hash the live slot had at export time; null when the manifest omits it.</summary>
    public string? BaselineSha256 { get; internal set; }

    /// <summary>Hash of the live slot as seen by the last inspect or apply.</summary>
    public string? LiveSha256 { get; internal set; }

    /// <summary>Hash written by a successful export.</summary>
    public string? ExportedSha256 { get; internal set; }

    /// <summary>Hash of the live slot after a successful apply.</summary>
    public string? NewSha256 { get; internal set; }

    /// <summary>Backup of the old live slot, created before a successful apply.</summary>
    public string? BackupPath { get; internal set; }
}

/// <summary>
/// Staged save import. A peer drops <c>data001Slot.bin</c> and <c>sha256</c> into the staging
/// directory; the Loader applies them before the game reads the save. The live slot is replaced
/// only after every check passes, and the old file is always backed up next to it first.
///
/// Manifest format (UTF-8, one entry per line, blank lines ignored):
/// <code>
/// &lt;64 lowercase hex sha256&gt;[  &lt;slot file name&gt;]
/// baseline=&lt;64 lowercase hex sha256&gt;
/// </code>
/// The file name is optional and must be <c>data001Slot.bin</c> when present. The baseline is the
/// live slot's hash at export time; a missing baseline accepts whatever live file is present.
/// </summary>
public sealed class SaveImporter
{
    public const string SlotFileName = "data001Slot.bin";
    public const string ManifestFileName = "sha256";
    public const string BaselinePrefix = "baseline=";
    public const string BackupInfix = ".popcoop-backup-";

    private const string TempInfix = ".popcoop-tmp-";

    private readonly string _liveRoot;
    private readonly string _stagingDirectory;

    public SaveImporter(string liveRoot, string stagingDirectory)
    {
        if (string.IsNullOrWhiteSpace(liveRoot)) throw new ArgumentException("live root is required", nameof(liveRoot));
        if (string.IsNullOrWhiteSpace(stagingDirectory)) throw new ArgumentException("staging directory is required", nameof(stagingDirectory));
        _liveRoot = liveRoot;
        _stagingDirectory = stagingDirectory;
    }

    public string LivePath => Path.Combine(_liveRoot, SlotFileName);
    public string StagingPath => Path.Combine(_stagingDirectory, SlotFileName);
    public string ManifestPath => Path.Combine(_stagingDirectory, ManifestFileName);

    /// <summary>QA/test override for the directory holding the live slot. Null when unset.</summary>
    public static string? SaveRootOverride()
    {
        var value = Environment.GetEnvironmentVariable("POPCOOP_SAVE_ROOT");
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>QA/test override for the staging directory. Null when unset.</summary>
    public static string? StagingDirectoryOverride()
    {
        var value = Environment.GetEnvironmentVariable("POPCOOP_SAVE_IMPORT_DIR");
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>The GSE Saves slot directory used by the game on this machine.</summary>
    public static string DefaultSaveRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "GSE Saves", "2638890", "remote", "win64_save");

    /// <summary>Checks the manifest and both files without writing anything.</summary>
    public SaveImportResult Inspect()
    {
        var result = NewResult(SaveImportStatus.NoStaging, "no staged save at " + _stagingDirectory);
        var hasSlot = File.Exists(StagingPath);
        var hasManifest = File.Exists(ManifestPath);

        if (!hasSlot && !hasManifest) return result;
        if (!hasSlot) return Reject(result, SaveImportStatus.BadManifest, "staged slot file is missing: " + StagingPath);
        if (!hasManifest) return Reject(result, SaveImportStatus.BadManifest, "manifest is missing: " + ManifestPath);

        if (!TryParseManifest(ManifestPath, out var manifest, out var error))
            return Reject(result, SaveImportStatus.BadManifest, error);

        result.ExpectedSha256 = manifest.Sha256;
        result.BaselineSha256 = manifest.Baseline;

        if (manifest.SlotName != null &&
            !string.Equals(manifest.SlotName, SlotFileName, StringComparison.OrdinalIgnoreCase))
        {
            return Reject(result, SaveImportStatus.SlotNameMismatch,
                "manifest names " + manifest.SlotName + ", expected " + SlotFileName);
        }

        if (!File.Exists(LivePath))
            return Reject(result, SaveImportStatus.MissingLiveSlot, "live save is missing: " + LivePath);

        string stagedHash;
        string liveHash;
        try
        {
            stagedHash = HashFile(StagingPath);
            liveHash = HashFile(LivePath);
        }
        catch (Exception ex)
        {
            return Fail(result, "could not hash the save files: " + ex.GetType().Name + ": " + ex.Message);
        }

        result.LiveSha256 = liveHash;

        if (!string.Equals(stagedHash, manifest.Sha256, StringComparison.Ordinal))
        {
            return Reject(result, SaveImportStatus.HashMismatch,
                "staged hash " + stagedHash + " does not match manifest " + manifest.Sha256);
        }

        if (manifest.Baseline != null && !string.Equals(manifest.Baseline, liveHash, StringComparison.Ordinal))
        {
            return Reject(result, SaveImportStatus.BaselineMismatch,
                "live hash " + liveHash + " changed since export (baseline " + manifest.Baseline + ")");
        }

        result.Status = SaveImportStatus.Ready;
        result.Detail = "ready to apply " + StagingPath + " -> " + LivePath;
        return result;
    }

    /// <summary>
    /// Verifies everything, copies the live slot to a timestamped backup, replaces the live slot
    /// through a temp file in the same directory, verifies the written hash, and only then deletes
    /// the staging files. Any failure leaves the live slot untouched and staging in place.
    /// </summary>
    public SaveImportResult Apply()
    {
        var plan = Inspect();
        if (plan.Status != SaveImportStatus.Ready) return plan;

        var expected = plan.ExpectedSha256!;
        var oldHash = plan.LiveSha256!;
        var backupPath = UniqueBackupPath(LivePath, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        string? tempPath = null;

        try
        {
            File.Copy(LivePath, backupPath, false);
            var backupHash = HashFile(backupPath);
            if (!string.Equals(backupHash, oldHash, StringComparison.Ordinal))
            {
                plan.BackupPath = backupPath;
                return Fail(plan, "backup hash " + backupHash + " does not match live hash " + oldHash +
                                  "; live save not replaced, backup kept at " + backupPath);
            }

            tempPath = Path.Combine(Path.GetDirectoryName(LivePath)!, SlotFileName + TempInfix + Guid.NewGuid().ToString("N"));
            File.Copy(StagingPath, tempPath, false);
            var tempHash = HashFile(tempPath);
            if (!string.Equals(tempHash, expected, StringComparison.Ordinal))
            {
                plan.BackupPath = backupPath;
                return Fail(plan, "staged copy hash " + tempHash + " does not match " + expected +
                                  "; live save not replaced, backup kept at " + backupPath);
            }

            // File.Replace maps to ReplaceFile: atomic on one volume.
            MoveReplacing(tempPath, LivePath);
            tempPath = null;
        }
        catch (Exception ex)
        {
            if (tempPath != null) TryDeleteFile(tempPath);
            plan.BackupPath = File.Exists(backupPath) ? backupPath : null;
            return Fail(plan, ex.GetType().Name + ": " + ex.Message + "; live save not replaced");
        }

        string writtenHash;
        try
        {
            writtenHash = HashFile(LivePath);
        }
        catch (Exception ex)
        {
            writtenHash = "<unreadable: " + ex.GetType().Name + ">";
        }

        if (!string.Equals(writtenHash, expected, StringComparison.Ordinal))
        {
            var restored = TryRestore(LivePath, backupPath);
            plan.BackupPath = backupPath;
            return Fail(plan, "written hash " + writtenHash + " does not match " + expected +
                              "; live restore " + (restored ? "succeeded" : "FAILED") + " from " + backupPath);
        }

        var cleanup = TryDeleteStaging();
        plan.NewSha256 = writtenHash;
        plan.BackupPath = backupPath;
        plan.Status = SaveImportStatus.Applied;
        plan.Detail = "applied " + StagingPath + " -> " + LivePath +
                      "; old=" + oldHash + "; new=" + writtenHash + "; backup=" + backupPath + cleanup;
        return plan;
    }

    /// <summary>
    /// Copies the live slot into the staging directory and writes the manifest with both the
    /// exported hash and the live baseline hash. Reads the live file only; never writes it.
    /// </summary>
    public SaveImportResult Export()
    {
        var result = NewResult(SaveImportStatus.Exported, "");
        if (!File.Exists(LivePath))
            return Reject(result, SaveImportStatus.MissingLiveSlot, "live save is missing: " + LivePath);

        string? slotTemp = null;
        string? manifestTemp = null;
        try
        {
            Directory.CreateDirectory(_stagingDirectory);
            var liveHash = HashFile(LivePath);

            slotTemp = Path.Combine(_stagingDirectory, SlotFileName + TempInfix + Guid.NewGuid().ToString("N"));
            File.Copy(LivePath, slotTemp, false);
            var stagedHash = HashFile(slotTemp);
            if (!string.Equals(stagedHash, liveHash, StringComparison.Ordinal))
            {
                TryDeleteFile(slotTemp);
                return Fail(result, "staged copy hash " + stagedHash + " does not match live hash " + liveHash);
            }
            MoveReplacing(slotTemp, StagingPath);
            slotTemp = null;

            var manifest = liveHash + "  " + SlotFileName + Environment.NewLine +
                           BaselinePrefix + liveHash + Environment.NewLine;
            manifestTemp = Path.Combine(_stagingDirectory, ManifestFileName + TempInfix + Guid.NewGuid().ToString("N"));
            File.WriteAllText(manifestTemp, manifest);
            MoveReplacing(manifestTemp, ManifestPath);
            manifestTemp = null;

            result.ExportedSha256 = stagedHash;
            result.ExpectedSha256 = stagedHash;
            result.BaselineSha256 = liveHash;
            result.LiveSha256 = liveHash;
            result.Detail = "exported " + LivePath + " -> " + StagingPath +
                            "; sha256=" + stagedHash + "; baseline=" + liveHash;
            return result;
        }
        catch (Exception ex)
        {
            if (slotTemp != null) TryDeleteFile(slotTemp);
            if (manifestTemp != null) TryDeleteFile(manifestTemp);
            return Fail(result, "export failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private SaveImportResult NewResult(SaveImportStatus status, string detail) => new(status, detail)
    {
        LivePath = LivePath,
        StagingPath = StagingPath,
        ManifestPath = ManifestPath,
    };

    private static SaveImportResult Reject(SaveImportResult result, SaveImportStatus status, string detail)
    {
        result.Status = status;
        result.Detail = detail;
        return result;
    }

    private static SaveImportResult Fail(SaveImportResult result, string detail)
    {
        result.Status = SaveImportStatus.Failed;
        result.Detail = detail;
        return result;
    }

    private static bool TryParseManifest(string path, out ManifestData manifest, out string error)
    {
        manifest = default;
        error = "";
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception ex)
        {
            error = "manifest is unreadable: " + ex.GetType().Name + ": " + ex.Message;
            return false;
        }

        string? sha256 = null;
        string? slotName = null;
        string? baseline = null;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (sha256 == null)
            {
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (!IsSha256(fields[0]))
                {
                    error = "manifest hash is not 64 hex characters";
                    return false;
                }
                sha256 = fields[0].ToLowerInvariant();
                if (fields.Length > 2)
                {
                    error = "manifest hash line has too many fields";
                    return false;
                }
                if (fields.Length == 2) slotName = Path.GetFileName(fields[1]);
                continue;
            }

            if (line.StartsWith(BaselinePrefix, StringComparison.Ordinal))
            {
                if (baseline != null)
                {
                    error = "manifest has more than one baseline";
                    return false;
                }
                var value = line.Substring(BaselinePrefix.Length).Trim();
                if (!IsSha256(value))
                {
                    error = "manifest baseline is not 64 hex characters";
                    return false;
                }
                baseline = value;
                continue;
            }

            error = "unexpected manifest line: " + line;
            return false;
        }

        if (sha256 == null)
        {
            error = "manifest is empty";
            return false;
        }

        manifest = new ManifestData(sha256, slotName, baseline);
        return true;
    }

    private static bool IsSha256(string value) => SaveAuthority.IsSha256Hex(value);

    private static string HashFile(string path)
    {
        using var stream = OpenRead(path);
        return SaveAuthority.ComputeSha256(stream);
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static string UniqueBackupPath(string livePath, string stamp)
    {
        var candidate = livePath + BackupInfix + stamp;
        if (!File.Exists(candidate)) return candidate;
        for (var i = 2; ; i++)
        {
            candidate = livePath + BackupInfix + stamp + "-" + i.ToString(CultureInfo.InvariantCulture);
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static bool TryRestore(string livePath, string backupPath)
    {
        string? tempPath = null;
        try
        {
            var directory = Path.GetDirectoryName(livePath)!;
            tempPath = Path.Combine(directory, SlotFileName + TempInfix + Guid.NewGuid().ToString("N"));
            File.Copy(backupPath, tempPath, false);
            MoveReplacing(tempPath, livePath);
            tempPath = null;
            return true;
        }
        catch (Exception)
        {
            if (tempPath != null) TryDeleteFile(tempPath);
            return false;
        }
    }

    /// <summary>Deletes the staging pair after a successful replace. Returns a note on failure.</summary>
    private string TryDeleteStaging()
    {
        try
        {
            File.Delete(StagingPath);
            File.Delete(ManifestPath);
            return "";
        }
        catch (Exception ex)
        {
            return "; staging cleanup failed: " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception) { }
    }

    /// <summary>Replaces an existing file atomically, or moves when there is no destination yet.</summary>
    private static void MoveReplacing(string source, string destination)
    {
        if (File.Exists(destination)) File.Replace(source, destination, null);
        else File.Move(source, destination);
    }

    private readonly struct ManifestData
    {
        public ManifestData(string sha256, string? slotName, string? baseline)
        {
            Sha256 = sha256;
            SlotName = slotName;
            Baseline = baseline;
        }

        public string Sha256 { get; }
        public string? SlotName { get; }
        public string? Baseline { get; }
    }
}
