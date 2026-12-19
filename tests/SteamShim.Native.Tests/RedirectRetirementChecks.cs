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

    sealed class RedirectRetirementFixture : IDisposable
    {
        readonly string directory;
        readonly FixRuntime previousRuntime;
        readonly nint previousOriginal;
        readonly bool previousInstalled;
        readonly bool previousRetired;
        readonly nint previousClientHandle;
        readonly string? previousLastError;
        readonly nint previousTargetOverride;
        readonly Func<nint, nint, nint, int>? previousCreate;
        readonly Func<nint, int>? previousEnable;
        readonly Func<nint, int>? previousRemove;
        readonly Func<nint, int>? previousDisable;
        readonly FieldInfo originalField;
        readonly FieldInfo installedField;
        readonly FieldInfo retiredField;
        readonly FieldInfo clientHandleField;
        readonly FieldInfo lastErrorField;

        public RedirectRetirementFixture()
        {
            directory = CreateAbiFixtureDirectory();
            var ini = Path.Combine(directory, "hidden.ini");
            File.WriteAllText(
                ini,
                File.ReadAllText(Path.Combine(directory, "SteamShim.ini")) + "\n[Misc]\nHideModule=true\n"
            );
            var config = FixConfiguration.Load(ini);
            originalField = NativePrivateField("originalSteamClientCreateInterface");
            installedField = NativePrivateField("clientCreateInterfaceHookInstalled");
            retiredField = NativePrivateField("redirectHooksRetired");
            clientHandleField = NativePrivateField("steamClientHandle");
            lastErrorField = NativePrivateField("lastErrorMessage");
            Gate = NativePrivateField("RedirectRetirementGate").GetValue(null)!;

            previousRuntime = Native.Runtime;
            previousOriginal = (nint)originalField.GetValue(null)!;
            previousInstalled = (bool)installedField.GetValue(null)!;
            previousRetired = (bool)retiredField.GetValue(null)!;
            previousClientHandle = (nint)clientHandleField.GetValue(null)!;
            previousLastError = (string?)lastErrorField.GetValue(null);
            previousTargetOverride = Native.UnredirectedCreateInterfaceTargetOverride;
            previousCreate = Native.CreateClientHookOverride;
            previousEnable = Native.EnableClientHookOverride;
            previousRemove = Native.RemoveClientHookOverride;
            previousDisable = Native.DisableRedirectHookOverride;

            Native.Runtime = new FixRuntime(config, Path.Combine(directory, "data"));
            Reset();
            Native.UnredirectedCreateInterfaceTargetOverride = Target;
            Native.CreateClientHookOverride = (hookTarget, detour, originalAddress) =>
            {
                CreateCalls++;
                if (ThrowOnCreate)
                {
                    throw new InvalidOperationException("synthetic client hook creation failure");
                }

                *(nint*)originalAddress = ActiveTrampoline;
                return 0;
            };
            Native.EnableClientHookOverride = hookTarget =>
            {
                EnableCalls++;
                return EnableResult;
            };
            Native.RemoveClientHookOverride = hookTarget =>
            {
                RemoveCalls++;
                return 0;
            };
            Native.DisableRedirectHookOverride = hookTarget =>
            {
                DisableCalls++;
                return FailDisableAtCall == DisableCalls ? 1 : 0;
            };
        }

        public object Gate { get; }

        public nint Target { get; } = 0x101010;

        public nint ActiveTrampoline { get; set; } = 0x202020;

        public int EnableResult { get; set; }

        public bool ThrowOnCreate { get; set; }

        public int FailDisableAtCall { get; set; } = -1;

        public int CreateCalls { get; private set; }

        public int EnableCalls { get; private set; }

        public int RemoveCalls { get; private set; }

        public int DisableCalls { get; private set; }

        public nint PublishedOriginal => (nint)originalField.GetValue(null)!;

        public bool HookInstalled => (bool)installedField.GetValue(null)!;

        public bool HooksRetired => (bool)retiredField.GetValue(null)!;

        public void SetClientHandle(nint handle) => clientHandleField.SetValue(null, handle);

        public void Reset()
        {
            originalField.SetValue(null, (nint)0);
            installedField.SetValue(null, false);
            retiredField.SetValue(null, false);
            clientHandleField.SetValue(null, (nint)1);
            lastErrorField.SetValue(null, null);
            CreateCalls = 0;
            EnableCalls = 0;
            RemoveCalls = 0;
            DisableCalls = 0;
            EnableResult = 0;
            ThrowOnCreate = false;
            FailDisableAtCall = -1;
        }

        public void Dispose()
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

    static (bool Joined, bool Finished, bool GateHeld, Exception? Error) RunRetirementAttempt(object gate)
    {
        var finished = false;
        var gateHeld = true;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                Native.RetireRedirectHooksWhenHidden();
                gateHeld = Monitor.IsEntered(gate);
                finished = true;
            }
            catch (Exception failure)
            {
                error = failure;
            }
        });
        thread.IsBackground = true;
        thread.Start();
        var joined = thread.Join(5000);
        return (joined, finished, gateHeld, error);
    }

    static bool TryAcquireGate(object gate)
    {
        if (!Monitor.TryEnter(gate, 1000))
        {
            return false;
        }

        Monitor.Exit(gate);
        return true;
    }

    static void TestRedirectHookRetirementAcrossThreads()
    {
        using var fixture = new RedirectRetirementFixture();
        fixture.EnableResult = 1;
        fixture.ActiveTrampoline = 0x202020;

        // The first hand-off fails while enabling the client hook on one
        // worker thread. The gate must be released when that attempt returns.
        var failedAttempt = RunRetirementAttempt(fixture.Gate);
        Check(failedAttempt.Joined, "the failing retirement attempt completes on its worker thread");
        Check(
            failedAttempt.Error is null,
            $"the failing retirement attempt does not throw: {failedAttempt.Error}"
        );
        Check(failedAttempt.Finished, "the failing retirement attempt returns on its worker thread");
        Check(
            !failedAttempt.GateHeld,
            "a failed retirement attempt releases the retirement gate on its thread"
        );
        Check(
            TryAcquireGate(fixture.Gate),
            "another thread can acquire the retirement gate after a failed attempt"
        );
        Check(
            fixture.CreateCalls == 1 && fixture.EnableCalls == 1 && fixture.RemoveCalls == 1,
            "the failed client hook enable is created, attempted and removed once"
        );
        Check(
            fixture.DisableCalls == 0,
            "no redirect hook is disabled while the client hook is not installed"
        );
        Check(
            !fixture.HooksRetired && !fixture.HookInstalled && fixture.PublishedOriginal == 0,
            "a failed client hook enable leaves no hook or trampoline behind"
        );
        Check(
            Native.ReadLastError().Contains("MH_EnableHook", StringComparison.Ordinal),
            "the failed client hook enable is recorded as the last error"
        );

        // A later hand-off on a different thread must be able to retry and
        // complete the retirement.
        fixture.EnableResult = 0;
        fixture.ActiveTrampoline = 0x303030;
        var retry = RunRetirementAttempt(fixture.Gate);
        Check(retry.Joined, "the retirement retry completes on a different worker thread");
        Check(retry.Error is null, $"the retirement retry does not throw: {retry.Error}");
        Check(retry.Finished, "the retirement retry returns on a different worker thread");
        Check(!retry.GateHeld, "the successful retirement releases the retirement gate on its thread");
        Check(
            TryAcquireGate(fixture.Gate),
            "another thread can acquire the retirement gate after retirement"
        );
        Check(
            fixture.CreateCalls == 2 && fixture.EnableCalls == 2 && fixture.RemoveCalls == 1,
            "the retry creates and enables the client hook again"
        );
        Check(fixture.DisableCalls == 8, "the retry disables all redirect hooks");
        Check(
            fixture.HooksRetired && fixture.HookInstalled,
            "the retry marks the client hook installed and the redirects retired"
        );
        Check(fixture.PublishedOriginal == 0x303030, "the retry publishes the new trampoline");
        Check(
            Native.GetSteamClientExportUnredirected("CreateInterface") == 0x303030,
            "readers resolve the trampoline after the retry"
        );

        var createBefore = fixture.CreateCalls;
        var disableBefore = fixture.DisableCalls;
        Native.RetireRedirectHooksWhenHidden();
        Check(
            fixture.CreateCalls == createBefore && fixture.DisableCalls == disableBefore,
            "a completed retirement is not repeated by a later hand-off"
        );
        Check(TryAcquireGate(fixture.Gate), "the retirement gate remains free after a completed retirement");
    }

    static void TestRedirectHookRetirementFailurePathsReleaseGate()
    {
        using var fixture = new RedirectRetirementFixture();

        // Early return before hook installation: the real client handle is
        // unavailable, so the gate must be released and a retry must work.
        fixture.SetClientHandle(0);
        Native.RetireRedirectHooksWhenHidden();
        Check(
            !Monitor.IsEntered(fixture.Gate),
            "the retirement gate is released when the client handle is missing"
        );
        Check(
            TryAcquireGate(fixture.Gate),
            "another thread can acquire the gate after the missing handle attempt"
        );
        Check(
            fixture.CreateCalls == 0
                && fixture.DisableCalls == 0
                && !fixture.HooksRetired
                && !fixture.HookInstalled,
            "a missing client handle returns before creating hooks"
        );
        Check(
            Native.ReadLastError().Contains("real client handle is unavailable", StringComparison.Ordinal),
            "the missing client handle is recorded as the last error"
        );

        fixture.Reset();
        fixture.ActiveTrampoline = 0x202020;
        Native.RetireRedirectHooksWhenHidden();
        Check(
            fixture.HooksRetired && fixture.HookInstalled && fixture.PublishedOriginal == 0x202020,
            "the retirement succeeds after the client handle becomes available"
        );
        Check(fixture.DisableCalls == 8, "the successful retry disables all redirect hooks");
        Check(
            !Monitor.IsEntered(fixture.Gate) && TryAcquireGate(fixture.Gate),
            "the successful reset retirement releases the gate"
        );

        // Partial disable failure returns after the client hook was installed;
        // a later retry must finish the retirement.
        fixture.Reset();
        fixture.ActiveTrampoline = 0x303030;
        fixture.FailDisableAtCall = 1;
        Native.RetireRedirectHooksWhenHidden();
        Check(
            !Monitor.IsEntered(fixture.Gate),
            "the retirement gate is released when a redirect hook cannot be disabled"
        );
        Check(
            TryAcquireGate(fixture.Gate),
            "another thread can acquire the gate after a partial disable failure"
        );
        Check(
            fixture.CreateCalls == 1 && fixture.EnableCalls == 1,
            "the client hook was installed before the disable attempt"
        );
        Check(fixture.DisableCalls == 8, "the partial disable attempt still tries every redirect hook");
        Check(
            fixture.HookInstalled && fixture.PublishedOriginal == 0x303030 && !fixture.HooksRetired,
            "a partial disable failure keeps the client hook and the published trampoline"
        );
        Check(
            Native.ReadLastError().Contains("LoadLibrary/registry", StringComparison.Ordinal),
            "the partial disable failure is recorded as the last error"
        );

        fixture.FailDisableAtCall = -1;
        Native.RetireRedirectHooksWhenHidden();
        Check(fixture.HooksRetired, "the retry after a partial disable failure completes the retirement");
        Check(fixture.DisableCalls == 16, "the retry disables the redirect hooks again");
        Check(
            fixture.CreateCalls == 1 && fixture.EnableCalls == 1,
            "the retry reuses the already installed client hook"
        );
        Check(
            !Monitor.IsEntered(fixture.Gate) && TryAcquireGate(fixture.Gate),
            "the completed retry releases the gate"
        );

        // An exception while creating the hook is caught, and the gate is
        // still released for a later retry.
        fixture.Reset();
        fixture.ThrowOnCreate = true;
        Native.RetireRedirectHooksWhenHidden();
        Check(!Monitor.IsEntered(fixture.Gate), "the retirement gate is released when hook creation throws");
        Check(TryAcquireGate(fixture.Gate), "another thread can acquire the gate after hook creation throws");
        Check(
            fixture.CreateCalls == 1
                && fixture.EnableCalls == 0
                && fixture.DisableCalls == 0
                && !fixture.HooksRetired
                && !fixture.HookInstalled
                && fixture.PublishedOriginal == 0,
            "a hook creation exception leaves no hook, trampoline or retirement behind"
        );
        Check(
            Native
                .ReadLastError()
                .Contains("synthetic client hook creation failure", StringComparison.Ordinal),
            "the hook creation exception is recorded as the last error"
        );

        fixture.ThrowOnCreate = false;
        fixture.ActiveTrampoline = 0x404040;
        Native.RetireRedirectHooksWhenHidden();
        Check(
            fixture.HooksRetired && fixture.HookInstalled && fixture.PublishedOriginal == 0x404040,
            "the retirement succeeds after the hook creation exception"
        );
        Check(
            fixture.CreateCalls == 2 && fixture.EnableCalls == 1 && fixture.DisableCalls == 8,
            "the post-exception retry creates the hook once and disables all redirect hooks"
        );
        Check(
            !Monitor.IsEntered(fixture.Gate) && TryAcquireGate(fixture.Gate),
            "the completed post-exception retirement releases the gate"
        );
    }
}
