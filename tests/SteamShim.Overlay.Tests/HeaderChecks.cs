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
        const string prototype = @"\bint32_t\s+(SteamShimOverlay_\w+)\s*\(([^)]*)\)\s*;";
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
            else
            {
                Expect(method.GetParameters().Length, 0, name);
                Expect(parameters, "void", name);
            }
        }

        Expect(declarations.Count, 0, $"Unmatched C declarations: {string.Join(", ", declarations)}");
    }
}
