using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using SteamShim;

unsafe partial class Program
{
    static void TestNativeLoaderLockChecks()
    {
        TestLoaderLockDetectionFailSafe();
        TestSteamClientPathChannel();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetModuleFileNameW(nint module, StringBuilder path, int count);

    // ---- loader-lock detection failure is fail-safe ----

    static void TestLoaderLockDetectionFailSafe()
    {
        TestLoaderLockDetectionFailSafeDuringAttach();
        TestLoaderLockDetectionFailSafeDuringScan();
        TestMissingLoaderLockExportsFailSafe();
        TestLoaderLockProbeStillDistinguishesNormalThreads();
    }

    static void TestLoaderLockDetectionFailSafeDuringAttach()
    {
        var directory = CreateAbiFixtureDirectory();
        var previousDetectionHook = Native.LoaderLockDetectionTestHook;
        using var scope = new NativeIsolationScope(isolateWrapState: true);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        try
        {
            Native.Runtime = null!;
            NativePrivateField("attached").SetValue(null, false);
            NativePrivateField("moduleHandle").SetValue(null, (nint)1);
            NativePrivateField("moduleFilePath").SetValue(null, Path.Combine(directory, "SteamShim.dll"));
            Native.InitializeBeforePublishTestHook = () =>
            {
                entered.Set();
                release.Wait(5000);
            };
            Native.AttachLoaderStepFilter = step => step == "initialize";

            byte attachResult = 0;
            var attaching = new Thread(() =>
                attachResult = ((delegate* unmanaged[Cdecl]<nint, byte>)&Native.Attach)(0)
            );
            attaching.Start();
            try
            {
                Check(entered.Wait(3000), "the blocked attach reached Initialize publication");
                Native.LoaderLockDetectionTestHook = () => null;
                Check(
                    Native.IsLoaderLockHeldByCurrentThread(),
                    "a failed loader-lock probe reports 'held' ( fail-safe )"
                );

                var original = AllocateTestInstance(AllocateTestVtable(128));
                nint forcedWrap = 0;
                var wrapCaller = new Thread(() => forcedWrap = Native.Wrap(original, "SteamUser021"));
                wrapCaller.Start();
                Check(
                    wrapCaller.Join(3000) && forcedWrap == 0,
                    "Wrap with failed detection defers ( 0 ) instead of blocking on the pending attach"
                );

                Exception? ensureError = null;
                var ensureCaller = new Thread(() =>
                {
                    try
                    {
                        var ensureSteamClient = typeof(Native).GetMethod(
                            "EnsureSteamClient",
                            BindingFlags.Static | BindingFlags.NonPublic
                        ) ?? throw new MissingMethodException("EnsureSteamClient");
                        ensureSteamClient.Invoke(null, null);
                    }
                    catch (TargetInvocationException error)
                    {
                        ensureError = error.InnerException;
                    }
                });
                ensureCaller.Start();
                Check(
                    ensureCaller.Join(3000) && ensureError is IOException,
                    "EnsureSteamClient with failed detection fails conservatively instead of blocking"
                );
            }
            finally
            {
                Native.LoaderLockDetectionTestHook = previousDetectionHook;
                release.Set();
            }

            Check(attaching.Join(5000) && attachResult == 1, "the blocked attach completes after release");
        }
        finally
        {
            Native.LoaderLockDetectionTestHook = previousDetectionHook;
            release.Set();
            DeleteAbiFixtureDirectory(directory);
        }
    }

    static void TestLoaderLockDetectionFailSafeDuringScan()
    {
        var synthetic = AllocateSyntheticSteamApiModule();
        var previousDetectionHook = Native.LoaderLockDetectionTestHook;
        using var scope = new LiveRegistryTestScope(enableModuleOverride: true, overrideModule: synthetic);
        using var scanEntered = new ManualResetEventSlim(false);
        using var releaseScan = new ManualResetEventSlim(false);
        try
        {
            Native.LoaderLockProbe = step =>
            {
                if (step == "live-registry-scan")
                {
                    scanEntered.Set();
                    releaseScan.Wait(5000);
                }
            };
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 2 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;
            var original = AllocateTestInstance(vtable);

            nint scannerResult = 0;
            var scanner = new Thread(() => scannerResult = Native.Wrap(original, "SteamUser021"));
            scanner.Start();
            try
            {
                Check(scanEntered.Wait(3000), "the live-registry scan is in flight");
                Native.LoaderLockDetectionTestHook = () => null;
                Check(
                    Native.IsLoaderLockHeldByCurrentThread(),
                    "failed detection during an in-flight scan reports 'held'"
                );

                nint deferredResult = 0;
                var deferredCaller = new Thread(() => deferredResult = Native.Wrap(original, "SteamUser021"));
                deferredCaller.Start();
                Check(
                    deferredCaller.Join(3000) && deferredResult == 0,
                    "failed detection never blocks on the in-flight scan; Wrap defers ( 0 )"
                );
            }
            finally
            {
                Native.LoaderLockDetectionTestHook = previousDetectionHook;
                releaseScan.Set();
            }

            Check(scanner.Join(5000) && scannerResult != 0, "the scan-completing Wrap still succeeds");
            Check(
                Native.GetLivePinnedVersion("ISteamUser") == "SteamUser021",
                "the scan publishes its live pin after the deferred caller"
            );
        }
        finally
        {
            Native.LoaderLockDetectionTestHook = previousDetectionHook;
            releaseScan.Set();
        }
    }

    static void TestLoaderLockProbeStillDistinguishesNormalThreads()
    {
        var previousDetectionHook = Native.LoaderLockDetectionTestHook;
        try
        {
            Native.LoaderLockDetectionTestHook = null;
            Check(
                !Native.IsLoaderLockHeldByCurrentThread(),
                "the real probe reports 'not held' for a normal thread"
            );

            bool held = false;
            bool acquired = false;
            var caller = new Thread(() =>
            {
                var status = LdrLockLoaderLock(0, out _, out var cookie);
                acquired = status == 0;
                try
                {
                    held = Native.IsLoaderLockHeldByCurrentThread();
                }
                finally
                {
                    if (status == 0)
                    {
                        LdrUnlockLoaderLock(0, cookie);
                    }
                }
            });
            caller.Start();
            Check(caller.Join(3000) && acquired && held, "the real probe still detects a held loader lock");
        }
        finally
        {
            Native.LoaderLockDetectionTestHook = previousDetectionHook;
        }
    }

    static void TestMissingLoaderLockExportsFailSafe()
    {
        var availabilityField = NativePrivateField("loaderLockProbeAvailability");
        var previousAvailability = (int)availabilityField.GetValue(null)!;
        var previousDetectionHook = Native.LoaderLockDetectionTestHook;
        try
        {
            Native.LoaderLockDetectionTestHook = null;
            // Simulate a Windows build without one of the undocumented ntdll
            // exports: the once-only availability probe latches "unavailable",
            // and the caller must fall back to "held".
            availabilityField.SetValue(null, 2);
            Check(
                Native.IsLoaderLockHeldByCurrentThread(),
                "missing ntdll loader-lock exports fail safe as 'held'"
            );
        }
        finally
        {
            availabilityField.SetValue(null, previousAvailability);
            Native.LoaderLockDetectionTestHook = previousDetectionHook;
        }
    }

    // ---- client path channel coordination ----

    static void TestSteamClientPathChannel()
    {
        nint loadedHandle = 0;
        var previousPath = (string?)NativePrivateField("publishedSteamClientPath").GetValue(null);
        var previousEnvironment = Environment.GetEnvironmentVariable("STEAMSHIM_CLIENT_PATH");
        try
        {
            // The old environment channel must stay untouched and unset.
            Environment.SetEnvironmentVariable("STEAMSHIM_CLIENT_PATH", null);
            using (var scope = new NativeIsolationScope(forceClientHandle: true, newClientHandle: 0))
            {
                NativePrivateField("publishedSteamClientPath").SetValue(null, "");
                var loadSteamClient = typeof(Native).GetMethod(
                    "LoadSteamClient",
                    BindingFlags.Static | BindingFlags.NonPublic
                ) ?? throw new MissingMethodException("LoadSteamClient");

                var missingClient = Path.Combine(
                    Path.GetTempPath(),
                    "steamshim-missing-client-" + Guid.NewGuid().ToString("N") + ".dll"
                );
                Exception? loadError = null;
                try
                {
                    loadSteamClient.Invoke(null, new object[] { missingClient });
                }
                catch (TargetInvocationException error)
                {
                    loadError = error.InnerException;
                }
                Check(
                    loadError is IOException
                        && Environment.GetEnvironmentVariable("STEAMSHIM_CLIENT_PATH") is null
                        && Native.PublishedSteamClientPath.Length == 0,
                    "a failed client load publishes neither the environment variable nor the in-process path"
                );

                loadSteamClient.Invoke(
                    null,
                    new object[] { Path.Combine(Environment.SystemDirectory, "ntdll.dll") }
                );
                loadedHandle = (nint)NativePrivateField("steamClientHandle").GetValue(null)!;
                Check(loadedHandle != 0, "LoadSteamClient loads the original client under the test fixture");

                var buffer = new StringBuilder(1024);
                var length = GetModuleFileNameW(loadedHandle, buffer, buffer.Capacity);
                var loadedPath =
                    length > 0 && length < buffer.Capacity
                        ? Path.GetFullPath(buffer.ToString(0, (int)length))
                        : "";
                Check(
                    loadedPath.Length != 0
                        && string.Equals(
                            Native.PublishedSteamClientPath,
                            loadedPath,
                            StringComparison.OrdinalIgnoreCase
                        )
                        && Environment.GetEnvironmentVariable("STEAMSHIM_CLIENT_PATH") is null,
                    "the authenticated client path is held only in process, not in the environment"
                );
            }
        }
        finally
        {
            NativePrivateField("publishedSteamClientPath").SetValue(null, previousPath ?? "");
            Environment.SetEnvironmentVariable("STEAMSHIM_CLIENT_PATH", previousEnvironment);
            // Free only after the scope restored the previous handle: a freed
            // handle must never remain visible in the global test state.
            if (loadedHandle != 0)
            {
                NativeLibrary.Free(loadedHandle);
            }
        }
    }
}
