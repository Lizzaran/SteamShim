using System.Runtime.InteropServices;
using System.Threading;
using SteamShim;

unsafe partial class Program
{
    // HideModule=true is fail-closed for an explicit attach ( wait=true ): if
    // the cloak step did not complete, Attach must report failure and must not
    // signal readiness. The production path is exercised with the existing
    // attach-step filter so the test host never has to unlink its own module.
    static void TestCloakFailClosed()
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
        var readyNameField = NativePrivateField("capturedReadyEventName");
        var readyHandleField = NativePrivateField("readyEventHandle");
        var readySignaledField = NativePrivateField("readySignaled");
        var previousRuntime = Native.Runtime;
        var previousAttached = (bool)attachedField.GetValue(null)!;
        var previousHandle = (nint)handleField.GetValue(null)!;
        var previousPath = (string)pathField.GetValue(null)!;
        var previousCloakState = (int)cloakStateField.GetValue(null)!;
        var previousReadyName = (string?)readyNameField.GetValue(null);
        var previousReadyHandle = (nint)readyHandleField.GetValue(null)!;
        var previousReadySignaled = (bool)readySignaledField.GetValue(null)!;
        var previousFilter = Native.AttachLoaderStepFilter;
        var previousOverride = Native.AttachLoaderStepOverride;
        try
        {
            Check(config.HideModule, "the cloak fail-closed fixture enables HideModule");
            Native.Runtime = runtime;
            Native.AttachLoaderStepOverride = null;
            var steps = new List<string>();
            Native.AttachLoaderStepFilter = step =>
            {
                steps.Add(step);
                return false;
            };
            handleField.SetValue(null, (nint)1);
            pathField.SetValue(null, Path.Combine(directory, "SteamShim.dll"));
            attachedField.SetValue(null, false);
            cloakStateField.SetValue(null, 0);
            readyNameField.SetValue(null, readyName);
            readyHandleField.SetValue(null, (nint)0);
            readySignaledField.SetValue(null, false);

            var attach = (delegate* unmanaged[Cdecl]<nint, byte>)&Native.Attach;
            Check(attach(0) == 0, "Attach( wait=true ) fails closed when cloaking did not complete");
            Check(attachedField.GetValue(null) is false, "the failed attach rolls back the attached commit");
            Check(
                steps.Contains("registry-hooks") && steps.Contains("cloak"),
                "the fail-closed attach reached its registry-hooks and cloak steps"
            );
            Check(!readyEvent.WaitOne(0), "a failed cloak does not signal the ready event");
            Check(!(bool)readySignaledField.GetValue(null)!, "a failed cloak leaves readySignaled false");

            // Repeated explicit attach must keep failing while cloak is
            // incomplete; it must not turn into success or signal readiness.
            steps.Clear();
            Check(attach(0) == 0, "a repeated Attach stays failed while HideModule is uncloaked");
            Check(!readyEvent.WaitOne(0), "a repeated failed Attach still does not signal ready");

            // Positive control: the named event and the captured ready name
            // really are wired together, so the assertions above are not
            // vacuous because of a name/access mismatch.
            Native.SignalReady();
            Check(
                readyEvent.WaitOne(1000),
                "the ready-event fixture observes SignalReady ( positive control )"
            );
        }
        finally
        {
            Native.AttachLoaderStepFilter = previousFilter;
            Native.AttachLoaderStepOverride = previousOverride;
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
