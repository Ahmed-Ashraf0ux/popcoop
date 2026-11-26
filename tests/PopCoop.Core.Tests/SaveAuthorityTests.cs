using System.Text;
using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class SaveAuthorityTests
{
    private const string Slot = "data001Slot.bin";
    private const long Size = 3317100;
    private const long Mtime = 638000000000000000;
    private const long Captured = 638000000000000001;

    private static string Hash(char c) => new(c, 64);

    private static SaveSnapshot Snapshot(
        string hash,
        long epoch,
        SnapshotRole role = SnapshotRole.Host,
        string slot = Slot,
        long captured = Captured)
        => new(slot, Size, Mtime, hash, epoch, captured, role);

    private static SaveSnapshot Host(string hash, long epoch) => Snapshot(hash, epoch, SnapshotRole.Host);

    private static SaveSnapshot Peer(string hash, long epoch) => Snapshot(hash, epoch, SnapshotRole.Peer);

    [Fact]
    public void Sha256_of_known_bytes_is_lowercase_hex()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                     SaveAuthority.ComputeSha256(Array.Empty<byte>()));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                     SaveAuthority.ComputeSha256(Encoding.UTF8.GetBytes("abc")));
    }

    [Fact]
    public void Sha256_of_stream_matches_bytes()
    {
        var bytes = Encoding.UTF8.GetBytes("popcoop save authority");

        using var stream = new MemoryStream(bytes);

        Assert.Equal(SaveAuthority.ComputeSha256(bytes), SaveAuthority.ComputeSha256(stream));
    }

    [Fact]
    public void Identical_hash_is_in_sync()
    {
        var local = Host(Hash('a'), 7);
        var remote = Peer(Hash('a'), 3);

        Assert.Equal(SaveComparison.InSync, SaveAuthority.Compare(local, remote));
    }

    [Fact]
    public void Hash_differs_with_equal_epoch_is_diverged()
    {
        var local = Host(Hash('a'), 7);
        var remote = Peer(Hash('b'), 7);

        Assert.Equal(SaveComparison.Diverged, SaveAuthority.Compare(local, remote));
        Assert.Equal(SnapshotVerdict.Diverged, SaveAuthority.Decide(local, remote));
    }

    [Fact]
    public void Lower_epoch_is_rejected()
    {
        var current = Host(Hash('a'), 7);
        var olderHost = Host(Hash('b'), 6);
        var olderPeer = Peer(Hash('b'), 6);

        Assert.Equal(SnapshotVerdict.Reject, SaveAuthority.Decide(current, olderHost));
        Assert.Equal(SnapshotVerdict.Reject, SaveAuthority.Decide(current, olderPeer));
    }

    [Fact]
    public void Higher_host_epoch_is_accepted()
    {
        var current = Peer(Hash('a'), 7);
        var newerHost = Host(Hash('b'), 8);

        Assert.Equal(SnapshotVerdict.Accept, SaveAuthority.Decide(current, newerHost));
    }

    [Fact]
    public void Higher_peer_epoch_is_rejected()
    {
        var current = Host(Hash('a'), 7);
        var newerPeer = Peer(Hash('b'), 8);

        Assert.Equal(SnapshotVerdict.Reject, SaveAuthority.Decide(current, newerPeer));
    }

    [Fact]
    public void Identical_hash_wins_even_with_a_lower_epoch()
    {
        var current = Peer(Hash('a'), 7);
        var staleButIdentical = Host(Hash('a'), 2);

        Assert.Equal(SnapshotVerdict.Accept, SaveAuthority.Decide(current, staleButIdentical));
    }

    [Fact]
    public void Missing_snapshot_is_unknown_but_first_snapshot_is_acceptable()
    {
        var snapshot = Host(Hash('a'), 1);

        Assert.Equal(SaveComparison.Unknown, SaveAuthority.Compare(null, snapshot));
        Assert.Equal(SaveComparison.Unknown, SaveAuthority.Compare(snapshot, null));
        Assert.Equal(SaveComparison.Unknown, SaveAuthority.Compare(null, null));
        Assert.Equal(SnapshotVerdict.Unknown, SaveAuthority.Decide(snapshot, null));
        Assert.Equal(SnapshotVerdict.Accept, SaveAuthority.Decide(null, snapshot));
    }

    [Fact]
    public void Different_slot_is_not_comparable()
    {
        var local = Snapshot(Hash('a'), 1, slot: "data001Slot.bin");
        var other = Snapshot(Hash('a'), 1, slot: "data002Slot.bin");

        Assert.Equal(SaveComparison.Unknown, SaveAuthority.Compare(local, other));
        Assert.Equal(SnapshotVerdict.Reject, SaveAuthority.Decide(local, other));
    }

    [Fact]
    public void Compare_reports_which_epoch_is_ahead()
    {
        Assert.Equal(SaveComparison.LocalAhead, SaveAuthority.Compare(Host(Hash('a'), 3), Host(Hash('b'), 2)));
        Assert.Equal(SaveComparison.RemoteAhead, SaveAuthority.Compare(Host(Hash('a'), 2), Host(Hash('b'), 3)));
    }

    [Fact]
    public void Metadata_round_trips_and_normalises_the_hash()
    {
        var snapshot = Snapshot(Hash('A'), 5, SnapshotRole.Peer);

        Assert.Equal(Slot, snapshot.SlotId);
        Assert.Equal(Size, snapshot.Size);
        Assert.Equal(Mtime, snapshot.ModifiedUtcTicks);
        Assert.Equal(Hash('a'), snapshot.Sha256);
        Assert.Equal(5, snapshot.ProgressionEpoch);
        Assert.Equal(Captured, snapshot.CapturedUtcTicks);
        Assert.Equal(SnapshotRole.Peer, snapshot.Role);
        Assert.False(snapshot.IsHost);
    }

    [Fact]
    public void Invalid_metadata_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => Snapshot(Hash('a'), 1, slot: " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SaveSnapshot(Slot, -1, Mtime, Hash('a'), 1, Captured, SnapshotRole.Host));
        Assert.Throws<ArgumentException>(() => new SaveSnapshot(Slot, Size, Mtime, "abc", 1, Captured, SnapshotRole.Host));
        Assert.Throws<ArgumentException>(() => new SaveSnapshot(Slot, Size, Mtime, Hash('g'), 1, Captured, SnapshotRole.Host));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SaveSnapshot(Slot, Size, Mtime, Hash('a'), -1, Captured, SnapshotRole.Host));
    }
}

public sealed class SaveImportTests : IDisposable
{
    private const string SlotFile = "data001Slot.bin";
    private const string ManifestFile = "sha256";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "popcoop-save-import-" + Guid.NewGuid().ToString("N"));

    public SaveImportTests()
    {
        Directory.CreateDirectory(LiveDir);
        Assert.StartsWith(Path.GetTempPath(), _root, StringComparison.OrdinalIgnoreCase);
    }

    private string LiveDir => Path.Combine(_root, "live");
    private string StagingDir => Path.Combine(_root, "staging");
    private string LivePath => Path.Combine(LiveDir, SlotFile);
    private string StagedPath => Path.Combine(StagingDir, SlotFile);
    private string ManifestPath => Path.Combine(StagingDir, ManifestFile);

    private SaveImporter Importer() => new(LiveDir, StagingDir);

    private static string HashOf(string text) => SaveAuthority.ComputeSha256(Encoding.UTF8.GetBytes(text));

    private void WriteLive(string text) => File.WriteAllText(LivePath, text);

    private void WriteStaging(string slotText, string manifestText)
    {
        Directory.CreateDirectory(StagingDir);
        File.WriteAllText(StagedPath, slotText);
        File.WriteAllText(ManifestPath, manifestText);
    }

    private string[] Backups() => Directory.GetFiles(LiveDir, SlotFile + ".popcoop-backup-*");

    [Fact]
    public void Export_writes_staging_manifest_and_only_reads_the_live_slot()
    {
        WriteLive("old-save");

        var result = Importer().Export();

        Assert.Equal(SaveImportStatus.Exported, result.Status);
        Assert.Equal(HashOf("old-save"), result.ExportedSha256);
        Assert.Equal(HashOf("old-save"), result.BaselineSha256);
        Assert.Equal("old-save", File.ReadAllText(StagedPath));
        var manifest = File.ReadAllText(ManifestPath);
        Assert.StartsWith(HashOf("old-save"), manifest);
        Assert.Contains("baseline=" + HashOf("old-save"), manifest);
        Assert.Equal("old-save", File.ReadAllText(LivePath));
        Assert.Empty(Backups());
    }

    [Fact]
    public void Export_refuses_cleanly_when_the_live_slot_is_missing()
    {
        var result = Importer().Export();

        Assert.Equal(SaveImportStatus.MissingLiveSlot, result.Status);
        Assert.False(Directory.Exists(StagingDir));
    }

    [Fact]
    public void Apply_replaces_the_live_slot_backs_it_up_and_deletes_staging()
    {
        WriteLive("old-save");
        WriteStaging("peer-save", HashOf("peer-save") + "\nbaseline=" + HashOf("old-save") + "\n");

        var result = Importer().Apply();

        Assert.Equal(SaveImportStatus.Applied, result.Status);
        Assert.Equal("peer-save", File.ReadAllText(LivePath));
        Assert.Equal(HashOf("old-save"), result.LiveSha256);
        Assert.Equal(HashOf("peer-save"), result.NewSha256);
        Assert.False(File.Exists(StagedPath));
        Assert.False(File.Exists(ManifestPath));
        var backups = Backups();
        Assert.Single(backups);
        Assert.Equal(result.BackupPath, backups[0]);
        Assert.Equal("old-save", File.ReadAllText(backups[0]));

        var second = Importer().Apply();

        Assert.Equal(SaveImportStatus.NoStaging, second.Status);
        Assert.Equal("peer-save", File.ReadAllText(LivePath));
        Assert.Single(Backups());
    }

    [Fact]
    public void Staging_hash_mismatch_leaves_the_live_slot_untouched()
    {
        WriteLive("old-save");
        WriteStaging("peer-save", HashOf("some-other-save") + "\n");

        Assert.Equal(SaveImportStatus.HashMismatch, Importer().Inspect().Status);
        Assert.Equal(SaveImportStatus.HashMismatch, Importer().Apply().Status);
        Assert.Equal("old-save", File.ReadAllText(LivePath));
        Assert.True(File.Exists(StagedPath));
        Assert.True(File.Exists(ManifestPath));
        Assert.Empty(Backups());
    }

    [Fact]
    public void Baseline_mismatch_leaves_the_live_slot_untouched()
    {
        WriteLive("changed-since-export");
        WriteStaging("peer-save", HashOf("peer-save") + "\nbaseline=" + HashOf("old-save") + "\n");

        Assert.Equal(SaveImportStatus.BaselineMismatch, Importer().Inspect().Status);
        Assert.Equal(SaveImportStatus.BaselineMismatch, Importer().Apply().Status);
        Assert.Equal("changed-since-export", File.ReadAllText(LivePath));
        Assert.True(File.Exists(StagedPath));
        Assert.Empty(Backups());
    }

    [Fact]
    public void Missing_baseline_accepts_any_current_live_slot()
    {
        WriteLive("whatever-is-there");
        WriteStaging("peer-save", HashOf("peer-save") + "\n\n");

        Assert.Equal(SaveImportStatus.Ready, Importer().Inspect().Status);
        Assert.Equal(SaveImportStatus.Applied, Importer().Apply().Status);
        Assert.Equal("peer-save", File.ReadAllText(LivePath));
    }

    [Fact]
    public void Missing_manifest_is_rejected()
    {
        Directory.CreateDirectory(StagingDir);
        File.WriteAllText(StagedPath, "peer-save");

        Assert.Equal(SaveImportStatus.BadManifest, Importer().Inspect().Status);
        Assert.Equal(SaveImportStatus.BadManifest, Importer().Apply().Status);
        Assert.Equal("peer-save", File.ReadAllText(StagedPath));
    }

    [Fact]
    public void Malformed_manifest_is_rejected()
    {
        WriteLive("old-save");
        WriteStaging("peer-save", "not-a-hash\n");

        Assert.Equal(SaveImportStatus.BadManifest, Importer().Inspect().Status);
        Assert.Equal(SaveImportStatus.BadManifest, Importer().Apply().Status);
        Assert.Equal("old-save", File.ReadAllText(LivePath));
    }

    [Fact]
    public void Wrong_slot_name_in_the_manifest_is_rejected()
    {
        WriteLive("old-save");
        WriteStaging("peer-save", HashOf("peer-save") + "  data002Slot.bin\n");

        Assert.Equal(SaveImportStatus.SlotNameMismatch, Importer().Inspect().Status);
        Assert.Equal(SaveImportStatus.SlotNameMismatch, Importer().Apply().Status);
        Assert.Equal("old-save", File.ReadAllText(LivePath));
    }

    [Fact]
    public void No_staging_directory_is_a_no_op()
    {
        WriteLive("old-save");

        Assert.Equal(SaveImportStatus.NoStaging, Importer().Inspect().Status);
        Assert.Equal(SaveImportStatus.NoStaging, Importer().Apply().Status);
        Assert.Equal("old-save", File.ReadAllText(LivePath));
        Assert.Empty(Backups());
    }

    [Fact]
    public void Missing_live_slot_is_a_no_op()
    {
        WriteStaging("peer-save", HashOf("peer-save") + "\n");

        Assert.Equal(SaveImportStatus.MissingLiveSlot, Importer().Inspect().Status);
        Assert.Equal(SaveImportStatus.MissingLiveSlot, Importer().Apply().Status);
        Assert.True(File.Exists(StagedPath));
        Assert.False(File.Exists(LivePath));
    }

    [Fact]
    public void A_second_apply_never_overwrites_an_existing_backup()
    {
        WriteLive("first-save");
        WriteStaging("second-save", HashOf("second-save") + "\nbaseline=" + HashOf("first-save") + "\n");
        Assert.Equal(SaveImportStatus.Applied, Importer().Apply().Status);

        WriteLive("third-save");
        WriteStaging("fourth-save", HashOf("fourth-save") + "\nbaseline=" + HashOf("third-save") + "\n");
        Assert.Equal(SaveImportStatus.Applied, Importer().Apply().Status);

        var backups = Backups();
        Assert.Equal(2, backups.Length);
        var contents = backups.Select(File.ReadAllText).ToArray();
        Assert.Contains("first-save", contents);
        Assert.Contains("third-save", contents);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }
}
