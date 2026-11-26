using System;
using System.IO;
using System.Text;
using PopCoop.Core;

namespace PopCoop.Loader;

/// <summary>
/// Loader-side save authority coordinator. Strictly read-only on <c>%APPDATA%\GSE Saves</c>:
/// never writes <c>data001Slot.bin</c> mid-session. Baselines and backups live under
/// <c>%LOCALAPPDATA%\PopCoop\save-authority</c> (via <see cref="SaveAuthorityStore"/>).
/// </summary>
internal static class SaveAuthoritySync
{
    private static readonly object Gate = new();

    private static SaveSnapshot? _lastLocalSnapshot;
    private static SaveSnapshot? _lastRemoteSnapshot;
    private static SaveComparison _lastComparison = SaveComparison.Unknown;
    private static SnapshotVerdict _lastVerdict = SnapshotVerdict.Unknown;
    private static string? _lastRemoteFingerprint;
    private static string _lastDetail = "no peer metadata received";
    private static string? _lastBackupPath;

    public static string LiveSlotPath()
    {
        var liveRoot = SaveImporter.SaveRootOverride() ?? SaveImporter.DefaultSaveRoot();
        return Path.Combine(liveRoot, SaveImporter.SlotFileName);
    }

    public static string StoreRootPath()
    {
        var overrideDir = Environment.GetEnvironmentVariable("POPCOOP_SAVE_AUTHORITY_DIR");
        return string.IsNullOrWhiteSpace(overrideDir) ? SaveAuthorityStore.DefaultRoot() : overrideDir;
    }

    public static SaveAuthorityStore CreateStore() => new(StoreRootPath());

    /// <summary>
    /// Captures the local slot (read-only with <see cref="FileShare.ReadWrite"/>) and encodes a
    /// compact <see cref="SaveMetaCodec"/> wire payload. Returns <see langword="null"/> if the
    /// live slot is missing or unreadable.
    /// </summary>
    public static byte[]? BuildLocalMetaPayload()
    {
        lock (Gate)
        {
            var store = CreateStore();
            var livePath = LiveSlotPath();
            var slotId = SaveAuthorityStore.DefaultSlotId;
            var fingerprint = CurrentFingerprint();
            var nowTicks = DateTime.UtcNow.Ticks;
            var isHost = NetSession.IsHost;
            var role = isHost ? SnapshotRole.Host : SnapshotRole.Peer;

            var baseline = store.ReadBaseline(slotId, fingerprint);
            SaveSnapshot? localSnapshot;
            if (baseline is null)
            {
                if (isHost)
                {
                    baseline = store.CommitHostSession(livePath, slotId, fingerprint, nowTicks);
                    if (baseline is null) return null;
                    localSnapshot = baseline.ToSnapshot(SnapshotRole.Host, nowTicks);
                }
                else
                {
                    localSnapshot = store.CaptureLiveSnapshot(livePath, slotId, 0, SnapshotRole.Peer, nowTicks);
                    if (localSnapshot is null) return null;
                    baseline = store.RecordPeerObservation(localSnapshot.Value, null, fingerprint, nowTicks);
                }
            }
            else
            {
                localSnapshot = store.CaptureLiveSnapshot(livePath, slotId, baseline.ProgressionEpoch, role, nowTicks);
                if (localSnapshot is null) return null;
            }

            _lastLocalSnapshot = localSnapshot;
            return SaveMetaCodec.Encode(localSnapshot.Value, fingerprint);
        }
    }

    /// <summary>
    /// Evaluates an incoming <see cref="SaveMetaCodec"/> payload against the local live slot and
    /// sidecar baseline, updating peer state and creating a pre-session backup on accept.
    /// </summary>
    public static SnapshotVerdict OnRemoteMetaPayload(byte[]? payload)
    {
        lock (Gate)
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            if (payload is null ||
                !SaveMetaCodec.TryDecode(payload, out var remoteSnapshot, out var remoteFingerprint, nowTicks))
            {
                _lastComparison = SaveComparison.Unknown;
                _lastVerdict = SnapshotVerdict.Unknown;
                _lastRemoteSnapshot = null;
                _lastRemoteFingerprint = null;
                _lastDetail = "invalid remote save metadata payload";
                Diag.Log("save-authority: " + _lastDetail);
                return SnapshotVerdict.Unknown;
            }

            _lastRemoteSnapshot = remoteSnapshot;
            _lastRemoteFingerprint = remoteFingerprint;

            var localFingerprint = CurrentFingerprint();
            if (!string.Equals(remoteFingerprint, localFingerprint, StringComparison.Ordinal))
            {
                _lastComparison = SaveComparison.Unknown;
                _lastVerdict = SnapshotVerdict.Reject;
                _lastDetail = $"fingerprint mismatch: local={localFingerprint} remote={remoteFingerprint}";
                Diag.Log("save-authority: " + _lastDetail);
                return SnapshotVerdict.Reject;
            }

            var store = CreateStore();
            var livePath = LiveSlotPath();
            var slotId = SaveAuthorityStore.DefaultSlotId;
            var isHost = NetSession.IsHost;
            var role = isHost ? SnapshotRole.Host : SnapshotRole.Peer;

            var baseline = store.ReadBaseline(slotId, localFingerprint);
            var localEpoch = baseline?.ProgressionEpoch ?? 0L;
            var localSnapshot = store.CaptureLiveSnapshot(livePath, slotId, localEpoch, role, nowTicks);
            _lastLocalSnapshot = localSnapshot;

            var localDirty = baseline != null &&
                (baseline.LocalDirty ||
                 (localSnapshot != null &&
                  !string.Equals(localSnapshot.Value.Sha256, baseline.BaselineSha256, StringComparison.Ordinal)));

            var comparison = SaveAuthority.Compare(localSnapshot, remoteSnapshot);
            var verdict = store.EvaluatePeerHandshake(localSnapshot, remoteSnapshot, localDirty);

            if (!isHost && localSnapshot != null)
            {
                store.RecordPeerObservation(localSnapshot.Value, remoteSnapshot, localFingerprint, nowTicks);

                if (verdict == SnapshotVerdict.Accept)
                {
                    try
                    {
                        _lastBackupPath = store.BackupSlot(livePath, slotId, localSnapshot.Value.Sha256, nowTicks);
                    }
                    catch (Exception ex)
                    {
                        Diag.Log("save-authority: pre-session backup failed: " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
            }

            _lastComparison = comparison;
            _lastVerdict = verdict;
            _lastDetail = $"localEpoch={localEpoch} remoteEpoch={remoteSnapshot.ProgressionEpoch} dirty={localDirty} " +
                          $"comparison={comparison} verdict={verdict}";
            Diag.Log("save-authority: " + _lastDetail);
            return verdict;
        }
    }

    /// <summary>
    /// Returns a human-readable summary of live slot hash, progression epoch, dirty state,
    /// sidecar path, and last peer comparison/verdict.
    /// </summary>
    public static string DescribeStatus()
    {
        lock (Gate)
        {
            var store = CreateStore();
            var livePath = LiveSlotPath();
            var slotId = SaveAuthorityStore.DefaultSlotId;
            var fingerprint = CurrentFingerprint();
            var sidecarPath = store.SidecarPath(slotId, fingerprint);
            var sidecarExists = File.Exists(sidecarPath);
            var baseline = store.ReadBaseline(slotId, fingerprint);

            var role = NetSession.IsHost ? SnapshotRole.Host : SnapshotRole.Peer;
            var epoch = baseline?.ProgressionEpoch ?? 0L;
            var snapshot = store.CaptureLiveSnapshot(livePath, slotId, epoch, role, DateTime.UtcNow.Ticks);
            if (snapshot != null) _lastLocalSnapshot = snapshot;

            string liveHashText;
            if (snapshot != null)
                liveHashText = snapshot.Value.Sha256;
            else if (!File.Exists(livePath))
                liveHashText = "<missing>";
            else
                liveHashText = "<unreadable>";

            string dirtyText;
            if (baseline is null)
            {
                dirtyText = "unknown (no baseline)";
            }
            else
            {
                var hashChanged = snapshot != null &&
                    !string.Equals(snapshot.Value.Sha256, baseline.BaselineSha256, StringComparison.Ordinal);
                dirtyText = (baseline.LocalDirty || hashChanged) ? "true" : "false";
            }

            var sb = new StringBuilder();
            sb.Append("save-authority:")
              .Append(" slot=").Append(slotId)
              .Append(" role=").Append(role == SnapshotRole.Host ? "host" : "peer")
              .Append(" fingerprint=").Append(fingerprint)
              .Append("\n  livePath=").Append(livePath)
              .Append("\n  liveHash=").Append(liveHashText)
              .Append("\n  epoch=").Append(epoch)
              .Append(" dirty=").Append(dirtyText)
              .Append("\n  sidecar=").Append(sidecarPath)
              .Append(" (").Append(sidecarExists ? (baseline != null ? "present" : "corrupt") : "missing").Append(')');

            if (baseline != null)
            {
                sb.Append("\n  baselineHash=").Append(baseline.BaselineSha256)
                  .Append(" lastHostEpoch=").Append(baseline.LastHostEpoch)
                  .Append(" lastHostHash=").Append(baseline.LastHostSha256 ?? "<none>");
            }

            sb.Append("\n  lastPeerComparison=").Append(_lastComparison)
              .Append(" lastPeerVerdict=").Append(_lastVerdict);
            if (_lastRemoteSnapshot is SaveSnapshot remote)
            {
                sb.Append(" remoteRole=").Append(remote.IsHost ? "host" : "peer")
                  .Append(" remoteEpoch=").Append(remote.ProgressionEpoch)
                  .Append(" remoteHash=").Append(remote.Sha256);
            }
            if (!string.IsNullOrEmpty(_lastRemoteFingerprint))
                sb.Append(" remoteFingerprint=").Append(_lastRemoteFingerprint);
            if (!string.IsNullOrEmpty(_lastDetail))
                sb.Append(" detail=").Append(_lastDetail);
            if (!string.IsNullOrEmpty(_lastBackupPath))
                sb.Append("\n  lastBackup=").Append(_lastBackupPath);

            return sb.ToString();
        }
    }

    /// <summary>
    /// Copies the live save slot into <c>%LOCALAPPDATA%\PopCoop\save-authority\backups\</c>
    /// (deduplicated by full SHA-256). Strictly read-only on the live slot.
    /// </summary>
    public static (bool Ok, string Output) CreateBackup()
    {
        lock (Gate)
        {
            var store = CreateStore();
            var livePath = LiveSlotPath();
            var slotId = SaveAuthorityStore.DefaultSlotId;
            if (!File.Exists(livePath))
                return (false, "live save is missing: " + livePath);

            try
            {
                var nowTicks = DateTime.UtcNow.Ticks;
                var role = NetSession.IsHost ? SnapshotRole.Host : SnapshotRole.Peer;
                var baseline = store.ReadBaseline(slotId, CurrentFingerprint());
                var epoch = baseline?.ProgressionEpoch ?? 0L;
                var snapshot = store.CaptureLiveSnapshot(livePath, slotId, epoch, role, nowTicks);
                if (snapshot is null)
                    return (false, "live save could not be read stably: " + livePath);

                var backupPath = store.BackupSlot(livePath, slotId, snapshot.Value.Sha256, nowTicks);
                _lastBackupPath = backupPath;
                _lastLocalSnapshot = snapshot;
                Diag.Log("save-authority: backed up " + livePath + " -> " + backupPath);
                return (true, "backed up " + livePath + " -> " + backupPath + "; sha256=" + snapshot.Value.Sha256);
            }
            catch (Exception ex)
            {
                return (false, "backup failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    private static string CurrentFingerprint() =>
        string.IsNullOrWhiteSpace(Plugin.Fingerprint) ? "v1-unknown" : Plugin.Fingerprint;
}
