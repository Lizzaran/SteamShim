using System.Reflection;
using SteamShim;

unsafe partial class Program
{
    static void TestRedirectHookRetirement()
    {
        var directory = CreateAbiFixtureDirectory();
        var ini = Path.Combine(directory, "hidden.ini");
        File.WriteAllText(
            ini,
            File.ReadAllText(Path.Combine(directory, "SteamShim.ini")) + "\n[Misc]\nHideModule=true\n"
        );
        var config = FixConfiguration.Load(ini);
        var runtime = new FixRuntime(config, Path.Combine(directory, "data"));

        var originalField = NativePrivateField("originalSteamClientCreateInterface");
        var installedField = NativePrivateField("clientCreateInterfaceHookInstalled");
        var retiredField = NativePrivateField("redirectHooksRetired");
        var clientHandleField = NativePrivateField("steamClientHandle");
        var lastErrorField = NativePrivateField("lastErrorMessage");
        var previousRuntime = Native.Runtime;
        var previousOriginal = (nint)originalField.GetValue(null)!;
        var previousInstalled = (bool)installedField.GetValue(null)!;
        var previousRetired = (bool)retiredField.GetValue(null)!;
        var previousClientHandle = (nint)clientHandleField.GetValue(null)!;
        var previousLastError = (string?)lastErrorField.GetValue(null);
        var previousTargetOverride = Native.UnredirectedCreateInterfaceTargetOverride;
        var previousCreate = Native.CreateClientHookOverride;
        var previousEnable = Native.EnableClientHookOverride;
        var previousRemove = Native.RemoveClientHookOverride;
        var previousDisable = Native.DisableRedirectHookOverride;
        try
        {
            Check(config.HideModule, "the retirement fixture enables HideModule");
            Native.Runtime = runtime;
            originalField.SetValue(null, (nint)0);
            installedField.SetValue(null, false);
            retiredField.SetValue(null, false);
            clientHandleField.SetValue(null, (nint)1);
            lastErrorField.SetValue(null, null);

            nint target = 0x101010;
            nint trampoline1 = 0x202020;
            nint trampoline2 = 0x303030;
            Native.UnredirectedCreateInterfaceTargetOverride = target;
            var createCalls = 0;
            var enableCalls = 0;
            var removeCalls = 0;
            var disableCalls = 0;
            var activeTrampoline = trampoline1;
            var enableResult = 1;

            Native.CreateClientHookOverride = (hookTarget, detour, originalAddress) =>
            {
                createCalls++;
                Check(hookTarget == target, "hook creation targets the unredirected client entry");
                Check(detour != 0, "hook creation installs the shim detour");
                *(nint*)originalAddress = activeTrampoline;
                return 0;
            };
            Native.RemoveClientHookOverride = hookTarget =>
            {
                removeCalls++;
                Check(hookTarget == target, "hook removal targets the unredirected client entry");
                return 0;
            };
            Native.DisableRedirectHookOverride = hookTarget =>
            {
                disableCalls++;
                return 0;
            };

            Check(
                Native.GetSteamClientExportUnredirected("CreateInterface") == target,
                "before installation the reader resolves the unredirected client entry"
            );

            // First attempt: MH_EnableHook fails while a concurrent reader is
            // waiting. The trampoline must never become visible and the hook
            // must be removed again; the failed attempt stays retryable.
            nint[]? readerResult1 = null;
            ManualResetEventSlim? readerFinished1 = null;
            var readerStarted1 = false;
            var readerBlocked1 = false;
            nint reentrantRead1 = 0;
            Native.EnableClientHookOverride = hookTarget =>
            {
                enableCalls++;
                var started = new ManualResetEventSlim(false);
                var finished = new ManualResetEventSlim(false);
                var result = new nint[1];
                var reader = new Thread(() =>
                {
                    started.Set();
                    result[0] = Native.GetSteamClientExportUnredirected("CreateInterface");
                    finished.Set();
                });
                reader.IsBackground = true;
                reader.Start();
                readerStarted1 = started.Wait(2000);
                readerBlocked1 = !finished.Wait(250);
                reentrantRead1 = Native.GetSteamClientExportUnredirected("CreateInterface");
                readerFinished1 = finished;
                readerResult1 = result;
                return enableResult;
            };

            Native.RetireRedirectHooksWhenHidden();

            Check(readerStarted1, "a concurrent reader starts while the hook is being enabled");
            Check(readerBlocked1, "a concurrent reader waits while the hook is being enabled");
            Check(reentrantRead1 == target, "the trampoline is not published before MH_EnableHook succeeds");
            Check(
                readerFinished1 is not null && readerFinished1.Wait(2000),
                "the concurrent reader completes after the failed enable"
            );
            Check(
                readerResult1 is not null && readerResult1[0] == target,
                "after a failed enable the reader falls back to the unredirected entry"
            );
            Check(createCalls == 1 && enableCalls == 1, "the failed enable reached the hook once");
            Check(removeCalls == 1, "a failed enable removes the hook again");
            Check(disableCalls == 0, "redirect hooks are not retired when the client hook failed");
            Check(
                (nint)originalField.GetValue(null)! == 0,
                "no trampoline is published after a failed enable"
            );
            Check(
                !(bool)installedField.GetValue(null)!,
                "the client hook is not marked installed after a failed enable"
            );
            Check(
                !(bool)retiredField.GetValue(null)!,
                "retirement is not marked complete after a failed enable"
            );
            Check(
                Native.ReadLastError().Contains("MH_EnableHook", StringComparison.Ordinal),
                "the enable failure is observable through SteamShim_LastError"
            );

            // Second attempt: the same hand-off retries and succeeds. The
            // concurrently waiting reader then receives the published
            // trampoline, and the redirect hooks are retired.
            activeTrampoline = trampoline2;
            enableResult = 0;
            nint[]? readerResult2 = null;
            ManualResetEventSlim? readerFinished2 = null;
            var readerStarted2 = false;
            var readerBlocked2 = false;
            nint reentrantRead2 = 0;
            Native.EnableClientHookOverride = hookTarget =>
            {
                enableCalls++;
                var started = new ManualResetEventSlim(false);
                var finished = new ManualResetEventSlim(false);
                var result = new nint[1];
                var reader = new Thread(() =>
                {
                    started.Set();
                    result[0] = Native.GetSteamClientExportUnredirected("CreateInterface");
                    finished.Set();
                });
                reader.IsBackground = true;
                reader.Start();
                readerStarted2 = started.Wait(2000);
                readerBlocked2 = !finished.Wait(250);
                reentrantRead2 = Native.GetSteamClientExportUnredirected("CreateInterface");
                readerFinished2 = finished;
                readerResult2 = result;
                return enableResult;
            };

            Native.RetireRedirectHooksWhenHidden();

            Check(readerStarted2, "the retry starts a concurrent reader during enable");
            Check(readerBlocked2, "the retry blocks the concurrent reader during enable");
            Check(reentrantRead2 == target, "the retry still hides the trampoline until enable succeeds");
            Check(
                readerFinished2 is not null && readerFinished2.Wait(2000),
                "the concurrent reader completes after the successful enable"
            );
            Check(
                readerResult2 is not null && readerResult2[0] == trampoline2,
                "after the successful enable the reader receives the published trampoline"
            );
            Check(
                createCalls == 2 && enableCalls == 2 && removeCalls == 1,
                "the retry creates and enables the client hook again"
            );
            Check(disableCalls == 8, "the retry retires all LoadLibrary/registry redirect hooks");
            Check(
                (nint)originalField.GetValue(null)! == trampoline2,
                "the successful enable publishes the new trampoline"
            );
            Check(
                (bool)installedField.GetValue(null)!,
                "the client hook is marked installed after the successful enable"
            );
            Check(
                (bool)retiredField.GetValue(null)!,
                "retirement is marked complete after the successful retry"
            );
            Check(
                Native.GetSteamClientExportUnredirected("CreateInterface") == trampoline2,
                "readers resolve the published trampoline after retirement"
            );

            var createBefore = createCalls;
            var enableBefore = enableCalls;
            var disableBefore = disableCalls;
            Native.RetireRedirectHooksWhenHidden();
            Check(
                createCalls == createBefore && enableCalls == enableBefore && disableCalls == disableBefore,
                "a completed retirement is not repeated on later hand-offs"
            );
        }
        finally
        {
            Native.DisableRedirectHookOverride = previousDisable;
            Native.RemoveClientHookOverride = previousRemove;
            Native.EnableClientHookOverride = previousEnable;
            Native.CreateClientHookOverride = previousCreate;
            Native.UnredirectedCreateInterfaceTargetOverride = previousTargetOverride;
            lastErrorField.SetValue(null, previousLastError);
            clientHandleField.SetValue(null, previousClientHandle);
            retiredField.SetValue(null, previousRetired);
            installedField.SetValue(null, previousInstalled);
            originalField.SetValue(null, previousOriginal);
            Native.Runtime = previousRuntime;
            DeleteAbiFixtureDirectory(directory);
        }
    }
}
