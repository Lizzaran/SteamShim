using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;

public sealed partial class LauncherTests
{
    private string CreateGameExecutable(string folder, string relativePath)
    {
        var path = Path.Combine(folder, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Environment.ProcessPath!, path);
        return path;
    }

    [TestMethod]
    public void AutoConfigUsesConfiguredExecutable()
    {
        var folder = root.CreateSubdirectory("auto-config-configured").FullName;
        var configured = CreateGameExecutable(folder, "Launcher.exe");
        CreateGameExecutable(folder, "Game.exe");
        File.WriteAllText(
            Path.Combine(folder, "SteamShim.ini"),
            "[Main]\nLanguage=italian\nRealAppId=70\n[Loader]\nExe=Launcher.exe\n"
        );

        var plan = GameAutoConfig.Analyze(folder);
        Check(
            plan.Record.Exe == configured
                && plan.Record.IniText.Contains("Exe=Launcher.exe", StringComparison.Ordinal),
            "an existing configured executable wins over the scanner heuristic and stays untouched"
        );
        Check(
            plan.Record.AppId == 70
                && plan.Record.IniText.Contains("Language=italian", StringComparison.Ordinal),
            "the imported profile keeps its AppID and unrelated settings"
        );
    }

    [TestMethod]
    public void AutoConfigPreferredExecutableOverridesConfiguration()
    {
        var folder = root.CreateSubdirectory("auto-config-preferred").FullName;
        var configured = CreateGameExecutable(folder, "Configured.exe");
        var selected = CreateGameExecutable(folder, "Selected.exe");
        File.WriteAllText(
            Path.Combine(folder, "SteamShim.ini"),
            $"[Main]\nRealAppId=70\n[Loader]\nExe={Path.GetFileName(configured)}\n"
        );

        var plan = GameAutoConfig.Analyze(folder, selected);
        Check(
            plan.Record.Exe == selected
                && plan.Record.IniText.Contains("Exe=Selected.exe", StringComparison.Ordinal)
                && !plan.Record.IniText.Contains("Exe=Configured.exe", StringComparison.Ordinal),
            "a manual executable choice replaces the stale configured value"
        );

        Throws<InvalidOperationException>(
            () => GameAutoConfig.Analyze(folder, Path.Combine(folder, "missing.exe")),
            "a vanished manual choice is rejected instead of silently choosing another executable"
        );
    }

    [TestMethod]
    public void AutoConfigIgnoresHelpersAndLauncherRuntime()
    {
        var folder = root.CreateSubdirectory("auto-config-helper-filter").FullName;
        var game = CreateGameExecutable(folder, "Game.exe");
        CreateGameExecutable(folder, "SteamShim.Loader.exe");
        CreateGameExecutable(folder, Path.Combine("Fix Repair", "Launcher.exe"));
        CreateGameExecutable(folder, Path.Combine("_CommonRedist", "vcredist", "setup.exe"));

        var candidates = GameScanner.ScanExecutables(folder);
        var plan = GameAutoConfig.Analyze(folder);
        Check(plan.Record.Exe == game, "the game executable outranks helper and shim binaries");
        Check(
            candidates.Count > 0
                && candidates[0].Path == game
                && candidates.Count(candidate =>
                    candidate.Path.Contains("SteamShim.Loader", StringComparison.OrdinalIgnoreCase)
                ) == 1,
            "runtime and helper executables are ranked below the game instead of winning by size"
        );
    }

    [TestMethod]
    public void AutoConfigEnablesSteamAppIdDefenseForShippedFiles()
    {
        var folder = root.CreateSubdirectory("auto-config-steam-trap").FullName;
        var exe = CreateGameExecutable(folder, Path.Combine("Binaries", "Win64", "Game.exe"));
        var appIdFile = Path.Combine(Path.GetDirectoryName(exe)!, "steam_appid.txt");
        File.WriteAllText(appIdFile, "70\n");

        var plan = GameAutoConfig.Analyze(folder);
        Check(
            plan.Record.AppId == 70
                && plan.RemoveSteamAppId
                && plan.Record.IniText.Contains("RealAppId=70", StringComparison.Ordinal)
                && plan.Record.IniText.Contains("RemoveSteamAppId=true", StringComparison.Ordinal),
            "an AppID next to a nested executable is imported and its relaunch trap guarded"
        );
        Check(
            plan.Record.IniText.Contains("Exe=Binaries\\Win64\\Game.exe", StringComparison.Ordinal)
                && plan.Notes.Any(note => note.Contains("steam_appid.txt", StringComparison.Ordinal)),
            "the nested executable stays loader-resolvable and the evidence names the AppID file"
        );
    }

    [TestMethod]
    public void AutoConfigFillsMissingAppIdWithoutReplacingExplicitValues()
    {
        var folder = root.CreateSubdirectory("auto-config-appid-merge").FullName;
        CreateGameExecutable(folder, "Game.exe");
        File.WriteAllText(Path.Combine(folder, "steam_appid.txt"), "70");
        File.WriteAllText(
            Path.Combine(folder, "SteamShim.ini"),
            "[Main]\nLanguage=italian\n[Loader]\nExe=Game.exe\n"
        );

        var filled = GameAutoConfig.Analyze(folder);
        Check(
            filled.Record.AppId == 70
                && filled.Record.IniText.Contains("RealAppId=70", StringComparison.Ordinal)
                && filled.Record.IniText.Contains("Language=italian", StringComparison.Ordinal),
            "a missing RealAppId is filled while unrelated imported settings stay intact"
        );

        File.WriteAllText(
            Path.Combine(folder, "SteamShim.ini"),
            "[Main]\nRealAppId=999\nLanguage=italian\n[Loader]\nExe=Game.exe\n"
        );
        var explicitValue = GameAutoConfig.Analyze(folder);
        Check(
            explicitValue.Record.AppId == 999
                && explicitValue.Record.IniText.Contains("RealAppId=999", StringComparison.Ordinal)
                && !explicitValue.Record.IniText.Contains("RealAppId=70", StringComparison.Ordinal),
            "an explicitly configured nonzero AppID stays authoritative"
        );
    }

    [TestMethod]
    public void AutoConfigKeepsExistingRemoveOptIn()
    {
        var folder = root.CreateSubdirectory("auto-config-remove-opt-in").FullName;
        CreateGameExecutable(folder, "Game.exe");
        File.WriteAllText(
            Path.Combine(folder, "SteamShim.ini"),
            "[Main]\nRealAppId=70\n[Loader]\nExe=Game.exe\nRemoveSteamAppId=true\n"
        );

        var plan = GameAutoConfig.Analyze(folder);
        Check(
            plan.RemoveSteamAppId
                && plan.Record.IniText.Contains("RemoveSteamAppId=true", StringComparison.Ordinal),
            "an existing relaunch defense stays reported as effective"
        );
    }

    [TestMethod]
    public void AutoConfigUsesSiblingFixRepairAppId()
    {
        var wrapper = root.CreateSubdirectory("auto-config-sibling").FullName;
        var gameFolder = Directory.CreateDirectory(Path.Combine(wrapper, "Game")).FullName;
        CreateGameExecutable(gameFolder, "Game.exe");
        var repair = Directory.CreateDirectory(Path.Combine(wrapper, "Fix Repair")).FullName;
        File.WriteAllText(
            Path.Combine(repair, "SteamShim.ini"),
            "[Main]\nRealAppId=70\nLanguage=english\n[Loader]\nMethod=auto\n"
        );

        var plan = GameAutoConfig.Analyze(gameFolder);
        Check(
            plan.Record.AppId == 70
                && plan.Record.IniText.Contains("RealAppId=70", StringComparison.Ordinal)
                && plan.Record.IniText.Contains("Language=english", StringComparison.Ordinal)
                && plan.Record.IniText.Contains("Method=auto", StringComparison.Ordinal),
            "a sibling fix-package profile supplies the AppID and keeps its unrelated settings"
        );
    }

    [TestMethod]
    public void AutoConfigIdentifiesCommonEngines()
    {
        void EngineCase(string name, string markerPath, string expectedEngine)
        {
            var folder = root.CreateSubdirectory("auto-config-engine-" + name).FullName;
            CreateGameExecutable(folder, "Game.exe");
            var marker = Path.Combine(folder, markerPath);
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, "");
            var plan = GameAutoConfig.Analyze(folder);
            Check(plan.Engine == expectedEngine, $"{expectedEngine} is recognized by '{markerPath}'");
        }

        EngineCase("unity", "UnityPlayer.dll", "Unity");
        EngineCase("source", "gameinfo.txt", "Source");
        EngineCase("godot", "Game.pck", "Godot");
        EngineCase("gamemaker", "data.win", "GameMaker");
        EngineCase("rpgmaker", "Game.rgss3a", "RPG Maker");
    }

    [TestMethod]
    public void AutoConfigRecognizesGoldSrcTrap()
    {
        var folder = root.CreateSubdirectory("auto-config-goldsrc").FullName;
        CreateGameExecutable(folder, "hl.exe");
        var valve = Directory.CreateDirectory(Path.Combine(folder, "valve")).FullName;
        File.WriteAllText(Path.Combine(valve, "liblist.gam"), "");

        var plan = GameAutoConfig.Analyze(folder);
        Check(
            plan.Engine == "GoldSrc"
                && plan.RemoveSteamAppId
                && plan.Record.IniText.Contains("RemoveSteamAppId=true", StringComparison.Ordinal)
                && plan.Notes.Any(note => note.Contains("GoldSrc", StringComparison.Ordinal)),
            "GoldSrc enables the relaunch defense and names the engine evidence"
        );
    }

    [TestMethod]
    public void AutoConfigRejectsFoldersWithoutExecutable()
    {
        var folder = root.CreateSubdirectory("auto-config-empty").FullName;
        Throws<InvalidOperationException>(
            () => GameAutoConfig.Analyze(folder),
            "a folder without a usable executable asks for a manual choice"
        );
        Throws<DirectoryNotFoundException>(
            () => GameAutoConfig.Analyze(Path.Combine(folder, "missing")),
            "a missing game folder is a distinct error"
        );
    }

    [TestMethod]
    public void AutoConfigProbeEvaluatesTraceAndLiveness()
    {
        const string trace =
            "[1] AttachCore: initialization ok (ini='x', data='y').\n"
            + "[2] CreateInterface: requested 'SteamClient017'\n"
            + "[3] GetPersonaName -> tester\n"
            + "[4] ERROR swallowed by the runtime\n";
        var passed = GameAutoConfig.EvaluateTrace(trace, true, "Game");
        Check(
            passed.Passed
                && passed.Evidence.Any(line => line.Contains("Persona resolved", StringComparison.Ordinal))
                && passed.Evidence.Any(line => line.Contains("errors in trace: 1", StringComparison.Ordinal)),
            "a complete trace with tolerated errors and a live process passes"
        );
        Check(
            !GameAutoConfig.EvaluateTrace(trace, false, "Game").Passed,
            "a vanished game process fails even with a perfect trace"
        );
        Check(
            !GameAutoConfig
                .EvaluateTrace("CreateInterface: requested 'SteamClient017'\n", true, "Game")
                .Passed,
            "a missing attach marker fails the probe"
        );
        Check(
            !GameAutoConfig
                .EvaluateTrace(
                    "AttachCore: initialization ok\nCreateInterface: requested 'x'\nAttachCore error\n",
                    true,
                    "Game"
                )
                .Passed,
            "a fatal attach error fails the probe"
        );
    }

    [TestMethod]
    public void AutoConfigProbeSuppressesTraceOnlyForHiddenModule()
    {
        Check(
            GameAutoConfig.ShouldSuppressProbeTrace("[Misc]\nHideModule=true\n", _ => null),
            "HideModule=true suppresses the automated probe trace"
        );
        Check(
            !GameAutoConfig.ShouldSuppressProbeTrace("[Misc]\nHideModule=false\n", _ => null),
            "HideModule=false keeps the existing trace-based probe"
        );
        Check(
            !GameAutoConfig.ShouldSuppressProbeTrace("[Main]\nRealAppId=70\n", _ => null),
            "a missing HideModule key keeps the existing trace-based probe"
        );
        Check(
            GameAutoConfig.ShouldSuppressProbeTrace("[Misc]\nHideModule=true\n", _ => null),
            "without an explicit opt-in the hidden probe trace stays suppressed"
        );
        Check(
            !GameAutoConfig.ShouldSuppressProbeTrace("[Misc]\nHideModule=true\n", name =>
                name == "STEAMSHIM_PROBE_TRACE" ? "1" : null
            ),
            "STEAMSHIM_PROBE_TRACE=1 explicitly restores the diagnostic trace"
        );
        Check(
            !GameAutoConfig.ShouldSuppressProbeTrace("[Misc]\nHideModule=true\n", name =>
                name == "STEAMSHIM_PROBE_TRACE" ? "yes" : null
            ),
            "accepted truthy spellings opt in to the hidden probe trace"
        );
        Check(
            GameAutoConfig.ShouldSuppressProbeTrace("[Misc]\nHideModule=true\n", name =>
                name == "STEAMSHIM_PROBE_TRACE" ? "0" : null
            ),
            "a false opt-in keeps the hidden probe trace suppressed"
        );
    }

    [TestMethod]
    public void AutoConfigProbeUsesThirtySecondBudget()
    {
        using var wizard = new AddGameViewModel();
        Check(
            GameAutoConfig.DefaultProbeSeconds == 30 && wizard.TestLaunchLabel == "Test launch (30 s)",
            "the live probe budget and wizard button both show 30 seconds"
        );
    }

    [TestMethod]
    public void AutoConfigSuppressedTraceFallsBackToLoaderAndLiveness()
    {
        var running = GameAutoConfig.EvaluateSuppressedTrace(true, false, 0, "Game");
        Check(
            running.Passed
                && running.TraceSuppressed
                && running.Evidence.Any(line =>
                    line.Contains("trace verification is suppressed", StringComparison.Ordinal)
                )
                && running.Evidence.Any(line =>
                    line.Contains("CreateInterface was not trace-verified", StringComparison.Ordinal)
                ),
            "a live game with a running loader passes only as a trace-suppressed check"
        );
        Check(
            GameAutoConfig.EvaluateSuppressedTrace(true, true, 0, "Game").Passed,
            "a cleanly exited loader with a live game remains acceptable"
        );
        Check(
            !GameAutoConfig.EvaluateSuppressedTrace(true, true, 4, "Game").Passed,
            "a loader injection failure fails even when the game process still exists"
        );
        Check(
            !GameAutoConfig.EvaluateSuppressedTrace(false, false, 0, "Game").Passed,
            "a vanished game process fails even while the loader is still running"
        );
    }

    [TestMethod]
    public async Task AutoConfigProbeRejectsMissingTargetsBeforeLaunching()
    {
        var folder = root.CreateSubdirectory("auto-config-probe-missing").FullName;
        var missingGame = await GameAutoConfig.TestLaunchAsync(
            new GameRecord { Folder = folder, Exe = Path.Combine(folder, "missing.exe") },
            Path.Combine(folder, "bundle"),
            1
        );
        Check(
            !missingGame.Passed
                && missingGame.Evidence.Any(line =>
                    line.Contains("executable missing", StringComparison.Ordinal)
                ),
            "a missing game executable is reported before touching the bundle"
        );

        var missingFolder = await GameAutoConfig.TestLaunchAsync(
            new GameRecord
            {
                Folder = Path.Combine(folder, "absent"),
                Exe = Path.Combine(folder, "absent", "Game.exe"),
            },
            Path.Combine(folder, "bundle"),
            1
        );
        Check(
            !missingFolder.Passed
                && missingFolder.Evidence.Any(line =>
                    line.Contains("folder missing", StringComparison.Ordinal)
                ),
            "a missing game folder is reported before touching the bundle"
        );
    }

    [TestMethod]
    public async Task AutoConfigWizardBuildsRecordFromScan()
    {
        var folder = root.CreateSubdirectory("auto-config-wizard-scan").FullName;
        var exe = CreateGameExecutable(folder, "Game.exe");
        File.WriteAllText(Path.Combine(folder, "steam_appid.txt"), "70");

        using var wizard = new AddGameViewModel();
        await wizard.ScanAsync(folder);
        Check(
            wizard.Plan is not null
                && wizard.EngineName == "Unknown"
                && wizard.AppIdText == "70"
                && wizard.SelectedExe?.Path == exe
                && wizard.CanAdd
                && wizard.AutoNotes.Any(note => note.Contains("steam_appid.txt", StringComparison.Ordinal)),
            "the wizard exposes the detected executable, AppID, engine and evidence"
        );

        var record = wizard.ToRecord();
        Check(
            record is not null
                && record.Exe == exe
                && record.AppId == 70
                && record.IniText.Contains("RemoveSteamAppId=true", StringComparison.Ordinal)
                && record.FileHashes is null
                && record.Id == 0,
            "the wizard record is a validated library candidate with the relaunch defense"
        );

        wizard.SelectedExe = null;
        Check(wizard.ToRecord() is null, "a record without a selected executable is rejected");
    }

    [TestMethod]
    public async Task AutoConfigWizardKeepsEditedFormWhenExecutableChanges()
    {
        var folder = root.CreateSubdirectory("auto-config-wizard-selection").FullName;
        CreateGameExecutable(folder, "First.exe");
        var second = CreateGameExecutable(folder, "Second.exe");

        using var wizard = new AddGameViewModel();
        await wizard.ScanAsync(folder);
        var other = wizard.Executables.FirstOrDefault(entry =>
            !string.Equals(entry.Path, wizard.SelectedExe?.Path, StringComparison.OrdinalIgnoreCase)
        );
        Check(other is not null, "the wizard offers alternative executables");
        wizard.Title = "Custom title";
        wizard.AppIdText = "999";
        await wizard.SelectExecutableAsync(other);
        Check(
            wizard.Plan?.Record.Exe == other!.Path
                && wizard.SelectedExe == other
                && wizard.Title == "Custom title"
                && wizard.AppIdText == "999",
            "changing the executable refreshes detection without discarding user-edited fields"
        );

        var record = wizard.ToRecord();
        Check(
            record is { AppId: 999, Title: "Custom title" }
                && record.IniText.Contains("Exe=Second.exe", StringComparison.Ordinal)
                && record.IniText.Contains("RealAppId=999", StringComparison.Ordinal),
            "the final record combines the selected executable with the edited fields"
        );
    }

    [TestMethod]
    public void AutoConfigFormValuesKeepUnrelatedIniText()
    {
        const string original =
            "; keep this comment\r\n[Main]\r\nLanguage=english\r\nRealAppId=480\r\n[Loader]\r\nExe=Game.exe\r\n";
        var updated = GameAutoConfig.ApplyFormValues(
            original,
            70,
            [
                new DlcRecord { AppId = 100, Name = "Soundtrack" },
                new DlcRecord { AppId = 200, Name = "Quoted Name" },
            ]
        );
        Check(
            updated.Contains("; keep this comment", StringComparison.Ordinal)
                && updated.Contains("Language=english", StringComparison.Ordinal)
                && updated.Contains("Exe=Game.exe", StringComparison.Ordinal)
                && updated.Contains("RealAppId=70", StringComparison.Ordinal)
                && updated.Contains("[DLC]", StringComparison.Ordinal)
                && updated.Contains("100=Soundtrack", StringComparison.Ordinal)
                && updated.Contains("200=Quoted Name", StringComparison.Ordinal),
            "form changes touch only RealAppId and the selected DLC entries"
        );

        Throws<ArgumentException>(
            () =>
                GameAutoConfig.ApplyFormValues(
                    original,
                    70,
                    [new DlcRecord { AppId = 300, Name = "bad\nname" }]
                ),
            "a line-breaking DLC name is rejected instead of injecting INI content"
        );
    }
}
