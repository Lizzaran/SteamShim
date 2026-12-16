using System.Security.Cryptography;

public sealed partial class DemoTests
{
    private string SampleFile => Path.Combine(root.FullName, "sample.txt");

    private static string PublicKey(ECDsa key)
    {
        var point = key.ExportParameters(false).Q;
        return $"{Convert.ToBase64String(point.X!)}.{Convert.ToBase64String(point.Y!)}";
    }

    private string WriteSignedSample()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] data = "sample data"u8.ToArray();
        File.WriteAllBytes(SampleFile, data);
        File.WriteAllText(SampleFile + ".sha256", Convert.ToHexString(SHA256.HashData(data)));
        File.WriteAllBytes(SampleFile + ".sig", key.SignData(data, HashAlgorithmName.SHA256));
        return PublicKey(key);
    }

    private void CheckSample(string publicKey, string hash, string signature)
    {
        using var package = new PackageFiles();
        var result = package.CheckExecutable(SampleFile, publicKey);
        Check(result == (hash, signature), $"Expected ({hash}, {signature}), got {result}");
    }

    [TestMethod]
    public void MissingAndUnreadableFilesAreDistinct()
    {
        using var package = new PackageFiles();
        Check(package.CheckHash(SampleFile, "") == "missing", "Missing library");
        CheckSample("", "missing", "notChecked");
        using var locked = File.Open(SampleFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        Check(package.CheckHash(SampleFile, "") == "unreadable", "Locked library");
        CheckSample("", "unreadable", "notChecked");
    }

    [TestMethod]
    public void VerifiedFilesStayReadOnlyUntilReleased()
    {
        var key = WriteSignedSample();
        using (var files = new PackageFiles())
        {
            Check(files.CheckExecutable(SampleFile, key) == ("match", "valid"), "Valid signed sample");
            foreach (var path in new[] { SampleFile, SampleFile + ".sig", SampleFile + ".sha256" })
            {
                Check(File.ReadAllBytes(path).Length > 0, "Other readers can inspect the package");
                Throws<IOException>(
                    () => File.OpenWrite(path).Dispose(),
                    $"Write blocked for {Path.GetFileName(path)}"
                );
                Throws<IOException>(() => File.Delete(path), $"Delete blocked for {Path.GetFileName(path)}");
            }
        }
        foreach (var file in root.GetFiles())
            file.Delete();
        Check(root.GetFiles().Length == 0, "All handles released by Dispose");
    }

    [TestMethod]
    public void HashAndSignatureAreCheckedIndependently()
    {
        var key = WriteSignedSample();
        var expected = File.ReadAllText(SampleFile + ".sha256");
        using (var files = new PackageFiles())
            Check(files.CheckHash(SampleFile, expected) == "match", "Matching library");
        File.Delete(SampleFile + ".sha256");
        CheckSample(key, "missing", "valid");
        File.WriteAllText(SampleFile + ".sha256", expected.PadRight(129));
        CheckSample(key, "mismatch", "valid");
        File.WriteAllText(SampleFile + ".sha256", expected.ToLowerInvariant() + Environment.NewLine);
        CheckSample(key, "match", "valid");
        File.AppendAllText(SampleFile, "changed");
        using (var files = new PackageFiles())
            Check(files.CheckHash(SampleFile, expected) == "mismatch", "Library contents changed");
        CheckSample(key, "mismatch", "invalid");
        File.WriteAllText(
            SampleFile + ".sha256",
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(SampleFile)))
        );
        CheckSample(key, "match", "invalid");
    }

    [TestMethod]
    public void SignatureRequiresCorrectKeyAndExactLength()
    {
        var key = WriteSignedSample();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CheckSample(PublicKey(other), "match", "invalid");
        CheckSample("malformed", "match", "invalid");
        CheckSample("!!!.!!!", "match", "invalid");
        var path = SampleFile + ".sig";
        var signature = File.ReadAllBytes(path);
        File.WriteAllBytes(path, signature[..^1]);
        CheckSample(key, "match", "invalid");
        File.WriteAllBytes(path, [.. signature, 0]);
        CheckSample(key, "match", "invalid");
        File.Delete(path);
        CheckSample(key, "match", "missing");
    }

    [TestMethod]
    public void LockedSidecarsDoNotHideOtherResults()
    {
        var key = WriteSignedSample();
        using (File.Open(SampleFile + ".sig", FileMode.Open, FileAccess.Read, FileShare.None))
            CheckSample(key, "match", "unreadable");
        using (File.Open(SampleFile + ".sha256", FileMode.Open, FileAccess.Read, FileShare.None))
            CheckSample(key, "unreadable", "valid");
        CheckSample(key, "match", "valid");
    }

    [TestMethod]
    public void PublishedBuildRequiresSignatureAndControlFlowGuard()
    {
        var release = Development with { Executable = "match", Signature = "valid" };
        Check(release.Evaluate(nativeAot: true, signedBuild: true) == null, "Complete native package");
        Check(release.Evaluate(nativeAot: true, signedBuild: false) == "buildType", "Missing publish key");
        Check(
            release.Evaluate(nativeAot: false, signedBuild: true) == "buildType",
            "Managed publish rejected"
        );
        Check(
            Development.Evaluate(nativeAot: true, signedBuild: true) == "executable",
            "No development fallback"
        );
        var unsigned = release with { Signature = "missing" };
        Check(unsigned.Evaluate(nativeAot: true, signedBuild: true) == "signature", "Missing signature");
        var noGuard = release with { Windows = release.Windows with { ControlFlowGuard = false } };
        Check(
            noGuard.Evaluate(nativeAot: true, signedBuild: true) == "controlFlowGuard",
            "CFG required for release"
        );
    }

    [TestMethod]
    public void OnlyVerifiedGraphicsCanDisplayStartupErrors()
    {
        var noSteam = Development with { SteamApi = "missing" };
        Check(
            noSteam is { Failure: "steamApi", CanRender: true, Passed: false },
            "Verified diagnostic window"
        );
        var noGraphics = noSteam with { Raylib = "unreadable" };
        Check(noGraphics is { Failure: "raylib", CanRender: false }, "Missing graphics blocks rendering");
        var badSignature = noSteam with { Signature = "invalid" };
        Check(badSignature is { Failure: "signature", CanRender: false }, "Signature failure takes priority");
        var policy = Development with { Windows = Development.Windows with { PreferSystem32 = false } };
        Check(policy is { Failure: "dllRestrictions", CanRender: false }, "Incomplete process policy");
    }

    [TestMethod]
    public void DevelopmentRunRequiresBothLibrariesAndAllDllRestrictions()
    {
        Check(Development.Passed, "Valid development setup");
        Check(!(Development with { SteamApi = "missing" }).Passed, "Missing Steam library");
        Check(!(Development with { Raylib = "mismatch" }).Passed, "Incorrect graphics library");
        var windows = Development.Windows;
        foreach (
            var policy in new[]
            {
                windows with
                {
                    RestrictedDllSearch = false,
                },
                windows with
                {
                    BlockRemoteImages = false,
                },
                windows with
                {
                    BlockLowIntegrityImages = false,
                },
                windows with
                {
                    PreferSystem32 = false,
                },
                windows with
                {
                    LegacyExtensionsDisabled = false,
                },
            }
        )
            Check(!(Development with { Windows = policy }).Passed, $"Incomplete DLL restrictions: {policy}");
    }
}
