using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim.Loader;

internal static unsafe partial class Program
{
    private const int ExitOk = 0;
    private const int ExitUsage = 2;
    private const int ExitLaunchError = 3;
    private const int ExitInjectError = 4;
    private const int ExitUnexpected = 99;

    private static int Main(string[] args)
    {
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
    }

    private static int Run(Options o, Logger log)
    {
        Native.TryEnableDebugPrivilege(log);

        // ---- Helper mode: only inject into a running process (bitness delegation). ----
        if (o.AttachPid > 0)
        {
            if (o.DllFiles.Count == 0)
            {
                log.Error("--attach requires --dll.");
                return ExitUsage;
            }
            List<string>? attachDlls = ResolveDllList(
                o.DllFiles,
                new[] { Environment.CurrentDirectory, AppContext.BaseDirectory },
                log
            );
            if (attachDlls is null)
            {
                return ExitUsage;
            }
            var svc = new InjectionService(log, attachDlls, o.ResolveMethod(), o.BootstrapName);
            return svc.TryInjectPid(o.AttachPid, "PID " + o.AttachPid, IntPtr.Zero, 0, verify: false)
                ? ExitOk
                : ExitInjectError;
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
        List<string>? dlls = ResolveDll(o, workDir, log);
        if (dlls is null)
        {
            return ExitUsage;
        }

        PeMachine? exeArch = PeInfo.TryReadMachine(exe);
        log.Detail($"Target exe: {exe}  [{PeInfo.Describe(exeArch)}]");

        // Bitness pre-check per DLL: a wrong bitness against the target exe is fatal
        // (as before), all affected DLLs are named in one message.
        var bitnessMismatch = new List<string>();
        foreach (string dll in dlls)
        {
            PeMachine? dllArch = PeInfo.TryReadMachine(dll);
            log.Detail($"DLL      : {dll}  [{PeInfo.Describe(dllArch)}]");
            if (
                exeArch != null
                && dllArch != null
                && PeInfo.Is32Bit(exeArch.Value) != PeInfo.Is32Bit(dllArch.Value)
            )
            {
                bitnessMismatch.Add($"'{Path.GetFileName(dll)}' is {PeInfo.Describe(dllArch)}");
            }
        }
        log.Detail($"Working directory: {workDir}");
        if (o.InjectNames.Count > 0)
        {
            log.Detail($"Inject targets: {string.Join("; ", o.InjectNames)}");
        }

        if (bitnessMismatch.Count > 0)
        {
            log.Error(
                $"Bitness mismatch: {string.Join(", ", bitnessMismatch)} - target is {PeInfo.Describe(exeArch)}. "
                    + "LoadLibrary would fail in the target (error 193)."
            );
            return ExitUsage;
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
            log.Info(
                $"Target is {PeInfo.Describe(exeArch)} - delegating the entire launch to {Path.GetRelativePath(AppContext.BaseDirectory, sib)}."
            );
            using Process? p = Process.Start(
                new ProcessStartInfo(sib, RebuildChildCommandLine()) { UseShellExecute = false }
            );
            if (p is null)
            {
                log.Error("Could not start the sibling loader.");
                return ExitLaunchError;
            }
            p.WaitForExit();
            return p.ExitCode;
        }

        return StartAndInject(o, log, exe, workDir, dlls, exeArch);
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

        // GoldSrc trap ([Loader] RemoveSteamAppId=true / --remove-steam-appid):
        // a shipped steam_appid.txt triggers SteamAPI_RestartAppIfNecessary - Steam
        // would start the game NEW (without our emulation) or fail for a game that
        // is not owned. Move it aside, push it back later on every exit path - best
        // effort as always.
        bool movedAppIdFile = o.RemoveSteamAppId && SteamAppIdFile.TryMoveAway(appIdFilePath, log);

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
                SteamAppIdFile.TryMoveBack(appIdFilePath, log);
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
        var inject = new InjectionService(log, dlls, o.ResolveMethod(), o.BootstrapName);
        bool direct = o.InjectsStartedExe();
        bool watch = o.InjectNames.Count > 0 && !direct;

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
            log.Detail($"CreateProcessW returned: {okCreate}");
        }
        finally
        {
            Marshal.FreeHGlobal(cmd);
            if (envBlock != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(envBlock);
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
            int err = Injector.Err();
            log.Error("Could not start the process: " + Injector.Describe(err, "CreateProcessW"));
            return ExitLaunchError;
        }

        int pid = (int)pi.dwProcessId;

        if (o.DebugFollow)
        {
            Native.CloseHandle(pi.hThread);
            Native.DebugSetProcessKillOnExit(0);
            var dbg = new DebugLoop(o, log, inject, dlls, SelfNames());
            return dbg.Run(pi.hProcess, pi.dwProcessId);
        }

        if (direct)
        {
            log.Info($"Target started: {exeName} (PID {pid}).");
            log.Info($"Injecting {dllNames} ...");
            if (!inject.TryInjectPid(pid, exeName, pi.hProcess, pi.dwThreadId, verify: false))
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

            Native.ResumeThread(pi.hThread);
            Native.CloseHandle(pi.hThread);
            log.Info("Main process resumed.");

            // Deferred bootstrap calls (apc/hijack on the suspended start): the
            // module is loaded only NOW. With loadlib/nt the list is empty and
            // nothing happens here (performance as before).
            if (inject.HasPendingBootstrap)
            {
                inject.RunPendingBootstrap(pi.hProcess, pid);
            }

            if (o.Verify)
            {
                foreach (string dll in dlls)
                {
                    inject.VerifyModule(pid, Path.GetFileName(dll), attempts: 8);
                }
            }
        }
        else
        {
            // Launcher case: the launcher itself deliberately gets no injection.
            Native.ResumeThread(pi.hThread);
            Native.CloseHandle(pi.hThread);
            log.Info(
                $"Launcher started: {exeName} (PID {pid}) - waiting for '{string.Join("; ", o.InjectNames)}' ..."
            );
        }

        if (o.Hidden)
        {
            Native.FreeConsole();
            log.ConsoleOut = false;
            log.Info("Console window hidden - the loader keeps running in the background.");
        }

        if (o.NoWait)
        {
            log.Info("Loader exiting (--no-wait).");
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

        var watcher = new InjectWatch(o, log, inject, pid, pi.hProcess, workDir, SelfNames());
        int exit = watcher.Run();
        log.Info(
            $"All processes exited - the loader is exiting (exit code of the launched process: {exit})."
        );
        Native.CloseHandle(pi.hProcess);
        return exit;
    }
}
