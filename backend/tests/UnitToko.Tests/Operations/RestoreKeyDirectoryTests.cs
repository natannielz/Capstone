using System.Security.Cryptography.X509Certificates;
using MongoDB.Bson;
using UnitToko.Platform.Identity;
using UnitToko.Platform.Integrity;
using UnitToko.Platform.Operations;
using UnitToko.Tests.Identity;

namespace UnitToko.Tests.Operations;

// J15/Q09: the key directories are part of the restore set. A restored copy must hold the same key files (hashes only in
// the manifest) and must still read what was protected before the backup; a missing or changed key directory fails.
public sealed class RestoreKeyDirectoryTests : IDisposable
{
    private const string Application = "UnitToko.RestoreKeyTests";
    private static readonly DateTimeOffset Captured = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
    private readonly IdentityRuntimeTests.RuntimeKeys source = new();
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "UnitToko-RestoreKeyTests", Guid.NewGuid().ToString("N"));
    private readonly string restored;
    private readonly X509Certificate2 certificate;
    private readonly string protectedValue;
    private readonly BsonDocument seal;

    public RestoreKeyDirectoryTests()
    {
        certificate = X509CertificateLoader.LoadPkcs12FromFile(source.CertificatePath, "synthetic-password", X509KeyStorageFlags.EphemeralKeySet);
        var protector = SessionPayloadProtector.CreatePersistent(source.Directory, Application, certificate);
        SealKeyRing.Provision(protector.Provider, source.Directory);
        protectedValue = protector.Protect(RestoreVerification.ProbePurpose, "synthetic-session");
        seal = ProvenanceSeal.Create(SealKeyRing.Load(protector.Provider, source.Directory), "restoreDrill", 1, "synthetic", new BsonArray(), new BsonArray(), Captured);
        // The restored copy keeps the same folder name in a new location, as a restore into a new environment would.
        restored = Path.Combine(scratch, "restore", Path.GetFileName(source.Directory));
        Directory.CreateDirectory(restored);
        foreach (var file in Directory.EnumerateFiles(source.Directory)) File.Copy(file, Path.Combine(restored, Path.GetFileName(file)));
    }

    public void Dispose()
    {
        certificate.Dispose(); source.Dispose();
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }

    private string Name => Path.GetFileName(source.Directory);
    private RestoreManifest Manifest(string keys) => new(RestoreVerification.Format, Captured, 0, [], [], RestoreVerification.DigestKeyDirectories([keys]));
    private IReadOnlyList<string> ReadBack() => RestoreVerification.ReadBack(restored, Application, certificate, protectedValue, "synthetic-session", seal);

    [Fact]
    public void An_exact_key_copy_verifies_clean_reads_protected_data_and_the_manifest_holds_no_key_bytes()
    {
        var expected = Manifest(source.Directory);

        Assert.Empty(RestoreVerification.Compare(expected, Manifest(restored)));
        Assert.Empty(ReadBack());
        var files = expected.KeyDirectories!.Single().Files.Select(file => file.Path).ToArray();
        Assert.Contains("synthetic.pfx", files);
        Assert.Contains("seal-current.txt", files);
        Assert.Contains(files, file => file.StartsWith("key-", StringComparison.Ordinal) && file.EndsWith(".xml", StringComparison.Ordinal));
        Assert.Contains(files, file => file.StartsWith("seal-key-", StringComparison.Ordinal));
        var json = System.Text.Json.JsonSerializer.Serialize(expected);
        foreach (var content in new[] { "encryptedSecret", "<key", Convert.ToBase64String(File.ReadAllBytes(source.CertificatePath)[..48]) })
            Assert.DoesNotContain(content, json);
    }

    [Fact]
    public void A_missing_key_directory_fails_verification_and_cannot_read_protected_data()
    {
        var expected = Manifest(source.Directory);
        Directory.Delete(restored, recursive: true);

        Assert.Equal(["key directory missing: " + Name + " (without it protected sessions, sign-in state and provenance seals cannot be read)"],
            RestoreVerification.Compare(expected, Manifest(restored)));
        Assert.Equal(["protected identity keys cannot be loaded from the restored key directory"], ReadBack());
    }

    [Fact]
    public void A_changed_key_directory_fails_verification_and_cannot_read_protected_data()
    {
        var expected = Manifest(source.Directory);
        // An older or partial key backup: the key ring is gone and the seal pointer names another key.
        foreach (var file in Directory.EnumerateFiles(restored, "key-*.xml")) File.Delete(file);
        File.WriteAllText(Path.Combine(restored, "seal-current.txt"), "20260101000000-00000000");

        var findings = RestoreVerification.Compare(expected, Manifest(restored));

        Assert.Contains("key file differs: " + Name + "/seal-current.txt", findings);
        Assert.Contains(findings, finding => finding.StartsWith("key file missing: " + Name + "/key-", StringComparison.Ordinal));
        Assert.Equal([
            "protected identity data cannot be read: the restored key ring lacks the key it was protected with",
            "provenance seal key ring cannot be read from the restored key directory",
        ], ReadBack());
    }

    [Fact]
    public void Key_directories_must_have_distinct_folder_names()
    {
        var other = Path.Combine(scratch, "other", Name);
        Directory.CreateDirectory(other);
        Assert.Throws<ArgumentException>(() => RestoreVerification.DigestKeyDirectories([source.Directory, other]));
    }
}
