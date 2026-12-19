using System.Runtime.InteropServices;
using System.Threading;
using SteamShim;

unsafe partial class Program
{
    // HideModule failures are isolated per aspect: pinning the module and
    // hiding the module's PEB entry are separate aspects, and the overlay
    // library has its own PEB-hide aspect. A failed aspect must not fail the
    // attach and must not suppress the ready signal; it stays observable
    // through the debug log, SteamShim_LastError and the internal aspect
    // status. The one dependency is deliberate: the PEB-hide aspect is not
    // attempted when the pin failed ( no hiding without a permanent pin ).
    // The production attach path runs with the existing attach-step filter,
    // and the cloak operations themselves are replaced by the
    // CloakAspectOverride seam so the test host never has to unlink its own
    // module.
    static void TestCloakFailureIsolation()
    {
        var directory = CreateAbiFixtureDirectory();
        var ini = Path.Combine(directory, "SteamShim.ini");
        File.AppendAllText(ini, "\n[Misc]\nHideModule=true\n");
        var config = FixConfiguration.Load(ini);
        var runtime = new FixRuntime(config, Path.Combine(directory, "data"));
        var readyName = "SteamShimTestReady-" + Guid.NewGuid().ToString("N");
        using var readyEvent = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);

        var attachedField = NativePrivateField("attached");
        var handleField = NativePrivateField("moduleHandle");
        var pathField = NativePrivateField("moduleFilePath");
        var cloakStateField = NativePrivateField("cloakState");
        var attemptedField = NativePrivateField("cloakAttemptedAspects");
        var failedField = NativePrivateField("cloakFailedAspects");
        var summaryField = NativePrivateField("cloakFailureSummary");
        var lastErrorField = NativePrivateField("lastErrorMessage");
        var readyNameField = NativePrivateField("capturedReadyEventName");
        var readyHandleField = NativePrivateField("readyEventHandle");
        var readySignaledField = NativePrivateField("readySignaled");
        var previousRuntime = Native.Runtime;
        var previousAttached = (bool)attachedField.GetValue(null)!;
        var previousHandle = (nint)handleField.GetValue(null)!;
        var previousPath = (string)pathField.GetValue(null)!;
        var previousCloakState = (int)cloakStateField.GetValue(null)!;
        var previousAttempted = (int)attemptedField.GetValue(null)!;
        var previousFailed = (int)failedField.GetValue(null)!;
        var previousSummary = (string)summaryField.GetValue(null)!;
        var previousLastError = (string?)lastErrorField.GetValue(null);
        var previousReadyName = (string?)readyNameField.GetValue(null);
        var previousReadyHandle = (nint)readyHandleField.GetValue(null)!;
        var previousReadySignaled = (bool)readySignaledField.GetValue(null)!;
        var previousFilter = Native.AttachLoaderStepFilter;
        var previousOverride = Native.AttachLoaderStepOverride;
        var previousCloakOverride = Native.CloakAspectOverride;
        try
        {
            const int bothAspects = Native.CloakAspectPin | Native.CloakAspectPebHide;
            Check(config.HideModule, "the cloak isolation fixture enables HideModule");
            Native.Runtime = runtime;
            Native.AttachLoaderStepOverride = null;
            // Run only the real cloak step; initialization, registry hooks and
            // the overlay host stay out of this fixture ( the runtime is
            // already published and the test host must not touch the real
            // loader/registry state ).
            Native.AttachLoaderStepFilter = step => step == "cloak";
            var attach = (delegate* unmanaged[Cdecl]<nint, byte>)&Native.Attach;
            var calls = new List<string>();

            void ResetAttempt()
            {
                handleField.SetValue(null, (nint)1);
                pathField.SetValue(null, Path.Combine(directory, "SteamShim.dll"));
                attachedField.SetValue(null, false);
                cloakStateField.SetValue(null, 0);
                attemptedField.SetValue(null, 0);
                failedField.SetValue(null, 0);
                summaryField.SetValue(null, "");
                lastErrorField.SetValue(null, null);
                readyNameField.SetValue(null, readyName);
                readyHandleField.SetValue(null, (nint)0);
                readySignaledField.SetValue(null, false);
                readyEvent.Reset();
                calls.Clear();
            }

            // Positive control: a clean attempt runs both aspects in order,
            // records nothing failed, and signals the ready event.
            Native.CloakAspectOverride = name => calls.Add(name);
            ResetAttempt();
            Check(attach(0) == 1, "Attach succeeds when both cloak aspects succeed");
            Check((bool)attachedField.GetValue(null)!, "a successful cloak keeps attached committed");
            Check(readyEvent.WaitOne(1000), "a successful cloak signals the ready event");
            Check((bool)readySignaledField.GetValue(null)!, "a successful cloak sets readySignaled");
            Check(
                calls.SequenceEqual(["pin", "peb-hide"]),
                "the attach runs the pin aspect before the PEB-hide aspect"
            );
            Check(
                (int)attemptedField.GetValue(null)! == bothAspects,
                "a successful cloak marks both aspects attempted"
            );
            Check((int)failedField.GetValue(null)! == 0, "a successful cloak records no failed aspect");
            Check(
                Native.CloakFailureSummary.Length == 0,
                "a successful cloak leaves the failure summary empty"
            );
            Check(Native.ReadLastError().Length == 0, "a successful cloak records no last error");
            calls.Clear();
            Check(attach(0) == 1, "a repeated Attach after a completed cloak still succeeds");
            Check(calls.Count == 0, "a completed cloak attempt is not repeated on a later Attach");

            // Only pinning fails: the PEB-hide aspect is skipped, the attach
            // still succeeds/signals ready and only pin is recorded.
            Native.CloakAspectOverride = name =>
            {
                calls.Add(name);
                if (name == "pin")
                    throw new IOException("simulated pin failure");
            };
            ResetAttempt();
            Check(attach(0) == 1, "a failing pin aspect does not fail the attach");
            Check(
                (bool)attachedField.GetValue(null)!,
                "the attach stays committed after a failed pin aspect"
            );
            Check(readyEvent.WaitOne(1000), "the ready event is signaled despite a failed pin aspect");
            Check((bool)readySignaledField.GetValue(null)!, "a failed pin aspect still sets readySignaled");
            Check(calls.SequenceEqual(["pin"]), "a failed pin aspect skips the PEB-hide aspect");
            Check(
                (int)attemptedField.GetValue(null)! == Native.CloakAspectPin,
                "only the pin aspect is marked attempted after a pin failure"
            );
            Check(
                (int)failedField.GetValue(null)! == Native.CloakAspectPin,
                "only the pin aspect is recorded failed"
            );
            Check(
                Native.CloakFailureSummary.Contains("'pin'", StringComparison.Ordinal),
                "the failed pin aspect is kept in the failure summary"
            );
            Check(
                Native.ReadLastError().Contains("'pin'", StringComparison.Ordinal),
                "the failed pin aspect is observable through SteamShim_LastError"
            );
            calls.Clear();
            Check(attach(0) == 1, "a repeated Attach after a failed pin aspect still succeeds");
            Check(
                calls.Count == 0,
                "a finished ( failed ) cloak attempt is not retried on every later Attach"
            );

            // Only the PEB hide fails: pinning already succeeded, the attach
            // still succeeds/signals ready, and only the hide aspect is failed.
            Native.CloakAspectOverride = name =>
            {
                calls.Add(name);
                if (name == "peb-hide")
                    throw new IOException("simulated PEB-hide failure");
            };
            ResetAttempt();
            Check(attach(0) == 1, "a failing PEB-hide aspect does not fail the attach");
            Check(
                (bool)attachedField.GetValue(null)!,
                "the attach stays committed after a failed PEB-hide aspect"
            );
            Check(readyEvent.WaitOne(1000), "the ready event is signaled despite a failed PEB-hide aspect");
            Check(
                (bool)readySignaledField.GetValue(null)!,
                "a failed PEB-hide aspect still sets readySignaled"
            );
            Check(
                calls.SequenceEqual(["pin", "peb-hide"]),
                "the pin aspect and the PEB-hide aspect both ran"
            );
            Check(
                (int)failedField.GetValue(null)! == Native.CloakAspectPebHide,
                "only the PEB-hide aspect is recorded failed"
            );
            Check(
                Native.CloakFailureSummary.Contains("'peb-hide'", StringComparison.Ordinal),
                "the failed PEB-hide aspect is kept in the failure summary"
            );
            Check(
                Native.ReadLastError().Contains("'peb-hide'", StringComparison.Ordinal),
                "the failed PEB-hide aspect is observable through SteamShim_LastError"
            );

            // Both operations would fail: because the pin fails first, the
            // PEB-hide aspect is not attempted at all. The attach still
            // reports success and signals ready.
            Native.CloakAspectOverride = name =>
            {
                calls.Add(name);
                throw new IOException($"simulated {name} failure");
            };
            ResetAttempt();
            Check(attach(0) == 1, "both cloak aspects failing still does not fail the attach");
            Check((bool)attachedField.GetValue(null)!, "the attach stays committed when both aspects fail");
            Check(readyEvent.WaitOne(1000), "the ready event is signaled when both aspects fail");
            Check(calls.SequenceEqual(["pin"]), "the PEB-hide aspect is not attempted after the pin fails");
            Check(
                (int)failedField.GetValue(null)! == Native.CloakAspectPin,
                "only the pin aspect is recorded when the pin fails first"
            );
            Check(
                Native.CloakFailureSummary.Contains("'pin'", StringComparison.Ordinal)
                    && !Native.CloakFailureSummary.Contains("'peb-hide'", StringComparison.Ordinal),
                "the failure summary records the pin failure and no skipped PEB-hide failure"
            );
            Check(
                Native.ReadLastError().Contains("'pin'", StringComparison.Ordinal),
                "the pin failure is observable through SteamShim_LastError"
            );

            // An unexpected exception from the whole cloak step ( rather than
            // one aspect ) is also isolated: the attach still succeeds, the
            // ready event is signaled, and the failure stays observable.
            Native.CloakAspectOverride = null;
            Native.AttachLoaderStepOverride = step =>
            {
                if (step == "cloak")
                    throw new IOException("simulated cloak step failure");
            };
            ResetAttempt();
            Check(attach(0) == 1, "an unexpected cloak-step exception does not fail the attach");
            Check(
                (bool)attachedField.GetValue(null)!,
                "the attach stays committed after a cloak-step exception"
            );
            Check(readyEvent.WaitOne(1000), "the ready event is signaled after a cloak-step exception");
            Check(
                Native.CloakFailureSummary.Contains("'cloak'", StringComparison.Ordinal),
                "the cloak-step exception is kept in the failure summary"
            );
            Check(
                Native.ReadLastError().Contains("'cloak'", StringComparison.Ordinal),
                "the cloak-step exception is observable through SteamShim_LastError"
            );
            Native.AttachLoaderStepOverride = null;

            // The overlay library's PEB hide is its own aspect. A real failure
            // ( the fake base address is not a loader entry ) is swallowed by
            // CloakOverlayLibrary so the overlay worker keeps running; only the
            // overlay bit is marked failed and the main module's aspects stay
            // untouched.
            Native.CloakAspectOverride = null;
            ResetAttempt();
            Exception? overlayError = null;
            try
            {
                Native.CloakOverlayLibrary((nint)1);
            }
            catch (Exception error)
            {
                overlayError = error;
            }
            Check(
                overlayError is null,
                "a failing overlay cloak is swallowed instead of aborting the overlay worker"
            );
            Check(
                (int)attemptedField.GetValue(null)! == Native.CloakAspectOverlayPebHide,
                "the overlay cloak aspect is marked attempted"
            );
            Check(
                (int)failedField.GetValue(null)! == Native.CloakAspectOverlayPebHide,
                "a failing overlay cloak is isolated to the overlay aspect"
            );
            Check(
                Native.CloakFailureSummary.Contains("'overlay-peb-hide'", StringComparison.Ordinal),
                "the failed overlay cloak aspect is kept in the failure summary"
            );
            Check(
                Native.ReadLastError().Contains("'overlay-peb-hide'", StringComparison.Ordinal),
                "the failed overlay cloak aspect is observable through SteamShim_LastError"
            );

            // Positive control for the overlay aspect: with the seam
            // pretending success, the failed bit clears and the aspect is
            // recorded attempted.
            Native.CloakAspectOverride = name => calls.Add(name);
            ResetAttempt();
            Native.CloakOverlayLibrary((nint)1);
            Check(
                calls.SequenceEqual(["overlay-peb-hide"]),
                "the overlay cloak helper runs only the overlay aspect"
            );
            Check(
                (int)attemptedField.GetValue(null)! == Native.CloakAspectOverlayPebHide
                    && (int)failedField.GetValue(null)! == 0,
                "a successful overlay cloak records no failed aspect"
            );
            Check(
                Native.CloakFailureSummary.Length == 0,
                "a successful overlay cloak leaves the failure summary empty"
            );
        }
        finally
        {
            Native.AttachLoaderStepFilter = previousFilter;
            Native.AttachLoaderStepOverride = previousOverride;
            Native.CloakAspectOverride = previousCloakOverride;
            summaryField.SetValue(null, previousSummary);
            failedField.SetValue(null, previousFailed);
            attemptedField.SetValue(null, previousAttempted);
            lastErrorField.SetValue(null, previousLastError);
            readyNameField.SetValue(null, previousReadyName);
            readyHandleField.SetValue(null, previousReadyHandle);
            readySignaledField.SetValue(null, previousReadySignaled);
            cloakStateField.SetValue(null, previousCloakState);
            pathField.SetValue(null, previousPath);
            handleField.SetValue(null, previousHandle);
            attachedField.SetValue(null, previousAttached);
            Native.Runtime = previousRuntime;
            DeleteAbiFixtureDirectory(directory);
        }
    }
}
