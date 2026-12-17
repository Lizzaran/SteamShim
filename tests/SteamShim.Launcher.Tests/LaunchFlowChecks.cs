using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Profiles;

public sealed partial class LauncherTests
{
    private string CreateRuntimeBundle(string name, bool configurator = true)
    {
        var bundle = root.CreateSubdirectory(name).FullName;
        foreach (
            var file in new[]
            {
                "SteamShim.Loader.exe",
                "SteamShim.Loader.x86.exe",
                "SteamShim.dll",
                "SteamShim.Overlay.dll",
                Path.Combine("x86", "SteamShim.dll"),
                Path.Combine("x86", "SteamShim.Overlay.dll"),
                "SteamShim.Configurator.exe",
                "MinHook-LICENSE.txt",
            }
        )
        {
            var path = Path.Combine(bundle, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "placeholder");
        }
        if (!configurator)
        {
            File.Delete(Path.Combine(bundle, "SteamShim.Configurator.exe"));
            File.Delete(Path.Combine(bundle, "MinHook-LICENSE.txt"));
        }
        return bundle;
    }

    private string CreateReleaseLayoutBundle(string name)
    {
        var bundle = CreateRuntimeBundle(name);
        File.Delete(Path.Combine(bundle, "SteamShim.Loader.x86.exe"));
        var x86 = Directory.CreateDirectory(Path.Combine(bundle, "x86")).FullName;
        File.WriteAllText(Path.Combine(x86, "SteamShim.Loader.exe"), "placeholder");
        return bundle;
    }

    [TestMethod]
    public void CheckLoaderStartsWithoutConsoleWindow()
    {
        var hidden = GameRunner.CreateLoaderStartInfo(
            @"C:\bundle\SteamShim.Loader.exe",
            "--exe=\"Game.exe\"",
            @"C:\game",
            showConsole: false
        );
        Check(
            !hidden.UseShellExecute
                && hidden.CreateNoWindow
                && hidden.WindowStyle == ProcessWindowStyle.Hidden
                && hidden.FileName == @"C:\bundle\SteamShim.Loader.exe"
                && hidden.Arguments == "--exe=\"Game.exe\""
                && hidden.WorkingDirectory == @"C:\game",
            "the launcher starts the console loader without a console window by default"
        );
        var visible = GameRunner.CreateLoaderStartInfo(
            @"C:\bundle\SteamShim.Loader.exe",
            "--exe=\"Game.exe\"",
            @"C:\game",
            showConsole: true
        );
        Check(
            !visible.CreateNoWindow && visible.WindowStyle == ProcessWindowStyle.Normal,
            "ShowConsole gives the loader a visible console window"
        );
        Check(
            GameRunner.ShowsLoaderConsole("[Loader]\nShowConsole=true\n")
                && !GameRunner.ShowsLoaderConsole("[Loader]\nShowConsole=false\n")
                && !GameRunner.ShowsLoaderConsole("[Loader]\n"),
            "the launcher honors the ShowConsole option from the profile INI"
        );
    }

    [TestMethod]
    public void CheckFocusHelperRecognizesOwnLoaderConsole()
    {
        const string loader =
            @"C:\Users\Developer\AppData\Local\Temp\showconsole\bundle\SteamShim.Loader.exe";
        Check(
            GameWindowActivator.IsLoaderConsoleTitle(
                @"C:\Users\DEVELO~1\AppData\Local\Temp\showconsole\bundle\SteamShim.Loader.exe",
                loader
            )
                && GameWindowActivator.IsLoaderConsoleTitle("SteamShim.Loader.exe", loader)
                && !GameWindowActivator.IsLoaderConsoleTitle("How They Built the Pyramids", loader)
                && !GameWindowActivator.IsLoaderConsoleTitle(@"C:\Other\SteamShim.Loader.exe", loader),
            "the focus helper only reclaims focus from its own loader console"
        );
    }

    [TestMethod]
    public void CheckRuntimeIniMapHandshake()
    {
        var name = IniMap.NewName();
        const string text = "[Main]\nRealAppId=42\n[Loader]\nShowConsole=true\n";
        using var launcherMap = IniMap.Create(name, text);
        Check(!launcherMap.IsReady, "a fresh runtime mapping is not marked ready");
        using var loaderMap = IniMap.Open(name);
        Check(
            loaderMap.ReadText() == text && !loaderMap.IsReady,
            "the loader reads the exact runtime INI text"
        );
        loaderMap.MarkReady();
        Check(launcherMap.IsReady, "the loader's ready mark reaches the launcher");
        Check(IniMap.Read(name) == text, "the injected shim can read the mapping by name");
    }

    [TestMethod]
    public void CheckPerProcessIniMapNamesAreOpaqueAndDeterministic()
    {
        string first = IniMap.NameForProcess(987654);
        string second = IniMap.NameForProcess(987654);
        string other = IniMap.NameForProcess(987655);
        Check(
            first == second
                && first != other
                && !first.Contains("SteamShim", StringComparison.OrdinalIgnoreCase)
                && first.StartsWith(@"Local\", StringComparison.Ordinal),
            "the HideModule transport derives an opaque per-process mapping name from the PID"
        );

        const string text = "[Main]\nRealAppId=42\n";
        using var map = IniMap.CreateForProcess(987654, text);
        Check(
            IniMap.ReadForProcess(987654) == text && IniMap.ReadForProcess(987655) is null,
            "the shim-side lookup reads only the mapping derived from its own PID"
        );
    }

    [TestMethod]
    public void CheckManagedLaunchPassesConfigurationWithoutIniFile()
    {
        var bundle = CreateRuntimeBundle("managed-map-bundle");
        var folder = root.CreateSubdirectory("managed-map-game").FullName;
        const string text = "[Main]\nRealAppId=42\n[Loader]\nArgs=-managed-map\n";
        var game = new GameRecord
        {
            Title = "Managed map",
            Folder = folder,
            Exe = "Game.exe",
            IniText = text,
        };
        var (start, map) = GameRunner.PrepareManagedLaunch(game, bundle);
        using (map)
        {
            Check(
                start.Arguments.Contains($"--ini-map={map.Name}", StringComparison.Ordinal)
                    && start.Arguments.Contains($"--exe=\"{game.Exe}\"", StringComparison.Ordinal)
                    && map.ReadText() == text
                    && !File.Exists(Path.Combine(bundle, "SteamShim.ini"))
                    && !File.Exists(Path.Combine(folder, "SteamShim.ini")),
                "managed launches pass the runtime INI in memory and write no INI file"
            );
        }
    }

    [TestMethod]
    public void CheckModeSwitchSupportsFlatReleaseLayout()
    {
        // The release package keeps the 32-bit sibling as
        // x86\SteamShim.Loader.exe instead of SteamShim.Loader.x86.exe.
        var bundle = CreateReleaseLayoutBundle("release-layout-bundle");
        var folder = root.CreateSubdirectory("release-layout-game").FullName;
        using var library = GameLibrary.CreateTemporary();
        library.Insert(
            new GameRecord
            {
                Title = "Release layout",
                Folder = folder,
                Exe = "Game.exe",
                AppId = 70,
                IniText = "[Main]\nRealAppId=70\n[Loader]\nExe=Game.exe\n",
            }
        );

        var game = library.LoadGames().Single();
        GameProfiles.MoveSettings(library, game, true, bundle);
        Check(
            File.Exists(Path.Combine(folder, "SteamShim.Loader.x86.exe"))
                && File.Exists(Path.Combine(folder, "x86", "SteamShim.dll"))
                && File.Exists(Path.Combine(folder, "x86", "SteamShim.Overlay.dll"))
                && File.Exists(Path.Combine(folder, "SteamShim.ini")),
            "managed to standalone resolves the x86 loader from the flat release layout"
        );

        GameProfiles.MoveSettings(library, library.LoadGames().Single(), false, bundle);
        Check(
            !File.Exists(Path.Combine(folder, "SteamShim.Loader.x86.exe"))
                && !Directory.Exists(Path.Combine(folder, "x86")),
            "standalone to managed removes the sibling loader and x86 runtime files"
        );
    }

    [TestMethod]
    public void CheckStandaloneDeploysConfiguratorWithoutLicense()
    {
        var bundle = CreateRuntimeBundle("standalone-configurator-bundle");
        var folder = root.CreateSubdirectory("standalone-configurator-game").FullName;
        var game = new GameRecord
        {
            Folder = folder,
            Exe = "Game.exe",
            AppId = 70,
            IniText = "[Main]\nRealAppId=70\n[Loader]\nExe=Game.exe\n",
        };

        GameRunner.DeployStandalone(game, bundle);
        var configurator = Path.Combine(folder, "SteamShim.Configurator.exe");
        var notice = Path.Combine(folder, "MinHook-LICENSE.txt");
        Check(
            File.Exists(configurator) && !File.Exists(notice),
            "standalone copies the configurator but not the MinHook license"
        );
        Check(
            game.FileHashes!.ContainsKey(Path.GetFullPath(configurator))
                && !game.FileHashes.ContainsKey(Path.GetFullPath(notice)),
            "only the copied configurator receives an ownership receipt"
        );

        // A license copied by an earlier launcher build is still cleaned up
        // through its receipt, but it is never deployed again.
        File.WriteAllText(notice, "license");
        game.FileHashes[Path.GetFullPath(notice)] = FileOwnership.Fingerprint(notice);
        GameRunner.RevertStandalone(game);
        Check(
            !File.Exists(configurator)
                && !File.Exists(notice)
                && !Directory.Exists(Path.Combine(folder, "x86"))
                && game.FileHashes == null,
            "revert removes the complete runtime set including empty x86 folders"
        );
    }

    [TestMethod]
    public void CheckModeSwitchDeploysAndRemovesRuntimeFiles()
    {
        var bundle = CreateRuntimeBundle("mode-switch-bundle");
        var folder = root.CreateSubdirectory("mode-switch-game").FullName;
        using var library = GameLibrary.CreateTemporary();
        library.Insert(
            new GameRecord
            {
                Title = "Mode switch",
                Folder = folder,
                Exe = "Game.exe",
                AppId = 70,
                IniText = "[Main]\nRealAppId=70\n[Loader]\nExe=Game.exe\n",
            }
        );

        var game = library.LoadGames().Single();
        GameProfiles.MoveSettings(library, game, true, bundle);
        var standalone = library.LoadGames().Single();
        Check(
            GameProfiles.UsesGameIni(standalone)
                && standalone.Standalone
                && standalone.FileHashes is not null
                && File.Exists(Path.Combine(folder, "SteamShim.Loader.exe"))
                && File.Exists(Path.Combine(folder, "SteamShim.Configurator.exe"))
                && File.Exists(Path.Combine(folder, "x86", "SteamShim.dll"))
                && File.Exists(Path.Combine(folder, "SteamShim.ini")),
            "managed to standalone copies the runtime set and records receipts"
        );

        using (var reopened = new GameLibrary(Path.GetDirectoryName(library.LibraryPath)!))
        {
            var saved = reopened.LoadGames().Single();
            Check(
                saved.Standalone
                    && saved.FileHashes!.ContainsKey(
                        Path.GetFullPath(Path.Combine(folder, "SteamShim.Loader.exe"))
                    )
                    && saved.FileHashes.ContainsKey(Path.GetFullPath(Path.Combine(folder, "SteamShim.ini"))),
                "receipts are persisted with the library entry"
            );
        }

        GameProfiles.MoveSettings(library, library.LoadGames().Single(), false, bundle);
        using (var reopened = new GameLibrary(Path.GetDirectoryName(library.LibraryPath)!))
        {
            var managed = reopened.LoadGames().Single();
            Check(
                !GameProfiles.UsesGameIni(managed)
                    && !managed.Standalone
                    && managed.FileHashes == null
                    && !File.Exists(Path.Combine(folder, "SteamShim.ini"))
                    && !File.Exists(Path.Combine(folder, "SteamShim.Loader.exe"))
                    && !File.Exists(Path.Combine(folder, "SteamShim.Configurator.exe"))
                    && !File.Exists(Path.Combine(folder, "SteamShim.dll"))
                    && !File.Exists(Path.Combine(folder, "x86", "SteamShim.dll"))
                    && !Directory.Exists(Path.Combine(folder, "x86")),
                "standalone to managed removes the settings file and the deployed runtime set"
            );
        }
    }

    [TestMethod]
    public void CheckManagedLaunchRendersCurrentProfile()
    {
        var folder = root.CreateSubdirectory("launch-profile").FullName;
        using var library = GameLibrary.CreateTemporary();
        library.Insert(
            new GameRecord
            {
                Title = "Launch profile",
                Folder = folder,
                Exe = "old.exe",
                AppId = 70,
                IniText = "[Main]\nRealAppId=70\n[Other]\nKeep=yes\n",
            }
        );
        var game = library.LoadGames().Single();
        var profile = GameProfiles.ForGame(game, library);
        var values = profile.Saved with
        {
            AppId = "1234",
            Executable = "current.exe",
            Arguments = "-windowed",
        };
        profile.Save(profile.Path!, values);

        var launch = GameProfiles.ForLaunch(library.LoadGames().Single(), library);
        var ini = IniFile.Parse(launch.IniText);
        Check(
            ini.Get("Main", "RealAppId") == "1234"
                && ini.Get("Loader", "Exe") == "current.exe"
                && ini.Get("Loader", "Args") == "-windowed"
                && launch.Exe == "current.exe",
            "managed launch uses the current library profile instead of stale record data"
        );
        Check(
            ini.Get("Other", "Keep") == "yes",
            "managed launch preserves unrelated runtime keys from the embedded INI"
        );
    }

    [TestMethod]
    public void CheckModeSwitchRollsBackRuntimeWhenTheLibraryCannotCommit()
    {
        var bundle = CreateRuntimeBundle("mode-switch-rollback-bundle");
        var folder = root.CreateSubdirectory("mode-switch-rollback-game").FullName;
        using var library = GameLibrary.CreateTemporary();
        library.Insert(
            new GameRecord
            {
                Title = "Rollback",
                Folder = folder,
                Exe = "Game.exe",
                AppId = 70,
                IniText = "[Main]\nRealAppId=70\n[Loader]\nExe=Game.exe\n",
            }
        );
        var game = library.LoadGames().Single();
        using (
            File.Open(
                library.LibraryPath + ".lock",
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
            Throws<IOException>(
                () => GameProfiles.MoveSettings(library, game, true, bundle),
                "a blocked library commit fails the mode change"
            );
        Check(
            !GameProfiles.UsesGameIni(library.LoadGames().Single())
                && !Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any(),
            "a failed mode change removes the runtime files it already copied"
        );
    }

    [TestMethod]
    public void CheckModeSwitchReplacesTrackedPreviousDeployment()
    {
        var bundle = CreateRuntimeBundle("mode-switch-replacement-bundle");
        var folder = root.CreateSubdirectory("mode-switch-replacement-game").FullName;
        using var library = GameLibrary.CreateTemporary();
        library.Insert(
            new GameRecord
            {
                Title = "Replacement",
                Folder = folder,
                Exe = "Game.exe",
                AppId = 70,
                IniText = "[Main]\nRealAppId=70\n[Loader]\nExe=Game.exe\n",
            }
        );
        var deployed = library.LoadGames().Single();
        GameRunner.DeployStandalone(deployed, bundle);
        File.Delete(Path.Combine(folder, "SteamShim.ini"));
        deployed.FileHashes!.Remove(Path.GetFullPath(Path.Combine(folder, "SteamShim.ini")));
        var game = library.LoadGames().Single();
        game.FileHashes = deployed.FileHashes;
        library.Update(game);

        GameProfiles.MoveSettings(library, library.LoadGames().Single(), true, bundle);
        Check(
            GameProfiles.UsesGameIni(library.LoadGames().Single())
                && File.Exists(Path.Combine(folder, "SteamShim.Loader.exe"))
                && File.Exists(Path.Combine(folder, "SteamShim.ini")),
            "leftover runtime files from an earlier deployment do not block the switch"
        );
    }

    [TestMethod]
    public void CheckNestedLoaderExe()
    {
        var folder = root.CreateSubdirectory("nested-game").FullName;
        var binaries = Path.Combine(folder, "Binaries", "Win64");
        Directory.CreateDirectory(binaries);
        // A real PE image ( the running test executable ) stands in for the
        // game binary so the scanner and analyzer see a valid x64 target.
        var exe = Path.Combine(binaries, "Game.exe");
        File.Copy(Environment.ProcessPath!, exe);
        var game = new GameRecord
        {
            Title = "Nested",
            Folder = folder,
            Exe = exe,
            Arch = "x64",
        };

        var ini = GameRunner.DefaultIni(game);
        Check(
            ini.Contains("Exe=Binaries\\Win64\\Game.exe", StringComparison.Ordinal)
                && !ini.Contains("Exe=Game.exe", StringComparison.Ordinal),
            "the default INI keeps the loader-resolvable relative path for a nested exe"
        );
        Check(
            ini.Contains("HideModule=false", StringComparison.Ordinal)
                && ini.Contains("Overlay=true", StringComparison.Ordinal)
                && Profile.InterfaceNames.All(name => ini.Contains($"{name}=true", StringComparison.Ordinal)),
            "the default INI uses the open cloaking, overlay and interface defaults"
        );
        Check(
            GameRunner.LoaderExeValue(new GameRecord { Folder = folder, Exe = "" }) == "",
            "an empty exe stays an empty value instead of crashing"
        );
        Check(
            GameRunner.LoaderExeValue(new GameRecord { Folder = folder, Exe = "Game.exe" }) == "Game.exe"
                && GameRunner.LoaderExeValue(new GameRecord { Folder = folder, Exe = @"bin\Game.exe" })
                    == @"bin\Game.exe",
            "a record-relative exe keeps its game-folder-relative path ( the launch CWD resolves it )"
        );

        // The loader section corrects a stale bare name in a tracked document.
        var iniPath = Path.Combine(folder, "SteamShim.ini");
        File.WriteAllText(iniPath, "[Loader]\r\nExe=Game.exe\r\n");
        game.FileHashes = new() { [Path.GetFullPath(iniPath)] = FileOwnership.Fingerprint(iniPath) };
        GameRunner.WriteLoaderSection(game, iniPath);
        Check(
            File.ReadAllText(iniPath).Contains("Exe=Binaries\\Win64\\Game.exe", StringComparison.Ordinal),
            "the loader section corrects a stale bare name"
        );

        // An existing correct value is never rewritten, however it is spelled.
        foreach (var good in new[] { "Exe=Binaries\\Win64\\Game.exe", $"Exe={exe}" })
        {
            File.WriteAllText(iniPath, $"[Loader]\r\n{good}\r\n");
            game.FileHashes[Path.GetFullPath(iniPath)] = FileOwnership.Fingerprint(iniPath);
            GameRunner.WriteLoaderSection(game, iniPath);
            Check(
                File.ReadAllText(iniPath).Contains(good, StringComparison.Ordinal),
                $"a correct value is preserved verbatim ({good})"
            );
        }

        // Auto-config keeps a correct Exe and repairs a stale bare name.
        File.WriteAllText(iniPath, $"[Loader]\r\nExe={exe}\r\n");
        var kept = GameAutoConfig.Analyze(folder);
        Check(
            kept.Record.IniText.Contains($"Exe={exe}", StringComparison.Ordinal),
            "auto-config keeps an already correct Exe"
        );

        File.WriteAllText(iniPath, "[Loader]\r\nExe=Game.exe\r\n");
        var repaired = GameAutoConfig.Analyze(folder);
        Check(
            repaired.Record.IniText.Contains("Exe=Binaries\\Win64\\Game.exe", StringComparison.Ordinal),
            "auto-config repairs a bare name for a nested exe"
        );

        // Section priority mirrors LoaderIni: [Loader] wins over [SteamShim].
        File.WriteAllText(iniPath, $"[SteamShim]\r\nExe={exe}\r\n[Loader]\r\nExe=Game.exe\r\n");
        var prioritized = GameAutoConfig.Analyze(folder);
        Check(
            prioritized.Record.IniText.Contains(
                "[Loader]\r\nExe=Binaries\\Win64\\Game.exe",
                StringComparison.Ordinal
            ) && prioritized.Record.IniText.Contains($"[SteamShim]\r\nExe={exe}", StringComparison.Ordinal),
            "with both sections the correction targets [Loader] ( the loader honors it first )"
        );

        // A section name inside a comment must not divert the correction.
        File.WriteAllText(
            iniPath,
            "; notes mentioning [SteamShim] in a comment\r\n[Loader]\r\nExe=Game.exe\r\n"
        );
        var commented = GameAutoConfig.Analyze(folder);
        Check(
            commented.Record.IniText.Contains(
                "[Loader]\r\nExe=Binaries\\Win64\\Game.exe",
                StringComparison.Ordinal
            ) && !commented.Record.IniText.Contains("[SteamShim]\r\n", StringComparison.Ordinal),
            "a section name inside a comment does not divert the Exe correction"
        );

        // An 'Exe' upsert never touches a longer key such as 'ExePath'.
        File.WriteAllText(iniPath, "[Loader]\r\nExePath=keep\r\nExe=Game.exe\r\n");
        var preserved = GameAutoConfig.Analyze(folder);
        Check(
            preserved.Record.IniText.Contains("ExePath=keep", StringComparison.Ordinal)
                && preserved.Record.IniText.Contains(
                    "Exe=Binaries\\Win64\\Game.exe",
                    StringComparison.Ordinal
                ),
            "an Exe upsert never touches a longer key such as ExePath"
        );

        // A header with an inline comment is recognized ( no duplicate [Loader] ).
        File.WriteAllText(iniPath, "[Loader] ; shipping header\r\nExe=Game.exe\r\n");
        var inline = GameAutoConfig.Analyze(folder);
        Check(
            inline.Record.IniText.Split("[Loader", StringSplitOptions.None).Length == 2
                && inline.Record.IniText.Contains("Exe=Binaries\\Win64\\Game.exe", StringComparison.Ordinal),
            "a section header with an inline comment is recognized ( no duplicate [Loader] section )"
        );

        // Duplicate keys follow the loader's last-wins rule ( IniFile.Get scans
        // backwards ): a stale FIRST Exe=... must not mask a correct LAST one,
        // and a correction must land on the LAST duplicate - the line the
        // loader actually reads.
        File.WriteAllText(iniPath, $"[Loader]\r\nExe={exe}\r\nExe=Game.exe\r\n");
        var duplicate = GameAutoConfig.Analyze(folder);
        Check(
            duplicate.Record.IniText.Contains("Exe=Binaries\\Win64\\Game.exe", StringComparison.Ordinal)
                && duplicate.Record.IniText.IndexOf("Exe=Binaries\\Win64\\Game.exe", StringComparison.Ordinal)
                    > duplicate.Record.IniText.IndexOf($"Exe={exe}", StringComparison.Ordinal),
            "duplicate Exe keys: the correction updates the LAST duplicate ( loader's last-wins rule )"
        );

        File.WriteAllText(iniPath, $"[Loader]\r\nExe=Game.exe\r\nExe={exe}\r\n");
        var duplicateKept = GameAutoConfig.Analyze(folder);
        Check(
            duplicateKept.Record.IniText.Contains("Exe=Game.exe", StringComparison.Ordinal)
                && duplicateKept.Record.IniText.Contains($"Exe={exe}", StringComparison.Ordinal),
            "duplicate Exe keys: a correct LAST value is left untouched ( no rewrite of the stale first one )"
        );
    }

    [TestMethod]
    public void CheckProbeOutputPump()
    {
        // A child that writes far more than an OS pipe holds must still
        // finish while its output is captured: the asynchronous pump keeps
        // the pipe from filling up and blocking the child - the probe's
        // 25-second window depends on this for chatty loaders.
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments =
                "/d /c for /L %i in (1,1,20000) do @echo 0123456789abcdef0123456789abcdef0123456789abcdef",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start)!;
        var pump = new ProcessOutputPump();
        pump.Attach(process);
        Check(process.WaitForExit(60_000), "a chatty child exits instead of blocking on a full pipe");
        process.WaitForExit(); // Let the asynchronous readers finish.
        Check(pump.Tail(100).Length > 0, "the pump captured the child's output");
    }
}
