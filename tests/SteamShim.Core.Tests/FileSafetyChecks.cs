using System.Security.AccessControl;
using System.Security.Principal;
using SteamShim;

partial class Program
{
    private sealed class WelcomeCounter : IWelcomePlatform
    {
        internal int Calls { get; private set; }

        public void ShowWelcome() => Calls++;
    }

    static void TestUnreadableMarker(string folder, string config)
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Change only the disposable marker. A denied read does not imply a denied write.
        var marker = new FileInfo(Path.Combine(folder, "welcome.mark"));
        const string previous = "previous marker";
        File.WriteAllText(marker.FullName, previous);
        using var identity = WindowsIdentity.GetCurrent();
        var acl = marker.GetAccessControl(AccessControlSections.Access);
        var original = acl.GetSecurityDescriptorBinaryForm();
        acl.AddAccessRule(
            new FileSystemAccessRule(identity.User!, FileSystemRights.ReadData, AccessControlType.Deny)
        );
        var counter = new WelcomeCounter();
        try
        {
            marker.SetAccessControl(acl);
            ExpectException<UnauthorizedAccessException>(
                () => File.ReadAllText(marker.FullName),
                "the test ACL really denies marker reads"
            );
            using (marker.Open(FileMode.Open, FileAccess.Write, FileShare.None)) { }
            WelcomeGuard.RunOnce(folder, config, counter);
        }
        finally
        {
            acl.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
            marker.SetAccessControl(acl);
        }
        Check(
            counter.Calls == 1 && File.ReadAllText(marker.FullName) == previous,
            "read denied cannot turn into a destructive marker write"
        );
        WelcomeGuard.RunOnce(folder, config, counter);
        WelcomeGuard.RunOnce(folder, config, counter);
        Check(
            counter.Calls == 2 && File.ReadAllText(marker.FullName) == WelcomeGuard.BuildFingerprint(config),
            "marker updates resume when the normal permissions are restored"
        );
    }

    static void TestFileSafety(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "safe-files")).FullName;
        var local = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify
        );
        var profile = new FixConfiguration { SourceDirectory = folder, RealAppId = 42 };
        Check(
            profile.ResolveDataDirectory() == Path.Combine(local, "SteamShim", "42"),
            "per-user default includes the app ID"
        );
        profile.SourceIni.Set("Reconstruction", "DataDirectory", @"%LOCALAPPDATA%\SteamShim\480");
        Check(
            profile.ResolveDataDirectory() == Path.Combine(local, "SteamShim", "480"),
            "legacy storage section"
        );
        profile.SourceIni.Set("Storage", "DataDirectory", "%localappdata%");
        Check(profile.ResolveDataDirectory() == local, "case-insensitive token and storage precedence");
        foreach (var literal in new[] { "%LOCALAPPDATA%other", "%APPDATA%", "custom" })
        {
            profile.SourceIni.Set("Storage", "DataDirectory", literal);
            Check(
                profile.ResolveDataDirectory() == Path.Combine(folder, literal),
                "relative path stays anchored to the INI"
            );
        }
        profile.SourceIni.Set("Storage", "DataDirectory", local);
        Check(profile.ResolveDataDirectory() == local, "absolute paths are unchanged");

        var ini = new IniDocument();
        ExpectException<ArgumentException>(() => ini.Set("A\r[B]", "x", "1"), "invalid section");
        ExpectException<ArgumentException>(() => ini.Set("A", "k\n[other]", "1"), "invalid key");
        ExpectException<ArgumentException>(() => ini.Set("A", "k", "1\r\n[other]"), "invalid value");
        ExpectException<ArgumentException>(() => ini.Set("A", " ", "v"), "empty key");
        ExpectException<ArgumentException>(() => ini.Set("A", "[broken", "v"), "malformed header prefix");
        ExpectException<ArgumentException>(() => ini.Set(" A ", "name", "v"), "ambiguous section name");
        ExpectException<ArgumentException>(() => ini.Set("A", "k", "a\0b"), "invalid NUL value");
        Check(ini.IsEmpty, "validation precedes mutation");
        ini.Set("A", "k", "ok");
        var view = ini.Section("A");
        if (view is IDictionary<string, string> editable)
            ExpectException<NotSupportedException>(
                () => editable["k"] = "changed",
                "section views must be read-only"
            );
        ini.Set("A", "k", "later");
        Check(view["k"] == "later", "read-only view reflects validated updates");
        var config = Path.Combine(folder, "settings.ini");
        File.WriteAllText(
            config,
            "[Main]\nRealAppId=1\nBuildId=2147483647\n[Misc]\nOverlay=off\n[Interfaces]\nStorage=on"
        );
        var loaded = FixConfiguration.Load(config);
        Check(
            !loaded.Overlay && loaded.Enabled("Storage") && loaded.BuildId == int.MaxValue,
            "editor and runtime grammar"
        );
        var textLoaded = FixConfiguration.LoadText(
            "[Main]\nRealAppId=42\n[Storage]\nDataDirectory=relative-save",
            folder
        );
        Check(
            textLoaded.RealAppId == 42
                && textLoaded.SourceDirectory == folder
                && textLoaded.ResolveDataDirectory() == Path.Combine(folder, "relative-save"),
            "in-memory runtime configuration keeps the loader directory as its source"
        );
        var statsPath = Path.Combine(folder, "Stats.ini");
        var bytes = System
            .Text.CodePagesEncodingProvider.Instance.GetEncoding(1252)!
            .GetBytes("[Stats]\nCafé=7");
        File.WriteAllBytes(statsPath, bytes);
        Check(IniDocument.Load(statsPath).Get("Stats", "Café") == "7", "CP1252 INI read");
        var stats = new LocalStats(folder);
        stats.SetInt("X\n[other]", 9);
        stats.SetAchievement("invalid\r\n[other]", true);
        stats.SetInt("broken\0key", 8);
        stats.SetAchievement("invalid\0name", true);
        stats.SetInt("valid", 8);
        stats.Store();
        Check(
            new LocalStats(folder).GetInt("Café") == 7 && !File.ReadAllText(statsPath).Contains("[other]"),
            "legacy stats survive UTF-8 normalization"
        );
        Check(
            File.ReadAllBytes(Path.Combine(folder, "Achievements.ini")).Length == 0,
            "invalid achievement cannot create a section"
        );

        LocalStats unavailable;
        using (File.Open(statsPath, FileMode.Open, FileAccess.Read, FileShare.None))
            unavailable = new LocalStats(folder);
        unavailable.SetInt("valid", 100);
        unavailable.SetAchievement("saved", true);
        unavailable.Store();
        var recovered = new LocalStats(folder);
        Check(
            unavailable.LastSaveError != null
                && recovered.GetInt("valid") == 8
                && recovered.GetAchievement("saved").Unlocked,
            "a failed read protects that file while other data still saves"
        );
        Check(
            WelcomeGuard.BuildFingerprint("") == "missing"
                && WelcomeGuard.BuildFingerprint("invalid\0file") == "missing",
            "empty and invalid welcome paths"
        );
        foreach (
            var malformed in new[]
            {
                "[Stats]\nscore=1\nSCORE=2",
                "[Stats]\nscore=2\n[unfinished\nother=7",
                "[Stats]\nscore=2\n=missing",
                "[Stats]\nscore=2\nincomplete",
                "[Stats]\nscore=2\nx=a\ry=b",
                "[Stats]\nscore=2\nx=a\0b",
            }
        )
        {
            File.WriteAllText(statsPath, malformed);
            var guarded = new LocalStats(folder);
            Check(guarded.GetInt("score") == 2, "read the usable part of damaged stats");
            guarded.SetInt("score", 10);
            guarded.SetAchievement("independent", true, 123);
            guarded.Store();
            Check(
                guarded.LastSaveError?.Contains("Stats.ini") == true
                    && File.ReadAllText(statsPath) == malformed
                    && new LocalStats(folder).GetAchievement("independent").Unlocked,
                "refuse destructive normalization while still saving the other document"
            );
        }

        File.WriteAllText(statsPath, "[Stats]\nscore=12");
        var badAchievements = Path.Combine(folder, "Achievements.ini");
        const string broken = "[other]\nAchieved=true\n[broken";
        File.WriteAllText(badAchievements, broken);
        var mixed = new LocalStats(folder);
        mixed.Reset(true);
        mixed.SetInt("score", 22);
        mixed.StoreIfChanged();
        Check(
            mixed.LastSaveError?.Contains("Achievements.ini") == true
                && File.ReadAllText(badAchievements) == broken
                && new LocalStats(folder).GetInt("score") == 22,
            "a reset cannot bypass the damaged document guard"
        );
        File.WriteAllText(badAchievements, "[other]\nAchieved=true");
        var repaired = new LocalStats(folder);
        repaired.SetAchievement("fixed", true, 12);
        repaired.Store();
        Check(
            repaired.LastSaveError == null && new LocalStats(folder).GetAchievement("fixed").Unlocked,
            "repair and reload permit a normal save"
        );

        TestUnreadableMarker(folder, config);
        var welcome = new WelcomeCounter();
        WelcomeGuard.RunOnce("", config, welcome);
        WelcomeGuard.RunOnce("invalid\0folder", config, welcome);
        WelcomeGuard.RunOnce(config, config, welcome);
        Check(welcome.Calls == 3, "missing or unusable directories cannot persist a marker");
        var marker = Path.Combine(folder, "welcome.mark");
        File.WriteAllText(marker, "previous");
        using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.None))
            WelcomeGuard.RunOnce(folder, config, welcome);
        Check(welcome.Calls == 4 && File.ReadAllText(marker) == "previous", "locked marker survives");
        File.SetAttributes(marker, FileAttributes.ReadOnly);
        try
        {
            WelcomeGuard.RunOnce(folder, config, welcome);
            Check(welcome.Calls == 5 && File.ReadAllText(marker) == "previous", "read-only marker survives");
        }
        finally
        {
            File.SetAttributes(marker, FileAttributes.Normal);
        }
        WelcomeGuard.RunOnce(folder, config, welcome);
        WelcomeGuard.RunOnce(folder, config, welcome);
        Check(welcome.Calls == 6, "normal marker behavior resumes after the file becomes writable");
    }
}
