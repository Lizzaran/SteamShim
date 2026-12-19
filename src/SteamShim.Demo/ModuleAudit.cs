using System.Runtime.InteropServices;

namespace SteamShim.Demo;

internal static class ModulePolicy
{
    internal static string? Suspicion(
        string? fullPath,
        string? fileName,
        string windowsRoot,
        string appRoot,
        IReadOnlySet<string> expectedAppFiles,
        bool signatureTrusted,
        string tempRoot,
        bool allowAnyAppModule
    )
    {
        if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(fileName))
            return "moduleWithoutPath";
        if (IsUnder(fullPath, windowsRoot))
            return null;
        if (IsUnder(fullPath, appRoot))
        {
            if (allowAnyAppModule)
                return null;
            string directory = Path.GetDirectoryName(fullPath) ?? "";
            if (
                string.Equals(directory, appRoot, StringComparison.OrdinalIgnoreCase)
                && expectedAppFiles.Contains(fileName)
            )
                return null;
            return "unexpectedAppModule";
        }
        if (expectedAppFiles.Contains(fileName))
            return "unexpectedAppModuleCopy";
        if (IsUnder(fullPath, tempRoot))
            return "tempModule";
        return signatureTrusted ? null : "untrustedModule";
    }

    internal static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root))
            return false;
        string prefix = root.EndsWith('\\') ? root : root + "\\";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class ModuleAudit
{
    private readonly string windowsRoot;
    private readonly string appRoot;
    private readonly string tempRoot;
    private readonly HashSet<string> expectedAppFiles;
    private readonly bool allowAnyAppModule;
    private readonly SignatureCache signatures;

    public ModuleAudit(
        string windowsRoot,
        string appRoot,
        string tempRoot,
        IEnumerable<string> expectedAppFiles,
        bool allowAnyAppModule,
        SignatureCache signatures
    )
    {
        this.windowsRoot = windowsRoot;
        this.appRoot = appRoot;
        this.tempRoot = tempRoot;
        this.expectedAppFiles = new(expectedAppFiles, StringComparer.OrdinalIgnoreCase);
        this.allowAnyAppModule = allowAnyAppModule;
        this.signatures = signatures;
    }

    public (string Status, string? Finding) Inspect(LoadedModule[]? modules)
    {
        if (modules == null)
            return ("unavailable", "moduleEnumeration");
        var suspicious = new List<string>();
        foreach (var module in modules)
        {
            string fullPath = Normalize(module.Path);
            string fileName = fullPath.Length != 0 ? Path.GetFileName(fullPath) : module.Name;
            bool signatureTrusted = false;
            if (
                fullPath.Length != 0
                && !ModulePolicy.IsUnder(fullPath, windowsRoot)
                && !ModulePolicy.IsUnder(fullPath, appRoot)
                && !ModulePolicy.IsUnder(fullPath, tempRoot)
                && !expectedAppFiles.Contains(fileName)
            )
                signatureTrusted = signatures.Get(fullPath) == "valid";
            string? reason = ModulePolicy.Suspicion(
                fullPath,
                fileName,
                windowsRoot,
                appRoot,
                expectedAppFiles,
                signatureTrusted,
                tempRoot,
                allowAnyAppModule
            );
            if (reason != null)
                suspicious.Add($"{reason}:{fileName}");
        }
        if (suspicious.Count == 0)
            return ("clear", null);
        string finding =
            string.Join(", ", suspicious.Take(3))
            + (suspicious.Count > 3 ? $", +{suspicious.Count - 3}" : "");
        return ("detected", finding);
    }

    internal static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        try
        {
            string value = path;
            if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                value = @"\\" + value[8..];
            else if (value.StartsWith(@"\\?\", StringComparison.Ordinal))
                value = value[4..];
            string full = Path.GetFullPath(value);
            return full.Length > 3 ? full.TrimEnd('\\') : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }
}
