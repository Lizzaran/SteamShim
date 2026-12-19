using System.Reflection;
using System.Runtime.InteropServices;
using SteamShim;

unsafe partial class Program
{
    private const uint TestModuleFromAddress = 0x4;
    private const uint TestModuleUnchangedRefCount = 0x2;

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint LoadLibraryWTest(string path);

    [DllImport("kernel32.dll", EntryPoint = "FreeLibrary", SetLastError = true)]
    static extern bool FreeLibraryTest(nint module);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW", SetLastError = true)]
    static extern bool GetModuleHandleExWTest(uint flags, nint address, out nint module);

    static bool TestModuleLoaded(nint module)
    {
        return GetModuleHandleExWTest(
                TestModuleFromAddress | TestModuleUnchangedRefCount,
                module,
                out var current
            )
            && current == module;
    }

    static void TestModuleLifetimeAndRedirectBalance()
    {
        TestPermanentPinRunsAtAttach();
        TestPinFailureSkipsPebHide();
        TestEarlyCloakPinFailureSkipsPebHide();
        TestRedirectAddsLoaderReference(hideModule: false);
        TestRedirectAddsLoaderReference(hideModule: true);
    }

    static void TestPermanentPinRunsAtAttach()
    {
        var directory = CreateAbiFixtureDirectory();
        var attachedField = NativePrivateField("attached");
        var handleField = NativePrivateField("moduleHandle");
        var pathField = NativePrivateField("moduleFilePath");
        var pinStateField = NativePrivateField("modulePinState");
        var readyNameField = NativePrivateField("capturedReadyEventName");
        var previousRuntime = Native.Runtime;
        var previousAttached = (bool)attachedField.GetValue(null)!;
        var previousHandle = (nint)handleField.GetValue(null)!;
        var previousPath = (string)pathField.GetValue(null)!;
        var previousPinState = (int)pinStateField.GetValue(null)!;
        var previousReadyName = (string?)readyNameField.GetValue(null);
        var previousFilter = Native.AttachLoaderStepFilter;
        var previousOverride = Native.AttachLoaderStepOverride;
        var previousPinOperation = Native.PinModuleOperation;
        try
        {
            var baseIni = Path.Combine(directory, "SteamShim.ini");
            var visibleIni = Path.Combine(directory, "visible.ini");
            File.WriteAllText(visibleIni, File.ReadAllText(baseIni));
            var hiddenIni = Path.Combine(directory, "hidden.ini");
            File.WriteAllText(hiddenIni, File.ReadAllText(baseIni) + "\n[Misc]\nHideModule=true\n");
            var visible = FixConfiguration.Load(visibleIni);
            var hidden = FixConfiguration.Load(hiddenIni);
            Check(
                !visible.HideModule && hidden.HideModule,
                "the permanent-pin fixtures cover HideModule=false and HideModule=true"
            );

            var attach = (delegate* unmanaged[Cdecl]<nint, byte>)&Native.Attach;
            Native.AttachLoaderStepOverride = null;
            Native.AttachLoaderStepFilter = step => step == "pin";
            handleField.SetValue(null, (nint)1);
            pathField.SetValue(null, Path.Combine(directory, "SteamShim.dll"));
            readyNameField.SetValue(null, null);
            var pinCalls = 0;
            Native.PinModuleOperation = () =>
            {
                pinCalls++;
                return true;
            };

            foreach (var config in new[] { visible, hidden })
            {
                var dataDirectory = Path.Combine(
                    directory,
                    config.HideModule ? "hidden-data" : "visible-data"
                );
                Directory.CreateDirectory(dataDirectory);
                Native.Runtime = new FixRuntime(config, dataDirectory);
                attachedField.SetValue(null, false);
                pinStateField.SetValue(null, 0);
                pinCalls = 0;
                Check(attach(0) == 1, $"a pin-only attach succeeds (HideModule={config.HideModule})");
                Check(
                    (bool)attachedField.GetValue(null)!,
                    $"the attach commits (HideModule={config.HideModule})"
                );
                Check(
                    pinCalls == 1,
                    $"the attach runs the permanent pin step (HideModule={config.HideModule})"
                );
                Check(
                    Native.ModulePinHeld,
                    $"the permanent pin is held independent of HideModule (HideModule={config.HideModule})"
                );
            }
        }
        finally
        {
            Native.PinModuleOperation = previousPinOperation;
            Native.AttachLoaderStepFilter = previousFilter;
            Native.AttachLoaderStepOverride = previousOverride;
            readyNameField.SetValue(null, previousReadyName);
            pinStateField.SetValue(null, previousPinState);
            pathField.SetValue(null, previousPath);
            handleField.SetValue(null, previousHandle);
            attachedField.SetValue(null, previousAttached);
            Native.Runtime = previousRuntime;
            DeleteAbiFixtureDirectory(directory);
        }
    }

    static void TestPinFailureSkipsPebHide()
    {
        var directory = CreateAbiFixtureDirectory();
        var ini = Path.Combine(directory, "hidden.ini");
        File.WriteAllText(
            ini,
            File.ReadAllText(Path.Combine(directory, "SteamShim.ini")) + "\n[Misc]\nHideModule=true\n"
        );
        var config = FixConfiguration.Load(ini);
        var runtime = new FixRuntime(config, Path.Combine(directory, "data"));

        var attachedField = NativePrivateField("attached");
        var handleField = NativePrivateField("moduleHandle");
        var pathField = NativePrivateField("moduleFilePath");
        var pinStateField = NativePrivateField("modulePinState");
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
        var previousPinState = (int)pinStateField.GetValue(null)!;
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
        var previousPinOperation = Native.PinModuleOperation;
        try
        {
            Check(config.HideModule, "the pin-failure fixture enables HideModule");
            Native.Runtime = runtime;
            Native.AttachLoaderStepOverride = null;
            Native.AttachLoaderStepFilter = step => step == "pin" || step == "cloak";
            handleField.SetValue(null, (nint)1);
            pathField.SetValue(null, Path.Combine(directory, "SteamShim.dll"));
            attachedField.SetValue(null, false);
            pinStateField.SetValue(null, 0);
            cloakStateField.SetValue(null, 0);
            attemptedField.SetValue(null, 0);
            failedField.SetValue(null, 0);
            summaryField.SetValue(null, "");
            lastErrorField.SetValue(null, null);
            readyNameField.SetValue(null, null);
            readyHandleField.SetValue(null, (nint)0);
            readySignaledField.SetValue(null, false);

            var pinCalls = 0;
            Native.PinModuleOperation = () =>
            {
                pinCalls++;
                return false;
            };
            var calls = new List<string>();
            Native.CloakAspectOverride = name =>
            {
                calls.Add(name);
                if (name == "pin")
                {
                    // Run the real pin routine ( and its production failure
                    // branch ) under the cloak aspect; the PEB-hide override
                    // only records whether the gated aspect was attempted.
                    Native.PinModule();
                }
            };

            var attach = (delegate* unmanaged[Cdecl]<nint, byte>)&Native.Attach;
            Check(attach(0) == 1, "attach succeeds even when the permanent pin fails");
            Check(
                (bool)attachedField.GetValue(null)!,
                "the attach stays committed when the permanent pin fails"
            );
            Check(pinCalls == 2, "the production pin is attempted at attach and again by the cloak aspect");
            Check(
                calls.SequenceEqual(["pin"]),
                "the PEB-hide aspect is not attempted when the production pin fails"
            );
            Check(
                (int)attemptedField.GetValue(null)! == Native.CloakAspectPin,
                "only the pin aspect is marked attempted after the production pin failure"
            );
            Check(
                (int)failedField.GetValue(null)! == Native.CloakAspectPin,
                "only the pin aspect is recorded failed after the production pin failure"
            );
            Check(!Native.ModulePinHeld, "the permanent pin is not held after the failure");
            Check(
                Native.CloakFailureSummary.Contains("'pin'", StringComparison.Ordinal)
                    && !Native.CloakFailureSummary.Contains("'peb-hide'", StringComparison.Ordinal),
                "the failure summary records the pin failure and no PEB-hide failure"
            );
            Check(
                Native.ReadLastError().Contains("'pin'", StringComparison.Ordinal),
                "the pin failure is observable through SteamShim_LastError"
            );
        }
        finally
        {
            Native.PinModuleOperation = previousPinOperation;
            Native.CloakAspectOverride = previousCloakOverride;
            Native.AttachLoaderStepFilter = previousFilter;
            Native.AttachLoaderStepOverride = previousOverride;
            summaryField.SetValue(null, previousSummary);
            failedField.SetValue(null, previousFailed);
            attemptedField.SetValue(null, previousAttempted);
            lastErrorField.SetValue(null, previousLastError);
            readyNameField.SetValue(null, previousReadyName);
            readyHandleField.SetValue(null, previousReadyHandle);
            readySignaledField.SetValue(null, previousReadySignaled);
            cloakStateField.SetValue(null, previousCloakState);
            pinStateField.SetValue(null, previousPinState);
            pathField.SetValue(null, previousPath);
            handleField.SetValue(null, previousHandle);
            attachedField.SetValue(null, previousAttached);
            Native.Runtime = previousRuntime;
            DeleteAbiFixtureDirectory(directory);
        }
    }

    static void TestEarlyCloakPinFailureSkipsPebHide()
    {
        var directory = CreateAbiFixtureDirectory();
        var ini = Path.Combine(directory, "hidden.ini");
        File.WriteAllText(
            ini,
            File.ReadAllText(Path.Combine(directory, "SteamShim.ini")) + "\n[Misc]\nHideModule=true\n"
        );
        var config = FixConfiguration.Load(ini);

        var pinStateField = NativePrivateField("modulePinState");
        var handleField = NativePrivateField("moduleHandle");
        var pathField = NativePrivateField("moduleFilePath");
        var cloakStateField = NativePrivateField("cloakState");
        var attemptedField = NativePrivateField("cloakAttemptedAspects");
        var failedField = NativePrivateField("cloakFailedAspects");
        var summaryField = NativePrivateField("cloakFailureSummary");
        var lastErrorField = NativePrivateField("lastErrorMessage");
        var previousRuntime = Native.Runtime;
        var previousHandle = (nint)handleField.GetValue(null)!;
        var previousPath = (string)pathField.GetValue(null)!;
        var previousPinState = (int)pinStateField.GetValue(null)!;
        var previousCloakState = (int)cloakStateField.GetValue(null)!;
        var previousAttempted = (int)attemptedField.GetValue(null)!;
        var previousFailed = (int)failedField.GetValue(null)!;
        var previousSummary = (string)summaryField.GetValue(null)!;
        var previousLastError = (string?)lastErrorField.GetValue(null);
        var previousCloakOverride = Native.CloakAspectOverride;
        var previousPinOperation = Native.PinModuleOperation;
        try
        {
            Native.Runtime = new FixRuntime(config, Path.Combine(directory, "data"));
            handleField.SetValue(null, (nint)1);
            pathField.SetValue(null, Path.Combine(directory, "SteamShim.dll"));
            pinStateField.SetValue(null, 0);
            cloakStateField.SetValue(null, 0);
            attemptedField.SetValue(null, 0);
            failedField.SetValue(null, 0);
            summaryField.SetValue(null, "");
            lastErrorField.SetValue(null, null);

            var pinCalls = 0;
            Native.PinModuleOperation = () =>
            {
                pinCalls++;
                return false;
            };
            var calls = new List<string>();
            Native.CloakAspectOverride = name =>
            {
                calls.Add(name);
                if (name == "pin")
                {
                    Native.PinModule();
                }
            };

            Native.EarlyCloakFromLoader();
            Check(pinCalls == 1, "the early cloak runs the production pin routine");
            Check(
                calls.SequenceEqual(["pin"]),
                "the early cloak skips PEB-hide when the production pin fails"
            );
            Check(
                (int)cloakStateField.GetValue(null)! == 2,
                "the early cloak completes after the pin failure"
            );
            Check(
                (int)attemptedField.GetValue(null)! == Native.CloakAspectPin,
                "the early cloak marks only the pin aspect attempted"
            );
            Check(
                (int)failedField.GetValue(null)! == Native.CloakAspectPin,
                "the early cloak records only the pin aspect failed"
            );
            Check(!Native.ModulePinHeld, "the early cloak leaves the permanent pin unheld");
            Check(
                Native.CloakFailureSummary.Contains("'pin'", StringComparison.Ordinal),
                "the early cloak keeps the pin failure in the summary"
            );
        }
        finally
        {
            Native.PinModuleOperation = previousPinOperation;
            Native.CloakAspectOverride = previousCloakOverride;
            summaryField.SetValue(null, previousSummary);
            failedField.SetValue(null, previousFailed);
            attemptedField.SetValue(null, previousAttempted);
            lastErrorField.SetValue(null, previousLastError);
            cloakStateField.SetValue(null, previousCloakState);
            pinStateField.SetValue(null, previousPinState);
            pathField.SetValue(null, previousPath);
            handleField.SetValue(null, previousHandle);
            Native.Runtime = previousRuntime;
            DeleteAbiFixtureDirectory(directory);
        }
    }

    static void TestRedirectAddsLoaderReference(bool hideModule)
    {
        var directory = CreateAbiFixtureDirectory();
        var ini = Path.Combine(directory, "SteamShim.ini");
        if (hideModule)
        {
            File.AppendAllText(ini, "\n[Misc]\nHideModule=true\n");
        }

        var config = FixConfiguration.Load(ini);
        var runtime = new FixRuntime(config, Path.Combine(directory, "data"));
        var moduleDirectory = Path.Combine(directory, "modules");
        Directory.CreateDirectory(moduleDirectory);
        var modulePath = Path.Combine(moduleDirectory, "reference-" + Guid.NewGuid().ToString("N") + ".dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), modulePath);

        var handleField = NativePrivateField("moduleHandle");
        var pathField = NativePrivateField("moduleFilePath");
        var wideField = NativePrivateField("moduleFilePathWide");
        var pinStateField = NativePrivateField("modulePinState");
        var previousRuntime = Native.Runtime;
        var previousHandle = (nint)handleField.GetValue(null)!;
        var previousPath = (string)pathField.GetValue(null)!;
        var previousWide = (nint)wideField.GetValue(null)!;
        var previousPinState = (int)pinStateField.GetValue(null)!;
        var redirect = typeof(Native).GetMethod(
            "RedirectToSelf",
            BindingFlags.Static | BindingFlags.NonPublic
        ) ?? throw new MissingMethodException(nameof(Native), "RedirectToSelf");
        nint fixture = 0;
        try
        {
            fixture = LoadLibraryWTest(modulePath);
            Check(fixture != 0, "the redirect reference fixture module loads");
            handleField.SetValue(null, fixture);
            pathField.SetValue(null, modulePath);
            wideField.SetValue(null, (nint)0);
            pinStateField.SetValue(null, 0);
            Native.Runtime = runtime;
            Check(
                config.HideModule == hideModule,
                $"the redirect fixture configures HideModule={hideModule}"
            );
            Check(
                !Native.ModulePinHeld,
                $"the redirect balance is measured without a permanent pin (HideModule={hideModule})"
            );

            if (hideModule)
            {
                Native.HideModuleEntry(fixture);
                Check(
                    TestModuleLoaded(fixture),
                    "the redirect fixture stays mapped after its PEB entry is removed"
                );
            }

            var first = (nint)redirect.Invoke(null, null)!;
            var second = (nint)redirect.Invoke(null, null)!;
            Check(
                first == fixture && second == fixture,
                $"the redirect returns the already loaded module handle (HideModule={hideModule})"
            );
            Check(
                TestModuleLoaded(fixture),
                $"the fixture is still mapped before the redirected handles are freed (HideModule={hideModule})"
            );
            Check(
                FreeLibraryTest(first) && FreeLibraryTest(second),
                $"both redirected handles can be freed (HideModule={hideModule})"
            );
            Check(
                TestModuleLoaded(fixture),
                $"two redirected returns balance two FreeLibrary calls (HideModule={hideModule})"
            );

            if (!hideModule)
            {
                var initialModule = fixture;
                Check(
                    FreeLibraryTest(fixture),
                    "the fixture's initial reference can be released without a permanent pin"
                );
                fixture = 0;
                Check(
                    !TestModuleLoaded(initialModule),
                    "the fixture unloads after the initial reference is released"
                );
            }
        }
        finally
        {
            if (fixture != 0 && !hideModule)
            {
                FreeLibraryTest(fixture);
            }

            wideField.SetValue(null, previousWide);
            pathField.SetValue(null, previousPath);
            handleField.SetValue(null, previousHandle);
            pinStateField.SetValue(null, previousPinState);
            Native.Runtime = previousRuntime;
            DeleteAbiFixtureDirectory(directory);
        }
    }
}
