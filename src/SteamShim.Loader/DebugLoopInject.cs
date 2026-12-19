using System.Text;

namespace SteamShim.Loader;

internal sealed unsafe partial class DebugLoop
{
    private const string TestDebugFailStagesVariable = "STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES";

    // Test-only seam: forces selected debug-loop stages to fail so the suite can
    // exercise the auto fallback and the fixed-method failure paths. Inert
    // unless the explicit loader test mode is enabled.
    private static bool ForceDebugStageFailure(string stage)
    {
        string? raw = LoaderTestHooks.Get(TestDebugFailStagesVariable);
        if (string.IsNullOrEmpty(raw))
            return false;
        foreach (
            string token in raw.Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        )
        {
            if (string.Equals(token, stage, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // One pending group per target process: the process is stopped during the
    // debug event; one remote thread runs per DLL and completes only after
    // ContinueDebugEvent. The process handle belongs to the group and is closed
    // exactly once (FinishPending or CleanupPending).
    private sealed class PendingInject
    {
        public uint Pid;
        public string Name = "";
        public IntPtr Process = IntPtr.Zero;
        public long CreationTime;
        public string MainModuleName = "";
        public IntPtr MainModuleBase;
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
        public InjectionAttempt Attempt = null!;

        // Module identity before the load: a pre-existing same-named module
        // ( decoy ) must not turn a failed LoadLibraryW into a success.
        public IntPtr BaselineBase;
        public bool BaselineKnown;
    }

    // One injection attempt per DLL. Completed and ( at most once ) failed are
    // tracked here so every early return / deferred exception is counted
    // exactly once, independent of the number of failure causes.
    private sealed class InjectionAttempt
    {
        public int Failed;
        public int Completed;

        public bool HasFailed => Volatile.Read(ref Failed) != 0;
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
        public Injector.ApcCleanup? ApcLoadCleanup;
        public IntPtr RemoteMem;
        public InjectionAttempt? Attempt;
        public string MethodLabel = "";
        public IntPtr ModuleBase;

        // Process identity (creation time from the debug event's process
        // handle). Every PID-based reopen in this deferred step verifies it
        // before touching the target.
        public long CreationTime;

        // Module identity before the load (same baseline rule as loadlib/nt):
        // a pre-existing same-named module must not count as load success.
        public IntPtr BaselineBase;
        public bool BaselineKnown;
    }

    private void BeginAttempt(out InjectionAttempt attempt)
    {
        attempt = new InjectionAttempt();
        Interlocked.Increment(ref _attempts);
    }

    private void FailAttempt(InjectionAttempt? attempt)
    {
        if (attempt is null)
            return;
        if (Interlocked.Exchange(ref attempt.Failed, 1) == 0)
        {
            Interlocked.Increment(ref _failures);
        }
    }

    private void CompleteAttempt(InjectionAttempt? attempt)
    {
        if (attempt is null)
            return;
        if (Interlocked.Exchange(ref attempt.Completed, 1) == 0)
        {
            Interlocked.Increment(ref _completed);
        }
    }

    private void FinishAttempt(InjectionAttempt? attempt, bool failed)
    {
        if (failed)
            FailAttempt(attempt);
        CompleteAttempt(attempt);
    }

    // For methods without a usable LoadLibraryW return value ( APC and the
    // hijack stub ) the module list is the only source of an HMODULE. A
    // same-named module that was ALREADY there before the injection ( e.g. the
    // main EXE whose base name equals the injected file ) must prove nothing:
    // require a successful snapshot, a known baseline and a module that is
    // newly listed or has a different base than the baseline.
    private static bool HasNewModuleInstance(
        uint pid,
        string dllFile,
        IntPtr baselineBase,
        bool baselineKnown,
        out IntPtr listedBase
    )
    {
        listedBase = IntPtr.Zero;
        if (!baselineKnown)
        {
            return false;
        }
        ProcessList.TryGetModuleBaseDetailed((int)pid, dllFile, out listedBase, out bool snapshotSucceeded);
        return snapshotSucceeded
            && listedBase != IntPtr.Zero
            && (baselineBase == IntPtr.Zero || baselineBase != listedBase);
    }

    // Deferred debug work no longer holds the debug-event process handle. Open
    // the process by PID, then verify the creation time captured at the debug
    // event BEFORE using the handle ( or let the held handle keep the PID
    // reserved for the duration of the step ). A PID that now belongs to a
    // different process instance is refused.
    private IntPtr OpenDeferredTarget(DeferredWork w, string step)
    {
        IntPtr hProcess = Native.OpenProcess(ProcessList.InjectRights, false, w.Pid);
        if (hProcess == IntPtr.Zero)
        {
            _log.Warn(
                $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via {step} could not be "
                    + "completed - the process is gone."
            );
            return IntPtr.Zero;
        }
        bool known = ProcessList.TryGetCreationTime(hProcess, out long actualCreation);
        if (!known || (w.CreationTime != 0 && actualCreation != w.CreationTime))
        {
            _log.Warn(
                $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via {step} was refused: the PID "
                    + $"now belongs to a different process instance (expected creation time {w.CreationTime}, "
                    + $"actual {(known ? actualCreation : 0)})."
            );
            Native.CloseHandle(hProcess);
            return IntPtr.Zero;
        }
        return hProcess;
    }

    private void StartRemoteInjectNow(
        IntPtr hProcess,
        IntPtr hThread,
        uint tid,
        uint pid,
        string name,
        IReadOnlyList<string> dlls,
        long creationTime,
        IntPtr mainModuleBase
    )
    {
        string mainModuleName = Path.GetFileName(ProcessList.GetImagePath(hProcess) ?? name);
        var group = new PendingInject
        {
            Pid = pid,
            Name = name,
            Process = hProcess,
            CreationTime = creationTime,
            MainModuleName = mainModuleName,
            MainModuleBase = mainModuleBase,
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
        BeginAttempt(out InjectionAttempt attempt);
        string dllFile = Path.GetFileName(dllAbs);
        ProcessList.TryGetModuleBaseDetailed(
            (int)pid,
            dllFile,
            out IntPtr baselineBase,
            out bool baselineKnown
        );
        if (!baselineKnown)
        {
            // At CREATE_PROCESS the debuggee's Toolhelp module snapshot can
            // still be unavailable. At that point the only module with a
            // known base is the main image from the debug event: use it as
            // the baseline ( a same-named main EXE decoy must still lose ), and
            // treat all other names as absent before the first instruction.
            baselineKnown = true;
            baselineBase = string.Equals(dllFile, group.MainModuleName, StringComparison.OrdinalIgnoreCase)
                ? group.MainModuleBase
                : IntPtr.Zero;
            _log.Detail(
                $"Debug module baseline for '{dllFile}' (PID {pid}) taken from the process image "
                    + $"(snapshot unavailable): base=0x{baselineBase.ToInt64():X}."
            );
        }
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
            FinishAttempt(attempt, failed: true);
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
            FinishAttempt(attempt, failed: true);
            return;
        }

        IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
        IntPtr loadLibraryW = k32 == IntPtr.Zero ? IntPtr.Zero : Native.GetProcAddress(k32, "LoadLibraryW");
        if (loadLibraryW == IntPtr.Zero)
        {
            _log.Warn("GetProcAddress(kernel32, LoadLibraryW) failed.");
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            FinishAttempt(attempt, failed: true);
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

        bool started = false;
        string? lastError = null;
        for (int i = 0; i < chain.Length && !started; i++)
        {
            InjectionMethod m = chain[i];
            switch (m)
            {
                case InjectionMethod.LoadLib:
                {
                    if (ForceDebugStageFailure("loadlib"))
                    {
                        lastError = "CreateRemoteThread failed: test-only stage failure.";
                        break;
                    }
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
                            DllFile = dllFile,
                            DllAbsPath = dllAbs,
                            MethodLabel = "CreateRemoteThread",
                            Thread = hRemote,
                            RemoteMem = remote,
                            Attempt = attempt,
                            BaselineBase = baselineBase,
                            BaselineKnown = baselineKnown,
                        }
                    );
                    started = true;
                    break;
                }
                case InjectionMethod.NtThread:
                {
                    if (ForceDebugStageFailure("nt"))
                    {
                        lastError = "NtCreateThreadEx failed: test-only stage failure.";
                        break;
                    }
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
                            DllFile = dllFile,
                            DllAbsPath = dllAbs,
                            MethodLabel = "NtCreateThreadEx",
                            Thread = hRemote,
                            RemoteMem = remote,
                            Attempt = attempt,
                            BaselineBase = baselineBase,
                            BaselineKnown = baselineKnown,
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
                    // Queue an in-target completion stub instead of the raw
                    // LoadLibraryW so a new module instance at the path can only
                    // be accepted after the queued APC itself consumed the path.
                    // The path block is shared by the whole chain and is freed
                    // exactly once: by the stage that starts ( pending thread /
                    // APC / hijack cleanup ) or at the chain end when nothing
                    // started. A failed APC stage must therefore leave it alone
                    // for the next fallback stage.
                    if (ForceDebugStageFailure("apc-stub"))
                    {
                        lastError = "APC completion stub could not be prepared: test-only stage failure.";
                        break;
                    }
                    if (
                        !Injector.TryBuildLoadApcStub(
                            hProcess,
                            loadLibraryW,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            out IntPtr stubMem,
                            out IntPtr stubData,
                            out int stubSize,
                            out string? stubError
                        )
                    )
                    {
                        lastError = $"APC completion stub could not be prepared: {stubError}";
                        break;
                    }
                    bool forceQueueFailure = ForceDebugStageFailure("apc-queue");
                    bool queued = !forceQueueFailure && Native.QueueUserAPC(stubMem, hThread, remote);
                    if (!queued && !forceQueueFailure)
                    {
                        try
                        {
                            queued = Native.QueueUserAPC2(
                                stubMem,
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
                        lastError = forceQueueFailure
                            ? "QueueUserAPC failed: test-only stage failure."
                            : Injector.Describe(Injector.Err(), "QueueUserAPC");
                        Native.VirtualFreeEx(hProcess, stubMem, UIntPtr.Zero, Native.MEM_RELEASE);
                        Native.VirtualFreeEx(hProcess, stubData, UIntPtr.Zero, Native.MEM_RELEASE);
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
                            DllFile = dllFile,
                            RemoteMem = remote,
                            ApcLoadCleanup = new Injector.ApcCleanup(stubMem, stubData, tid, stubSize),
                            Attempt = attempt,
                            CreationTime = group.CreationTime,
                            BaselineBase = baselineBase,
                            BaselineKnown = baselineKnown,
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
                            DllFile = dllFile,
                            Cleanup = new Injector.HijackCleanup(
                                stubMem,
                                remote,
                                flagAddr,
                                tid,
                                checked((int)(flagAddr - stubMem))
                            ),
                            Attempt = attempt,
                            CreationTime = group.CreationTime,
                            BaselineBase = baselineBase,
                            BaselineKnown = baselineKnown,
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
            _log.Warn($"Injecting '{dllFile}' into '{name}' (PID {pid}) failed: {lastError}");
            FinishAttempt(attempt, failed: true);
            // Nothing owns the shared path block: release it exactly once.
            if (Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE))
            {
                _log.Detail(
                    $"Debug path: released the DLL path block for '{dllFile}' (PID {pid}) after no stage started."
                );
            }
            else
            {
                _log.Warn(
                    $"Releasing the DLL path block for '{name}' (PID {pid}) failed: "
                        + Injector.Describe(Injector.Err(), "")
                );
            }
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
                bool loadVerified = false;
                IntPtr reportedBase = IntPtr.Zero;
                if (hmod != 0)
                {
                    loadVerified = true;
                    reportedBase = new IntPtr(hmod);
                }
                else
                {
                    // A 4-GiB-aligned HMODULE has a zero low dword in the 32-bit
                    // exit code. Do NOT accept any same-named module blindly: it
                    // must be listed with a matching ( zero ) low dword, the
                    // baseline snapshot must have succeeded, and the module must
                    // not have existed before this injection ( identity check
                    // against a pre-loaded decoy ).
                    ProcessList.TryGetModuleBaseDetailed(
                        (int)p.Pid,
                        thread.DllFile,
                        out IntPtr listedBase,
                        out bool snapshotSucceeded
                    );
                    bool lowDwordMatches = listedBase != IntPtr.Zero && (uint)listedBase.ToInt64() == 0;
                    bool newlyListed =
                        thread.BaselineKnown
                        && (thread.BaselineBase == IntPtr.Zero || thread.BaselineBase != listedBase);
                    if (snapshotSucceeded && lowDwordMatches && newlyListed)
                    {
                        loadVerified = true;
                        reportedBase = listedBase;
                    }
                    else if (listedBase != IntPtr.Zero)
                    {
                        _log.Warn(
                            $"Injecting '{thread.DllFile}' into '{p.Name}' (PID {p.Pid}): LoadLibraryW "
                                + $"returned NULL; the same-named module at 0x{listedBase.ToInt64():X} was not "
                                + "accepted as the injected module (identity not verified)."
                        );
                    }
                }
                if (loadVerified)
                {
                    Native.VirtualFreeEx(p.Process, thread.RemoteMem, UIntPtr.Zero, Native.MEM_RELEASE);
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
                            FailAttempt(thread.Attempt);
                        }
                    }
                    if (_inject.BootstrapEnabled())
                    {
                        // Bootstrap over the export - the debug path initializes
                        // foreign DLLs this way too ( DLLs WITHOUT the export are
                        // tolerated inside TryCallBootstrap unless the DLL is
                        // SteamShim.dll ). Runs as a background task: the call
                        // may block for seconds, and the success/exit accounting
                        // only completes after its structured result.
                        _deferred.Add(
                            new DeferredWork
                            {
                                Kind = DeferredKind.Bootstrap,
                                Pid = p.Pid,
                                Name = p.Name,
                                DllAbsPath = thread.DllAbsPath,
                                DllFile = thread.DllFile,
                                Attempt = thread.Attempt,
                                MethodLabel = thread.MethodLabel,
                                ModuleBase = reportedBase,
                                CreationTime = p.CreationTime,
                            }
                        );
                    }
                    else
                    {
                        if (!thread.Attempt.HasFailed)
                        {
                            _log.Info(
                                $"Injected: '{p.Name}' (PID {p.Pid}) -> {thread.DllFile} via "
                                    + $"{thread.MethodLabel} (base 0x{reportedBase.ToInt64():X8})."
                            );
                        }
                        CompleteAttempt(thread.Attempt);
                    }
                }
                else
                {
                    _log.Warn(
                        $"Injecting '{thread.DllFile}' into '{p.Name}' (PID {p.Pid}) failed: "
                            + "LoadLibraryW returned NULL (bitness/dependencies?)."
                    );
                    FinishAttempt(thread.Attempt, failed: true);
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
                    FinishAttempt(thread.Attempt, failed: true);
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
                    // A background task that dies before its own completion must
                    // still count the attempt as failed/completed.
                    FailAttempt(w.Attempt);
                    CompleteAttempt(w.Attempt);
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
                bool ok = _inject.TryInjectPid(
                    (int)w.Pid,
                    w.Name,
                    IntPtr.Zero,
                    0,
                    _o.Verify,
                    expectedCreationTime: w.CreationTime
                );
                FinishAttempt(w.Attempt, failed: !ok);
                break;
            }

            case DeferredKind.Bootstrap:
            {
                // The bootstrap call may block for up to 20 s - hence deferred.
                BootstrapResult? boot = RunBootstrapInTarget(w);
                bool accepted = BootstrapAccepted(boot, w);
                if (!accepted)
                {
                    FailAttempt(w.Attempt);
                }
                if (accepted && w.Attempt is not null && !w.Attempt.HasFailed)
                {
                    _log.Info(
                        $"Injected: '{w.Name}' (PID {w.Pid}) -> {w.DllFile} via {w.MethodLabel} "
                            + $"(base 0x{w.ModuleBase.ToInt64():X8})."
                    );
                }
                CompleteAttempt(w.Attempt);
                break;
            }

            case DeferredKind.ApcCheck:
            {
                // The APC was queued before ContinueDebugEvent; the module load
                // completes asynchronously once the thread continues.
                IntPtr hProcess = OpenDeferredTarget(w, "APC");
                if (hProcess == IntPtr.Zero)
                {
                    FailAttempt(w.Attempt);
                    CompleteAttempt(w.Attempt);
                    break;
                }
                bool loaded = false;
                bool completed = false;
                IntPtr listedBase = IntPtr.Zero;
                try
                {
                    for (int k = 0; k < 150; k++)
                    {
                        completed =
                            w.ApcLoadCleanup is not null
                            && Injector.IsApcStubComplete(hProcess, w.ApcLoadCleanup);
                        loaded = HasNewModuleInstance(
                            w.Pid,
                            w.DllFile!,
                            w.BaselineBase,
                            w.BaselineKnown,
                            out listedBase
                        );
                        if (loaded && completed)
                        {
                            break;
                        }
                        Thread.Sleep(100);
                    }
                    if (loaded && completed)
                    {
                        // The queued APC confirmed completion ( its LoadLibraryW
                        // returned ) AND a new module instance is listed - only
                        // then was the UTF-16 path block consumed by the queued
                        // call. A target self-load at the path before the queued
                        // APC ran never reaches this branch on its own.
                        Native.VirtualFreeEx(hProcess, w.RemoteMem, UIntPtr.Zero, Native.MEM_RELEASE);
                        if (w.ApcLoadCleanup is not null)
                        {
                            Injector.TryCompleteApcLoadCleanup(hProcess, w.ApcLoadCleanup, _log);
                        }
                        if (_o.Verify)
                        {
                            _log.Info($"Verified: '{w.DllFile}' is loaded in PID {w.Pid}.");
                        }
                        bool accepted = true;
                        if (_inject.BootstrapEnabled())
                        {
                            BootstrapResult? boot = RunBootstrapInTarget(w);
                            accepted = BootstrapAccepted(boot, w);
                            if (!accepted)
                            {
                                FailAttempt(w.Attempt);
                            }
                        }
                        if (accepted && w.Attempt is not null && !w.Attempt.HasFailed)
                        {
                            _log.Info(
                                $"Injected: '{w.Name}' (PID {w.Pid}) -> {w.DllFile} via QueueUserAPC (debug loop)."
                            );
                        }
                    }
                    else
                    {
                        _log.Warn(
                            loaded
                                ? $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via APC: the module "
                                    + "appeared as a NEW module instance but the queued APC did not confirm "
                                    + "completion within 15 s - counted as a failed injection; the path block stays "
                                    + "retained."
                                : $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via APC: the module did "
                                    + "not appear within 15 s as a NEW module instance (a pre-existing same-named "
                                    + "module does not count) - counted as a failed injection."
                        );
                        FailAttempt(w.Attempt);
                    }
                }
                finally
                {
                    Native.CloseHandle(hProcess);
                }
                CompleteAttempt(w.Attempt);
                break;
            }

            case DeferredKind.HijackCheck:
            {
                // The hijack stub runs after ContinueDebugEvent; its completion
                // flag tells us when the LoadLibraryW call is done - then stub
                // and path block are released in the target ( fixed leak ).
                IntPtr hProcess = OpenDeferredTarget(w, "hijack");
                if (hProcess == IntPtr.Zero)
                {
                    FinishAttempt(w.Attempt, failed: true);
                    break;
                }
                try
                {
                    bool done = Injector.TryCompleteHijackCleanup(hProcess, w.Cleanup!, _log, 15000);
                    if (!done)
                    {
                        _log.Warn(
                            $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via hijack: the stub did "
                                + "not complete within 15 s - counted as a failed injection."
                        );
                        FinishAttempt(w.Attempt, failed: true);
                        break;
                    }
                    // The completion flag only proves that the stub executed,
                    // not that LoadLibraryW succeeded: require a NEW module
                    // instance (baseline identity, as for loadlib/nt) before
                    // reporting success - a pre-existing same-named decoy must
                    // not be accepted.
                    bool loaded = false;
                    IntPtr listedBase = IntPtr.Zero;
                    for (
                        int k = 0;
                        k < 50
                            && !(
                                loaded = HasNewModuleInstance(
                                    w.Pid,
                                    w.DllFile!,
                                    w.BaselineBase,
                                    w.BaselineKnown,
                                    out listedBase
                                )
                            );
                        k++
                    )
                    {
                        Thread.Sleep(100);
                    }
                    if (loaded)
                    {
                        if (_o.Verify)
                        {
                            _log.Info($"Verified: '{w.DllFile}' is loaded in PID {w.Pid}.");
                        }
                        bool accepted = true;
                        if (_inject.BootstrapEnabled())
                        {
                            BootstrapResult? boot = RunBootstrapInTarget(w);
                            accepted = BootstrapAccepted(boot, w);
                            if (!accepted)
                            {
                                FailAttempt(w.Attempt);
                            }
                        }
                        if (accepted && w.Attempt is not null && !w.Attempt.HasFailed)
                        {
                            _log.Info(
                                $"Injected: '{w.Name}' (PID {w.Pid}) -> {w.DllFile} via Thread-Hijack (debug loop)."
                            );
                        }
                    }
                    else
                    {
                        _log.Warn(
                            $"Injection of '{w.DllFile}' into '{w.Name}' (PID {w.Pid}) via hijack: the module was not "
                                + "loaded as a NEW module instance (a pre-existing same-named module does not count) "
                                + "- counted as a failed injection."
                        );
                        FailAttempt(w.Attempt);
                    }
                }
                finally
                {
                    Native.CloseHandle(hProcess);
                }
                CompleteAttempt(w.Attempt);
                break;
            }
        }
    }

    private BootstrapResult? RunBootstrapInTarget(DeferredWork w)
    {
        IntPtr hProcess = OpenDeferredTarget(w, "bootstrap");
        if (hProcess == IntPtr.Zero)
        {
            _log.Detail($"Bootstrap for PID {w.Pid} skipped - the process is gone or its identity changed.");
            return null;
        }
        try
        {
            return Injector.TryCallBootstrap(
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

    private bool BootstrapAccepted(BootstrapResult? result, DeferredWork w)
    {
        if (result is null)
        {
            _log.Warn(
                $"Bootstrap for '{w.DllFile}' (PID {w.Pid}) could not run - the process is gone or its "
                    + "identity changed; the injection is counted as failed."
            );
            return false;
        }
        bool required = Injector.BootstrapRequired(w.DllFile!, _o.BootstrapName);
        if (result.Value.Failed(required))
        {
            _log.Error($"Bootstrap: '{w.DllFile}' failed ({result.Value.Status}) - the injection failed.");
            return false;
        }
        return true;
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
                // Still-pending threads at teardown are unfinished attempts:
                // count them as failed/completed so the exit code reflects them.
                FinishAttempt(thread.Attempt, failed: true);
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
