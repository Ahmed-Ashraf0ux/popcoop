using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public sealed class SaveAuthorityStoreTests : IDisposable
{
    private const string SlotId = "data001Slot.bin";
    private const string Fingerprint = "v1-1184cca478c23412";
    private const string FingerprintV2 = "v1-deadbeefcafebabe";
    private static readonly long BaseTicks = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc).Ticks;

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "popcoop-save-auth-store-" + Guid.NewGuid().ToString("N"));

    private string LiveDir => Path.Combine(_root, "live");
    private string StoreDir => Path.Combine(_root, "store");
    private string LivePath => Path.Combine(LiveDir, SlotId);

    public SaveAuthorityStoreTests()
    {
        Directory.CreateDirectory(LiveDir);
    }

    private SaveAuthorityStore Store() => new(StoreDir);

    private void WriteLive(string content)
    {
        File.WriteAllBytes(LivePath, Encoding.UTF8.GetBytes(content));
    }

    private static string HashOf(string content) =>
        SaveAuthority.ComputeSha256(Encoding.UTF8.GetBytes(content));

    [Fact]
    public void DefaultRoot_is_under_local_appdata_and_outside_gse_saves()
    {
        var defaultRoot = SaveAuthorityStore.DefaultRoot();
        Assert.Contains("PopCoop", defaultRoot, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("save-authority", defaultRoot, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GSE Saves", defaultRoot, StringComparison.OrdinalIgnoreCase);

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            var forbidden = Path.Combine(appData, "GSE Saves", "2638890", "popcoop");
            Assert.Throws<ArgumentException>(() => new SaveAuthorityStore(forbidden));
        }
    }

    [Fact]
    public void Sidecar_write_read_round_trips_atomically_and_leaves_no_temp_files()
    {
        var store = Store();
        var record = new SaveBaselineRecord(
            SlotId,
            Fingerprint,
            progressionEpoch: 7,
            baselineSha256: HashOf("save-v1"),
            baselineSize: 3317100,
            baselineModifiedUtcTicks: 638000000000000000,
            baselineCapturedUtcTicks: 638000000000000001,
            lastHostSha256: HashOf("host-v1"),
            lastHostEpoch: 7,
            localDirty: false,
            updatedUtcTicks: 638000000000000002);

        store.WriteBaseline(record);

        var sidecarPath = store.SidecarPath(SlotId, Fingerprint);
        Assert.True(File.Exists(sidecarPath));
        Assert.Empty(Directory.GetFiles(StoreDir, "*.tmp-*"));

        var loaded = store.ReadBaseline(SlotId, Fingerprint);
        Assert.NotNull(loaded);
        Assert.Equal(record.SlotId, loaded!.SlotId);
        Assert.Equal(record.ContentFingerprint, loaded.ContentFingerprint);
        Assert.Equal(7, loaded.ProgressionEpoch);
        Assert.Equal(record.BaselineSha256, loaded.BaselineSha256);
        Assert.Equal(3317100, loaded.BaselineSize);
        Assert.Equal(638000000000000000, loaded.BaselineModifiedUtcTicks);
        Assert.Equal(638000000000000001, loaded.BaselineCapturedUtcTicks);
        Assert.Equal(record.LastHostSha256, loaded.LastHostSha256);
        Assert.Equal(7, loaded.LastHostEpoch);
        Assert.False(loaded.LocalDirty);
        Assert.Equal(638000000000000002, loaded.UpdatedUtcTicks);

        // Overwrite with null lastHostSha256 and localDirty=true.
        var updated = new SaveBaselineRecord(
            SlotId, Fingerprint, 8, HashOf("save-v2"), 128,
            638000000000000010, 638000000000000011,
            lastHostSha256: null, lastHostEpoch: 7, localDirty: true, updatedUtcTicks: 638000000000000012);
        store.WriteBaseline(updated);

        var reloaded = store.ReadBaseline(SlotId, Fingerprint);
        Assert.NotNull(reloaded);
        Assert.Equal(8, reloaded!.ProgressionEpoch);
        Assert.Null(reloaded.LastHostSha256);
        Assert.True(reloaded.LocalDirty);
        Assert.Empty(Directory.GetFiles(StoreDir, "*.tmp-*"));
    }

    [Fact]
    public void Missing_or_corrupt_sidecar_degrades_cleanly_to_null()
    {
        var store = Store();
        Assert.Null(store.ReadBaseline(SlotId, Fingerprint));

        Directory.CreateDirectory(StoreDir);
        var path = store.SidecarPath(SlotId, Fingerprint);

        File.WriteAllText(path, "{ truncated json");
        Assert.Null(store.ReadBaseline(SlotId, Fingerprint));

        File.WriteAllText(path, "not json at all");
        Assert.Null(store.ReadBaseline(SlotId, Fingerprint));

        // Valid JSON but mismatched slotId.
        var wrongSlot = new SaveBaselineRecord(
            "data002Slot.bin", Fingerprint, 1, HashOf("x"), 1, 1, 1, null, 0, false, 1);
        File.Copy(path, path + ".bak", overwrite: true);
        store.WriteBaseline(wrongSlot);
        File.Copy(store.SidecarPath("data002Slot.bin", Fingerprint), path, overwrite: true);
        Assert.Null(store.ReadBaseline(SlotId, Fingerprint));

        // Valid JSON with negative epoch.
        File.WriteAllText(path, @"{
          ""slotId"": ""data001Slot.bin"",
          ""contentFingerprint"": ""v1-1184cca478c23412"",
          ""progressionEpoch"": -1,
          ""baselineSha256"": """ + HashOf("x") + @""",
          ""baselineSize"": 1,
          ""baselineModifiedUtcTicks"": 1,
          ""baselineCapturedUtcTicks"": 1,
          ""lastHostSha256"": null,
          ""lastHostEpoch"": 0,
          ""localDirty"": false,
          ""updatedUtcTicks"": 1
        }");
        Assert.Null(store.ReadBaseline(SlotId, Fingerprint));
    }

    [Fact]
    public void Doc_schema_json_deserializes_cleanly()
    {
        var store = Store();
        Directory.CreateDirectory(StoreDir);
        var path = store.SidecarPath(SlotId, Fingerprint);
        File.WriteAllText(path, """
            {
              "slotId": "data001Slot.bin",
              "contentFingerprint": "v1-1184cca478c23412",
              "progressionEpoch": 7,
              "baselineSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "baselineSize": 3317100,
              "baselineModifiedUtcTicks": 638000000000000000,
              "baselineCapturedUtcTicks": 638000000000000001,
              "lastHostSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "lastHostEpoch": 7,
              "localDirty": false,
              "updatedUtcTicks": 638000000000000002
            }
            """);

        var record = store.ReadBaseline(SlotId, Fingerprint);
        Assert.NotNull(record);
        Assert.Equal(7, record!.ProgressionEpoch);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", record.BaselineSha256);
    }

    [Fact]
    public void CaptureLiveSnapshot_reads_with_FileShare_ReadWrite_and_never_modifies_live_file()
    {
        var store = Store();
        Assert.Null(store.CaptureLiveSnapshot(LivePath, SlotId, 1, SnapshotRole.Host, BaseTicks));

        WriteLive("DSSS-live-slot-bytes");
        var expectedHash = HashOf("DSSS-live-slot-bytes");

        // Hold the live file open with ReadWrite sharing (just like a running game).
        using var openHandle = new FileStream(LivePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var snapshot = store.CaptureLiveSnapshot(LivePath, SlotId, 4, SnapshotRole.Host, BaseTicks + 50);

        Assert.NotNull(snapshot);
        Assert.Equal(SlotId, snapshot!.Value.SlotId);
        Assert.Equal(expectedHash, snapshot.Value.Sha256);
        Assert.Equal(Encoding.UTF8.GetByteCount("DSSS-live-slot-bytes"), snapshot.Value.Size);
        Assert.Equal(4, snapshot.Value.ProgressionEpoch);
        Assert.Equal(BaseTicks + 50, snapshot.Value.CapturedUtcTicks);
        Assert.Equal(SnapshotRole.Host, snapshot.Value.Role);
    }

    [Fact]
    public void CommitHostSession_increments_epoch_monotonically_and_handles_fingerprint_upgrade()
    {
        var store = Store();
        Assert.Null(store.CommitHostSession(LivePath, SlotId, Fingerprint, BaseTicks));

        WriteLive("slot-bytes-1");
        var first = store.CommitHostSession(LivePath, SlotId, Fingerprint, BaseTicks + 1);
        Assert.NotNull(first);
        Assert.Equal(1, first!.ProgressionEpoch);
        Assert.Equal(HashOf("slot-bytes-1"), first.BaselineSha256);
        Assert.Equal(first.BaselineSha256, first.LastHostSha256);
        Assert.Equal(1, first.LastHostEpoch);
        Assert.False(first.LocalDirty);

        // Even with identical bytes, a new host commit increments epoch.
        var second = store.CommitHostSession(LivePath, SlotId, Fingerprint, BaseTicks + 2);
        Assert.NotNull(second);
        Assert.Equal(2, second!.ProgressionEpoch);
        Assert.Equal(first.BaselineSha256, second.BaselineSha256);

        // Corrupt an unrelated json file; fingerprint upgrade should still start from max(2) + 1 = 3.
        File.WriteAllText(store.SidecarPath(SlotId, "v1-corrupt"), "{broken");
        var upgraded = store.CommitHostSession(LivePath, SlotId, FingerprintV2, BaseTicks + 3);
        Assert.NotNull(upgraded);
        Assert.Equal(3, upgraded!.ProgressionEpoch);
        Assert.Equal(FingerprintV2, upgraded.ContentFingerprint);
    }

    [Fact]
    public void RecordPeerObservation_tracks_host_epoch_and_dirty_state()
    {
        var store = Store();
        WriteLive("shared-start");
        var initialLocal = store.CaptureLiveSnapshot(LivePath, SlotId, 0, SnapshotRole.Peer, BaseTicks)!.Value;

        // First observation without remote captures baseline.
        var baseline = store.RecordPeerObservation(initialLocal, null, Fingerprint, BaseTicks + 1);
        Assert.Equal(0, baseline.ProgressionEpoch);
        Assert.Equal(0, baseline.LastHostEpoch);
        Assert.Null(baseline.LastHostSha256);
        Assert.False(baseline.LocalDirty);

        // Host sends epoch 5 with same hash -> InSync, lastHostEpoch advances to 5.
        var hostEpoch5 = new SaveSnapshot(SlotId, initialLocal.Size, initialLocal.ModifiedUtcTicks, HashOf("shared-start"), 5, BaseTicks + 2, SnapshotRole.Host);
        var synced = store.RecordPeerObservation(initialLocal, hostEpoch5, Fingerprint, BaseTicks + 3);
        Assert.Equal(5, synced.LastHostEpoch);
        Assert.Equal(5, synced.ProgressionEpoch);
        Assert.Equal(hostEpoch5.Sha256, synced.LastHostSha256);
        Assert.False(synced.LocalDirty);

        // Stale host (epoch 3, different bytes) -> rejected, lastHostEpoch stays 5.
        var staleHost = new SaveSnapshot(SlotId, 10, 1, HashOf("stale"), 3, BaseTicks + 4, SnapshotRole.Host);
        var localAt5 = initialLocal;
        localAt5 = new SaveSnapshot(SlotId, initialLocal.Size, initialLocal.ModifiedUtcTicks, initialLocal.Sha256, 5, BaseTicks + 4, SnapshotRole.Peer);
        var afterStale = store.RecordPeerObservation(localAt5, staleHost, Fingerprint, BaseTicks + 5);
        Assert.Equal(5, afterStale.LastHostEpoch);
        Assert.Equal(hostEpoch5.Sha256, afterStale.LastHostSha256);

        // Peer autosaves locally -> localDirty becomes true.
        WriteLive("peer-autosaved");
        var dirtyLocal = store.CaptureLiveSnapshot(LivePath, SlotId, 5, SnapshotRole.Peer, BaseTicks + 6)!.Value;
        var hostEpoch6 = new SaveSnapshot(SlotId, 20, 2, HashOf("host-progressed"), 6, BaseTicks + 6, SnapshotRole.Host);
        var diverged = store.RecordPeerObservation(dirtyLocal, hostEpoch6, Fingerprint, BaseTicks + 7);
        Assert.True(diverged.LocalDirty);
        Assert.Equal(5, diverged.LastHostEpoch); // not advanced on Diverged!

        // If peer aligns back to host bytes (InSync), localDirty clears.
        WriteLive("host-progressed");
        var alignedLocal = store.CaptureLiveSnapshot(LivePath, SlotId, 5, SnapshotRole.Peer, BaseTicks + 8)!.Value;
        var recovered = store.RecordPeerObservation(alignedLocal, hostEpoch6, Fingerprint, BaseTicks + 9);
        Assert.False(recovered.LocalDirty);
        Assert.Equal(6, recovered.LastHostEpoch);
        Assert.Equal(HashOf("host-progressed"), recovered.BaselineSha256);
    }

    [Fact]
    public void EvaluatePeerHandshake_enforces_dirty_both_diverged_rule()
    {
        var store = Store();
        var local = new SaveSnapshot(SlotId, 100, 1, HashOf("local"), 4, BaseTicks, SnapshotRole.Peer);
        var hostHigher = new SaveSnapshot(SlotId, 120, 2, HashOf("host"), 5, BaseTicks, SnapshotRole.Host);
        var peerHigher = new SaveSnapshot(SlotId, 120, 2, HashOf("peer"), 5, BaseTicks, SnapshotRole.Peer);
        var hostLower = new SaveSnapshot(SlotId, 120, 2, HashOf("host-old"), 3, BaseTicks, SnapshotRole.Host);
        var hostSameHash = new SaveSnapshot(SlotId, 100, 1, HashOf("local"), 2, BaseTicks, SnapshotRole.Host);
        var otherSlot = new SaveSnapshot("data002Slot.bin", 100, 1, HashOf("local"), 5, BaseTicks, SnapshotRole.Host);

        Assert.Equal(SnapshotVerdict.Unknown, store.EvaluatePeerHandshake(null, hostHigher, false));
        Assert.Equal(SnapshotVerdict.Unknown, store.EvaluatePeerHandshake(local, null, true));
        Assert.Equal(SnapshotVerdict.Reject, store.EvaluatePeerHandshake(local, otherSlot, false));
        Assert.Equal(SnapshotVerdict.Accept, store.EvaluatePeerHandshake(local, hostSameHash, localDirty: true));

        // Clean local accepts higher host epoch, rejects higher peer epoch, rejects lower host epoch.
        Assert.Equal(SnapshotVerdict.Accept, store.EvaluatePeerHandshake(local, hostHigher, localDirty: false));
        Assert.Equal(SnapshotVerdict.Reject, store.EvaluatePeerHandshake(local, peerHigher, localDirty: false));
        Assert.Equal(SnapshotVerdict.Reject, store.EvaluatePeerHandshake(local, hostLower, localDirty: false));

        // Dirty local + higher host epoch + different hash => Diverged (never silent Accept).
        Assert.Equal(SnapshotVerdict.Diverged, store.EvaluatePeerHandshake(local, hostHigher, localDirty: true));
        // Dirty local + stale host epoch => Reject.
        Assert.Equal(SnapshotVerdict.Reject, store.EvaluatePeerHandshake(local, hostLower, localDirty: true));
    }

    [Fact]
    public void BackupSlot_writes_to_backups_folder_and_deduplicates_identical_hashes()
    {
        var store = Store();
        WriteLive("DSSS-backup-one");
        var sha1 = HashOf("DSSS-backup-one");

        using var openHandle = new FileStream(LivePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var backup1 = store.BackupSlot(LivePath, SlotId, sha1, BaseTicks);

        Assert.StartsWith(store.BackupsDirectory, backup1, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(backup1));
        Assert.EndsWith("-" + sha1.Substring(0, 8) + ".bin", backup1, StringComparison.Ordinal);
        Assert.Equal("DSSS-backup-one", File.ReadAllText(backup1));

        // Second call at a different timestamp with the same hash deduplicates.
        var backup2 = store.BackupSlot(LivePath, SlotId, sha1.ToUpperInvariant(), BaseTicks + TimeSpan.TicksPerMinute);
        Assert.Equal(backup1, backup2);
        Assert.Single(Directory.GetFiles(store.BackupsDirectory, "*.bin"));

        openHandle.Dispose();

        // Different content produces a second backup.
        WriteLive("DSSS-backup-two");
        var sha2 = HashOf("DSSS-backup-two");
        var backup3 = store.BackupSlot(LivePath, SlotId, sha2, BaseTicks + TimeSpan.TicksPerMinute);
        Assert.NotEqual(backup1, backup3);
        Assert.Equal(2, Directory.GetFiles(store.BackupsDirectory, "*.bin").Length);
        Assert.Equal("DSSS-backup-two", File.ReadAllText(backup3));
    }

    [Fact]
    public void BackupSlot_throws_on_missing_file_or_hash_mismatch()
    {
        var store = Store();
        Assert.Throws<FileNotFoundException>(() => store.BackupSlot(LivePath, SlotId, HashOf("missing"), BaseTicks));

        WriteLive("actual-bytes");
        Assert.Throws<IOException>(() => store.BackupSlot(LivePath, SlotId, HashOf("wrong-bytes"), BaseTicks));
        Assert.False(Directory.Exists(store.BackupsDirectory) && Directory.GetFiles(store.BackupsDirectory).Length > 0);
    }

    [Fact]
    public void SaveMetaCodec_round_trips_and_rejects_malformed_packets()
    {
        var snapshot = new SaveSnapshot(
            SlotId,
            3317100,
            638000000000000000,
            "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
            42,
            BaseTicks,
            SnapshotRole.Host);

        var bytes = SaveMetaCodec.Encode(snapshot, Fingerprint);
        Assert.Equal(SaveMetaCodec.Magic, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0, 2)));
        Assert.Equal(SaveMetaCodec.Version, bytes[2]);
        Assert.Equal((byte)SnapshotRole.Host, bytes[3]);

        Assert.True(SaveMetaCodec.TryDecode(bytes, out var decoded, out var decodedFp, BaseTicks + 99));
        Assert.Equal(snapshot.SlotId, decoded.SlotId);
        Assert.Equal(snapshot.Size, decoded.Size);
        Assert.Equal(snapshot.ModifiedUtcTicks, decoded.ModifiedUtcTicks);
        Assert.Equal(snapshot.Sha256, decoded.Sha256);
        Assert.Equal(snapshot.ProgressionEpoch, decoded.ProgressionEpoch);
        Assert.Equal(SnapshotRole.Host, decoded.Role);
        Assert.Equal(BaseTicks + 99, decoded.CapturedUtcTicks);
        Assert.Equal(Fingerprint, decodedFp);

        // Truncated prefixes fail cleanly.
        for (var len = 0; len < bytes.Length; len++)
        {
            Assert.False(SaveMetaCodec.TryDecode(bytes.AsSpan(0, len), out _, out _));
        }

        // Trailing garbage fails.
        var withTrailing = new byte[bytes.Length + 1];
        bytes.CopyTo(withTrailing, 0);
        Assert.False(SaveMetaCodec.TryDecode(withTrailing, out _, out _));

        // Bad magic.
        var badMagic = (byte[])bytes.Clone();
        badMagic[0] ^= 0xFF;
        Assert.False(SaveMetaCodec.TryDecode(badMagic, out _, out _));

        // Bad version.
        var badVersion = (byte[])bytes.Clone();
        badVersion[2] = 2;
        Assert.False(SaveMetaCodec.TryDecode(badVersion, out _, out _));

        // Bad role.
        var badRole = (byte[])bytes.Clone();
        badRole[3] = 2;
        Assert.False(SaveMetaCodec.TryDecode(badRole, out _, out _));

        // Negative epoch.
        var badEpoch = (byte[])bytes.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(badEpoch.AsSpan(4, 8), -1);
        Assert.False(SaveMetaCodec.TryDecode(badEpoch, out _, out _));

        // Null array.
        Assert.False(SaveMetaCodec.TryDecode((byte[]?)null, out _, out _));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
