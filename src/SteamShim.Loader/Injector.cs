using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim.Loader;

internal enum InjectionMethod
{
    Auto,
    LoadLib,
    NtThread,
    Apc,
    Hijack,
}

internal static unsafe partial class Injector
{
    // Addresses to release in the target once the hijack stub has demonstrably
    // run ( set by TryHijack on success; the caller owns the cleanup then ).
    internal sealed record HijackCleanup(
        IntPtr StubMem,
        IntPtr PathMem,
        IntPtr FlagAddr,
        uint ThreadId,
        int StubSize
    );

    // An APC wait stub is queued only for a suspended startup thread. The
    // completion flag lives in a separate read-write page; once the stub has
    // written it and the thread's RIP is outside the executable stub page,
    // both pages are released.
    internal sealed record ApcCleanup(IntPtr StubMem, IntPtr DataMem, uint ThreadId, int StubSize);

    public static int Err() => Marshal.GetLastWin32Error();

    public static string Describe(int e, string what)
    {
        string msg = new Win32Exception(e).Message;
        return string.IsNullOrEmpty(what) ? $"Win32 error {e}: {msg}" : $"{what} (Win32 error {e}: {msg})";
    }

    public static string MethodToName(InjectionMethod m) =>
        m switch
        {
            InjectionMethod.LoadLib => "loadlib",
            InjectionMethod.NtThread => "nt",
            InjectionMethod.Apc => "apc",
            InjectionMethod.Hijack => "hijack",
            _ => "auto",
        };

    /// <summary>
    /// Injects the DLL into the opened target process. Methods modeled after the
    /// GuidedHacking injector: loadlib (CreateRemoteThread), nt (NtCreateThreadEx),
    /// apc (QueueUserAPC/-2), hijack (thread-context hijack with a rescue stub;
    /// only for a known stopped thread), auto (loadlib, then nt, apc - and
    /// hijack only when a stopped thread is known). The calling process must
    /// have the same bitness as the target (the kernel32 base is bitness-dependent).
    /// 'usedMethod' reports the method that actually succeeded: with a fixed
    /// method that very method, with auto the stage that last had success (if all
    /// fail, the initial value Auto remains).
    /// The target's hard-error mode is suppressed and restored by the caller
    /// (InjectionService) around the whole per-process injection pass, so the
    /// previous mode is captured once even when several DLLs are injected and
    /// asynchronous ( APC / hijack ) loads are involved.
    /// <paramref name="apcCompletionStub"/> is true
    /// when the APC stage queued an in-target load stub that tracks its
    /// LoadLibraryW completion with a flag; the caller may accept the load and
    /// release the path block only after that completion ( and, for a deferred
    /// startup load, a new module instance at the exact injected path ).
    /// <paramref name="apcLoadCleanup"/> is the completion stub of the queued
    /// load ( running or startup ); <paramref name="apcWaitCleanup"/> is the
    /// optional startup-gate wait stub queued behind it. For a running-thread
    /// pass <paramref name="errorModeGuard"/> receives the shared guard page
    /// whose target-side last completion restores the captured error mode.
    /// </summary>
    public static bool TryInjectRemote(
        IntPtr hProcess,
        int pid,
        uint knownThreadId,
        string dllAbsPath,
        InjectionMethod method,
        ApcGuard? errorModeGuard,
        Logger log,
        out IntPtr moduleBase,
        out InjectionMethod usedMethod,
        out string? methodLabel,
        out string? error,
        out HijackCleanup? hijackCleanup,
        out IntPtr startupGateLoader,
        out IntPtr apcPathBlock,
        out ApcCleanup? apcLoadCleanup,
        out ApcCleanup? apcWaitCleanup,
        out bool apcCompletionStub
    )
    {
        moduleBase = IntPtr.Zero;
        usedMethod = InjectionMethod.Auto;
        methodLabel = null;
        error = null;
        hijackCleanup = null;
        startupGateLoader = IntPtr.Zero;
        apcPathBlock = IntPtr.Zero;
        apcLoadCleanup = null;
        apcWaitCleanup = null;
        apcCompletionStub = false;

        byte[] payload = Encoding.Unicode.GetBytes(dllAbsPath + "\0");

        IntPtr k32 = Native.GetModuleHandleW("kernel32.dll");
        IntPtr loadLibraryW = k32 == IntPtr.Zero ? IntPtr.Zero : Native.GetProcAddress(k32, "LoadLibraryW");
        if (loadLibraryW == IntPtr.Zero)
        {
            error = "GetProcAddress(kernel32, LoadLibraryW) failed.";
            return false;
        }

        IntPtr baseLocal = IntPtr.Zero;
        InjectionMethod usedLocal = InjectionMethod.Auto;
        string? labelLocal = null;
        string? lastError = null;
        HijackCleanup? hijackLocal = null;
        ApcCleanup? apcLoadLocal = null;
        ApcCleanup? apcWaitLocal = null;
        bool apcCompletionStubLocal = false;
        IntPtr successfulPathBlock = IntPtr.Zero;

        // The startup gate is only created when the APC/hijack stage is
        // actually attempted ( never for a successful loadlib/nt stage ). It
        // blocks the suspended startup thread until the bootstrap finished.
        IntPtr waitFunction = IntPtr.Zero;
        IntPtr targetGate = IntPtr.Zero;
        IntPtr loaderGate = IntPtr.Zero;
        void EnsureStartupGate()
        {
            if (targetGate != IntPtr.Zero || loaderGate != IntPtr.Zero)
            {
                return;
            }
            waitFunction = Native.GetProcAddress(k32, "WaitForSingleObject");
            IntPtr gate = Native.CreateEventW(IntPtr.Zero, true, false, null);
            if (
                waitFunction != IntPtr.Zero
                && gate != IntPtr.Zero
                && Native.DuplicateHandle(
                    Native.GetCurrentProcess(),
                    gate,
                    hProcess,
                    out targetGate,
                    0,
                    false,
                    Native.DuplicateSameAccess
                )
            )
            {
                loaderGate = gate;
                log.Detail("Startup gate created for the asynchronous injection method.");
                return;
            }
            if (gate != IntPtr.Zero)
                Native.CloseHandle(gate);
            targetGate = IntPtr.Zero;
            waitFunction = IntPtr.Zero;
            log.Warn("Startup gate could not be created - apc/hijack may race the game startup.");
        }

        bool Try(InjectionMethod m)
        {
            baseLocal = IntPtr.Zero;
            labelLocal = null;
            hijackLocal = null;
            apcLoadLocal = null;
            apcWaitLocal = null;
            apcCompletionStubLocal = false;
            string? err = null;

            // A fresh remote block per attempt: a failed stage already frees its
            // block in some error paths (timeout stages deliberately do not, since
            // the thread could still read it). With a dedicated block per stage no
            // subsequent stage is handed an already-freed pointer - with a fixed
            // method the behavior stays identical (exactly one block per call).
            IntPtr remote = Native.VirtualAllocEx(
                hProcess,
                IntPtr.Zero,
                (UIntPtr)(uint)payload.Length,
                Native.MEM_COMMIT | Native.MEM_RESERVE,
                Native.PAGE_READWRITE
            );
            if (remote == IntPtr.Zero)
            {
                lastError = Describe(Err(), "VirtualAllocEx");
                return false;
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
                int writeError = Err();
                Native.VirtualFreeEx(hProcess, remote, UIntPtr.Zero, Native.MEM_RELEASE);
                lastError = Describe(writeError, "WriteProcessMemory");
                return false;
            }

            bool ok;
            switch (m)
            {
                case InjectionMethod.LoadLib:
                    ok = TryLoadLib(
                        hProcess,
                        pid,
                        Path.GetFileName(dllAbsPath),
                        loadLibraryW,
                        remote,
                        out baseLocal,
                        out labelLocal,
                        out err
                    );
                    break;
                case InjectionMethod.NtThread:
                    ok = TryNtThread(
                        hProcess,
                        pid,
                        Path.GetFileName(dllAbsPath),
                        loadLibraryW,
                        remote,
                        out baseLocal,
                        out labelLocal,
                        out err
                    );
                    break;
                case InjectionMethod.Apc:
                    if (knownThreadId != 0)
                        EnsureStartupGate();
                    ok = TryApc(
                        hProcess,
                        pid,
                        knownThreadId,
                        loadLibraryW,
                        remote,
                        waitFunction,
                        targetGate,
                        errorModeGuard,
                        log,
                        out labelLocal,
                        out err,
                        out apcLoadLocal,
                        out apcWaitLocal,
                        out bool stubTracksCompletion
                    );
                    if (ok && stubTracksCompletion)
                    {
                        apcCompletionStubLocal = true;
                    }
                    break;
                case InjectionMethod.Hijack:
                    if (knownThreadId != 0)
                        EnsureStartupGate();
                    ok = TryHijack(
                        hProcess,
                        pid,
                        knownThreadId,
                        loadLibraryW,
                        remote,
                        waitFunction,
                        targetGate,
                        out labelLocal,
                        out err,
                        out hijackLocal
                    );
                    break;
                default:
                    err = "Unknown method.";
                    ok = false;
                    break;
            }

            if (!ok)
            {
                lastError = err;
                return false;
            }
            if (m == InjectionMethod.Apc)
                successfulPathBlock = remote;
            return true;
        }

        bool success;
        if (method == InjectionMethod.Auto)
        {
            // Auto chain: loadlib -> nt -> apc -> hijack. Hijack is only valid
            // for a known stopped thread ( suspended startup thread / debug
            // event thread ); for a running target it would always be refused,
            // so the auto chain stops at apc and keeps apc's real error.
            InjectionMethod[] chain =
                knownThreadId != 0
                    ? new[]
                    {
                        InjectionMethod.LoadLib,
                        InjectionMethod.NtThread,
                        InjectionMethod.Apc,
                        InjectionMethod.Hijack,
                    }
                    : new[] { InjectionMethod.LoadLib, InjectionMethod.NtThread, InjectionMethod.Apc };
            success = false;
            for (int i = 0; i < chain.Length; i++)
            {
                if (Try(chain[i]))
                {
                    success = true;
                    usedLocal = chain[i];
                    break;
                }
                // Definitive verdict from LoadLibraryW inside the target: the
                // DLL cannot be loaded with ANY technique. Falling through to
                // apc/hijack would only queue the same failing load and report
                // success at enqueue time - stop the chain and report failure.
                if (lastError == LoadLibraryFailedError)
                {
                    log.Detail(
                        $"Method {MethodToName(chain[i])} failed with a definitive DLL load failure - "
                            + "no fallback method can load this file; stopping the auto chain."
                    );
                    break;
                }
                if (i + 1 < chain.Length)
                {
                    log.Detail(
                        $"Method {MethodToName(chain[i])} failed ({lastError}) - "
                            + $"trying {MethodToName(chain[i + 1])} as fallback ..."
                    );
                }
            }
        }
        else
        {
            success = Try(method);
            usedLocal = method;
        }

        moduleBase = baseLocal;
        usedMethod = usedLocal;
        methodLabel = labelLocal;
        error = success ? null : lastError;
        hijackCleanup = hijackLocal;
        apcLoadCleanup = success ? apcLoadLocal : null;
        apcWaitCleanup = success ? apcWaitLocal : null;
        apcCompletionStub = success && apcCompletionStubLocal;
        if (success)
        {
            startupGateLoader =
                (usedLocal == InjectionMethod.Apc || usedLocal == InjectionMethod.Hijack)
                    ? loaderGate
                    : IntPtr.Zero;
            apcPathBlock = successfulPathBlock;
            if (startupGateLoader == IntPtr.Zero && loaderGate != IntPtr.Zero)
                Native.CloseHandle(loaderGate);
        }
        else if (loaderGate != IntPtr.Zero)
        {
            Native.CloseHandle(loaderGate);
        }
        return success;
    }
}
