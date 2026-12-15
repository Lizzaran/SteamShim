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
        public IntPtr Thread = IntPtr.Zero;
        public IntPtr RemoteMem = IntPtr.Zero;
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

    private void StartRemoteInjectNow(IntPtr hProcess, uint pid, string name, IReadOnlyList<string> dlls)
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
            StartRemoteInjectSingle(hProcess, group, pid, name, dll);
        }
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

        IntPtr hThread = Native.CreateRemoteThread(
            hProcess,
            IntPtr.Zero,
            UIntPtr.Zero,
            loadLibraryW,
            remote,
            0,
            out _
        );
        if (hThread == IntPtr.Zero)
        {
            int e = Injector.Err();
            _log.Warn($"CreateRemoteThread for '{name}' (PID {pid}) failed: {Injector.Describe(e, "")}");
            Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
            return;
        }

        group.Threads.Add(
            new PendingThread
            {
                DllFile = Path.GetFileName(dllAbs),
                Thread = hThread,
                RemoteMem = remote,
            }
        );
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
                if (hmod != 0)
                {
                    _log.Info($"Injected: '{p.Name}' (PID {p.Pid}) -> {thread.DllFile} (base 0x{hmod:X8}).");
                    if (_o.Verify && ProcessList.IsModuleLoaded((int)p.Pid, thread.DllFile))
                    {
                        _log.Info($"Verified: '{thread.DllFile}' is loaded in PID {p.Pid}.");
                    }
                    Native.VirtualFreeEx(p.Process, thread.RemoteMem, UIntPtr.Zero, Native.MEM_RELEASE);
                }
                else
                {
                    _log.Warn(
                        $"Injecting '{thread.DllFile}' into '{p.Name}' (PID {p.Pid}) failed: "
                            + "LoadLibraryW returned NULL (bitness/dependencies?)."
                    );
                    Native.VirtualFreeEx(p.Process, thread.RemoteMem, UIntPtr.Zero, Native.MEM_RELEASE);
                }
                Native.CloseHandle(thread.Thread);
                p.Threads.RemoveAt(t);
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
                }
                p.Threads.Clear();
            }

            Native.CloseHandle(p.Process);
            _pending.RemoveAt(i);
        }
    }

    private void RunDeferred()
    {
        for (int i = _deferredSibling.Count - 1; i >= 0; i--)
        {
            (uint pid, string name) = _deferredSibling[i];
            _deferredSibling.RemoveAt(i);
            _log.Detail($"Injection of '{name}' (PID {pid}) now runs through the sibling loader ...");
            _ = _inject.TryInjectPid((int)pid, name, IntPtr.Zero, 0, verify: _o.Verify);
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
            IntPtr peb = pbi.PebBaseAddress;
            int gfOff = sizeof(IntPtr) == 8 ? 0xBC : 0x68;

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
