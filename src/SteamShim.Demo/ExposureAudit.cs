using System.Globalization;

namespace SteamShim.Demo;

internal sealed record ExposureOutcome(bool Passed, string PassDetail, string FailDetail)
{
    internal string Detail => Passed ? PassDetail : FailDetail;
}

internal sealed record ExposureContext(
    SteamSession Session,
    RuntimeProtection? Runtime,
    IExposureProbe Probe
);

internal sealed record ExposureDefinition(
    string Category,
    string Name,
    Func<ExposureContext, ExposureOutcome> Run
);

internal sealed record ExposureAuditResult(ShimCheck[] Checks)
{
    public bool Passed => Checks.Length > 0 && Checks.All(check => check.Status == "passed");
    public int PassedCount => Checks.Count(check => check.Status == "passed");
    public int FailedCount => Checks.Count(check => check.Status == "failed");

    internal static ExposureAuditResult NotRun(string reason) =>
        new([new("audit", "audit.not-run", "failed", $"Exposure audit not run: {reason}.")]);
}

internal sealed record SignedModuleObservation(string Path, string Signature, string? Publisher);

internal sealed record ClientObservation(
    nint LoadedHandle,
    nint ModuleHandle,
    SignedModuleObservation? LoadedModule,
    SignedModuleObservation? ModuleHandleModule,
    string[] Exports,
    string? ExportError
);

internal sealed record ModuleOrigin(nint Address, string? ModulePath, string? Signature, string? Publisher);

internal sealed record InterfaceObservation(
    string Name,
    nint Interface,
    nint Vtable,
    ModuleOrigin? VtableOrigin,
    ModuleOrigin[] MethodOrigins,
    string? Error
);

internal sealed record RegistryObservation(
    string View,
    string ValueName,
    string? ApiPath,
    string? DirectPath,
    SignedModuleObservation? ApiModule,
    string? Error
);

internal sealed record ImageObservation(string Kind, nint Base, string? Path, string Summary);

internal sealed record HookObservation(string Status, string? Finding);

internal sealed record ThreadObservation(
    uint ThreadId,
    string? Description,
    nint StartAddress,
    string? StartModulePath
);

internal sealed record LocalArtifactsObservation(
    string[] Files,
    string[] Windows,
    string? LocalDataDirectory,
    string? WelcomeMarker,
    string? Error
);

internal sealed record NamedDetectionObservation(string[] Events, string? Error, IniMapExposure IniMap);

internal sealed record RegistryRawValue(string ValueName, string? ApiPath, string? DirectPath, string? Error);

internal interface IRegistryAccessor
{
    bool TryRead(
        string subKey,
        uint viewFlags,
        IReadOnlyList<string> valueNames,
        out IReadOnlyList<RegistryRawValue> values
    );
}

internal interface IExposureProbe
{
    IReadOnlyDictionary<string, string> ObserveEnvironment();
    ClientObservation ObserveClient();
    IReadOnlyList<InterfaceObservation> ObserveInterfaces(SteamSession session);
    IReadOnlyList<RegistryObservation> ObserveRegistry();
    IReadOnlyList<ImageObservation> ObserveImages();
    HookObservation ObserveHooks(RuntimeProtection? runtime);
    IReadOnlyList<ThreadObservation> ObserveThreads();
    LocalArtifactsObservation ObserveLocalArtifacts();
    IReadOnlyList<string> ObserveLoaderProcesses();
    NamedDetectionObservation ObserveNamedDetection();
}

/// <summary>
/// The exposure checks are part of the regular verification by default. The
/// shim still needs several of these artifacts to function, so --shim-test
/// requires all nine exposure checks alongside its other checks. Normal runs
/// additionally run the two detection checks and record all eleven under
/// integrity.checks. Functional live harnesses suppress the exposure audit
/// with the test-only environment switch below and exercise the functional
/// checks only.
/// </summary>
internal static class ExposureAudit
{
    internal const string Category = "exposure";
    internal const string InternalFailureDetail = "Check could not be evaluated (internal error).";
    internal const string FunctionalHarnessSwitch = "STEAMSHIM_TEST_NO_EXPOSURE_AUDIT";
    internal static bool SuppressedForFunctionalHarness =>
        Environment.GetEnvironmentVariable(FunctionalHarnessSwitch) is "1" or "true";
    internal const string SteamClientLibrary =
#if DEMO_X86
        "steamclient.dll";
#else
        "steamclient64.dll";
#endif

    private delegate ExposureOutcome Evaluation(ExposureContext context);

    private static readonly ExposureDefinition[] definitions =
    [
        Define("exposure.client-signature", ClientSignature),
        Define("exposure.client-exports", ClientExports),
        Define("exposure.client-handle", ClientHandle),
        Define("exposure.client-path-env", ClientPathEnvironment),
        Define("exposure.registry-redirect", RegistryRedirect),
        Define("exposure.hooks", InlineHooks),
        Define("exposure.local-artifacts", LocalArtifacts),
        Define("exposure.steam-app-id", SteamAppIdEnvironment),
        Define("exposure.loader", LoaderProcesses),
    ];

    internal static IReadOnlyList<ExposureDefinition> Definitions => definitions;

    private static readonly ExposureDefinition[] detectionDefinitions =
    [
        DefineDetection("detection.environment", EnvironmentAudit),
        DefineDetection("detection.ini-map", IniMapAudit),
    ];

    private static readonly ExposureDefinition[] auditDefinitions = [.. definitions, .. detectionDefinitions];

    internal static ExposureAuditResult RunAudit(
        SteamSession session,
        RuntimeProtection? runtime,
        IExposureProbe? probe = null
    )
    {
        var context = new ExposureContext(session, runtime, probe ?? new NativeExposureProbe());
        var checks = new List<ShimCheck>(auditDefinitions.Length);
        foreach (var definition in auditDefinitions)
        {
            var outcome = EvaluateSafely(definition, context);
            checks.Add(
                new(
                    definition.Category,
                    definition.Name,
                    outcome.Passed ? "passed" : "failed",
                    outcome.Detail
                )
            );
        }
        return new([.. checks]);
    }

    internal static ExposureOutcome EvaluateSafely(ExposureDefinition definition, ExposureContext context)
    {
        try
        {
            return definition.Run(context);
        }
        catch (Exception error)
        {
            TraceError(definition.Name, error);
            return new(false, "", InternalFailureDetail);
        }
    }

    private static void TraceError(string name, Exception error)
    {
        string? tracePath = Environment.GetEnvironmentVariable("SHIM_TEST_LOG");
        if (string.IsNullOrEmpty(tracePath))
            return;
        try
        {
            File.AppendAllText(tracePath, $"[{DateTime.Now:HH:mm:ss.fff}] audit:{name}: error {error}\n");
        }
        catch
        {
            // Diagnostics must never change the check result.
        }
    }

    private static ExposureDefinition Define(string name, Evaluation evaluation) =>
        new(Category, name, context => evaluation(context));

    private static ExposureDefinition DefineDetection(string name, Evaluation evaluation) =>
        new("detection", name, context => evaluation(context));

    private static ExposureOutcome Pass(string detail) => new(true, detail, detail);

    private static ExposureOutcome Fail(string detail) => new(false, detail, detail);

    private static string Compact(IEnumerable<string> values, int maximum = 4)
    {
        var items = values.ToArray();
        string text = string.Join("; ", items.Take(maximum));
        return items.Length > maximum ? $"{text}; +{items.Length - maximum}" : text;
    }

    // The client that provides CreateInterface must be a Valve-signed
    // steamclient module. The SteamShim module is unsigned and has no Valve
    // publisher; the client path is also checked explicitly.
    private static ExposureOutcome ClientSignature(ExposureContext context)
    {
        var client = context.Probe.ObserveClient();
        var modules = new List<SignedModuleObservation>();
        if (client.LoadedModule is { } loaded)
            modules.Add(loaded);
        if (
            client.ModuleHandleModule is { } visible
            && !modules.Any(module => module.Path.Equals(visible.Path, StringComparison.OrdinalIgnoreCase))
        )
            modules.Add(visible);
        if (modules.Count == 0)
            return Fail("No steamclient module could be resolved through LoadLibraryW/GetModuleHandleW.");

        string detail = string.Join(
            ", ",
            modules.Select(module =>
                $"{module.Path} signature={module.Signature} publisher={module.Publisher ?? "<none>"}"
            )
        );
        if (modules.Any(module => !IsValveSigned(module)))
            return Fail($"Client module is not a Valve-signed steamclient: {detail}.");
        return Pass($"Client module is a Valve-signed steamclient: {detail}.");
    }

    // The client handle must not expose the shim's export contract.
    private static ExposureOutcome ClientExports(ExposureContext context)
    {
        var client = context.Probe.ObserveClient();
        if (!string.IsNullOrEmpty(client.ExportError))
            return Fail($"Client export table is not readable: {client.ExportError}.");
        var suspicious = client
            .Exports.Where(IsShimExportName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (suspicious.Length > 0)
            return Fail(
                $"Client handle exposes {suspicious.Length} SteamShim marker export(s) of {client.Exports.Length}: {Compact(suspicious)}."
            );
        return Pass($"Client handle exposes {client.Exports.Length} export(s) without SteamShim markers.");
    }

    // A real client behaves consistently under LoadLibrary and
    // GetModuleHandle. The redirect returns the shim handle while its PEB name
    // is wiped, so the two lookups disagree.
    private static ExposureOutcome ClientHandle(ExposureContext context)
    {
        var client = context.Probe.ObserveClient();
        if (client.LoadedHandle == 0 && client.ModuleHandle == 0)
            return Pass("steamclient is not loaded and LoadLibrary returned no handle.");
        if (client.LoadedHandle == client.ModuleHandle)
            return Pass(
                $"LoadLibraryW('{SteamClientLibrary}') and GetModuleHandleW return the same handle 0x{client.LoadedHandle:X}."
            );
        string path = client.LoadedModule?.Path ?? client.ModuleHandleModule?.Path ?? "<unresolved>";
        return Fail(
            $"LoadLibraryW('{SteamClientLibrary}')=0x{client.LoadedHandle:X} but GetModuleHandleW=0x{client.ModuleHandle:X} (module={path})."
        );
    }

    // The overlay/client coordination variable and other product-named
    // environment variables remain in the game process.
    private static ExposureOutcome ClientPathEnvironment(ExposureContext context)
    {
        var variables = context
            .Probe.ObserveEnvironment()
            .Where(pair => IsProductEnvironmentName(pair.Key) && !string.IsNullOrEmpty(pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")
            .ToArray();
        if (variables.Length > 0)
            return Fail($"Product environment variable(s) are visible: {Compact(variables, 4)}.");
        return Pass("No STEAMSHIM_*/SHIM_* environment variables are visible.");
    }

    // The Win32 registry view is redirected to the shim file while a
    // direct NtQueryValueKey on the same key returns the real client value.
    private static ExposureOutcome RegistryRedirect(ExposureContext context) =>
        EvaluateRegistry(context.Probe.ObserveRegistry());

    internal static ExposureOutcome EvaluateRegistry(IReadOnlyList<RegistryObservation> observations)
    {
        if (observations.Count == 0)
            return Pass("No readable Steam client registry values were found.");

        var problems = new List<string>();
        foreach (var item in observations)
        {
            if (item.Error is not null)
            {
                problems.Add($"{item.View}/{item.ValueName}: {item.Error}");
                continue;
            }
            if (IsShimModulePath(item.DirectPath))
                problems.Add(
                    $"{item.View}/{item.ValueName}: direct value points to SteamShim path '{item.DirectPath}'"
                );
            if (string.IsNullOrEmpty(item.ApiPath))
                continue;
            if (IsShimModulePath(item.ApiPath))
                problems.Add(
                    $"{item.View}/{item.ValueName}: Win32 API returned SteamShim path '{item.ApiPath}'"
                );
            else if (item.ApiModule is not { } module || !IsValveSigned(module))
                problems.Add(
                    $"{item.View}/{item.ValueName}: Win32 API path '{item.ApiPath}' is not a Valve-signed steamclient"
                );
            if (
                !string.IsNullOrEmpty(item.DirectPath)
                && !string.Equals(item.ApiPath, item.DirectPath, StringComparison.OrdinalIgnoreCase)
            )
                problems.Add(
                    $"{item.View}/{item.ValueName}: API '{item.ApiPath}' != direct NtQueryValueKey '{item.DirectPath}'"
                );
        }

        if (problems.Count > 0)
            return Fail($"Steam client registry redirect detected: {Compact(problems)}.");
        return Pass("Win32 and direct NtQueryValueKey registry reads agree on Valve-signed client paths.");
    }

    // The existing optional redirect-hook audit.
    private static ExposureOutcome InlineHooks(ExposureContext context)
    {
        var hook = context.Probe.ObserveHooks(context.Runtime);
        if (hook.Status == "clear")
            return Pass("No inline hooks were found on the audited LoadLibrary/registry exports.");
        return Fail(
            $"Inline hooks detected on LoadLibrary/registry exports ({hook.Status}): {hook.Finding ?? "check"}."
        );
    }

    // Files, welcome marker, local data directory and window title are
    // independent of the module-list stealth.
    private static ExposureOutcome LocalArtifacts(ExposureContext context)
    {
        var artifacts = context.Probe.ObserveLocalArtifacts();
        if (artifacts.Error is not null)
            return Fail($"Local artifact enumeration failed: {artifacts.Error}.");

        var problems = new List<string>();
        foreach (
            string file in artifacts
                .Files.Where(name => IsShimArtifactName(Path.GetFileName(name)))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
        )
            problems.Add($"file:{file}");
        foreach (
            string title in artifacts
                .Windows.Where(IsShimWindowTitle)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(title => title, StringComparer.OrdinalIgnoreCase)
        )
            problems.Add($"window:{title}");
        if (!string.IsNullOrEmpty(artifacts.LocalDataDirectory))
            problems.Add($"localData:{artifacts.LocalDataDirectory}");
        if (!string.IsNullOrEmpty(artifacts.WelcomeMarker))
            problems.Add($"welcomeMarker:{artifacts.WelcomeMarker}");

        if (problems.Count > 0)
            return Fail($"Local SteamShim artifact(s) are visible: {Compact(problems)}.");
        return Pass("No SteamShim files, window, or local data artifacts are visible.");
    }

    // The shim rewrites SteamAppId to FakeAppId and SteamGameId to
    // RealAppId. Any value that differs from the compiled AppId is a signal.
    private static ExposureOutcome SteamAppIdEnvironment(ExposureContext context)
    {
        var environment = context.Probe.ObserveEnvironment();
        string[] names = ["SteamAppId", "SteamGameId", "SteamOverlayGameId"];
        var values = new List<string>();
        var problems = new List<string>();
        foreach (string name in names)
        {
            if (!environment.TryGetValue(name, out string? value) || string.IsNullOrEmpty(value))
                continue;
            values.Add($"{name}={value}");
            if (
                !ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed)
                || parsed != Product.AppId
            )
                problems.Add($"{name}={value} (expected {Product.AppId})");
        }
        if (problems.Count > 0)
            return Fail(
                $"Steam App ID environment does not match the game (FakeAppId-like rewrite): {Compact(problems)}."
            );
        return values.Count == 0
            ? Pass("No SteamAppId/SteamGameId/SteamOverlayGameId environment values are set.")
            : Pass($"Steam App ID environment matches AppId {Product.AppId}: {Compact(values)}.");
    }

    // The existing optional loader-process audit.
    private static ExposureOutcome LoaderProcesses(ExposureContext context)
    {
        var processes = context.Probe.ObserveLoaderProcesses();
        if (processes.Count > 0)
            return Fail($"SteamShim loader process(es) are visible: [{string.Join(", ", processes)}].");
        return Pass("No SteamShim loader process is visible.");
    }

    // The regular --shim-test detection checks. The normal-run audit runs them
    // without needing the shim's config table, so every handshake marker and
    // every discoverable configuration mapping is a finding instead of a
    // successful transport self-test.
    private static ExposureOutcome EnvironmentAudit(ExposureContext context)
    {
        var environment = context.Probe.ObserveEnvironment();
        var markers = new List<string>();
        if (EnvironmentValue(environment, "STEAMSHIM_READY_EVENT") is not null)
            markers.Add("STEAMSHIM_READY_EVENT");
        if (EnvironmentValue(environment, "STEAMSHIM_EARLY_CLOAK") is not null)
            markers.Add("STEAMSHIM_EARLY_CLOAK");
        if (EnvironmentValue(environment, "STEAMSHIM_INI_MAP") is not null)
            markers.Add("STEAMSHIM_INI_MAP");

        var named = context.Probe.ObserveNamedDetection();
        string namedEvents = named.Events.Length == 0 ? "none" : string.Join(", ", named.Events);
        string environmentMarkers = markers.Count == 0 ? "none" : string.Join(", ", markers);
        string detail = $"environmentMarkers=[{environmentMarkers}], namedEvents=[{namedEvents}]";
        if (!string.IsNullOrEmpty(named.Error))
            detail += $", probeError={named.Error}";
        if (markers.Count == 0 && named.Events.Length == 0 && string.IsNullOrEmpty(named.Error))
            return Pass($"No loader handshake markers or SteamShim-named events are visible: {detail}.");
        return Fail($"Loader handshake markers or SteamShim-named events are visible: {detail}.");
    }

    private static ExposureOutcome IniMapAudit(ExposureContext context)
    {
        IniMapExposure exposure = context.Probe.ObserveNamedDetection().IniMap;
        string sections = exposure.Sections.Length == 0 ? "none" : string.Join(", ", exposure.Sections);
        string detail =
            $"environmentConfigured={exposure.Configured}, sectionVisible={exposure.SectionVisible}, "
            + $"openable={exposure.Openable}, sections=[{sections}]";
        if (!string.IsNullOrEmpty(exposure.Error))
            detail += $", probeError={exposure.Error}";
        if (
            !exposure.Configured
            && !exposure.SectionVisible
            && !exposure.Openable
            && exposure.Sections.Length == 0
            && string.IsNullOrEmpty(exposure.Error)
        )
            return Pass($"No named configuration mapping is discoverable: {detail}.");
        return Fail($"A named configuration mapping is discoverable: {detail}.");
    }

    private static string? EnvironmentValue(IReadOnlyDictionary<string, string> environment, string name) =>
        environment.TryGetValue(name, out string? value) && !string.IsNullOrEmpty(value) ? value : null;

    internal static bool IsValveSigned(SignedModuleObservation module) =>
        !IsShimModulePath(module.Path) && module.Signature == "valid" && IsValvePublisher(module.Publisher);

    internal static bool IsValveSigned(string? path, string? signature, string? publisher) =>
        !IsShimModulePath(path) && signature == "valid" && IsValvePublisher(publisher);

    internal static bool IsValvePublisher(string? publisher) =>
        publisher is not null
        && (
            publisher.Trim().Equals("Valve", StringComparison.OrdinalIgnoreCase)
            || publisher.Trim().StartsWith("Valve ", StringComparison.OrdinalIgnoreCase)
        );

    internal static bool IsShimModulePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string name;
        try
        {
            name = Path.GetFileName(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            name = path;
        }
        if (name.Length == 0)
            name = path;
        return (
                name.StartsWith("SteamShim.", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("SteamShim.Demo", StringComparison.OrdinalIgnoreCase)
            ) || name.Equals("SteamShim", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsShimExportName(string name) =>
        name.StartsWith("SteamShim", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("SHIM_", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DotNetRuntimeContractDescriptor", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProductEnvironmentName(string name) =>
        name.StartsWith("STEAMSHIM_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("SHIM_", StringComparison.OrdinalIgnoreCase);

    internal static bool IsShimArtifactName(string name) =>
        name.Equals("SteamShim.dll", StringComparison.OrdinalIgnoreCase)
        || name.Equals("SteamShim.Overlay.dll", StringComparison.OrdinalIgnoreCase)
        || name.Equals("SteamShim.ini", StringComparison.OrdinalIgnoreCase)
        || name.Equals("SteamShim.Loader.exe", StringComparison.OrdinalIgnoreCase)
        || name.Equals("SteamShim.Loader.x86.exe", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("shim-debug", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("steamshim-compat-", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".steamshim-bak", StringComparison.OrdinalIgnoreCase);

    internal static bool IsShimWindowTitle(string title)
    {
        string value = title.Trim();
        return value.Equals("SteamShim", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("SteamShim ", StringComparison.OrdinalIgnoreCase);
    }
}
