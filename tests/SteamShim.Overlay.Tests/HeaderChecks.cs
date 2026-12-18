using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SteamShim.Overlay;

internal static partial class Program
{
    private static void CheckHeader()
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("SteamShim.Overlay.h")
            ?? throw new InvalidOperationException("The C header is missing from the test assembly.");
        using var reader = new StreamReader(stream);
        var header = reader.ReadToEnd();
        CheckResultCodes(header);
        CheckExportSignatures(header);
        Expect(
            header.Contains("STEAMSHIM_OVERLAY_CALL __cdecl", StringComparison.Ordinal)
                && Regex
                    .Matches(header, @"int32_t\s+STEAMSHIM_OVERLAY_CALL\s+SteamShimOverlay_\w+\s*\(")
                    .Count == 7,
            true,
            "every export states the cdecl calling convention explicitly"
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
        const string pattern = @"\bSteamShimOverlay_(\w+)\s*=\s*(-?\d+)\b";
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

    private static void CheckExportSignatures(string header)
    {
        const string prototype =
            @"\bint32_t\s+(?:STEAMSHIM_OVERLAY_CALL\s+)?(SteamShimOverlay_\w+)\s*\(([^)]*)\)\s*;";
        var declarations = Regex
            .Matches(header, prototype)
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value.Trim());
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var method in typeof(OverlayExports).GetMethods(flags))
        {
            var export = method.GetCustomAttribute<UnmanagedCallersOnlyAttribute>();
            if (export == null)
            {
                continue;
            }

            var name = export.EntryPoint ?? method.Name;
            Expect(method.ReturnType, typeof(int), name);
            Expect(declarations.Remove(name, out var parameters), true, $"C declaration for {name}");
            if (name == "SteamShimOverlay_GetLastError")
            {
                Expect(
                    method
                        .GetParameters()
                        .Select(parameter => parameter.ParameterType)
                        .SequenceEqual(new[] { typeof(nint), typeof(int) }),
                    true,
                    name
                );
                Expect(Regex.Replace(parameters!, @"\s+", " "), "char *buffer, int32_t capacity", name);
            }
            else if (name == "SteamShimOverlay_SetAuthenticatedClient")
            {
                Expect(
                    method
                        .GetParameters()
                        .Select(parameter => parameter.ParameterType)
                        .SequenceEqual(new[] { typeof(nint), typeof(int) }),
                    true,
                    name
                );
                Expect(Regex.Replace(parameters!, @"\s+", " "), "const char *path, int32_t length", name);
            }
            else
            {
                Expect(method.GetParameters().Length, 0, name);
                Expect(parameters, "void", name);
            }
        }

        Expect(declarations.Count, 0, $"Unmatched C declarations: {string.Join(", ", declarations)}");
    }
}
