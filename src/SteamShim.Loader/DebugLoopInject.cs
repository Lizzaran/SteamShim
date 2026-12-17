using System.Text;

namespace SteamShim.Loader;

internal sealed unsafe partial class DebugLoop
{
    // One pending group per target process: the process is stopped during the
    // debug event; one remote thread runs per DLL and completes only after
    // ContinueDebugEvent. The process handle belongs to the group and is closed
    // exactly once (FinishPending or CleanupPending).
    private sealed class PendingInject
    {
        public uint Pid;
        public string Name = "";
        public IntPtr Process = IntPtr.Zero;
        public DateTime StartedUtc;
        public List<PendingThread> Threads = new();
    }

    private sealed class PendingThread
    {
        public string DllFile = "";
        public string DllAbsPath = "";
        public string MethodLabel = "";
        public IntPtr Thread = IntPtr.Zero;
        public IntPtr RemoteMem = IntPtr.Zero;
    }

    private enum DeferredKind
    {
        Sibling,
        Bootstrap,
        ApcCheck,
        HijackCheck,
    }

    // Follow-up work that must not run inside the debug event loop: sibling
    // runs ( blocking up to 30 s ), bootstrap export calls ( up to 20 s ) and
    // the completion checks for apc/hijack ( asynchronous by design ).
    private sealed class DeferredWork
    {
        public DeferredKind Kind;
        public uint Pid;
        public string Name = "";
        public string? DllAbsPath;
        public string? DllFile;
        public Injector.HijackCleanup? Cleanup;
        public IntPtr RemoteMem;
    }

    private static string GetProcessName(uint pid)
    {
        string? img = ProcessList.GetImagePath((int)pid);
        return img is null ? "?" : Path.GetFileName(img);
    }

    private static PeMachine? GetArchByPid(uint pid)
    {
        string? img = ProcessList.GetImagePath((int)pid);
        return img is null ? null : PeInfo.TryReadMachine(img);
    }

    private void StartRemoteInjectNow(
        IntPtr hProcess,
        IntPtr hThread,
        uint tid,
        uint pid,
        string name,
        IReadOnlyList<string> dlls
    )
    {
        var group = new PendingInject
        {
            Pid = pid,
            Name = name,
            Process = hProcess,
            StartedUtc = DateTime.UtcNow,
        };
        foreach (string dll in dlls)
        {
            StartRemoteInjectSingle(hProcess, hThread, tid, group, pid, name, dll);
        }
        // The event's thread handle was only needed for apc/hijack dispatch.
        Native.CloseHandle(hThread);
        if (group.Threads.Count > 0)
        {
            _pending.Add(group);
        }
        else
        {
            // Nothing was started - release the handle right away.
            Native.CloseHandle(hProcess);
        }
    }

    private void StartRemoteInjectSingle(
        IntPtr hProcess,
        IntPtr hThread,
        uint tid,
        PendingInject group,
        uint pid,
        string name,
        string dllAbs
    )
    {
        // IMPORTANT: this deliberately does NOT wait for the injection thread. The
        // target process is stopped while the debug event is being handled; a
        // blocking wait would be a potential deadlock. Completion is handled by
        // FinishPending, once ContinueDebugEvent lets the target run again.
        byte[] payload = Encoding.Unicode.GetBytes(dllAbs + "\0");
        IntPtr remote = Native.VirtualAllocEx(
            hProcess,
            IntPtr.Zero,
            (UIntPtr)(uint)payload.Length,
            Native.MEM_COMMIT | Native.MEM_RESERVE,
            Native.PAGE_READWRITE
        );
        if (remote == IntPtr.Zero)
        {
            int e = Injector.Err();
            _log.Warn($"VirtualAllocEx for '{name}' (PID {pid}) failed: {Injector.Describe(e, "")}");
            return;
        }

        bool writeOk;
        UIntPtr written;
        fixed (byte* p = payload)
        {
            writeOk = Native.WriteProcessMemory(
                hProcess,
                remote,
                p,
                (UIntPtr)(uint)payload.Length,
                out written
            );
        }
        if (!writeOk || (uint)written != (uint)payload.Length)
        {
            int e = Injector.Err();
            _log.Warn($"WriteProcessMemory for '{name}' (PID {pid}) failed: {Injector.Describe(e, "")}");
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return;
        }

        IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
        IntPtr loadLibraryW = k32 == IntPtr.Zero ? IntPtr.Zero : Native.GetProcAddress(k32, "LoadLibraryW");
        if (loadLibraryW == IntPtr.Zero)
        {
            _log.Warn("GetProcAddress(kernel32, LoadLibraryW) failed.");
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return;
        }

        // '--method' is honored in the debug path as well ( L2 ): auto tries
        // loadlib -> nt -> apc -> hijack, a fixed method only that one. The
        // target is stopped right now, so apc ( special user APC ) and hijack
        // ( context of the stopped event thread ) are feasible here too.
        InjectionMethod resolved = _o.ResolveMethod();
        InjectionMethod[] chain =
            resolved == InjectionMethod.Auto
                ? new[]
                {
                    InjectionMethod.LoadLib,
                    InjectionMethod.NtThread,
                    InjectionMethod.Apc,
                    InjectionMethod.Hijack,
                }
                : new[] { resolved };
        Interlocked.Increment(ref _attempts);

        bool started = false;
        string? lastError = null;
        for (int i = 0; i < chain.Length && !started; i++)
        {
            InjectionMethod m = chain[i];
            switch (m)
            {
                case InjectionMethod.LoadLib:
                {
                    IntPtr hRemote = Native.CreateRemoteThread(
                        hProcess,
                        IntPtr.Zero,
                        UIntPtr.Zero,
                        loadLibraryW,
                        remote,
                        0,
                        out _
                    );
                    if (hRemote == IntPtr.Zero)
                    {
                        lastError = Injector.Describe(Injector.Err(), "CreateRemoteThread");
                        break;
                    }
                    group.Threads.Add(
                        new PendingThread
                        {
                            DllFile = Path.GetFileName(dllAbs),
                            DllAbsPath = dllAbs,
                            MethodLabel = "CreateRemoteThread",
                            Thread = hRemote,
                            RemoteMem = remote,
                        }
                    );
                    started = true;
                    break;
                }
                case InjectionMethod.NtThread:
                {
                    int st = Native.NtCreateThreadEx(
                        out IntPtr hRemote,
                        Native.THREAD_ALL_ACCESS,
                        IntPtr.Zero,
                        hProcess,
                        loadLibraryW,
                        remote,
                        0,
                        UIntPtr.Zero,
                        UIntPtr.Zero,
                        UIntPtr.Zero,
                        IntPtr.Zero
                    );
                    if (st != 0)
                    {
                        lastError = $"NtCreateThreadEx failed (NTSTATUS 0x{st:X8}).";
                        break;
                    }
                    group.Threads.Add(
                        new PendingThread
                        {
                            DllFile = Path.GetFileName(dllAbs),
                            DllAbsPath = dllAbs,
                            MethodLabel = "NtCreateThreadEx",
                            Thread = hRemote,
                            RemoteMem = remote,
                        }
                    );
                    started = true;
                    break;
                }
                case InjectionMethod.Apc:
                {
                    // The event thread has not run a single user instruction - the
                    // same state as a suspended startup thread, for which the
                    // CLASSIC APC is delivered before the start address. The
                    // special user APC proved unreliable on debug-stopped threads
                    // ( queued, but never executed ), so classic comes first.
                    bool queued = Native.QueueUserAPC(loadLibraryW, hThread, remote);
                    if (!queued)
                    {
                        try
                        {
                            queued = Native.QueueUserAPC2(
                                loadLibraryW,
                                hThread,
                                remote,
                                Native.QUEUE_USER_APC_FLAGS_SPECIAL_USER_APC
                            );
                        }
                        catch (EntryPointNotFoundException)
                        {
                            // Both variants unavailable on this OS.
                        }
                    }
                    if (!queued)
                    {
                        lastError = Injector.Describe(Injector.Err(), "QueueUserAPC");
                        break;
                    }
                    // No waitable handle: the completion check polls the module
                    // list as a background task once the process runs again.
                    _deferred.Add(
                        new DeferredWork
                        {
                            Kind = DeferredKind.ApcCheck,
                            Pid = pid,
                            Name = name,
                            DllAbsPath = dllAbs,
                            DllFile = Path.GetFileName(dllAbs),
                            RemoteMem = remote,
                        }
                    );
                    started = true;
                    break;
                }
                case InjectionMethod.Hijack:
                {
                    // The event thread is stopped right now - the context
                    // hijack needs no suspension of its own.
                    if (
                        !Injector.HijackStoppedThread(
                            hProcess,
                            hThread,
                            loadLibraryW,
                            remote,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            out IntPtr stubMem,
                            out IntPtr flagAddr,
                            out string? err
                        )
                    )
                    {
                        lastError = err;
                        break;
                    }
                    _deferred.Add(
                        new DeferredWork
                        {
                            Kind = DeferredKind.HijackCheck,
                            Pid = pid,
                            Name = name,
                            DllAbsPath = dllAbs,
                            DllFile = Path.GetFileName(dllAbs),
                            Cleanup = new Injector.HijackCleanup(
                                stubMem,
                                remote,
                                flagAddr,
                                tid,
                                checked((int)(flagAddr - stubMem))
                            ),
                        }
                    );
                    started = true;
                    break;
                }
            }
            if (!started && i + 1 < chain.Length)
            {
                _log.Detail(
                    $"Debug path: method {Injector.MethodToName(m)} failed ({lastError}) - "
                        + $"trying {Injector.MethodToName(chain[i + 1])} as fallback ..."
                );
            }
        }

        if (!started)
        {
            _log.Warn(
                $"Injecting '{Path.GetFileName(dllAbs)}' into '{name}' (PID {pid}) failed: {lastError}"
            );
            Interlocked.Increment(ref _failures);
            Interlocked.Increment(ref _completed);
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
        }
    }

    private void FinishPending(uint waitMs)
    {
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            PendingInject p = _pending[i];
            for (int t = p.Threads.Count - 1; t >= 0; t--)
            {
                PendingThread thread = p.Threads[t];
                uint w = Native.WaitForSingleObject(thread.Thread, waitMs);
                if (w != 0)
                {
                    continue; // not finished yet
                }

                Native.GetExitCodeThread(thread.Thread, out uint hmod);
                Native.CloseHandle(thread.Thread);
                p.Threads.RemoveAt(t);
                Interlocked.Increment(ref _completed);
                // A 4-GiB-aligned HMODULE has a zero low dword in the 32-bit
                // exit code: check the module list before reporting failure.
                IntPtr listedBase = IntPtr.Zero;
                bool listed =
                    hmod == 0 && ProcessList.TryGetModuleBase((int)p.Pid, thread.DllFile, out listedBase);
                if (hmod != 0 || listed)
                {
                    IntPtr reportedBase = hmod != 0 ? new IntPtr(hmod) : listedBase;
                    _log.Info(
                        $"Injected: '{p.Name}' (PID {p.Pid}) -> {thread.DllFile} via {thread.MethodLabel} (base 0x{reportedBase.ToInt64():X8})."
                    );
                    Native.VirtualFreeEx(p.Process, thread.RemoteMem, UIntPtr.Zero, Native.MEM_RELEASE);
                    // Bootstrap over the export - the debug path initializes
                    // foreign DLLs this way too ( DLLs WITHOUT the export are
                    // skipped inside TryCallBootstrap ). Runs as a background
                    // task: the call may block for seconds.
                    if (_inject.BootstrapEnabled())
                    {
                        _deferred.Add(
                            new DeferredWork
                            {
                                Kind = DeferredKind.Bootstrap,
                                Pid = p.Pid,
                                Name = p.Name,
                                DllAbsPath = thread.DllAbsPath,
                                DllFile = thread.DllFile,
                            }
                        );
                    }
                    if (_o.Verify)
                    {
                        // Documented trade-off: the module-list retry sleeps
                        // INLINE in the debug event loop ( up to 5 x 100 ms ).
                        // That lags event delivery briefly but keeps the
                        // verify result synchronous to the attempt accounting;
                        // moving it out would detach it from the exit code.
                        bool loaded = false;
                        for (
                            int k = 0;
                            k < 5 && !(loaded = ProcessList.IsModuleLoaded((int)p.Pid, thread.DllFile));
                            k++
                        )
                        {
                            Thread.Sleep(100);
                        }
                        if (loaded)
                        {
                            _log.Info($"Verified: '{thread.DllFile}' is loaded in PID {p.Pid}.");
                        }
                        else
                        {
                            _log.Warn(
                                $"Verification: '{thread.DllFile}' not found in PID {p.Pid} - counted as a failed injection."
                            );
                            Interlocked.Increment(ref _failures);
                        }
                    }
                }
                else
                {
                    _log.Warn(
                        $"Injecting '{thread.DllFile}' into '{p.Name}' (PID {p.Pid}) failed: "
                            + "LoadLibraryW returned NULL (bitness/dependencies?)."
                    );
                    Interlocked.Increment(ref _failures);
                    Native.VirtualFreeEx(p.Process, thread.RemoteMem, UIntPtr.Zero, Native.MEM_RELEASE);
                }
            }

            if (p.Threads.Count > 0)
            {
                if ((DateTime.UtcNow - p.StartedUtc).TotalSeconds < 60)
                {
                    continue; // at least one thread not finished yet
                }
                _log.Warn(
                    $"Injection into '{p.Name}' (PID {p.Pid}): thread did not finish (timeout) - "
                        + "the reserved memory stays in the target (safer than freeing it)."
                );
                foreach (PendingThread thread in p.Threads)
                {
                    Native.CloseHandle(thread.Thread);
                    Interlocked.Increment(ref _completed);
                    Interlocked.Increment(ref _failures);
                }
                p.Threads.Clear();
            }

            Native.CloseHandle(p.Process);
            _pending.RemoveAt(i);
        }
    }

    /// <summary>
    /// Hands the collected follow-up work to background tasks: sibling runs,
    /// bootstrap calls and the completion checks for apc/hijack all block for
    /// seconds - the debug event loop must not.
    /// </summary>
    private void RunDeferred()
    {
        for (int i = _deferred.Count - 1; i >= 0; i--)
        {
            DeferredWork w = _deferred[i];
            _deferred.RemoveAt(i);
            Interlocked.Increment(ref _outstanding);
            _ = Task.Run(() =>
            {
                try
                {
                    RunDeferredWork(w);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Deferred injection step for PID {w.Pid} failed unexpectedly: {ex.Message}");
                }
                finally
                {
                    Interlocked.Decrement(ref _outstanding);
                }
            });
        }
    }

    private void RunDeferredWork(DeferredWork w)
    {
        switch (w.Kind)
        {
            case DeferredKind.Sibling:
            {
                _log.Detail($"Injection of '{w.Name}' (PID {w.Pid}) now runs through the sibling loader ...");
                bool ok = _inject.TryInjectPid((int)w.Pid, w.Name, IntPtr.Zero, 0, _o.Verify);
                Interlocked.Increment(ref _completed);
                if (!ok)
                {
                    Interlocked.Increment(ref _failures);
                }
                break;
            }

            case DeferredKind.Bootstrap:
            {
                // The bootstrap call may block for up to 20 s - hence deferred.
                RunBootstrapInTarget(w);
                break;
            }

            case DeferredKind.ApcCheck:
            {
                // The APC was queued before ContinueDebugEvent; the module load
                // completes asynchronously once the thread continues.
                IntPtr hProcess = Native.OpenProcess(ProcessList.InjectRights, false, w.Pid);
                bool loaded = false;
                try
                {
                    for (
                        int k = 0;
                        k < 150 && !(loaded = ProcessList.IsModuleLoaded((int)w.Pid, w.DllFile!));
                        k++
                    )
                    {
                        Thread.Sleep(100);
                    }
                    Interlocked.Increment(ref _completed);
                    if (loaded)
                    {
                        _log.Info(
                            $"Injected: '{w.Name}' (PID {w.Pid}) -> {w.DllFile} via QueueUserAPC (debug loop)."
                        );
                        if (_o.Verify)
                        {
                            _log.Info($"Verified: '{w.DllFile}' is loaded in PID {w.Pid}.");
                        }
                        if (hProcess != IntPtr.Zero)
                        {
                            // The queued APC has consumed the UTF-16 path block.
                            Native.VirtualFreeEx(hProcess, w.RemoteMem, UIntPtr.Zero, Native.MEM_RELEASE);
                        }
                        if (_inject.BootstrapEnabled())
                        {
                            RunBootstrapInTarget(w);
                        }
                    }
                    else
                    {
                        _log.Warn(
                            $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via APC: the module did not "
                                + "appear within 15 s - counted as a failed injection."
                        );
                        Interlocked.Increment(ref _failures);
                    }
                }
                finally
                {
                    if (hProcess != IntPtr.Zero)
                        Native.CloseHandle(hProcess);
                }
                break;
            }

            case DeferredKind.HijackCheck:
            {
                // The hijack stub runs after ContinueDebugEvent; its completion
                // flag tells us when the LoadLibraryW call is done - then stub
                // and path block are released in the target ( fixed leak ).
                IntPtr hProcess = Native.OpenProcess(ProcessList.InjectRights, false, w.Pid);
                if (hProcess == IntPtr.Zero)
                {
                    _log.Warn(
                        $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via hijack could not be "
                            + "completed - the process is gone."
                    );
                    Interlocked.Increment(ref _completed);
                    Interlocked.Increment(ref _failures);
                    break;
                }
                try
                {
                    bool done = Injector.TryCompleteHijackCleanup(hProcess, w.Cleanup!, _log, 15000);
                    Interlocked.Increment(ref _completed);
                    if (!done)
                    {
                        _log.Warn(
                            $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via hijack: the stub did "
                                + "not complete within 15 s - counted as a failed injection."
                        );
                        Interlocked.Increment(ref _failures);
                        break;
                    }
                    // The completion flag only proves that the stub executed,
                    // not that LoadLibraryW succeeded: require the module to be
                    // present before reporting success.
                    bool loaded = false;
                    for (
                        int k = 0;
                        k < 50 && !(loaded = ProcessList.IsModuleLoaded((int)w.Pid, w.DllFile!));
                        k++
                    )
                    {
                        Thread.Sleep(100);
                    }
                    if (loaded)
                    {
                        _log.Info(
                            $"Injected: '{w.Name}' (PID {w.Pid}) -> {w.DllFile} via Thread-Hijack (debug loop)."
                        );
                        if (_o.Verify)
                        {
                            _log.Info($"Verified: '{w.DllFile}' is loaded in PID {w.Pid}.");
                        }
                        if (_inject.BootstrapEnabled())
                        {
                            RunBootstrapInTarget(w);
                        }
                    }
                    else
                    {
                        _log.Warn(
                            $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via hijack: the module was not "
                                + "loaded - counted as a failed injection."
                        );
                        Interlocked.Increment(ref _failures);
                    }
                }
                finally
                {
                    Native.CloseHandle(hProcess);
                }
                break;
            }
        }
    }

    private void RunBootstrapInTarget(DeferredWork w)
    {
        IntPtr hProcess = Native.OpenProcess(ProcessList.InjectRights, false, w.Pid);
        if (hProcess == IntPtr.Zero)
        {
            _log.Detail($"Bootstrap for PID {w.Pid} skipped - the process is already gone.");
            return;
        }
        try
        {
            Injector.TryCallBootstrap(
                hProcess,
                (int)w.Pid,
                w.DllAbsPath!,
                w.DllFile!,
                _o.BootstrapName,
                _log
            );
        }
        finally
        {
            Native.CloseHandle(hProcess);
        }
    }

    private void DetachAll()
    {
        if (_members.Count == 0)
        {
            return;
        }
        uint[] pids = new uint[_members.Count];
        _members.Keys.CopyTo(pids, 0);
        foreach (uint pid in pids)
        {
            try
            {
                Native.DebugActiveProcessStop(pid);
            }
            catch
            {
                // Best effort - irrelevant during teardown.
            }
        }
        _members.Clear();
    }

    private void CleanupPending()
    {
        foreach (PendingInject p in _pending)
        {
            // Deliberately do NOT free the memory - a still-running thread could read it.
            foreach (PendingThread thread in p.Threads)
            {
                if (thread.Thread != IntPtr.Zero)
                {
                    Native.CloseHandle(thread.Thread);
                }
            }
            if (p.Process != IntPtr.Zero)
            {
                Native.CloseHandle(p.Process);
            }
        }
        _pending.Clear();
    }

    private static void HideDebuggerTraces(IntPtr hProcess)
    {
        try
        {
            var pbi = new ProcessBasicInformation();
            int status = Native.NtQueryInformationProcess(
                hProcess,
                0,
                &pbi,
                sizeof(ProcessBasicInformation),
                out _
            );
            if (status != 0 || pbi.PebBaseAddress == IntPtr.Zero)
            {
                return;
            }

            // The child architecture decides WHICH PEB the game reads: for a
            // WOW64 child ( x86 game under an x64 debugger ) that is PEB32 -
            // patching PEB64 left the flags visible to the game. Determine the
            // child bitness FIRST, then pick address + offsets accordingly.
            IntPtr peb;
            int gfOff;
            if (Native.IsWow64Process(hProcess, out bool isWow64) && isWow64)
            {
                peb = IntPtr.Zero;
                Native.NtQueryInformationProcess(
                    hProcess,
                    Native.ProcessWow64Information,
                    &peb,
                    sizeof(IntPtr),
                    out _
                );
                gfOff = 0x68; // PEB32: NtGlobalFlag
                if (peb == IntPtr.Zero)
                {
                    return;
                }
            }
            else
            {
                peb = pbi.PebBaseAddress;
                gfOff = sizeof(IntPtr) == 8 ? 0xBC : 0x68;
            }

            byte being = 0;
            if (Native.ReadProcessMemory(hProcess, peb + 0x2, &being, 1, out _) && being != 0)
            {
                byte zero = 0;
                Native.WriteProcessMemory(hProcess, peb + 0x2, &zero, 1, out _);
            }

            uint flags = 0;
            if (Native.ReadProcessMemory(hProcess, peb + gfOff, &flags, 4, out _) && flags != 0)
            {
                uint zero = 0;
                Native.WriteProcessMemory(hProcess, peb + gfOff, &zero, 4, out _);
            }
        }
        catch
        {
            // Best effort - at worst the debug flag stays visible.
        }
    }
}
