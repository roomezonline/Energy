using EnergyMonitor.Application.Energy;

namespace EnergyMonitor.Tests;

/// <summary>
/// Pins the archive manifest: a whole exported anchor file must be sealed as a set, so deleting
/// or adding one device's line is detectable even though every remaining line is still valid.
/// </summary>
public class ArchiveManifestEngineTests
{
    private static readonly DateTime Created = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string Key = "test-anchor-key-0123456789";
    private static readonly string Hash = new('A', 64);

    private static readonly string[] Lines =
    {
        "anchor-v1|DEV-001|" + new string('1', 64) + "|638000000000000000|10|639028656000000000|" + new string('S', 64),
        "anchor-v1|DEV-002|" + new string('2', 64) + "|638000000000000001|20|639028656000000001|" + new string('T', 64)
    };

    [Fact]
    public void Payload_IsStable()
    {
        Assert.Equal(
            "archive-v1|2|2|" + Hash + "|639028656000000000",
            ArchiveManifestEngine.BuildPayload(2, 2, Hash, Created));
    }

    [Fact]
    public void Signature_Verifies()
    {
        var sig = ArchiveManifestEngine.Sign(2, 2, Hash, Created, Key);

        Assert.Equal(64, sig.Length);
        Assert.True(ArchiveManifestEngine.Verify(2, 2, Hash, Created, sig, Key));
    }

    [Theory]
    [InlineData(1, 2, 0)]   // a device line was removed
    [InlineData(3, 2, 0)]   // a device was added
    [InlineData(2, 1, 0)]   // a line was removed
    [InlineData(2, 3, 0)]   // a line was added
    [InlineData(2, 2, 1)]   // different export time
    public void ChangedManifest_FailsVerification(int devices, int lines, int createdShiftMinutes)
    {
        var sig = ArchiveManifestEngine.Sign(2, 2, Hash, Created, Key);

        Assert.False(ArchiveManifestEngine.Verify(
            devices, lines, Hash, Created.AddMinutes(createdShiftMinutes), sig, Key));
    }

    [Fact]
    public void ChangedLineHash_FailsVerification()
    {
        var sig = ArchiveManifestEngine.Sign(2, 2, Hash, Created, Key);

        Assert.False(ArchiveManifestEngine.Verify(2, 2, new string('B', 64), Created, sig, Key));
    }

    [Fact]
    public void WrongKey_FailsVerification()
    {
        var sig = ArchiveManifestEngine.Sign(2, 2, Hash, Created, Key);

        Assert.False(ArchiveManifestEngine.Verify(2, 2, Hash, Created, sig, "another-key"));
    }

    [Fact]
    public void LinesHash_ChangesWhenALineIsRemovedOrEdited()
    {
        var full = ArchiveManifestEngine.ComputeLinesHash(Lines);
        var removed = ArchiveManifestEngine.ComputeLinesHash(Lines.Take(1));
        var edited = ArchiveManifestEngine.ComputeLinesHash(new[] { Lines[0], Lines[1] + "x" });

        Assert.Equal(64, full.Length);
        Assert.NotEqual(full, removed);
        Assert.NotEqual(full, edited);
    }

    [Fact]
    public void LinesHash_IsIndependentOfOperatingSystemNewlines()
    {
        // The contract is LF-delimited, so recomputation on Linux/Windows matches.
        var expected = ArchiveManifestEngine.ComputeLinesHash(new[] { "a", "b" });

        using var sha = System.Security.Cryptography.SHA256.Create();
        var manual = Convert.ToHexString(
            sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes("a\nb\n")));

        Assert.Equal(manual, expected);
    }

    [Fact]
    public void ManifestLine_IsACommentWithSixFields()
    {
        var line = ArchiveManifestEngine.BuildLine(2, 2, Hash, Created, new string('S', 64));

        Assert.StartsWith("# archive-v1|", line);
        Assert.Equal(6, line.Split('|').Length);
        // Anchor readers skip it; the payload itself never contains the leading "# ".
        Assert.DoesNotContain("# ", ArchiveManifestEngine.BuildPayload(2, 2, Hash, Created));
    }

    [Fact]
    public void SqlRoundTrip_KindIsLost_SignatureStillVerifies()
    {
        var sig = ArchiveManifestEngine.Sign(2, 2, Hash, Created, Key);
        var fromFile = DateTime.SpecifyKind(Created, DateTimeKind.Unspecified);

        Assert.True(ArchiveManifestEngine.Verify(2, 2, Hash, fromFile, sig, Key));
    }
}
