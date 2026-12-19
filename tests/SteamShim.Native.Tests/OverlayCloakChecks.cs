using System.Reflection;
using System.Runtime.InteropServices;
using SteamShim;

unsafe partial class Program
{
    static void TestOverlayCloakBeforeExportResolution()
    {
        var directory = CreateAbiFixtureDirectory();
        var ini = Path.Combine(directory, "hidden.ini");
        File.WriteAllText(
            ini,
            File.ReadAllText(Path.Combine(directory, "SteamShim.ini")) + "\n[Misc]\nHideModule=true\n"
        );
        var config = FixConfiguration.Load(ini);
        var runtime = new FixRuntime(config, Path.Combine(directory, "data"));

        var overlayDirectory = Path.Combine(directory, "overlay");
        Directory.CreateDirectory(overlayDirectory);
        File.WriteAllText(Path.Combine(overlayDirectory, "SteamShim.Overlay.dll"), "placeholder");
        var modulePath = Path.Combine(overlayDirectory, "SteamShim.dll");

        var pathField = NativePrivateField("moduleFilePath");
        var cloakStateField = NativePrivateField("cloakState");
        var attemptedField = NativePrivateField("cloakAttemptedAspects");
        var failedField = NativePrivateField("cloakFailedAspects");
        var summaryField = NativePrivateField("cloakFailureSummary");
        var lastErrorField = NativePrivateField("lastErrorMessage");
        var preparedField = NativePrivateField("overlayPrepared");
        var previousRuntime = Native.Runtime;
        var previousPath = (string)pathField.GetValue(null)!;
        var previousCloakState = (int)cloakStateField.GetValue(null)!;
        var previousAttempted = (int)attemptedField.GetValue(null)!;
        var previousFailed = (int)failedField.GetValue(null)!;
        var previousSummary = (string)summaryField.GetValue(null)!;
        var previousLastError = (string?)lastErrorField.GetValue(null);
        var previousPrepared = (ManualResetEventSlim)preparedField.GetValue(null)!;
        var previousPreparedSet = previousPrepared.IsSet;
        var previousCloakOverride = Native.CloakAspectOverride;
        var previousLoadOverride = Native.OverlayLibraryLoadOverride;
        var previousResolverOverride = Native.OverlayExportResolverOverride;
        var overlayModule = NativeLibrary.Load("version.dll");
        try
        {
            Check(config.HideModule, "the overlay quarantine fixture enables HideModule");
            Native.Runtime = runtime;
            pathField.SetValue(null, modulePath);
            cloakStateField.SetValue(null, 0);
            attemptedField.SetValue(null, 0);
            failedField.SetValue(null, 0);
            summaryField.SetValue(null, "");
            lastErrorField.SetValue(null, null);
            previousPrepared.Reset();

            var calls = new List<string>();
            Native.OverlayLibraryLoadOverride = path =>
            {
                calls.Add("load");
                return overlayModule;
            };
            Native.CloakAspectOverride = name => calls.Add(name);
            Native.OverlayExportResolverOverride = (module, ordinal) =>
            {
                calls.Add($"resolve-{ordinal}");
                return 0;
            };

            var worker = typeof(Native).GetMethod(
                "OverlayWorker",
                BindingFlags.Static | BindingFlags.NonPublic
            ) ?? throw new MissingMethodException(nameof(Native), "OverlayWorker");
            worker.Invoke(null, null);

            Check(
                calls.SequenceEqual(["load", "overlay-peb-hide", "resolve-7"]),
                "the overlay cloak runs immediately after load and before export resolution"
            );
            Check(
                (int)attemptedField.GetValue(null)! == Native.CloakAspectOverlayPebHide,
                "the overlay cloak aspect is attempted on the missing-ordinal path"
            );
            Check(
                ((int)failedField.GetValue(null)! & Native.CloakAspectOverlayPebHide) == 0,
                "the successful overlay cloak is not recorded as failed"
            );
            Check(
                (string)summaryField.GetValue(null)! == "",
                "the missing ordinal does not masquerade as a failed cloak aspect"
            );
            Check(
                previousPrepared.IsSet,
                "the overlay prepared barrier is released after the missing-ordinal error"
            );
        }
        finally
        {
            Native.OverlayExportResolverOverride = previousResolverOverride;
            Native.OverlayLibraryLoadOverride = previousLoadOverride;
            Native.CloakAspectOverride = previousCloakOverride;
            if (previousPreparedSet)
            {
                previousPrepared.Set();
            }
            else
            {
                previousPrepared.Reset();
            }

            lastErrorField.SetValue(null, previousLastError);
            summaryField.SetValue(null, previousSummary);
            failedField.SetValue(null, previousFailed);
            attemptedField.SetValue(null, previousAttempted);
            cloakStateField.SetValue(null, previousCloakState);
            pathField.SetValue(null, previousPath);
            Native.Runtime = previousRuntime;
            NativeLibrary.Free(overlayModule);
            DeleteAbiFixtureDirectory(directory);
        }
    }
}
