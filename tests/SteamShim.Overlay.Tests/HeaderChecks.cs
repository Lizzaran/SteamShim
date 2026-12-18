using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SteamShim.Overlay;

internal static partial class Program
{
    private const BindingFlags ExportedMethods =
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly (
        string Method,
        string OrdinalMacro,
        int Ordinal,
        string Parameters
    )[] OverlayContract =
    [
        ("CheckInstallation", "CHECK_INSTALLATION", 1, "void"),
        ("GetLastError", "GET_LAST_ERROR", 2, "char *buffer, int32_t capacity"),
        ("Initialize", "INITIALIZE", 3, "void"),
        ("IsEnabled", "IS_ENABLED", 4, "void"),
        ("SetAuthenticatedClient", "SET_AUTHENTICATED_CLIENT", 5, "const char *path, int32_t length"),
        ("Shutdown", "SHUTDOWN", 6, "void"),
        ("StartRenderer", "START_RENDERER", 7, "void"),
    ];

    private static void CheckHeader()
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("SteamShim.Overlay.h")
            ?? throw new InvalidOperationException("The C header is missing from the test assembly.");
        using var reader = new StreamReader(stream);
        var header = reader.ReadToEnd();
        CheckResultCodes(header);
        CheckExportContract(header);
        Expect(
            header.Contains("OVERLAY_RUNTIME_CALL __cdecl", StringComparison.Ordinal),
            true,
            "every export states the cdecl calling convention explicitly"
        );
        Expect(
            !header.Contains("SteamShimOverlay_", StringComparison.Ordinal)
                && !header.Contains("STEAMSHIM_OVERLAY_", StringComparison.Ordinal),
            true,
            "header uses neutral OverlayRuntime_* names without SteamShim markers"
        );
        Expect(
            Regex.Matches(header, @"int32_t\s+OVERLAY_RUNTIME_CALL\s+OverlayRuntime_\w+\s*\(").Count,
            0,
            "header exposes ordinal function-pointer types instead of name-linked prototypes"
        );
        Expect(
            !header.Contains("schedules the renderer automatically", StringComparison.OrdinalIgnoreCase),
            true,
            "header does not claim the renderer starts automatically"
        );
        Expect(
            header.Contains("loading the DLL does not start anything", StringComparison.Ordinal),
            true,
            "header describes the host-driven load contract"
        );
        // the old text claimed neither explicit call can create a
        // session, but Initialize may open an overlay-owned session when the
        // game has no active pipe yet ( and tests exercise exactly that ).
        Expect(
            !header.Contains("Neither call creates a competing session", StringComparison.Ordinal),
            true,
            "header does not contain the incorrect no-session claim"
        );
        Expect(
            header.Contains("overlay-owned session through SteamAPI_InitFlat", StringComparison.Ordinal),
            true,
            "header documents the initialize-owned fallback"
        );
        Expect(
            header.Contains("Call Initialize only after the game owns a session", StringComparison.Ordinal),
            true,
            "header states the host condition for avoiding a competing session"
        );
        Expect(
            header.Contains("StartRenderer", StringComparison.Ordinal)
                && header.Contains("never creates a Steam session", StringComparison.Ordinal),
            true,
            "header states that StartRenderer never creates a session"
        );
    }

    private static void CheckResultCodes(string header)
    {
        const string pattern = @"\bOverlayRuntime_(\w+)\s*=\s*(-?\d+)\b";
        var values = Regex
            .Matches(header, pattern)
            .ToDictionary(
                match => match.Groups[1].Value,
                match => int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                StringComparer.Ordinal
            );

        var names = Enum.GetNames<OverlayResult>();
        Expect(values.Count, names.Length);
        foreach (var name in names)
        {
            Expect(values[name], (int)Enum.Parse<OverlayResult>(name), name);
        }
    }

    private static void CheckExportContract(string header)
    {
        const string ordinalPattern = @"#define\s+OVERLAY_RUNTIME_ORDINAL_(\w+)\s+(\d+)\b";
        var ordinals = Regex
            .Matches(header, ordinalPattern)
            .ToDictionary(
                match => match.Groups[1].Value,
                match => int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                StringComparer.Ordinal
            );
        const string typedefPattern =
            @"typedef\s+int32_t\s*\(\s*OVERLAY_RUNTIME_CALL\s*\*\s*(OverlayRuntime_\w+Fn)\s*\)\s*\(([^)]*)\)\s*;";
        var typedefs = Regex
            .Matches(header, typedefPattern)
            .ToDictionary(
                match => match.Groups[1].Value,
                match => match.Groups[2].Value.Trim(),
                StringComparer.Ordinal
            );
        var methods = typeof(OverlayExports)
            .GetMethods(ExportedMethods)
            .Where(method => method.GetCustomAttribute<UnmanagedCallersOnlyAttribute>() != null)
            .ToDictionary(method => method.Name, StringComparer.Ordinal);
        var markerExports = methods
            .Values.Select(method =>
                method.GetCustomAttribute<UnmanagedCallersOnlyAttribute>()?.EntryPoint ?? ""
            )
            .Where(name =>
                name.StartsWith("SteamShim", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("SHIM_", StringComparison.OrdinalIgnoreCase)
                || name.Equals("DotNetRuntimeContractDescriptor", StringComparison.OrdinalIgnoreCase)
            )
            .ToArray();
        Expect(
            markerExports.Length,
            0,
            $"overlay exports use neutral source names: {string.Join(", ", markerExports)}"
        );
        Expect(ordinals.Count, OverlayContract.Length, "overlay ordinal constant count");
        Expect(typedefs.Count, OverlayContract.Length, "overlay function-pointer typedef count");
        Expect(methods.Count, OverlayContract.Length, "overlay export method count");
        foreach (var entry in OverlayContract)
        {
            Expect(
                ordinals.Remove(entry.OrdinalMacro, out var ordinal),
                true,
                $"ordinal constant {entry.OrdinalMacro}"
            );
            Expect(ordinal, entry.Ordinal, $"ordinal value {entry.OrdinalMacro}");
            var typedefName = $"OverlayRuntime_{entry.Method}Fn";
            Expect(
                typedefs.Remove(typedefName, out var parameters),
                true,
                $"function-pointer typedef {typedefName}"
            );
            Expect(
                Regex.Replace(parameters ?? "", @"\s+", " ").Trim(),
                entry.Parameters,
                $"parameters for {typedefName}"
            );
            Expect(methods.Remove(entry.Method, out var method), true, $"method {entry.Method}");
            if (method is null)
            {
                continue;
            }
            Expect(method.ReturnType, typeof(int), $"return type for {entry.Method}");
            var export = method.GetCustomAttribute<UnmanagedCallersOnlyAttribute>();
            Expect(
                export?.EntryPoint,
                $"OverlayRuntime_{entry.Method}",
                $"raw export name for {entry.Method}"
            );
            if (entry.Parameters == "void")
            {
                Expect(method.GetParameters().Length, 0, $"parameter count for {entry.Method}");
            }
            else
            {
                Expect(
                    method
                        .GetParameters()
                        .Select(parameter => parameter.ParameterType)
                        .SequenceEqual(new[] { typeof(nint), typeof(int) }),
                    true,
                    $"parameter types for {entry.Method}"
                );
            }
        }
        Expect(ordinals.Count, 0, $"unmatched ordinal constants: {string.Join(", ", ordinals.Keys)}");
        Expect(typedefs.Count, 0, $"unmatched typedefs: {string.Join(", ", typedefs.Keys)}");
        Expect(methods.Count, 0, $"unmatched export methods: {string.Join(", ", methods.Keys)}");
    }
}
