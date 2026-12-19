using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SteamShim.Loader;

internal static unsafe partial class Program
{
    private const int ExitOk = ExitCodes.Ok;
    private const int ExitUsage = ExitCodes.Usage;
    private const int ExitLaunchError = ExitCodes.LaunchError;
    private const int ExitInjectError = ExitCodes.InjectError;
    private const int ExitUnexpected = ExitCodes.Unexpected;

    // Keeps the managed-launch configuration mapping alive for the whole loader
    // lifetime ( child processes inherit only the mapping name ).
    internal static IniMap? activeIniMap;
    internal static string? activeIniText;
    private static int lastStartedPid;

    private static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--restore-appid-after-exit")
        {
            if (
                args.Length == 4
                && int.TryParse(args[1], out int restorePid)
                && long.TryParse(args[2], out long expectedCreation)
                && SteamAppIdFile.IsGuardPath(args[3])
            )
            {
                return RestoreAppIdAfterExit(restorePid, expectedCreation, args[3]);
            }
            Console.Error.WriteLine("[SteamShim.Loader] Invalid --restore-appid-after-exit invocation.");
            return ExitUsage;
        }
        if (args.Length == 0 && FindConfigPath() is null)
        {
            PrintHelp();
            return ExitUsage;
        }

        Options o = Options.Parse(args);
        if (o.Help)
        {
            PrintHelp();
            return ExitOk;
        }
        if (o.ParseError != null)
        {
            Console.Error.WriteLine("[SteamShim.Loader] " + o.ParseError);
            Console.Error.WriteLine("Run with --help to see all options.");
            return ExitUsage;
        }

        try
        {
            ApplyIni(o);
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine("[SteamShim.Loader] " + ex.Message);
            return ExitUsage;
        }
        catch (Exception ex)
        {
            // I/O and access errors from IniFile.Load would otherwise end the
            // loader with a crash dump BEFORE the logger exists - a clean
            // usage error with the actual reason is the documented behavior.
            Console.Error.WriteLine("[SteamShim.Loader] Configuration could not be read: " + ex.Message);
            return ExitUsage;
        }

        using var log = new Logger(o.Verbose, o.Quiet, o.LogFile);
        try
        {
            return Run(o, log);
        }
        catch (Exception ex)
        {
            log.Error("Unexpected error: " + ex.Message);
            log.Detail(ex.ToString());
            return ExitUnexpected;
        }
        finally
        {
            TrustPolicy.ReleaseProtectedFiles();
        }
    }

    private static int Run(Options o, Logger log)
    {
        Native.TryEnableDebugPrivilege(log);
        if (TrustPolicy.Elevated)
        {
            log.Detail(
                "Elevated token detected - the elevation trust policy is active ( no CWD search paths, "
                    + "trusted-only DLL/INI/sibling/target paths, locked file handles )."
            );
        }

        // Problems the INI parser found ( invalid booleans/numbers ) - reported
        // late, but reported instead of being silently swallowed.
        foreach (string warning in o.IniWarnings)
        {
            log.Warn(warning);
        }

        if (InjectionService.DelegationDepth >= InjectionService.MaxDelegationDepth)
        {
            log.Error(
                $"Delegation depth limit ({InjectionService.MaxDelegationDepth}) exceeded - "
                    + "refusing to start another loader recursively."
            );
            return ExitUsage;
        }

        // ---- Helper mode: only inject into a running process (bitness delegation). ----
        if (o.AttachPid > 0)
        {
            if (o.DllFiles.Count == 0)
            {
                log.Error("--attach requires --dll.");
                return ExitUsage;
            }
            // Search order for the DLLs of an attached process: directory of the
            // TARGET exe first, then CWD ( non-elevated only ) and the loader
            // directory.
            var attachDirs = new List<string> { AppContext.BaseDirectory };
            if (!TrustPolicy.Elevated)
            {
                // the current directory is never a search path for an
                // elevated loader.
                attachDirs.Insert(0, Environment.CurrentDirectory);
            }
            string? attachImg = ProcessList.GetImagePath(o.AttachPid, o.AttachCreationTime);
            if (attachImg is not null && Path.GetDirectoryName(attachImg) is string attachDir)
            {
                attachDirs.Insert(0, attachDir);
            }
            List<string>? attachDlls = ResolveDllList(o.DllFiles, attachDirs.ToArray(), log);
            if (attachDlls is null)
            {
                return ExitUsage;
            }
            if (!ValidateShimSidecars(o, attachDlls, log))
            {
                return ExitUsage;
            }
            using var svc = new InjectionService(
                log,
                attachDlls,
                o.ResolveMethod(),
                o.BootstrapName,
                o.EffectiveIniPath,
                o.IniMapName,
                o.LogFile,
                hiddenIniText: o.HideModule && o.IniMapName is not null ? activeIniText : null,
                guardSteamAppId: o.RemoveSteamAppId
            );

            // steam_appid.txt next to the attached process's exe: the same
            // best-effort GoldSrc trap guard as in the launch path ( previously
            // --attach ignored RemoveSteamAppId completely ).
            string? attachAppIdFile = attachImg is null
                ? null
                : Path.Combine(Path.GetDirectoryName(attachImg)!, SteamAppIdFile.FileName);
            if (attachAppIdFile is not null)
            {
                // A previous loader crash may have left the game's original
                // steam_appid.txt as a .steamshim-bak next to the target.
                SteamAppIdFile.TryRecoverBackup(attachAppIdFile, log);
            }
            bool movedAppIdFile =
                o.RemoveSteamAppId
                && attachAppIdFile is not null
                && SteamAppIdFile.TryMoveAway(attachAppIdFile, log);
            try
            {
                // --attach honors --verify ( the previous hard-coded 'false'
                // ignored the option ).
                return svc.TryInjectPid(
                    o.AttachPid,
                    "PID " + o.AttachPid,
                    IntPtr.Zero,
                    0,
                    verify: o.Verify,
                    expectedCreationTime: o.AttachCreationTime
                )
                    ? ExitOk
                    : ExitInjectError;
            }
            finally
            {
                if (
                    movedAppIdFile
                    && attachAppIdFile is not null
                    && !SteamAppIdFile.StartDeferredRestore(o.AttachPid, attachAppIdFile, log)
                )
                {
                    SteamAppIdFile.TryMoveBack(attachAppIdFile, log);
                }
            }
        }

        // ---- Resolve paths ----
        string? exe = ResolveTargetExe(o, log);
        if (exe is null)
        {
            return ExitUsage;
        }
        string workDir = string.IsNullOrWhiteSpace(o.WorkDir)
            ? Path.GetDirectoryName(exe)!
            : Path.GetFullPath(o.WorkDir);
        if (!Directory.Exists(workDir))
        {
            log.Error($"Working directory does not exist: {workDir}");
            return ExitUsage;
        }
        // the elevated game inherits the elevated token and the working
        // directory as its CWD - a user-writable directory there is a DLL-search
        // and configuration hijack. The default ( the target exe's directory ) is
        // already covered by the target-exe check; an explicit --workdir / INI
        // WorkDir must pass the trust policy as well.
        if (TrustPolicy.Elevated && !TrustPolicy.IsTrustedDirectory(workDir, out string workDirReason))
        {
            log.Error(
                $"Refusing to use working directory '{workDir}' while running elevated: {workDirReason}. "
                    + TrustPolicy.ElevatedGuidance
            );
            return ExitUsage;
        }
        if (TrustPolicy.Elevated)
        {
            log.Detail($"Elevated trust policy: verified working directory '{workDir}'.");
        }
        List<string>? dlls = ResolveDll(o, workDir, Path.GetDirectoryName(exe)!, log);
        if (dlls is null)
        {
            return ExitUsage;
        }
        if (!ValidateShimSidecars(o, dlls, log))
        {
            return ExitUsage;
        }

        PeMachine? exeArch = PeInfo.TryReadMachine(exe);
        log.Detail($"Target exe: {exe}  [{PeInfo.Describe(exeArch)}]");
        foreach (string dll in dlls)
        {
            // Architecture per DLL is only REPORTED here: a mismatched entry is
            // filtered out per target at injection time ( mixed x64/x86 lists are
            // legitimate and documented ) - fatal is only an empty remainder.
            log.Detail($"DLL      : {dll}  [{PeInfo.Describe(PeInfo.TryReadMachine(dll))}]");
        }
        log.Detail($"Working directory: {workDir}");
        if (o.InjectNames.Count > 0)
        {
            log.Detail($"Inject targets: {string.Join("; ", o.InjectNames)}");
        }

        bool self32 = IntPtr.Size == 4;
        if (exeArch != null && PeInfo.Is32Bit(exeArch.Value) != self32)
        {
            // Our own bitness does not match the target: delegate the entire launch
            // to the matching loader.
            string sib = InjectionService.SiblingPath(PeInfo.Is32Bit(exeArch.Value));
            if (!File.Exists(sib))
            {
                // The file name alone is ambiguous in the release layout (
                // both loaders are called SteamShim.Loader.exe ): show where
                // the sibling is expected, relative to our own folder.
                string expected = Path.GetRelativePath(AppContext.BaseDirectory, Path.GetFullPath(sib));
                log.Error(
                    $"This is the {(self32 ? "x86" : "x64")} loader, but the target is {PeInfo.Describe(exeArch)}. "
                        + $"Please also provide the matching sibling at '{expected}' (see README)."
                );
                return ExitUsage;
            }
            if (!RequireTrustedLaunchInput(sib, "sibling loader", log))
            {
                return ExitUsage;
            }
            log.Info(
                $"Target is {PeInfo.Describe(exeArch)} - delegating the entire launch to {Path.GetRelativePath(AppContext.BaseDirectory, sib)}."
            );
            bool hiddenDelegation = o.HideModule && o.IniMapName is not null && activeIniMap is not null;
            if (hiddenDelegation)
            {
                // The sibling loader re-reads this mapping. Clear the earlier
                // consumption mark so its handshake identifies the sibling's
                // read before the parent drops its own handle.
                activeIniMap!.ResetConsumed();
            }
            Process? p;
            try
            {
                var psi = new ProcessStartInfo(sib)
                {
                    UseShellExecute = false,
                    CreateNoWindow = !o.ShowConsole,
                };
                string[] argv = Environment.GetCommandLineArgs();
                for (int i = 1; i < argv.Length; i++)
                {
                    psi.ArgumentList.Add(argv[i]);
                }
                psi.Environment[InjectionService.DelegationDepthVariable] =
                    InjectionService.NextDelegationDepth();
                if (o.IniPath is null && o.EffectiveIniPath is not null)
                {
                    psi.ArgumentList.Add("--ini");
                    psi.ArgumentList.Add(o.EffectiveIniPath);
                }
                p = Process.Start(psi);
            }
            catch
            {
                if (hiddenDelegation)
                    ReleaseActiveIniMap();
                throw;
            }
            if (p is null)
            {
                log.Error("Could not start the sibling loader.");
                if (hiddenDelegation)
                    ReleaseActiveIniMap();
                return ExitLaunchError;
            }
            using (p)
            {
                if (hiddenDelegation)
                    WaitForDelegatedSiblingIniRead(p, log);
                HideConsoleIfRequested(o, log);
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        if (
            o.HideModule
            && o.IniMapName is not null
            && activeIniMap is not null
            && o.InjectNames.Count == 0
            && !o.DebugFollow
        )
        {
            // HideModule direct launch: the shim gets its configuration from
            // the per-process mapping. The launcher-side mapping only carried
            // the text into the loader and can disappear before the game runs.
            ReleaseActiveIniMap();
        }

        return StartAndInject(o, log, exe, workDir, dlls, exeArch);
    }

    private static void WaitForDelegatedSiblingIniRead(Process sibling, Logger log)
    {
        IniMap? map = activeIniMap;
        if (map is null)
            return;

        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!map.IsConsumed && !sibling.HasExited && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }

        if (map.IsConsumed)
        {
            ReleaseActiveIniMap();
            return;
        }

        if (sibling.HasExited)
        {
            log.Detail(
                "The delegated loader exited before reading the configuration mapping - dropping the handoff map."
            );
            ReleaseActiveIniMap();
            return;
        }

        log.Warn(
            "The delegated loader did not confirm reading the configuration mapping "
                + "within 15 s - the parent keeps its handle for the sibling."
        );
    }

    private static void ReleaseActiveIniMap()
    {
        activeIniMap?.Dispose();
        activeIniMap = null;
    }

    private static int StartAndInject(
        Options o,
        Logger log,
        string exe,
        string workDir,
        IReadOnlyList<string> dlls,
        PeMachine? exeArch
    )
    {
        // GoldSrc trap guard target: the path of a possibly shipped
        // 'steam_appid.txt' next to the game exe ( handled below ).
        string appIdFilePath = Path.Combine(Path.GetDirectoryName(exe)!, SteamAppIdFile.FileName);
        // A crashed previous run may have left the original file as a backup;
        // recover it before this run guards or uses steam_appid.txt.
        SteamAppIdFile.TryRecoverBackup(appIdFilePath, log);

        // GoldSrc trap ([Loader] RemoveSteamAppId=true / --remove-steam-appid):
        // a shipped steam_appid.txt triggers SteamAPI_RestartAppIfNecessary - Steam
        // would start the game NEW (without our emulation) or fail for a game that
        // is not owned. Move it aside, push it back later on every exit path - best
        // effort as always.
        bool movedAppIdFile = o.RemoveSteamAppId && SteamAppIdFile.TryMoveAway(appIdFilePath, log);
        lastStartedPid = 0;

        try
        {
            return StartAndInjectCore(o, log, exe, workDir, dlls, exeArch);
        }
        finally
        {
            // Cleanup on all exit paths: after the game ends ('Target exited' or
            // 'All processes exited'), with --no-wait, at the end of the --debug loop
            // and on launch/injection failures - best effort, never aborting.
            if (movedAppIdFile)
            {
                if (
                    !(
                        o.NoWait
                        && lastStartedPid > 0
                        && SteamAppIdFile.StartDeferredRestore(lastStartedPid, appIdFilePath, log)
                    )
                )
                {
                    SteamAppIdFile.TryMoveBack(appIdFilePath, log);
                }
            }
        }
    }

    private static int StartAndInjectCore(
        Options o,
        Logger log,
        string exe,
        string workDir,
        IReadOnlyList<string> dlls,
        PeMachine? exeArch
    )
    {
        string exeName = Path.GetFileName(exe);
        string dllNames = string.Join(", ", dlls.Select(d => Path.GetFileName(d)));
        bool hiddenProcessConfig = o.HideModule && o.IniMapName is not null;
        using var inject = new InjectionService(
            log,
            dlls,
            o.ResolveMethod(),
            o.BootstrapName,
            o.EffectiveIniPath,
            o.IniMapName,
            o.LogFile,
            hiddenIniText: hiddenProcessConfig ? activeIniText : null,
            guardSteamAppId: o.RemoveSteamAppId
        );
        // Pattern hit on the started exe ( name OR path pattern ): the root is
        // injected DIRECTLY - and the watcher keeps running for children ( L1:
        // watch is decoupled from 'direct' ). A skip-list hit on the started
        // exe suppresses the root injection entirely ( '--skip' promises
        // 'never inject processes with a matching name' - the root included ).
        bool skipRoot = o.SkipsStartedExe(exe);
        if (skipRoot && o.InjectsStartedExe(exe))
        {
            log.Info(
                "The started exe matches the skip list - it is launched WITHOUT injection"
                    + (o.InjectNames.Count > 0 ? " (the watcher stays active for child processes)." : ".")
            );
        }
        bool direct = o.InjectsStartedExe(exe) && !skipRoot;
        bool watch = o.InjectNames.Count > 0;
        string? shimDll = dlls.FirstOrDefault(d =>
            string.Equals(Path.GetFileName(d), "SteamShim.dll", StringComparison.OrdinalIgnoreCase)
        );
        // Effective [Misc] HideModule - the SAME source the shim itself reads:
        // an explicit configuration map is authoritative; without a map the
        // shim reads its own sidecar SteamShim.ini next to SteamShim.dll ( the
        // loader's own INI is a different configuration then ). Early cloak and
        // the automatic direct-launch detach both use this one decision, so a
        // loader-INI-only HideModule neither cloaks nor detaches and a
        // sidecar-only HideModule does both.
        bool effectiveHideModule = o.IniMapName is not null
            ? o.HideModule
            : shimDll is not null && ShimConfigHidesModule(shimDll, log);
        if (o.IniMapName is null && o.HideModule && !effectiveHideModule)
        {
            log.Detail(
                "HideModule: the loader's own [Misc] HideModule=true is not used without --ini-map - the "
                    + "shim sidecar SteamShim.ini next to SteamShim.dll is authoritative (no early cloak or "
                    + "auto-detach without it)."
            );
        }
        // HideModule direct launches already hide the shim and its map; do not
        // leave the loader process visible for the rest of the game session.
        // Watch/debug need the loader for later injections, and a deferred
        // steam_appid removal needs it to restore the file when the target
        // exits.
        bool detachAfterInjection =
            effectiveHideModule && direct && !watch && !o.DebugFollow && !o.RemoveSteamAppId;

        // Direct launches of SteamShim.dll use the module's own initializer
        // bootstrap. The loader announces itself through a readiness event so
        // it can wait for a cloaked module that no longer appears in the
        // loader lists. Only the default/off bootstrap contract fits: a custom
        // export is still called explicitly through the module list below.
        bool selfBootstrapTarget =
            direct
            && !watch
            && !o.DebugFollow
            // x86 NativeAOT does not run the module initializer on load, so the
            // explicit attach remains the only reliable bootstrap there.
            && IntPtr.Size == 8
            && IsLoaderSelfBootstrapName(o.BootstrapName)
            && !(Environment.GetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP") is "1" or "true")
            && shimDll is not null;
        IntPtr readyEvent = IntPtr.Zero;
        bool steamEnvironmentSet = false;
        if (selfBootstrapTarget)
        {
            string readyEventName = $"Local\\SteamShim.Ready.{Environment.ProcessId}.{Guid.NewGuid():N}";
            readyEvent = Native.CreateEventW(IntPtr.Zero, true, false, readyEventName);
            if (readyEvent != IntPtr.Zero)
            {
                inject.ReadyEvent = readyEvent;
                Environment.SetEnvironmentVariable("STEAMSHIM_READY_EVENT", readyEventName);
                steamEnvironmentSet = true;
                // The effective configuration source decides: an explicit map is
                // the shim's complete configuration and wins over any sidecar next
                // to the DLL; without a map the shim reads its sidecar
                // (trust-validated when elevated).
                if (effectiveHideModule)
                {
                    // The shim then hides itself from the module initializer,
                    // before the first game instruction.
                    Environment.SetEnvironmentVariable("STEAMSHIM_EARLY_CLOAK", "1");
                }
            }
            else
            {
                log.Warn(
                    "SteamShim readiness event could not be created - using the module list for verification."
                );
            }
        }

        // --no-wait returns BEFORE anything could be injected: reject the
        // combination explicitly instead of silently doing nothing. In debug mode
        // the injection only happens inside the loop - never reachable with
        // --no-wait; in watch mode without a pattern hit on the started exe the
        // child injection would never run.
        if (o.NoWait && o.DebugFollow)
        {
            log.Error(
                "--no-wait cannot be combined with --debug: the debug loop must run for the injection."
            );
            return ExitUsage;
        }
        if (o.NoWait && watch && !direct)
        {
            log.Error(
                "--no-wait with an inject pattern that does not match the started exe: nothing would be "
                    + "injected before the loader exits. Extend the pattern so it matches the started exe "
                    + "or drop --no-wait."
            );
            return ExitUsage;
        }

        // Watch baseline: processes that already exist must never be injected.
        // Taken HERE - immediately before CreateProcessW - so a launcher that
        // brings the game up before the watcher loop spins up is still detected
        // ( the old first-snapshot-inside-Run missed such processes ).
        var baselinePids = new List<int>(200);
        bool baselineOk = false;
        for (int attempt = 0; attempt < 5 && !baselineOk; attempt++)
        {
            if (ProcessList.TrySnapshot(out var baseline))
            {
                foreach (ProcessList.ProcEntry p in baseline)
                {
                    baselinePids.Add(p.Pid);
                }
                baselineOk = true;
            }
            else
            {
                Thread.Sleep(50);
            }
        }
        if (!baselineOk && watch)
        {
            log.Error(
                "Could not take the initial process snapshot - the watch baseline cannot be established; aborting."
            );
            return ExitLaunchError;
        }

        // The injected shim reads the managed runtime configuration from the
        // same mapping. Only the mapping name travels in the environment; the
        // loader keeps the mapping handle alive. With HideModule the shim reads
        // a per-process mapping derived from its PID instead; the game must not
        // inherit the name through its environment.
        string? previousIniMap = Environment.GetEnvironmentVariable(IniMap.EnvironmentVariable);
        bool iniMapEnvironmentChanged = false;
        if (hiddenProcessConfig)
        {
            if (previousIniMap is not null)
            {
                Environment.SetEnvironmentVariable(IniMap.EnvironmentVariable, null);
                iniMapEnvironmentChanged = true;
            }
        }
        else if (o.IniMapName is not null)
        {
            Environment.SetEnvironmentVariable(IniMap.EnvironmentVariable, o.IniMapName);
            iniMapEnvironmentChanged = true;
        }
        else if (previousIniMap is not null)
        {
            Environment.SetEnvironmentVariable(IniMap.EnvironmentVariable, null);
            iniMapEnvironmentChanged = true;
        }
        // The delegation marker belongs to loader-to-loader launches only; the
        // game must not inherit it. The loader's own marker is restored right
        // after CreateProcessW for later sibling delegations.
        string? previousDelegationDepth = Environment.GetEnvironmentVariable(
            InjectionService.DelegationDepthVariable
        );
        bool delegationEnvironmentChanged = false;
        if (previousDelegationDepth is not null)
        {
            Environment.SetEnvironmentVariable(InjectionService.DelegationDepthVariable, null);
            delegationEnvironmentChanged = true;
        }

        string cmdLine = "\"" + exe + "\"" + (o.GameArgs.Length > 0 ? " " + o.GameArgs : "");
        var siEx = new Native.StartupInfoExW
        {
            StartupInfo = new StartupInfoW { cb = (uint)sizeof(StartupInfoW) },
        };
        if (o.Minimize)
        {
            // Start the game minimized WITHOUT activating its window - the
            // desktop stays usable ( automated test runs, working alongside ).
            // STARTF_USESHOWWINDOW = 0x01, SW_SHOWMINNOACTIVE = 6.
            siEx.StartupInfo.dwFlags |= 0x01;
            siEx.StartupInfo.wShowWindow = 6;
            log.Detail("Startup hint: minimized, no focus change.");
        }

        IntPtr attrList = IntPtr.Zero;
        bool attrListInitialized = false;
        IntPtr parentHandle = IntPtr.Zero;
        IntPtr cmd = Marshal.StringToHGlobalUni(cmdLine);
        IntPtr envBlock = IntPtr.Zero;
        bool okCreate;
        int createErrorCode = 0;
        ProcessInformation pi;
        try
        {
            // Direct case: start suspended so we can inject BEFORE the first
            // instruction. Launcher case: start normally (injection happens later,
            // into the target).
            uint flags = o.DebugFollow ? Native.DEBUG_PROCESS : (direct ? Native.CREATE_SUSPENDED : 0);

            // Spoof the parent process ([Loader] SpoofParent / --spoof-parent):
            // the target then sees e.g. explorer.exe as parent instead of the
            // loader. Only for GUI targets (games) - console targets need their
            // real parent process. Fault-tolerant: without a candidate or on API
            // errors the target starts normally.
            if (o.SpoofParentEnabled() && PeInfo.IsWindowsGui(exe))
            {
                parentHandle = Native.OpenParentCandidate(o.SpoofParent);
                if (parentHandle != IntPtr.Zero)
                {
                    IntPtr size = IntPtr.Zero;
                    Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                    if (size.ToInt64() > 0)
                    {
                        attrList = Marshal.AllocHGlobal(size);
                        attrListInitialized = Native.InitializeProcThreadAttributeList(
                            attrList,
                            1,
                            0,
                            ref size
                        );
                        // lpValue is a POINTER to the value (here: &hParent), not the
                        // handle itself - CreateProcessW dereferences it only at start.
                        if (
                            attrListInitialized
                            && Native.UpdateProcThreadAttribute(
                                attrList,
                                0,
                                (IntPtr)Native.PROC_THREAD_ATTRIBUTE_NUMBER,
                                (nint)(&parentHandle),
                                (IntPtr)sizeof(IntPtr),
                                IntPtr.Zero,
                                IntPtr.Zero
                            )
                        )
                        {
                            siEx.AttributeList = attrList;
                            siEx.StartupInfo.cb = (uint)sizeof(Native.StartupInfoExW);
                            flags |= Native.EXTENDED_STARTUPINFO_PRESENT;
                            log.Detail($"Parent process spoofed as '{o.SpoofParent}'.");
                        }
                        else
                        {
                            log.Detail(
                                "Parent spoofing: attribute list could not be set up - starting normally."
                            );
                        }
                    }
                    else
                    {
                        log.Detail("Parent spoofing: attribute list size unavailable - starting normally.");
                    }
                }
                else
                {
                    log.Detail("Parent spoofing: no candidate - starting normally.");
                }
            }
            else if (o.SpoofParentEnabled())
            {
                log.Detail("Parent spoofing: console target - starting normally.");
            }

            // The child environment is simply inherited - this way SHIM_DEBUG_LOG
            // (and everything else) also reaches the injected DLL in the game, just
            // as it did with the old winmm proxy. Explicit env blocks are unnecessary.

            log.Detail(
                $"before CreateProcessW: flags=0x{flags:X}, cb={siEx.StartupInfo.cb}, "
                    + $"attr=0x{attrList:X}, parent=0x{parentHandle:X}, env=0x{envBlock:X}"
            );
            okCreate = Native.CreateProcessW(
                IntPtr.Zero,
                cmd,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                flags,
                envBlock,
                workDir,
                (nint)(&siEx),
                out pi
            );
            if (!okCreate)
            {
                // Capture the Win32 error before any cleanup/logging call can
                // overwrite the thread's last-error value.
                createErrorCode = Marshal.GetLastWin32Error();
            }
            log.Detail($"CreateProcessW returned: {okCreate}");
        }
        finally
        {
            Marshal.FreeHGlobal(cmd);
            if (envBlock != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(envBlock);
            }

            if (steamEnvironmentSet)
            {
                // The child captured the environment at CreateProcess time;
                // do not leak the loader's handshake into later children.
                Environment.SetEnvironmentVariable("STEAMSHIM_READY_EVENT", null);
                Environment.SetEnvironmentVariable("STEAMSHIM_EARLY_CLOAK", null);
            }
            if (iniMapEnvironmentChanged)
            {
                Environment.SetEnvironmentVariable(IniMap.EnvironmentVariable, previousIniMap);
            }
            if (delegationEnvironmentChanged)
            {
                Environment.SetEnvironmentVariable(
                    InjectionService.DelegationDepthVariable,
                    previousDelegationDepth
                );
            }

            if (attrList != IntPtr.Zero)
            {
                if (attrListInitialized)
                {
                    Native.DeleteProcThreadAttributeList(attrList);
                }

                Marshal.FreeHGlobal(attrList);
            }

            if (parentHandle != IntPtr.Zero)
            {
                Native.CloseHandle(parentHandle);
            }
        }
        if (!okCreate)
        {
            log.Error("Could not start the process: " + Injector.Describe(createErrorCode, "CreateProcessW"));
            return ExitLaunchError;
        }

        int pid = (int)pi.dwProcessId;
        lastStartedPid = pid;

        if (o.DebugFollow)
        {
            // the debuggee was started with DEBUG_PROCESS. Detach the
            // default kill-on-exit BEFORE the hidden-map setup so an error
            // below cannot end in the global "Unexpected error"/exit 99 path
            // with the debuggee left to the debugger teardown. On failure the
            // debuggee is terminated explicitly and the loader reports exit 4.
            Native.DebugSetProcessKillOnExit(0);
            if (hiddenProcessConfig)
            {
                if (!inject.TryEnsureHiddenMapFor(pid, out _))
                {
                    log.Error(
                        $"HideModule: the debuggee (PID {pid}) cannot be initialized - terminating it and "
                            + "reporting exit code 4."
                    );
                    Native.TerminateProcess(pi.hProcess, 1);
                    Native.WaitForSingleObject(pi.hProcess, 5000);
                    Native.CloseHandle(pi.hThread);
                    Native.CloseHandle(pi.hProcess);
                    return ExitInjectError;
                }
            }
            Native.CloseHandle(pi.hThread);
            HideConsoleIfRequested(o, log);
            if (!o.Minimize)
            {
                WindowFocus.Start(pid);
            }
            var dbg = new DebugLoop(o, log, inject, dlls, SelfNames(), exe);
            return dbg.Run(pi.hProcess, pi.dwProcessId);
        }

        if (direct)
        {
            bool resumed = false;
            try
            {
                log.Info($"Target started: {exeName} (PID {pid}).");
                log.Info($"Injecting {dllNames} ...");
                if (
                    !inject.TryInjectPid(
                        pid,
                        exeName,
                        pi.hProcess,
                        pi.dwThreadId,
                        verify: o.Verify,
                        out var injectableDlls
                    )
                )
                {
                    log.Error(
                        "Injection into the main process failed - the process is terminated again so "
                            + "nothing stays half-started."
                    );
                    Native.TerminateProcess(pi.hProcess, 1);
                    Native.CloseHandle(pi.hProcess);
                    Native.CloseHandle(pi.hThread);
                    return ExitInjectError;
                }

                if (
                    selfBootstrapTarget
                    && readyEvent != IntPtr.Zero
                    && inject.IsVerified(pid, "SteamShim.dll")
                )
                {
                    // The game is still suspended here. The shim has already
                    // signaled readiness, so its named handshake event can vanish
                    // before the first game instruction.
                    CloseReadyEvent(inject, ref readyEvent);
                }

                Native.ResumeThread(pi.hThread);
                resumed = true;
                Native.CloseHandle(pi.hThread);
                log.Info("Main process resumed.");

                // Deferred bootstrap calls (apc/hijack on the suspended start): the
                // module is loaded only NOW. With loadlib/nt the list is empty and
                // nothing happens here (performance as before).
                if (inject.HasPendingBootstrap)
                {
                    bool bootstrapOk = inject.RunPendingBootstrap(pi.hProcess, pid);
                    if (
                        bootstrapOk
                        && selfBootstrapTarget
                        && readyEvent != IntPtr.Zero
                        && inject.IsVerified(pid, "SteamShim.dll")
                    )
                    {
                        CloseReadyEvent(inject, ref readyEvent);
                    }
                    if (!bootstrapOk)
                    {
                        log.Error(
                            "The deferred load/bootstrap did not complete after the target started - "
                                + "terminating the target and reporting exit code 4."
                        );
                        Native.TerminateProcess(pi.hProcess, 1);
                        Native.CloseHandle(pi.hProcess);
                        return ExitInjectError;
                    }
                }

                // APC wait stub: release its executable page and completion flag
                // after the startup thread has left the stub.
                if (inject.HasPendingApcCleanup)
                {
                    inject.RunPendingApcCleanup(pi.hProcess, pid);
                }

                // Hijack: the path block is released in the target now that the
                // call has demonstrably run ( the stub stays mapped ).
                if (inject.HasPendingHijackCleanup)
                {
                    inject.RunPendingHijackCleanup(pi.hProcess, pid);
                }

                if (o.Verify)
                {
                    foreach (string dll in injectableDlls)
                    {
                        if (!inject.VerifyModule(pid, Path.GetFileName(dll), attempts: 8))
                        {
                            log.Error(
                                $"Verification failed: '{Path.GetFileName(dll)}' is not loaded in the target "
                                    + $"(PID {pid}) - reporting exit code 4."
                            );
                            Native.CloseHandle(pi.hProcess);
                            return ExitInjectError;
                        }
                    }
                }
            }
            catch (Exception error)
            {
                log.Error("Unexpected error during direct injection: " + error.Message);
                log.Detail(error.ToString());
                if (!resumed)
                {
                    Native.TerminateProcess(pi.hProcess, 1);
                    Native.CloseHandle(pi.hThread);
                }
                Native.CloseHandle(pi.hProcess);
                return ExitInjectError;
            }
        }
        else
        {
            // Launcher case: the launcher itself deliberately gets no injection.
            Native.ResumeThread(pi.hThread);
            Native.CloseHandle(pi.hThread);
            if (o.InjectNames.Count > 0)
            {
                log.Info(
                    $"Launcher started: {exeName} (PID {pid}) - waiting for '{string.Join("; ", o.InjectNames)}' ..."
                );
            }
            else
            {
                // Only reachable when the started exe is on the skip list: a
                // plain launch without any injection.
                log.Info($"Started: {exeName} (PID {pid}) - no injection (skip list).");
            }
        }

        if (!watch && readyEvent != IntPtr.Zero)
        {
            // All direct verification is complete at this point; the event has
            // no further use for the remaining lifetime of the target.
            CloseReadyEvent(inject, ref readyEvent);
        }

        HideConsoleIfRequested(o, log);
        if (!o.Minimize && !o.NoWait)
        {
            WindowFocus.Start(pid);
        }

        if (o.NoWait || detachAfterInjection)
        {
            log.Info(
                o.NoWait ? "Loader exiting (--no-wait)." : "Loader detaching after injection (HideModule)."
            );
            Native.CloseHandle(pi.hProcess);
            return ExitOk;
        }

        if (!watch)
        {
            Native.WaitForSingleObject(pi.hProcess, unchecked(0xFFFFFFFFu));
            Native.GetExitCodeProcess(pi.hProcess, out uint code);
            Native.CloseHandle(pi.hProcess);
            log.Info($"Target exited (exit code {code}).");
            return unchecked((int)code);
        }

        // Watch (also alongside a direct root injection - L1): children matching
        // the pattern are injected; the loader stays until everything is gone.
        var watcher = new InjectWatch(o, log, inject, pid, pi.hProcess, SelfNames(), baselinePids);
        int exit = watcher.Run();
        log.Info(
            $"All processes exited - the loader is exiting (exit code of the launched process: {exit})."
        );
        Native.CloseHandle(pi.hProcess);
        return exit;
    }

    private static bool IsLoaderSelfBootstrapName(string name) =>
        name.Length == 0
        || name.Equals(Injector.DefaultBootstrapName, StringComparison.OrdinalIgnoreCase)
        || name.Equals("off", StringComparison.OrdinalIgnoreCase);

    // Internal helper mode: wait for the target process to exit, then restore
    // the guarded steam_appid.txt. Spawned by StartDeferredRestore for
    // --no-wait and --attach, where the loader returns before the game ends.
    private static int RestoreAppIdAfterExit(int pid, long expectedCreation, string path)
    {
        try
        {
            // Bind the wait to the process INSTANCE ( PID + creation time ), not
            // to a recyclable PID. If the original process is gone ( OpenProcess
            // fails, or the handle belongs to a newer instance with the same
            // PID ), restore immediately.
            IntPtr target = Native.OpenProcess(
                Native.SYNCHRONIZE | Native.PROCESS_QUERY_LIMITED_INFORMATION,
                false,
                (uint)pid
            );
            if (target != IntPtr.Zero)
            {
                try
                {
                    bool timed = Native.GetProcessTimes(target, out long created, out _, out _, out _);
                    if (timed && expectedCreation != 0 && created == expectedCreation)
                    {
                        Native.WaitForSingleObject(target, Native.INFINITE);
                    }
                }
                finally
                {
                    Native.CloseHandle(target);
                }
            }
        }
        catch (Exception)
        {
            // Even if waiting failed, still attempt the restore below.
        }
        using var log = new Logger(false, false, null) { ConsoleOut = false };
        SteamAppIdFile.TryMoveBack(path, log);
        return ExitOk;
    }

    private static void CloseReadyEvent(InjectionService inject, ref IntPtr readyEvent)
    {
        if (readyEvent == IntPtr.Zero)
        {
            return;
        }

        Native.CloseHandle(readyEvent);
        readyEvent = IntPtr.Zero;
        inject.ReadyEvent = IntPtr.Zero;
    }

    /// <summary>
    /// Reads [Misc] HideModule from the INI the shim itself will read ( next to
    /// the injected DLL ). Only a confirmed true value enables the early cloak
    /// handshake; every doubt leaves the normal attach-time path in charge.
    /// </summary>
    private static void HideConsoleIfRequested(Options o, Logger log)
    {
        if (o.ShowConsole || Native.GetConsoleWindow() == IntPtr.Zero)
            return;
        Native.FreeConsole();
        if (!Console.IsOutputRedirected)
            log.ConsoleOut = false;
        log.Info("Console window hidden - the loader keeps running in the background.");
    }

    private static string? ShimConfigPath(string dllAbsolutePath)
    {
        string? directory = Path.GetDirectoryName(dllAbsolutePath);
        return directory is null ? null : Path.Combine(directory, "SteamShim.ini");
    }

    /// <summary>
    /// Elevated launch preflight for the shim's own sidecar SteamShim.ini.
    /// Without a configuration map the shim reads that file next to its DLL;
    /// an elevated loader therefore refuses an existing sidecar that is not
    /// trusted (or cannot be locked) before it launches or injects. An
    /// explicit --ini-map reaches a self-started game through its environment
    /// and every hidden-map target through a per-PID map, so only those cases
    /// are covered without the sidecar. An --attach target or a watched
    /// process may not carry the map environment (the loader cannot set it),
    /// so a non-hidden map validates the sidecar as well.
    /// </summary>
    private static bool ValidateShimSidecars(Options o, IReadOnlyList<string> dlls, Logger log)
    {
        if (!TrustPolicy.Elevated)
        {
            return true;
        }
        bool mapAuthoritative =
            o.IniMapName is not null && (o.HideModule || (o.AttachPid <= 0 && o.InjectNames.Count == 0));
        if (mapAuthoritative)
        {
            return true;
        }
        foreach (string dllAbs in dlls)
        {
            if (!string.Equals(Path.GetFileName(dllAbs), "SteamShim.dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string? sidecar = ShimConfigPath(dllAbs);
            if (sidecar is null || !File.Exists(sidecar))
            {
                continue;
            }
            if (!TrustPolicy.IsTrustedFile(sidecar, out string trustReason))
            {
                log.Error(
                    $"Refusing to use shim configuration '{sidecar}' while running elevated: "
                        + $"{trustReason}. {TrustPolicy.ElevatedGuidance}"
                );
                return false;
            }
            if (!TrustPolicy.TryProtectFile(sidecar, out string? protectError))
            {
                log.Error(
                    $"Refusing to use shim configuration '{sidecar}' while running elevated: the file could "
                        + $"not be held open without write/delete sharing ({protectError})."
                );
                return false;
            }
            log.Detail($"Elevated trust policy: verified and locked shim configuration '{sidecar}'.");
        }
        return true;
    }

    // Also used by InjectionService after a cross-bitness sibling injection:
    // with [Misc] HideModule=true the shim removes itself from the PEB loader
    // lists, so the parent must not re-enumerate the module by path. An
    // elevated loader only derives that opt-in from a trusted, locked sidecar.
    internal static bool ShimConfigHidesModule(string dllAbsolutePath, Logger? log = null)
    {
        try
        {
            string? ini = ShimConfigPath(dllAbsolutePath);
            if (ini is null || !File.Exists(ini))
            {
                return false;
            }
            if (TrustPolicy.Elevated)
            {
                if (!TrustPolicy.IsTrustedFile(ini, out string trustReason))
                {
                    log?.Warn(
                        $"Ignoring untrusted shim configuration '{ini}' while running elevated: "
                            + $"{trustReason}. The loader does not derive HideModule from it."
                    );
                    return false;
                }
                if (!TrustPolicy.TryProtectFile(ini, out string? protectError))
                {
                    log?.Warn(
                        $"Ignoring shim configuration '{ini}' while running elevated: the file could not be "
                            + $"held open without write/delete sharing ({protectError})."
                    );
                    return false;
                }
            }

            var sections = LoaderIni.Load(ini);
            if (
                !sections.TryGetValue("Misc", out Dictionary<string, string>? misc)
                || !misc.TryGetValue("HideModule", out string? raw)
            )
            {
                return false;
            }

            return raw.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "yes" or "on" => true,
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }
}
