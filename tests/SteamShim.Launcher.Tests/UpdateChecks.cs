using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher;
using SteamShim.Updates;

public sealed partial class LauncherTests
{
    private sealed class ReleaseHandler(string tag = "v1.10.0", bool preview = false) : HttpMessageHandler
    {
        internal readonly List<Uri> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token
        )
        {
            Requests.Add(request.RequestUri!);
            var json = $$"""
                {"tag_name":"{{tag}}","draft":false,"prerelease":{{(
                    preview ? "true" : "false"
                )}},"body":"Changes",
                "assets":[{"name":"unrelated.zip","size":10},{"name":"SteamShim-1.10.0-win.zip","size":500}]}
                """;
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }
            );
        }
    }

    [TestMethod]
    public async Task DiscoveryNeverDownloadsAnAsset()
    {
        var handler = new ReleaseHandler();
        using var github = new GitHubReleases(handler);
        var release = await github.LatestAsync(default);
        Check(
            handler.Requests
                is [{ AbsoluteUri: "https://api.github.com/repos/Lizzaran/SteamShim/releases/latest" }],
            "discovery only requests the GitHub metadata"
        );
        Check(
            release.Version > new Version(1, 9, 0) && release.Notes == "Changes" && release.Size == 500,
            "select the exact portable release asset with numeric version comparison"
        );
        foreach (
            var invalid in new[] { new ReleaseHandler("v1.10.0-beta.1"), new ReleaseHandler(preview: true) }
        )
        {
            using var client = new GitHubReleases(invalid);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => client.LatestAsync(default));
        }
    }

    [TestMethod]
    public async Task UpdateHandoffWaitsForNormalLauncherExit()
    {
        var id = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(
            "SteamShim.Update." + id,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connection = UpdateHandoff.ConnectAsync(id, timeout.Token);
        await pipe.WaitForConnectionAsync(timeout.Token);
        using (var approval = new BinaryWriter(pipe, Encoding.UTF8, leaveOpen: true))
        {
            approval.Write(Environment.ProcessId);
            approval.Write(1);
            approval.Write(10);
            approval.Write(3);
        }
        using var handoff = await connection;
        Check(handoff.Approved == new Version(1, 10, 3), "the approval is bound to the displayed release");
        var closing = handoff.RequestCloseAsync(timeout.Token);
        var ready = new byte[1];
        await pipe.ReadExactlyAsync(ready, timeout.Token);
        Check(ready[0] == 1 && !closing.IsCompleted, "asking to close does not authorize file replacement");
        timeout.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => closing);
    }

    [TestMethod]
    public void UpdateDecisionsSurviveRestart()
    {
        var path = Path.Combine(root.FullName, "updates.json");
        var now = DateTimeOffset.UtcNow;
        var installed = new Version(1, 1, 0);
        var newer = new Version(1, 2, 0);
        var settings = UpdatePreferences.Load(path);
        Check(
            settings.Due(now) && settings.ShouldPrompt(installed, newer, false),
            "default prompts for upgrades"
        );
        Check(
            !settings.ShouldPrompt(installed, installed, true)
                && !settings.ShouldPrompt(newer, installed, true),
            "no downgrade prompt"
        );
        settings = settings with { LastCheck = now, Available = newer.ToString() };
        settings.Save(path);
        settings = UpdatePreferences.Load(path);
        Check(
            !settings.Due(now.AddHours(11))
                && settings.Due(now.AddHours(12))
                && settings.Available == "1.2.0",
            "later retains the indicator and throttles startup checks"
        );
        (settings with { Skipped = "1.2.0" }).Save(path);
        settings = UpdatePreferences.Load(path);
        Check(
            !settings.ShouldPrompt(installed, newer, false)
                && settings.ShouldPrompt(installed, newer, true)
                && settings.ShouldPrompt(installed, new Version(1, 2, 1), false),
            "skip only this version until manual check"
        );
        (settings with { CheckOnStartup = false }).Save(path);
        Check(!UpdatePreferences.Load(path).Due(now.AddDays(1)), "disabled checks stay disabled");
    }

    private static byte[] CreateZip(string? extra = null, string? omit = null)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in UpdatePackage.Names)
            {
                if (name == omit)
                    continue;
                var content = Encoding.UTF8.GetBytes("updated " + name);
                using var output = zip.CreateEntry(name).Open();
                output.Write(content);
            }
            if (extra != null)
            {
                using var output = zip.CreateEntry(extra).Open();
                output.WriteByte(1);
            }
        }
        return stream.ToArray();
    }

    private static Release ReleaseFor(byte[] zip, string version = "1.2.0") =>
        new(Version.Parse(version), "", zip.Length);

    [TestMethod]
    public void UpdatePackageRejectsTamperingAndForeignFiles()
    {
        var zip = CreateZip();
        var release = ReleaseFor(zip);
        var package = UpdatePackage.Load(release, zip);
        Check(
            package.Version == release.Version && package.Files.Count == UpdatePackage.Names.Length,
            "full package"
        );
        Throws<InvalidDataException>(
            () => UpdatePackage.Load(release with { Size = zip.Length + 1 }, zip),
            "wrong archive size"
        );
        var truncated = zip[..^2];
        Throws<InvalidDataException>(
            () => UpdatePackage.Load(ReleaseFor(truncated), truncated),
            "truncated ZIP"
        );
        var incomplete = CreateZip(omit: UpdatePackage.Launcher);
        Throws<InvalidDataException>(
            () => UpdatePackage.Load(ReleaseFor(incomplete), incomplete),
            "incomplete ZIP"
        );
        foreach (var extra in new[] { "../bad.exe", "game.ini", UpdatePackage.Launcher })
        {
            var bad = CreateZip(extra);
            Throws<InvalidDataException>(
                () => UpdatePackage.Load(ReleaseFor(bad), bad),
                "unexpected or duplicate path"
            );
        }
    }

    private sealed class AssetHandler(byte[] zip) : HttpMessageHandler
    {
        internal readonly List<Uri> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken token
        )
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) }
            );
        }
    }

    [TestMethod]
    public async Task ReleaseDownloadNeedsOnlyTheZipAsset()
    {
        var zip = CreateZip();
        var release = ReleaseFor(zip);
        var handler = new AssetHandler(zip);
        using var github = new GitHubReleases(handler);
        var package = await github.DownloadAsync(release, new Progress<double>(), default);
        Check(
            package.Version == release.Version && package.Files.Count == UpdatePackage.Names.Length,
            "download a complete package without a manifest or signature"
        );
        Check(
            handler.Requests
                is [
                    {
                        AbsoluteUri: "https://github.com/Lizzaran/SteamShim/releases/download/v1.2.0/SteamShim-1.2.0-win.zip"
                    },
                ],
            "only the release ZIP is downloaded"
        );
    }

    [TestMethod]
    public void UpdatePreservesUserFilesAndRepairsProgramFiles()
    {
        var zip = CreateZip();
        var package = UpdatePackage.Load(ReleaseFor(zip), zip);
        var install = new Installation(root.FullName);
        var ini = Path.Combine(root.FullName, UpdatePackage.Ini);
        var foreign = Path.Combine(root.FullName, "another.exe");
        File.WriteAllText(ini, "my settings");
        File.WriteAllText(foreign, "foreign");
        File.WriteAllText(install.Updater, "old");
        using (File.Open(install.Updater, FileMode.Open, FileAccess.Read, FileShare.Read))
            Throws<IOException>(
                () => install.Install(package, new Version(1, 1, 0)),
                "locked binaries defer installation"
            );
        Check(!File.Exists(install.Launcher) && !install.Interrupted, "no partial installation when locked");
        Throws<InvalidDataException>(
            () => install.Install(package, new Version(2, 0, 0)),
            "refuse downgrades"
        );
        Check(install.Install(package, new Version(1, 1, 0)) == 9, "install all binaries including updater");
        Check(
            File.ReadAllText(ini) == "my settings" && File.ReadAllText(foreign) == "foreign",
            "user files untouched"
        );
        var current = new Version(1, 2, 0);
        Check(install.Install(package, current) == 0, "verifying unchanged files has no effect");
        File.Delete(install.Launcher);
        File.WriteAllText(Path.Combine(root.FullName, "x86/SteamShim.dll"), "corrupt");
        Check(
            install.Install(package, current) == 2 && File.Exists(install.Launcher),
            "restore missing and damaged files"
        );
        File.Delete(ini);
        Check(install.Install(package, current) == 1 && File.Exists(ini), "create missing default INI");
        Check(!install.Interrupted && !root.EnumerateFiles("*.bak").Any(), "commit removes recovery files");
    }

    [TestMethod]
    public void UpdateRollsBackWhenAWriteFailsAfterReplacingFiles()
    {
        var zip = CreateZip();
        var package = UpdatePackage.Load(ReleaseFor(zip), zip);
        var install = new Installation(root.FullName);
        var loader = Path.Combine(root.FullName, "SteamShim.Loader.exe");
        var obstruction = Path.Combine(root.FullName, "x86");
        File.WriteAllText(loader, "original loader");
        // Creating x86/ fails after the top-level files have already been written.
        File.WriteAllText(obstruction, "keep this file");

        Throws<IOException>(() => install.Install(package, new Version(1, 1, 0)), "blocked x86 directory");
        Check(File.ReadAllText(loader) == "original loader", "restore replaced program files");
        Check(File.ReadAllText(obstruction) == "keep this file", "preserve unrelated files");
        Check(!File.Exists(Path.Combine(root.FullName, "SteamShim.dll")), "remove newly created files");
        Check(!install.Interrupted && !root.EnumerateFiles("*.bak").Any(), "finish rollback");
        File.Delete(obstruction);
        Check(install.Install(package, new Version(1, 1, 0)) == 10, "retry after rollback");
    }

    [TestMethod]
    public void UpdateCannotOverwriteDevelopmentBundles()
    {
        var zip = CreateZip();
        var install = new Installation(root.FullName);
        var bundle = root.CreateSubdirectory("bundle");
        File.WriteAllText(Path.Combine(bundle.FullName, "SteamShim.Loader.exe"), "dev");
        Check(install.IsDevelopment, "recognize development layout");
        Throws<IOException>(
            () => install.Install(UpdatePackage.Load(ReleaseFor(zip), zip), new Version(1, 1, 0)),
            "no flat install over development build"
        );
        Check(!File.Exists(install.Launcher) && !install.Interrupted, "no development files changed");
    }

    [TestMethod]
    public void InterruptedUpdateRestoresOnlyUnchangedFiles()
    {
        var install = new Installation(root.FullName);
        var id = Guid.NewGuid();
        var target = Path.Combine(root.FullName, UpdatePackage.Names[0]);
        var backup = Path.Combine(root.FullName, $".steamshim-{id:N}-0.bak");
        var state = new Recovery(
            id,
            [new Change(UpdatePackage.Names[0], UpdatePackage.Hash([1]), UpdatePackage.Hash([2]))]
        );
        File.WriteAllBytes(
            Path.Combine(root.FullName, ".steamshim-update.json"),
            JsonSerializer.SerializeToUtf8Bytes(state, RecoveryContext.Default.Recovery)
        );
        File.WriteAllBytes(backup, [1]);
        File.WriteAllBytes(target, [3]);
        Throws<IOException>(install.Recover, "preserve a later edit");
        Check(install.Interrupted && File.ReadAllBytes(target) is [3], "retain the journal for a retry");
        File.WriteAllBytes(target, [2]);
        install.Recover();
        Check(
            !install.Interrupted && File.ReadAllBytes(target) is [1] && !File.Exists(backup),
            "restore after interruption"
        );
    }
}
