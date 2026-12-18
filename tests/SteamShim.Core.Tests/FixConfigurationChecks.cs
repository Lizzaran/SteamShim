using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using SteamShim;

partial class Program
{
    static void TestFixConfiguration(string root)
    {
        TestFixConfigurationDefaultsAndValues(root);
        TestFixConfigurationValidation(root);
        TestFixConfigurationLoadConfigured(root);
        TestFixConfigurationEnvironment(root);
        TestFixRuntimeConstruction(root);
    }

    private static void CheckThrows<T>(Action action, string messagePart, string description)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T error)
        {
            Check(
                error.Message.Contains(messagePart, StringComparison.Ordinal),
                description + " (message: " + error.Message + ")"
            );
            return;
        }
        catch (Exception error)
        {
            Check(
                false,
                description + " (wrong exception " + error.GetType().Name + ": " + error.Message + ")"
            );
            return;
        }
        Check(false, description + " (no exception)");
    }

    private static readonly string[] InterfaceNames =
    [
        "Apps",
        "User",
        "Utils",
        "Storage",
        "UserStats",
        "Friends",
        "UGC",
        "Inventory",
        "AppTicket",
    ];

    private static void TestFixConfigurationDefaultsAndValues(string root)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "fix-defaults")).FullName;
        var minimal = FixConfiguration.LoadText("[Main]\nRealAppId=42\n", source);
        Check(minimal.RealAppId == 42, "defaults: RealAppId");
        Check(minimal.FakeAppId == 480, "defaults: FakeAppId");
        Check(minimal.Language == "english", "defaults: Language");
        Check(minimal.BuildId == 0, "defaults: BuildId");
        Check(!minimal.UnlockAllDlc, "defaults: UnlockAllDlc");
        Check(!minimal.HideModule, "defaults: HideModule");
        Check(minimal.Overlay, "defaults: Overlay");
        Check(minimal.Dlcs.Count == 0, "defaults: Dlcs empty");
        Check(
            string.Equals(minimal.InstallDir, Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase),
            "defaults: InstallDir is the source directory"
        );
        Check(
            string.Equals(
                minimal.SourceDirectory,
                Path.GetFullPath(source),
                StringComparison.OrdinalIgnoreCase
            ),
            "defaults: SourceDirectory is full path"
        );
        foreach (string name in InterfaceNames)
        {
            Check(minimal.Enabled(name) && minimal.Interfaces[name], "defaults: interface " + name);
        }
        Check(minimal.Enabled("NotAnInterface"), "defaults: unknown interface enabled");
        Check(minimal.Owns(42) && !minimal.Owns(43), "defaults: ownership");
        Check(
            minimal.Dlcs is { Count: 0 } && minimal.Interfaces.Count == InterfaceNames.Length,
            "defaults: collections initialized"
        );

        var initial = minimal.InitialEnvironment();
        Check(
            initial.Count == 3
                && initial["SteamAppId"] == "42"
                && initial["SteamGameId"] == "42"
                && initial["SteamOverlayGameId"] == "480",
            "InitialEnvironment maps app ids"
        );
        var connected = minimal.ConnectedEnvironment();
        Check(
            connected.Count == 2
                && connected["SteamAppId"] == "480"
                && connected["SteamGameId"] == "42"
                && !connected.ContainsKey("SteamOverlayGameId"),
            "ConnectedEnvironment maps app ids"
        );

        var defaultsFile = Path.Combine(source, "minimal.ini");
        File.WriteAllText(defaultsFile, "[Main]\nRealAppId=42\n");
        var loaded = FixConfiguration.Load(defaultsFile);
        Check(
            loaded.RealAppId == 42
                && loaded.FakeAppId == 480
                && loaded.Language == "english"
                && loaded.BuildId == 0
                && loaded.Overlay
                && !loaded.HideModule
                && !loaded.UnlockAllDlc,
            "FixConfiguration.Load reads the same defaults"
        );

        var fullSource = Directory.CreateDirectory(Path.Combine(root, "fix-full")).FullName;
        var otherInstall = Directory.CreateDirectory(Path.Combine(root, "install-target")).FullName;
        var full = FixConfiguration.LoadText(
            "[Main]\n"
                + "RealAppId=5472080\n"
                + "FakeAppId=481\n"
                + "BuildId=12345\n"
                + "Language=german\n"
                + "InstallDir=game\n"
                + "UnlockAllDLC=false\n"
                + "[Misc]\n"
                + "HideModule=on\n"
                + "Overlay=off\n"
                + "[Interfaces]\n"
                + "Apps=false\n"
                + "User=no\n"
                + "Utils=0\n"
                + "Storage=off\n"
                + "UserStats=TRUE\n"
                + "Friends=1\n"
                + "UGC=yes\n"
                + "Inventory=On\n"
                + "AppTicket=FALSE\n"
                + "Unknown=false\n"
                + "[DLC]\n"
                + "110902=Aurora Pass\n"
                + "42=Answer\n"
                + "[Storage]\n"
                + "DataDirectory=saves\n",
            fullSource
        );
        Check(full.RealAppId == 5472080, "full: RealAppId");
        Check(full.FakeAppId == 481, "full: FakeAppId");
        Check(full.BuildId == 12345, "full: BuildId");
        Check(full.Language == "german", "full: Language");
        Check(!full.UnlockAllDlc, "full: UnlockAllDLC=false");
        Check(full.HideModule, "full: HideModule=on");
        Check(!full.Overlay, "full: Overlay=off");
        Check(
            string.Equals(
                full.InstallDir,
                Path.GetFullPath(Path.Combine(fullSource, "game")),
                StringComparison.OrdinalIgnoreCase
            ),
            "full: relative InstallDir anchored to source"
        );
        Check(
            string.Equals(
                full.SourceDirectory,
                Path.GetFullPath(fullSource),
                StringComparison.OrdinalIgnoreCase
            ),
            "full: SourceDirectory"
        );
        Check(
            full.Dlcs.Count == 2
                && full.Dlcs[0].Id == 110902
                && full.Dlcs[0].Name == "Aurora Pass"
                && full.Dlcs[1].Id == 42
                && full.Dlcs[1].Name == "Answer",
            "full: DLC entries in order"
        );
        Check(
            !full.Enabled("Apps")
                && !full.Enabled("User")
                && !full.Enabled("Utils")
                && !full.Enabled("Storage")
                && full.Enabled("UserStats")
                && full.Enabled("Friends")
                && full.Enabled("UGC")
                && full.Enabled("Inventory")
                && !full.Enabled("AppTicket"),
            "full: interface switches"
        );
        Check(full.Enabled("UnknownInterface"), "full: unknown interface still enabled");
        Check(
            full.Owns(5472080) && full.Owns(110902) && full.Owns(42) && !full.Owns(7),
            "full: ownership with DLC and locked rest"
        );
        Check(
            full.InitialEnvironment()["SteamOverlayGameId"] == "481"
                && full.ConnectedEnvironment()["SteamAppId"] == "481"
                && full.ConnectedEnvironment()["SteamGameId"] == "5472080",
            "full: fake app id reaches environments"
        );

        var unlocked = FixConfiguration.LoadText("[Main]\nRealAppId=7\nUnlockAllDLC=true\n", fullSource);
        Check(unlocked.UnlockAllDlc && unlocked.Owns(123456), "unlock all owns arbitrary app id");

        var absoluteInstall = FixConfiguration.LoadText(
            "[Main]\nRealAppId=7\nInstallDir=" + otherInstall + "\n",
            fullSource
        );
        Check(
            string.Equals(absoluteInstall.InstallDir, otherInstall, StringComparison.OrdinalIgnoreCase),
            "absolute InstallDir kept"
        );

        var emptyInstall = FixConfiguration.LoadText("[Main]\nRealAppId=7\nInstallDir=\n", fullSource);
        Check(
            string.Equals(
                emptyInstall.InstallDir,
                Path.GetFullPath(fullSource),
                StringComparison.OrdinalIgnoreCase
            ),
            "empty InstallDir falls back to source directory"
        );

        foreach (string value in new[] { "true", "TRUE", "1", "yes", "on", " on ", "\"on\"" })
        {
            var config = FixConfiguration.LoadText(
                "[Main]\nRealAppId=1\nUnlockAllDLC=" + value + "\n",
                fullSource
            );
            Check(config.UnlockAllDlc, "bool truthy: " + value);
        }
        foreach (string value in new[] { "false", "FALSE", "0", "no", "off", " off " })
        {
            var config = FixConfiguration.LoadText(
                "[Main]\nRealAppId=1\nUnlockAllDLC=" + value + "\n",
                fullSource
            );
            Check(!config.UnlockAllDlc, "bool falsy: " + value);
        }

        var ignored = FixConfiguration.LoadText(
            "[Main]\nRealAppId=9\nNote=ignored\n[Loader]\nExe=ignored.exe\n[Other]\nFoo=bar\n",
            fullSource
        );
        Check(ignored.RealAppId == 9, "unknown sections and keys are ignored");
    }

    private static void TestFixConfigurationValidation(string root)
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "fix-invalid")).FullName;
        CheckThrows<FileNotFoundException>(
            () => FixConfiguration.Load(Path.Combine(source, "missing.ini")),
            "SteamShim.ini not found",
            "missing INI file throws FileNotFoundException"
        );
        CheckThrows<FormatException>(
            () => FixConfiguration.LoadText("[Main]\n", source),
            "RealAppId must be a positive decimal ID.",
            "missing RealAppId"
        );
        foreach (string value in new[] { "0", "-1", "abc", "12abc", "1.5", "4294967296" })
        {
            CheckThrows<FormatException>(
                () => FixConfiguration.LoadText("[Main]\nRealAppId=" + value + "\n", source),
                "RealAppId must be a positive decimal ID.",
                "invalid RealAppId: " + value
            );
        }
        foreach (string value in new[] { "0", "-1", "abc", "4294967296" })
        {
            CheckThrows<FormatException>(
                () => FixConfiguration.LoadText("[Main]\nRealAppId=1\nFakeAppId=" + value + "\n", source),
                "FakeAppId must be a positive decimal ID.",
                "invalid FakeAppId: " + value
            );
        }
        foreach (string value in new[] { "-1", "2147483648", "abc", "1.5" })
        {
            CheckThrows<FormatException>(
                () => FixConfiguration.LoadText("[Main]\nRealAppId=1\nBuildId=" + value + "\n", source),
                "BuildId must be a decimal number from 0 to 2147483647.",
                "invalid BuildId: " + value
            );
        }
        CheckThrows<FormatException>(
            () => FixConfiguration.LoadText("[Main]\nRealAppId=1\n[DLC]\n" + "x" + "=Dlc\n", source),
            "[DLC] invalid app id 'x'",
            "invalid DLC id: x"
        );
        try
        {
            var maxBuild = FixConfiguration.LoadText("[Main]\nRealAppId=1\nBuildId=2147483647\n", source);
            Check(maxBuild.BuildId == int.MaxValue, "BuildId int.MaxValue");
        }
        catch (Exception error)
        {
            Check(false, "BuildId int.MaxValue threw " + error.Message);
        }

        foreach (string key in new[] { "abc", "0", "-1" })
        {
            CheckThrows<FormatException>(
                () => FixConfiguration.LoadText("[Main]\nRealAppId=1\n[DLC]\n" + key + "=Dlc\n", source),
                "[DLC] invalid app id '" + key + "'",
                "invalid DLC id: " + key
            );
        }

        CheckThrows<FormatException>(
            () => FixConfiguration.LoadText("[Main]\nRealAppId=1\nUnlockAllDLC=maybe\n", source),
            "[Main] UnlockAllDLC: invalid boolean value 'maybe'",
            "invalid [Main] boolean"
        );
        CheckThrows<FormatException>(
            () => FixConfiguration.LoadText("[Main]\nRealAppId=1\n[Misc]\nHideModule=maybe\n", source),
            "[Misc] HideModule: invalid boolean value 'maybe'",
            "invalid [Misc] HideModule boolean"
        );
        CheckThrows<FormatException>(
            () => FixConfiguration.LoadText("[Main]\nRealAppId=1\n[Misc]\nOverlay=2\n", source),
            "[Misc] Overlay: invalid boolean value '2'",
            "invalid [Misc] Overlay boolean"
        );
        CheckThrows<FormatException>(
            () => FixConfiguration.LoadText("[Main]\nRealAppId=1\n[Interfaces]\nApps=maybe\n", source),
            "[Interfaces] Apps: invalid boolean value 'maybe'",
            "invalid [Interfaces] boolean"
        );
    }

    private sealed class TestIniMap : IDisposable
    {
        private readonly MemoryMappedFile file;
        private readonly MemoryMappedViewAccessor view;

        public TestIniMap(string name, string text, int? declaredLength = null, int? capacityOverride = null)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            int length = declaredLength ?? payload.Length;
            int capacity = capacityOverride ?? (8 + payload.Length);
            file = MemoryMappedFile.CreateNew(name, capacity);
            view = file.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.ReadWrite);
            byte[] header = new byte[8];
            BitConverter.GetBytes(length).CopyTo(header, 0);
            view.WriteArray(0, header, 0, header.Length);
            if (payload.Length > 0 && capacity >= 8 + payload.Length)
            {
                view.WriteArray(8, payload, 0, payload.Length);
            }
            view.Flush();
        }

        public byte ReadByte(int offset) => view.ReadByte(offset);

        public void Dispose()
        {
            view.Dispose();
            file.Dispose();
        }
    }

    private static void TestFixConfigurationLoadConfigured(string root)
    {
        string? previousMap = Environment.GetEnvironmentVariable("STEAMSHIM_INI_MAP");
        var source = Directory.CreateDirectory(Path.Combine(root, "fix-map")).FullName;
        var mapName = "Local\\SteamShim.Core.Tests." + Guid.NewGuid().ToString("N");
        var badMapName = "Local\\SteamShim.Core.Tests.Bad." + Guid.NewGuid().ToString("N");
        var missingMapName = "Local\\SteamShim.Core.Tests.Missing." + Guid.NewGuid().ToString("N");
        try
        {
            var missingPath = Path.Combine(source, "not-created.ini");
            using (
                var map = new TestIniMap(mapName, "[Main]\nRealAppId=314\n[Storage]\nDataDirectory=data\n")
            )
            {
                Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", mapName);
                var config = FixConfiguration.LoadConfigured(missingPath);
                Check(config.RealAppId == 314, "LoadConfigured reads environment mapping");
                Check(!File.Exists(missingPath), "LoadConfigured mapping does not need the file");
                Check(
                    string.Equals(
                        config.SourceDirectory,
                        Path.GetFullPath(source),
                        StringComparison.OrdinalIgnoreCase
                    ),
                    "LoadConfigured keeps the INI path directory as source"
                );
                Check(
                    string.Equals(
                        config.ResolveDataDirectory(),
                        Path.Combine(Path.GetFullPath(source), "data"),
                        StringComparison.OrdinalIgnoreCase
                    ),
                    "LoadConfigured resolves relative [Storage] DataDirectory"
                );
            }

            var existingPath = Path.Combine(source, "existing.ini");
            File.WriteAllText(existingPath, "[Main]\nRealAppId=1\n");
            using (var map = new TestIniMap(mapName, "[Main]\nRealAppId=271\n[UGC]\n42=From Map\n"))
            {
                Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", mapName);
                var config = FixConfiguration.LoadConfigured(existingPath);
                Check(config.RealAppId == 271, "mapping wins over an existing INI file");
            }

            using (var bad = new TestIniMap(badMapName, "", declaredLength: 1_000_000, capacityOverride: 12))
            {
                Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", badMapName);
                CheckThrows<InvalidDataException>(
                    () => FixConfiguration.LoadConfigured(missingPath),
                    "could not be read",
                    "invalid mapping header is reported"
                );
            }

            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", missingMapName);
            CheckThrows<InvalidDataException>(
                () => FixConfiguration.LoadConfigured(missingPath),
                missingMapName,
                "missing configured mapping is reported"
            );

            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", "");
            CheckThrows<FileNotFoundException>(
                () => FixConfiguration.LoadConfigured(missingPath),
                "SteamShim.ini not found",
                "empty mapping variable falls back to the INI file"
            );

            // Per-process transport (HideModule): name derived from the current PID.
            byte[] hash = SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    "SteamShim.IniMap.v1:" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
                )
            );
            string perProcessName = "Local\\" + Convert.ToHexString(hash.AsSpan(0, 16));
            var perProcessPath = Path.Combine(source, "per-process.ini");
            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", null);
            using (var map = new TestIniMap(perProcessName, "[Main]\nRealAppId=272\n"))
            {
                var config = FixConfiguration.LoadConfigured(perProcessPath);
                Check(config.RealAppId == 272, "LoadConfigured reads per-process mapping");
                Check(map.ReadByte(5) == 1, "per-process mapping is marked consumed");
            }
            var presentPath = Path.Combine(source, "present.ini");
            File.WriteAllText(presentPath, "[Main]\nRealAppId=273\n");
            var fallback = FixConfiguration.LoadConfigured(presentPath);
            Check(fallback.RealAppId == 273, "LoadConfigured falls back to file without a map");

            using (
                var bad = new TestIniMap(perProcessName, "", declaredLength: 1_000_000, capacityOverride: 12)
            )
            {
                CheckThrows<InvalidDataException>(
                    () => FixConfiguration.LoadConfigured(perProcessPath),
                    "runtime configuration mapping is invalid",
                    "invalid per-process mapping is reported"
                );
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", previousMap);
        }
    }

    private static void TestFixConfigurationEnvironment(string root)
    {
        string[] names = ["SteamAppId", "SteamGameId", "SteamOverlayGameId"];
        string?[] saved = names.Select(Environment.GetEnvironmentVariable).ToArray();
        string? savedCustom = Environment.GetEnvironmentVariable("SteamShimCoreTestVar");
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "fix-env")).FullName;
            var config = FixConfiguration.LoadText("[Main]\nRealAppId=77\nFakeAppId=480\n", source);
            var initial = config.InitialEnvironment();
            Check(
                initial["SteamAppId"] == "77"
                    && initial["SteamGameId"] == "77"
                    && initial["SteamOverlayGameId"] == "480",
                "InitialEnvironment exact values"
            );
            FixConfiguration.ApplyEnvironment(initial);
            Check(
                Environment.GetEnvironmentVariable("SteamAppId") == "77"
                    && Environment.GetEnvironmentVariable("SteamGameId") == "77"
                    && Environment.GetEnvironmentVariable("SteamOverlayGameId") == "480",
                "ApplyEnvironment applies initial values"
            );

            var connected = config.ConnectedEnvironment();
            Check(
                connected.Count == 2 && connected["SteamAppId"] == "480" && connected["SteamGameId"] == "77",
                "ConnectedEnvironment exact values"
            );
            FixConfiguration.ApplyEnvironment(connected);
            Check(
                Environment.GetEnvironmentVariable("SteamAppId") == "480"
                    && Environment.GetEnvironmentVariable("SteamGameId") == "77",
                "ApplyEnvironment applies connected values"
            );
            Check(
                Environment.GetEnvironmentVariable("SteamOverlayGameId") == "480",
                "ApplyEnvironment does not clear variables it does not contain"
            );

            FixConfiguration.ApplyEnvironment(
                new Dictionary<string, string> { ["SteamAppId"] = "5", ["SteamShimCoreTestVar"] = "applied" }
            );
            Check(
                Environment.GetEnvironmentVariable("SteamAppId") == "5"
                    && Environment.GetEnvironmentVariable("SteamGameId") == "77"
                    && Environment.GetEnvironmentVariable("SteamShimCoreTestVar") == "applied",
                "ApplyEnvironment applies arbitrary keys and leaves others"
            );
        }
        finally
        {
            for (int index = 0; index < names.Length; index++)
            {
                Environment.SetEnvironmentVariable(names[index], saved[index]);
            }
            Environment.SetEnvironmentVariable("SteamShimCoreTestVar", savedCustom);
        }
    }

    private static void TestFixRuntimeConstruction(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "fix-runtime")).FullName;
        File.WriteAllText(
            Path.Combine(directory, "schema.json"),
            """{"game":{"availableGameStats":{"achievements":[]}}}"""
        );
        File.WriteAllText(
            Path.Combine(directory, "inventory.json"),
            """{"item_definition_ids":[100],"items_count":1,"100":{"name":"Alpha","available_properties":"name"}}"""
        );
        Directory.CreateDirectory(Path.Combine(directory, "Workshop", "42"));
        File.WriteAllText(
            Path.Combine(directory, "SteamShim.ini"),
            "[Main]\nRealAppId=123\n[Storage]\nSchemaCache=schema.json\n[UGC]\n42=First Workshop\n"
        );
        var configuration = FixConfiguration.Load(Path.Combine(directory, "SteamShim.ini"));
        var data = Path.Combine(directory, "runtime-data");
        var runtime = new FixRuntime(configuration, data);
        Check(ReferenceEquals(runtime.Configuration, configuration), "FixRuntime keeps configuration");
        Check(
            string.Equals(runtime.DataDirectory, Path.GetFullPath(data), StringComparison.OrdinalIgnoreCase),
            "FixRuntime full data directory"
        );
        Check(Directory.Exists(runtime.DataDirectory), "FixRuntime creates the data directory");
        Check(
            string.Equals(
                runtime.Storage.Root,
                Path.Combine(Path.GetFullPath(data), "Saves"),
                StringComparison.OrdinalIgnoreCase
            ),
            "FixRuntime wires storage to data/Saves"
        );
        Check(
            runtime.Callbacks is not null
                && runtime.Stats is not null
                && runtime.Inventory is not null
                && runtime.Workshop is not null
                && runtime.Schema is not null
                && runtime.Tickets is not null,
            "FixRuntime exposes all services"
        );
        Check(runtime.SteamId == 0 && runtime.PersonaName is null, "FixRuntime identity defaults");
        runtime.SteamId = 0x0110000100001234UL;
        runtime.PersonaName = "Tester";
        Check(
            runtime.SteamId == 0x0110000100001234UL && runtime.PersonaName == "Tester",
            "FixRuntime identity settable"
        );
        Check(
            runtime.Workshop!.Items.Count == 1
                && runtime.Workshop.Items[0].Id == 42
                && runtime.Workshop.Items[0].Title == "First Workshop"
                && string.Equals(
                    runtime.Workshop.Items[0].Folder,
                    Path.GetFullPath(Path.Combine(directory, "Workshop", "42")),
                    StringComparison.OrdinalIgnoreCase
                ),
            "FixRuntime workshop loads [UGC] titles and source folders"
        );
        Check(
            runtime.Inventory!.Available
                && runtime.Inventory.DefinitionCount == 1
                && runtime.Inventory.DefinitionIds.SequenceEqual([100]),
            "FixRuntime inventory loads source definitions"
        );
        Check(
            runtime.Schema!.LastError is null
                && runtime.Schema.TryGetSnapshot(out var stats, out var achievements)
                && stats.Count == 0
                && achievements.Count == 0,
            "FixRuntime schema loads the configured local cache"
        );
        Check(
            runtime.Storage.Write("probe.bin", new byte[] { 1, 2, 3 })
                && runtime.Storage.Exists("probe.bin")
                && runtime.Storage.Size("probe.bin") == 3
                && Directory.Exists(Path.Combine(runtime.DataDirectory, "Saves")),
            "FixRuntime storage is usable and creates its Saves directory"
        );
    }
}
