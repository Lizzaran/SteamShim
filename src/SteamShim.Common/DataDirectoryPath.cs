using System.Globalization;

namespace SteamShim;

internal static class DataDirectoryPath
{
    private const string Token = "%LOCALAPPDATA%";

    internal static string Select(string? storage, string? legacy) =>
        string.IsNullOrEmpty(storage) ? legacy ?? "" : storage;

    internal static string Default(uint appId) =>
        Path.Combine(Token, "SteamShim", appId.ToString(CultureInfo.InvariantCulture));

    internal static string Resolve(string value, string? sourceDirectory)
    {
        // Expand only a complete leading component. Other percent signs are literal.
        if (
            value.StartsWith(Token, StringComparison.OrdinalIgnoreCase)
            && (value.Length == Token.Length || value[Token.Length] is '\\' or '/')
        )
        {
            var path = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify
            );
            if (string.IsNullOrEmpty(path))
                throw new DirectoryNotFoundException("Windows local application data folder is unavailable.");
            value = path + value[Token.Length..];
        }

        if (Path.IsPathFullyQualified(value))
            return Path.GetFullPath(value);
        // An unsaved profile has no base directory yet.
        return sourceDirectory == null ? value : Path.GetFullPath(value, sourceDirectory);
    }
}
