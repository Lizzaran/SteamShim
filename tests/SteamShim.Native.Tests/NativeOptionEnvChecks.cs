using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SteamShim;

// Options / environment coverage for SteamShim.Native ( audit gaps ):
// SHIM_DEBUG_LOG, SHIM_TRACE, SHIM_STRICT_ABI spellings, SHIM_COMPAT_REPORT_DIR,
// STEAMSHIM_DISABLE_SELF_BOOTSTRAP, STEAMSHIM_INI_MAP / per-process maps through
// SteamShim_Initialize, and invalid/missing configuration reporting through
// SteamShim_LastError. Uses only managed Native.* APIs; no PE export names.
unsafe partial class Program
{
    [ModuleInitializer]
    internal static void OptionEnvChildProbeEntry()
    {
        string[] arguments = Environment.GetCommandLineArgs();
        int marker = Array.IndexOf(arguments, "--native-option-env-probe");
        if (marker < 0)
        {
            return;
        }

        string mode = marker + 1 < arguments.Length ? arguments[marker + 1] : "";
        if (mode == "options-only")
        {
            // Isolated entry for these checks ( useful while other suites are
            // being refactored in parallel ); normal runs call TestNativeOptionEnv
            // from Main after the shared fixtures were initialized.
            Environment.Exit(OptionEnvRunSelfTest());
        }

        int exitCode = 0;
        try
        {
            if (mode is "trace-on" or "trace-off")
            {
                Native.TraceCall("EnvTraceProbe");
            }
            else
            {
                exitCode = 2;
            }
        }
        catch
        {
            exitCode = 1;
        }

        // The child probe only exists to let the static traceEnabled field
        // ( initialized once per process ) observe SHIM_TRACE in a fresh process.
        Environment.Exit(exitCode);
    }

    private static int OptionEnvRunSelfTest()
    {
        string root = OptionEnvTempDirectory("selftest");
        try
        {
            Environment.SetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP", "1");
            Environment.SetEnvironmentVariable("STEAMSHIM_QUIET", "1");
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", null);
            Environment.SetEnvironmentVariable("SHIM_TRACE", null);
            Environment.SetEnvironmentVariable("SHIM_STRICT_ABI", null);
            Environment.SetEnvironmentVariable("SHIM_COMPAT_REPORT_DIR", null);
            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", null);
            Environment.SetEnvironmentVariable("STEAMSHIM_READY_EVENT", null);
            Environment.SetEnvironmentVariable("STEAMSHIM_EARLY_CLOAK", null);
            File.WriteAllText(
                Path.Combine(root, "schema.json"),
                """{"game":{"availableGameStats":{"achievements":[]}}}"""
            );
            File.WriteAllText(
                Path.Combine(root, "inventory.json"),
                """{"item_definition_ids":[],"items_count":0}"""
            );
            string ini = OptionEnvWriteIni(
                Path.Combine(root, "SteamShim.ini"),
                "[Main]",
                "RealAppId=5472080",
                "FakeAppId=480",
                "BuildId=42",
                "[Storage]",
                "SchemaCache=schema.json"
            );
            if (OptionEnvInitialize(ini, Path.Combine(root, "native-option-env")) != 1)
            {
                Console.Error.WriteLine("option/env self-test Initialize failed: " + Native.ReadLastError());
                return 1;
            }
            TestNativeOptionEnv();
            Console.WriteLine($"PASS: {checks} option/env checks (isolated)");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            OptionEnvDeleteDirectory(root);
        }
    }

    static void TestNativeOptionEnv()
    {
        TestDebugLogEnvironment();
        TestTraceEnvironment();
        TestStrictAbiSpellings();
        TestCompatibilityReportEnvironment();
        TestSelfBootstrapEnvironment();
        TestNativeInitializeMapAndConfig();
        TestNativeInitializeFailures();
    }

    private sealed class OptionEnvIniMap : IDisposable
    {
        private readonly MemoryMappedFile file;
        private readonly MemoryMappedViewAccessor view;

        public OptionEnvIniMap(
            string name,
            string text,
            int? declaredLength = null,
            int? capacityOverride = null
        )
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

    private static string OptionEnvTempDirectory(string label)
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "steamshim-native-options-" + label + "-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void OptionEnvDeleteDirectory(string? directory)
    {
        if (directory is null)
        {
            return;
        }

        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static string OptionEnvWriteIni(string path, params string[] lines)
    {
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static string OptionEnvPerProcessMapName(int processId)
    {
        byte[] hash = SHA256.HashData(
            Encoding.UTF8.GetBytes("SteamShim.IniMap.v1:" + processId.ToString(CultureInfo.InvariantCulture))
        );
        return @"Local\" + Convert.ToHexString(hash.AsSpan(0, 16));
    }

    private static byte OptionEnvInitialize(string iniPath, string dataPath)
    {
        nint iniPointer = Utf8(iniPath);
        nint dataPointer = Utf8(dataPath);
        try
        {
            var initialize = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Native.Initialize;
            return initialize(iniPointer, dataPointer, 0);
        }
        finally
        {
            Marshal.FreeCoTaskMem(iniPointer);
            Marshal.FreeCoTaskMem(dataPointer);
        }
    }

    private static (int ExitCode, string Output) OptionEnvRunChildProbe(
        string mode,
        string logPath,
        bool passLogVariable,
        string? trace
    )
    {
        string entry = Assembly.GetEntryAssembly()?.Location
            ?? throw new InvalidOperationException("Entry assembly location is unavailable.");
        string host = Environment.ProcessPath
            ?? throw new InvalidOperationException("Process path is unavailable.");
        var info = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(entry) ?? Environment.CurrentDirectory,
        };
        if (
            string.Equals(
                Path.GetFileNameWithoutExtension(host),
                "dotnet",
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            info.ArgumentList.Add(entry);
        }
        info.ArgumentList.Add("--native-option-env-probe");
        info.ArgumentList.Add(mode);
        info.Environment.Remove("SHIM_DEBUG_LOG");
        info.Environment.Remove("SHIM_TRACE");
        info.Environment.Remove("SHIM_COMPAT_REPORT_DIR");
        if (passLogVariable)
        {
            info.Environment["SHIM_DEBUG_LOG"] = logPath;
        }
        if (trace is not null)
        {
            info.Environment["SHIM_TRACE"] = trace;
        }
        info.Environment["STEAMSHIM_DISABLE_SELF_BOOTSTRAP"] = "1";
        info.Environment["STEAMSHIM_QUIET"] = "1";

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("Could not start probe.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000))
        {
            try
            {
                process.Kill(true);
            }
            catch
            {
                // Best effort.
            }
            process.WaitForExit(5000);
        }
        string output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        return (process.HasExited ? process.ExitCode : -1, output);
    }

    private static void TestDebugLogEnvironment()
    {
        string directory = OptionEnvTempDirectory("debug-log");
        string? previousLog = Environment.GetEnvironmentVariable("SHIM_DEBUG_LOG");
        FieldInfo lastErrorField = NativePrivateField("lastErrorMessage");
        string? previousLastError = (string?)lastErrorField.GetValue(null);
        try
        {
            string log = Path.Combine(directory, "native-debug.log");
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", log);
            Native.DebugLog("option-env-probe-line");
            Check(File.Exists(log), "SHIM_DEBUG_LOG creates the debug log file");
            string text = File.ReadAllText(log);
            Check(
                text.Contains("option-env-probe-line", StringComparison.Ordinal),
                "SHIM_DEBUG_LOG records DebugLog text"
            );
            Check(
                Regex.IsMatch(
                    text,
                    @"\[\d{2}:\d{2}:\d{2}\.\d{3}\] option-env-probe-line",
                    RegexOptions.Multiline
                ),
                "SHIM_DEBUG_LOG writes timestamped lines"
            );

            Native.RecordError(new InvalidOperationException("option-env-error"));
            text = File.ReadAllText(log);
            Check(
                text.Contains("ERROR: InvalidOperationException: option-env-error", StringComparison.Ordinal),
                "SHIM_DEBUG_LOG records RecordError details"
            );
            Check(
                Native.ReadLastError() == "option-env-error",
                "RecordError publishes the error through SteamShim_LastError"
            );
            Check(
                Regex.Matches(text, "option-env-probe-line").Count == 1,
                "SHIM_DEBUG_LOG appends one line per DebugLog call"
            );

            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", null);
            string beforeUnset = File.ReadAllText(log);
            Native.DebugLog("option-env-probe-after-unset");
            Native.RecordError(new InvalidOperationException("option-env-unset-error"));
            Check(File.ReadAllText(log) == beforeUnset, "unset SHIM_DEBUG_LOG suppresses debug log writes");
            Check(
                Native.ReadLastError() == "option-env-unset-error",
                "unset SHIM_DEBUG_LOG still records errors in SteamShim_LastError"
            );

            // An unwritable destination (an existing directory) must be ignored
            // without throwing or disturbing the error state.
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", directory);
            Native.DebugLog("cannot-write-here");
            Check(
                Native.ReadLastError() == "option-env-unset-error",
                "an unwritable SHIM_DEBUG_LOG does not disturb LastError"
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", previousLog);
            lastErrorField.SetValue(null, previousLastError);
            OptionEnvDeleteDirectory(directory);
        }
    }

    private static void TestTraceEnvironment()
    {
        string directory = OptionEnvTempDirectory("trace");
        try
        {
            string withLog = Path.Combine(directory, "trace-with-log.log");
            var on = OptionEnvRunChildProbe("trace-on", withLog, passLogVariable: true, trace: "1");
            Check(
                on.ExitCode == 0,
                "SHIM_TRACE=1 child probe exits cleanly (output: " + on.Output.Trim() + ")"
            );
            string onText = File.Exists(withLog) ? File.ReadAllText(withLog) : "";
            Check(
                onText.Contains("CALL EnvTraceProbe", StringComparison.Ordinal),
                "SHIM_TRACE=1 with SHIM_DEBUG_LOG records CALL lines"
            );

            string withoutLog = Path.Combine(directory, "trace-without-log.log");
            var onNoLog = OptionEnvRunChildProbe("trace-on", withoutLog, passLogVariable: false, trace: "1");
            Check(
                onNoLog.ExitCode == 0,
                "SHIM_TRACE=1 without SHIM_DEBUG_LOG exits cleanly (output: " + onNoLog.Output.Trim() + ")"
            );
            Check(!File.Exists(withoutLog), "SHIM_TRACE=1 without SHIM_DEBUG_LOG writes no trace file");

            string offLog = Path.Combine(directory, "trace-off.log");
            var off = OptionEnvRunChildProbe("trace-off", offLog, passLogVariable: true, trace: null);
            Check(
                off.ExitCode == 0,
                "unset SHIM_TRACE child probe exits cleanly (output: " + off.Output.Trim() + ")"
            );
            Check(
                !File.Exists(offLog)
                    || !File.ReadAllText(offLog).Contains("CALL EnvTraceProbe", StringComparison.Ordinal),
                "unset SHIM_TRACE does not write CALL lines"
            );

            string emptyTraceLog = Path.Combine(directory, "trace-empty.log");
            var empty = OptionEnvRunChildProbe("trace-off", emptyTraceLog, passLogVariable: true, trace: "");
            Check(
                empty.ExitCode == 0,
                "empty SHIM_TRACE child probe exits cleanly (output: " + empty.Output.Trim() + ")"
            );
            Check(
                !File.Exists(emptyTraceLog)
                    || !File.ReadAllText(emptyTraceLog)
                        .Contains("CALL EnvTraceProbe", StringComparison.Ordinal),
                "empty SHIM_TRACE does not write CALL lines"
            );
        }
        finally
        {
            OptionEnvDeleteDirectory(directory);
        }
    }

    // Mounts the argument-independent GetNumAchievements local for the newer
    // UserStats014 version. Under the strict policy the sentinel original runs;
    // after an opt-out ( 0/false/no ) the catalog adapter mounts.
    private static uint OptionEnvWrapNewerUserStats014()
    {
        var stableSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUserStats"] = new() { ["GetNumAchievements"] = 13 },
        };
        var stablePins = new Dictionary<string, string> { ["ISteamUserStats"] = "SteamUserStats014" };
        using var scope = new NativeRegistryScope(stableSlots, stablePins);
        var vtable = AllocateTestVtable(128);
        *(nint*)(vtable + 13 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel7777;
        var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION014");
        var table = *(nint**)wrapper;
        return ((delegate* unmanaged[Cdecl]<nint, uint>)table[13])(wrapper);
    }

    private static void TestStrictAbiSpellings()
    {
        uint mounted = (uint)Native.Runtime!.Schema.Achievements.Count;
        foreach (string value in new[] { "false", "no", "FALSE", "No", " false " })
        {
            using (new StrictAbiEnvironmentScope(value))
            {
                Check(
                    OptionEnvWrapNewerUserStats014() == mounted,
                    "SHIM_STRICT_ABI='" + value + "' opts out and mounts the adapter"
                );
            }
        }

        foreach (string value in new[] { "", "   ", "trueX", "true", "yes" })
        {
            using (new StrictAbiEnvironmentScope(value))
            {
                Check(
                    OptionEnvWrapNewerUserStats014() == 0x7777,
                    "SHIM_STRICT_ABI='" + value + "' keeps the strict default"
                );
            }
        }
    }

    private static void TestCompatibilityReportEnvironment()
    {
        string directory = OptionEnvTempDirectory("compat");
        string? previousDirectory = Environment.GetEnvironmentVariable("SHIM_COMPAT_REPORT_DIR");
        string? previousLog = Environment.GetEnvironmentVariable("SHIM_DEBUG_LOG");
        FieldInfo lastErrorField = NativePrivateField("lastErrorMessage");
        string? previousLastError = (string?)lastErrorField.GetValue(null);
        Native.ResetCompatibilityReportForTests();
        try
        {
            Environment.SetEnvironmentVariable("SHIM_COMPAT_REPORT_DIR", null);
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", null);
            Check(
                Native.BeginCompatibilityInterface("SteamFutureInterface001", null, null, null, false, false)
                    is null,
                "unset SHIM_COMPAT_REPORT_DIR disables compatibility report builders"
            );

            string reports = Path.Combine(directory, "nested", "reports");
            Environment.SetEnvironmentVariable("SHIM_COMPAT_REPORT_DIR", reports);
            Native.RecordUnknownFamilyPassThrough("SteamFutureInterface001");
            string report = Path.Combine(reports, $"steamshim-compat-{Environment.ProcessId}.json");
            Check(File.Exists(report), "SHIM_COMPAT_REPORT_DIR creates a missing report directory on write");
            if (File.Exists(report))
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(report));
                Check(
                    document.RootElement.GetProperty("schema").GetString() == "steamshim.compatibility/1",
                    "missing-directory report uses the compatibility schema"
                );
                Check(
                    document
                        .RootElement.GetProperty("interfaces")
                        .EnumerateArray()
                        .Any(item => item.GetProperty("version").GetString() == "SteamFutureInterface001"),
                    "missing-directory report records the interface"
                );
            }

            // A regular file at the report directory path cannot be created as
            // a directory: the write failure stays best-effort and is only
            // reported through the debug log, never through LastError.
            string blocker = Path.Combine(directory, "not-a-directory");
            File.WriteAllText(blocker, "block");
            string debugLog = Path.Combine(directory, "compat-debug.log");
            Environment.SetEnvironmentVariable("SHIM_COMPAT_REPORT_DIR", blocker);
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", debugLog);
            Native.RecordUnknownFamilyPassThrough("SteamFutureInterface001");
            string debugText = File.Exists(debugLog) ? File.ReadAllText(debugLog) : "";
            Check(
                debugText.Contains("Compatibility report write failed:", StringComparison.Ordinal),
                "an unwritable SHIM_COMPAT_REPORT_DIR is reported through SHIM_DEBUG_LOG"
            );
            Check(
                (string?)lastErrorField.GetValue(null) == previousLastError,
                "an unwritable SHIM_COMPAT_REPORT_DIR does not disturb LastError"
            );
        }
        finally
        {
            Native.ResetCompatibilityReportForTests();
            Environment.SetEnvironmentVariable("SHIM_COMPAT_REPORT_DIR", previousDirectory);
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", previousLog);
            lastErrorField.SetValue(null, previousLastError);
            OptionEnvDeleteDirectory(directory);
        }
    }

    private static void TestSelfBootstrapEnvironment()
    {
        string directory = OptionEnvTempDirectory("self-bootstrap");
        FieldInfo attachedField = NativePrivateField("attached");
        FieldInfo handleField = NativePrivateField("moduleHandle");
        FieldInfo pathField = NativePrivateField("moduleFilePath");
        FieldInfo readyNameField = NativePrivateField("capturedReadyEventName");
        FieldInfo readyHandleField = NativePrivateField("readyEventHandle");
        FieldInfo readySignaledField = NativePrivateField("readySignaled");
        FieldInfo scheduledField = NativePrivateField("bootstrapScheduled");
        FieldInfo pendingField = NativePrivateField("attachPendingOperations");
        FieldInfo lastErrorField = NativePrivateField("lastErrorMessage");

        bool savedAttached = (bool)attachedField.GetValue(null)!;
        nint savedHandle = (nint)handleField.GetValue(null)!;
        string savedPath = (string)pathField.GetValue(null)!;
        string? savedReadyName = (string?)readyNameField.GetValue(null);
        nint savedReadyHandle = (nint)readyHandleField.GetValue(null)!;
        bool savedReadySignaled = (bool)readySignaledField.GetValue(null)!;
        bool savedScheduled = (bool)scheduledField.GetValue(null)!;
        int savedPending = (int)pendingField.GetValue(null)!;
        string? savedLastError = (string?)lastErrorField.GetValue(null);
        var savedFilter = Native.AttachLoaderStepFilter;
        var savedOverride = Native.AttachLoaderStepOverride;
        string? savedDisable = Environment.GetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP");
        string? savedReady = Environment.GetEnvironmentVariable("STEAMSHIM_READY_EVENT");
        string? savedEarly = Environment.GetEnvironmentVariable("STEAMSHIM_EARLY_CLOAK");
        string? savedLog = Environment.GetEnvironmentVariable("SHIM_DEBUG_LOG");
        try
        {
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", null);
            Environment.SetEnvironmentVariable("STEAMSHIM_EARLY_CLOAK", null);
            attachedField.SetValue(null, false);
            handleField.SetValue(null, (nint)1);
            pathField.SetValue(null, Path.Combine(directory, "SteamShim.dll"));
            readyNameField.SetValue(null, null);
            readyHandleField.SetValue(null, (nint)0);
            readySignaledField.SetValue(null, false);
            lastErrorField.SetValue(null, null);
            scheduledField.SetValue(null, false);
            pendingField.SetValue(null, 0);
            Native.AttachLoaderStepOverride = null;
            Native.AttachLoaderStepFilter = _ => false;

            foreach (string disabled in new[] { "1", "true" })
            {
                string readyName = "SteamShimOptionEnvReady-" + Guid.NewGuid().ToString("N");
                Environment.SetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP", disabled);
                Environment.SetEnvironmentVariable("STEAMSHIM_READY_EVENT", readyName);
                Native.InitializeModule();
                Check(
                    !(bool)scheduledField.GetValue(null)! && (int)pendingField.GetValue(null)! == 0,
                    "STEAMSHIM_DISABLE_SELF_BOOTSTRAP=" + disabled + " suppresses the worker"
                );
                Check(
                    Environment.GetEnvironmentVariable("STEAMSHIM_READY_EVENT") == readyName,
                    "STEAMSHIM_DISABLE_SELF_BOOTSTRAP=" + disabled + " leaves the handshake env"
                );
                Check(
                    !(bool)attachedField.GetValue(null)!,
                    "STEAMSHIM_DISABLE_SELF_BOOTSTRAP=" + disabled + " does not attach"
                );
            }

            Environment.SetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP", null);
            string workerReadyName = "SteamShimOptionEnvReady-" + Guid.NewGuid().ToString("N");
            using var workerReady = new EventWaitHandle(false, EventResetMode.ManualReset, workerReadyName);
            Environment.SetEnvironmentVariable("STEAMSHIM_READY_EVENT", workerReadyName);
            Native.InitializeModule();
            Check(
                Environment.GetEnvironmentVariable("STEAMSHIM_READY_EVENT") is null,
                "the unset-disable path consumes the ready-event handshake"
            );
            Check(
                workerReady.WaitOne(10000),
                "without STEAMSHIM_DISABLE_SELF_BOOTSTRAP the worker runs and signals ready"
            );
            var deadline = Stopwatch.StartNew();
            while ((int)pendingField.GetValue(null)! != 0 && deadline.ElapsedMilliseconds < 5000)
            {
                Thread.Sleep(10);
            }
            Check((bool)attachedField.GetValue(null)!, "the self-bootstrap worker completes the attach");
            Check(
                !(bool)scheduledField.GetValue(null)! && (int)pendingField.GetValue(null)! == 0,
                "the self-bootstrap worker releases its scheduled attach credit"
            );
        }
        finally
        {
            Native.AttachLoaderStepFilter = savedFilter;
            Native.AttachLoaderStepOverride = savedOverride;
            attachedField.SetValue(null, savedAttached);
            handleField.SetValue(null, savedHandle);
            pathField.SetValue(null, savedPath);
            readyNameField.SetValue(null, savedReadyName);
            readyHandleField.SetValue(null, savedReadyHandle);
            readySignaledField.SetValue(null, savedReadySignaled);
            scheduledField.SetValue(null, savedScheduled);
            pendingField.SetValue(null, savedPending);
            lastErrorField.SetValue(null, savedLastError);
            Environment.SetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP", savedDisable);
            Environment.SetEnvironmentVariable("STEAMSHIM_READY_EVENT", savedReady);
            Environment.SetEnvironmentVariable("STEAMSHIM_EARLY_CLOAK", savedEarly);
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", savedLog);
            OptionEnvDeleteDirectory(directory);
        }
    }

    private static void TestNativeInitializeMapAndConfig()
    {
        string directory = OptionEnvTempDirectory("initialize");
        string? previousMap = Environment.GetEnvironmentVariable("STEAMSHIM_INI_MAP");
        string? previousLog = Environment.GetEnvironmentVariable("SHIM_DEBUG_LOG");
        string[] appliedNames = ["SteamAppId", "SteamGameId", "SteamOverlayGameId"];
        string?[] appliedSaved = appliedNames.Select(Environment.GetEnvironmentVariable).ToArray();
        FieldInfo lastErrorField = NativePrivateField("lastErrorMessage");
        string? previousLastError = (string?)lastErrorField.GetValue(null);
        try
        {
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", null);
            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", null);
            File.WriteAllText(
                Path.Combine(directory, "schema.json"),
                """{"game":{"availableGameStats":{"achievements":[]}}}"""
            );

            // 1. Defaults and config-file loading through the managed Initialize.
            using (new NativeIsolationScope())
            {
                Native.Runtime = null!;
                string defaultsDir = Path.Combine(directory, "defaults");
                Directory.CreateDirectory(defaultsDir);
                File.WriteAllText(
                    Path.Combine(defaultsDir, "schema.json"),
                    """{"game":{"availableGameStats":{"achievements":[]}}}"""
                );
                string ini = OptionEnvWriteIni(
                    Path.Combine(defaultsDir, "SteamShim.ini"),
                    "[Main]",
                    "RealAppId=77",
                    "[Storage]",
                    "SchemaCache=schema.json"
                );
                string data = Path.Combine(defaultsDir, "data");
                Check(
                    OptionEnvInitialize(ini, data) == 1,
                    "SteamShim_Initialize accepts a minimal configuration"
                );
                Check(Native.Runtime is not null, "Initialize publishes the runtime");
                FixConfiguration configuration = Native.Runtime!.Configuration;
                Check(configuration.RealAppId == 77, "Initialize loads RealAppId");
                Check(configuration.FakeAppId == 480, "Initialize applies the FakeAppId default");
                Check(configuration.Language == "english", "Initialize applies the Language default");
                Check(configuration.BuildId == 0, "Initialize applies the BuildId default");
                Check(configuration.UnlockAllDlc == false, "Initialize defaults UnlockAllDLC");
                Check(configuration.HideModule == false, "Initialize defaults HideModule");
                Check(configuration.Overlay, "Initialize defaults Overlay=true");
                Check(configuration.Dlcs.Count == 0, "Initialize defaults to no DLC entries");
                Check(
                    configuration.Enabled("Apps")
                        && configuration.Enabled("User")
                        && configuration.Enabled("Utils")
                        && configuration.Enabled("Storage")
                        && configuration.Enabled("UserStats")
                        && configuration.Enabled("Friends")
                        && configuration.Enabled("UGC")
                        && configuration.Enabled("Inventory")
                        && configuration.Enabled("AppTicket"),
                    "Initialize defaults all nine interfaces to enabled"
                );
                Check(
                    string.Equals(
                        configuration.SourceDirectory,
                        Path.GetFullPath(defaultsDir),
                        StringComparison.OrdinalIgnoreCase
                    ),
                    "Initialize anchors SourceDirectory at the INI directory"
                );
                Check(
                    string.Equals(
                        configuration.InstallDir,
                        Path.GetFullPath(defaultsDir),
                        StringComparison.OrdinalIgnoreCase
                    ),
                    "Initialize defaults InstallDir to the source directory"
                );
                Check(
                    string.Equals(
                        Native.Runtime.DataDirectory,
                        Path.GetFullPath(data),
                        StringComparison.OrdinalIgnoreCase
                    ),
                    "Initialize anchors the data directory"
                );
                Check(
                    Native.Runtime.Storage is not null
                        && Native.Runtime.Stats is not null
                        && Native.Runtime.Inventory is not null
                        && Native.Runtime.Workshop is not null
                        && Native.Runtime.Schema is not null
                        && Native.Runtime.Tickets is not null,
                    "Initialize wires all runtime services"
                );
                Check(
                    Environment.GetEnvironmentVariable("SteamAppId") == "77"
                        && Environment.GetEnvironmentVariable("SteamGameId") == "77"
                        && Environment.GetEnvironmentVariable("SteamOverlayGameId") == "480",
                    "Initialize applies the initial environment IDs"
                );
            }

            // 2. STEAMSHIM_INI_MAP supplies the complete configuration with
            //    [Interfaces] / [DLC] and overrides an absent INI file.
            using (new NativeIsolationScope())
            {
                Native.Runtime = null!;
                string mapDir = Path.Combine(directory, "map-config");
                Directory.CreateDirectory(mapDir);
                File.WriteAllText(
                    Path.Combine(mapDir, "schema.json"),
                    """{"game":{"availableGameStats":{"achievements":[]}}}"""
                );
                string iniPath = Path.Combine(mapDir, "SteamShim.ini");
                string text =
                    "[Main]\n"
                    + "RealAppId=5472081\n"
                    + "FakeAppId=481\n"
                    + "BuildId=9\n"
                    + "Language=german\n"
                    + "InstallDir=relative-install\n"
                    + "UnlockAllDLC=true\n"
                    + "[Misc]\n"
                    + "HideModule=false\n"
                    + "Overlay=false\n"
                    + "[Interfaces]\n"
                    + "Apps=false\n"
                    + "Utils=true\n"
                    + "[DLC]\n"
                    + "42=Map DLC\n"
                    + "[Storage]\n"
                    + "SchemaCache=schema.json\n";
                string mapName = "Local\\SteamShim.NativeOptionEnvMap." + Guid.NewGuid().ToString("N");
                using var map = new OptionEnvIniMap(mapName, text);
                Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", mapName);
                string data = Path.Combine(mapDir, "data");
                Check(
                    OptionEnvInitialize(iniPath, data) == 1,
                    "Initialize reads STEAMSHIM_INI_MAP without an INI file"
                );
                Check(!File.Exists(iniPath), "the mapped configuration does not create an INI file");
                Check(Native.Runtime is not null, "mapped Initialize publishes the runtime");
                FixConfiguration configuration = Native.Runtime!.Configuration;
                Check(configuration.RealAppId == 5472081, "mapped RealAppId");
                Check(configuration.FakeAppId == 481, "mapped FakeAppId");
                Check(configuration.BuildId == 9, "mapped BuildId");
                Check(configuration.Language == "german", "mapped Language");
                Check(configuration.UnlockAllDlc, "mapped UnlockAllDLC");
                Check(!configuration.HideModule, "mapped HideModule=false");
                Check(!configuration.Overlay, "mapped Overlay=false");
                Check(
                    string.Equals(
                        configuration.InstallDir,
                        Path.GetFullPath(Path.Combine(mapDir, "relative-install")),
                        StringComparison.OrdinalIgnoreCase
                    ),
                    "mapped relative InstallDir is anchored at the INI directory"
                );
                Check(
                    !configuration.Enabled("Apps") && configuration.Enabled("Utils"),
                    "mapped [Interfaces] toggles are loaded"
                );
                Check(
                    configuration.Enabled("User")
                        && configuration.Enabled("Storage")
                        && configuration.Enabled("UserStats")
                        && configuration.Enabled("Friends")
                        && configuration.Enabled("UGC")
                        && configuration.Enabled("Inventory")
                        && configuration.Enabled("AppTicket"),
                    "unspecified mapped interfaces stay enabled"
                );
                Check(
                    configuration.Dlcs.Count == 1
                        && configuration.Dlcs[0].Id == 42
                        && configuration.Dlcs[0].Name == "Map DLC"
                        && configuration.Owns(42),
                    "mapped [DLC] entries are loaded and owned"
                );
                Check(
                    Environment.GetEnvironmentVariable("SteamAppId") == "5472081"
                        && Environment.GetEnvironmentVariable("SteamGameId") == "5472081"
                        && Environment.GetEnvironmentVariable("SteamOverlayGameId") == "481",
                    "mapped Initialize applies the initial environment IDs"
                );
                nint original = AllocateTestInstance(AllocateTestVtable(128));
                Check(
                    Native.Wrap(original, "STEAMAPPS_INTERFACE_VERSION009") == original,
                    "a disabled interface category passes the original through"
                );
                nint enabledOriginal = AllocateTestInstance(AllocateTestVtable(128));
                Check(
                    Native.Wrap(enabledOriginal, "ISteamUtils011") != enabledOriginal,
                    "an enabled interface category is wrapped"
                );
            }
            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", null);

            // 3. HideModule per-process map: without STEAMSHIM_INI_MAP the shim
            //    reads the PID-derived mapping and marks it consumed.
            using (new NativeIsolationScope())
            {
                Native.Runtime = null!;
                string perDir = Path.Combine(directory, "per-process");
                Directory.CreateDirectory(perDir);
                File.WriteAllText(
                    Path.Combine(perDir, "schema.json"),
                    """{"game":{"availableGameStats":{"achievements":[]}}}"""
                );
                string iniPath = OptionEnvWriteIni(
                    Path.Combine(perDir, "SteamShim.ini"),
                    "[Main]",
                    "RealAppId=111",
                    "[Storage]",
                    "SchemaCache=schema.json"
                );
                string mapName = OptionEnvPerProcessMapName(Environment.ProcessId);
                using var map = new OptionEnvIniMap(
                    mapName,
                    "[Main]\nRealAppId=222\n[Storage]\nSchemaCache=schema.json\n"
                );
                string data = Path.Combine(perDir, "data");
                Check(
                    OptionEnvInitialize(iniPath, data) == 1,
                    "Initialize reads the PID-derived per-process map"
                );
                Check(
                    Native.Runtime is not null && Native.Runtime.Configuration.RealAppId == 222,
                    "the per-process map wins over the on-disk INI"
                );
                Check(map.ReadByte(5) == 1, "the per-process map is marked consumed");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", previousMap);
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", previousLog);
            for (int index = 0; index < appliedNames.Length; index++)
            {
                Environment.SetEnvironmentVariable(appliedNames[index], appliedSaved[index]);
            }
            lastErrorField.SetValue(null, previousLastError);
            OptionEnvDeleteDirectory(directory);
        }
    }

    private static void TestNativeInitializeFailures()
    {
        string directory = OptionEnvTempDirectory("initialize-failures");
        string? previousMap = Environment.GetEnvironmentVariable("STEAMSHIM_INI_MAP");
        string? previousLog = Environment.GetEnvironmentVariable("SHIM_DEBUG_LOG");
        FieldInfo lastErrorField = NativePrivateField("lastErrorMessage");
        string? previousLastError = (string?)lastErrorField.GetValue(null);
        try
        {
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", null);
            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", null);
            string data = Path.Combine(directory, "data");

            void ExpectFailure(string name, string iniPath, string expectedError)
            {
                using var scope = new NativeIsolationScope();
                Native.Runtime = null!;
                Check(OptionEnvInitialize(iniPath, data) == 0, name + ": Initialize returns 0");
                Check(Native.Runtime is null, name + ": no runtime is published on failure");
                string lastError = Native.ReadLastError();
                Check(
                    lastError.Contains(expectedError, StringComparison.Ordinal),
                    name + ": LastError contains '" + expectedError + "' (got '" + lastError + "')"
                );
            }

            ExpectFailure(
                "missing INI file",
                Path.Combine(directory, "missing.ini"),
                "SteamShim.ini not found"
            );
            ExpectFailure(
                "invalid RealAppId",
                OptionEnvWriteIni(Path.Combine(directory, "bad-appid.ini"), "[Main]", "RealAppId=0"),
                "RealAppId must be a positive decimal ID."
            );
            ExpectFailure(
                "invalid [Misc] boolean",
                OptionEnvWriteIni(
                    Path.Combine(directory, "bad-bool.ini"),
                    "[Main]",
                    "RealAppId=1",
                    "[Misc]",
                    "HideModule=maybe"
                ),
                "[Misc] HideModule: invalid boolean value 'maybe'"
            );
            ExpectFailure(
                "invalid [Interfaces] boolean",
                OptionEnvWriteIni(
                    Path.Combine(directory, "bad-interface.ini"),
                    "[Main]",
                    "RealAppId=1",
                    "[Interfaces]",
                    "Apps=maybe"
                ),
                "[Interfaces] Apps: invalid boolean value 'maybe'"
            );
            ExpectFailure(
                "invalid [DLC] id",
                OptionEnvWriteIni(
                    Path.Combine(directory, "bad-dlc.ini"),
                    "[Main]",
                    "RealAppId=1",
                    "[DLC]",
                    "abc=Bad DLC"
                ),
                "[DLC] invalid app id 'abc'"
            );

            string missingMapName = "Local\\SteamShim.NativeOptionEnvMissing." + Guid.NewGuid().ToString("N");
            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", missingMapName);
            ExpectFailure(
                "missing STEAMSHIM_INI_MAP target",
                Path.Combine(directory, "any.ini"),
                "could not be read"
            );

            string badMapName = "Local\\SteamShim.NativeOptionEnvBadMap." + Guid.NewGuid().ToString("N");
            using (new OptionEnvIniMap(badMapName, "", declaredLength: 1_000_000, capacityOverride: 12))
            {
                Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", badMapName);
                ExpectFailure(
                    "invalid STEAMSHIM_INI_MAP header",
                    Path.Combine(directory, "any.ini"),
                    "could not be read"
                );
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("STEAMSHIM_INI_MAP", previousMap);
            Environment.SetEnvironmentVariable("SHIM_DEBUG_LOG", previousLog);
            lastErrorField.SetValue(null, previousLastError);
            OptionEnvDeleteDirectory(directory);
        }
    }
}
