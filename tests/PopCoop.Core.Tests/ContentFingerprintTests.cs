using PopCoop.Core;
using Xunit;

namespace PopCoop.Core.Tests;

public class ContentFingerprintTests
{
    private const string Exe = "2021.3.29f1";
    private const string Metadata = "2AE4DE8555F2A477535C43800E63A9D33517730087D12ECAC1600DFED2C27AF3";
    private const string Catalog = "FA246427B422129414563293EFD929C49277C49846B5396A21D78959EAE51CC5";

    [Fact]
    public void Golden_vector_matches_this_build()
    {
        var fingerprint = ContentFingerprint.Compute(Exe, Metadata, Catalog);

        Assert.Equal("v1-1184cca478c23412", fingerprint);
    }

    [Fact]
    public void Different_catalog_changes_fingerprint()
    {
        var other = "FA246427B422129414563293EFD929C49277C49846B5396A21D78959EAE51CC6";

        Assert.NotEqual(ContentFingerprint.Compute(Exe, Metadata, Catalog),
                        ContentFingerprint.Compute(Exe, Metadata, other));
    }

    [Fact]
    public void Different_game_version_changes_fingerprint()
    {
        Assert.NotEqual(ContentFingerprint.Compute(Exe, Metadata, Catalog),
                        ContentFingerprint.Compute("2021.3.30f1", Metadata, Catalog));
    }

    [Fact]
    public void Hash_case_does_not_change_fingerprint()
    {
        Assert.Equal(ContentFingerprint.Compute(Exe, Metadata, Catalog),
                     ContentFingerprint.Compute(Exe, Metadata.ToLowerInvariant(), Catalog.ToLowerInvariant()));
    }

    [Fact]
    public void Missing_input_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => ContentFingerprint.Compute("", Metadata, Catalog));
        Assert.Throws<ArgumentException>(() => ContentFingerprint.Compute(Exe, "", Catalog));
        Assert.Throws<ArgumentException>(() => ContentFingerprint.Compute(Exe, Metadata, null!));
    }
}
