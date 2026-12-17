using System.Globalization;

namespace SteamShim;

/// <summary>Canonical per-user local data layout below %LOCALAPPDATA%\SteamShim.</summary>
public static class SteamShimPaths
{
    public const string LocalAppDataToken = "%LOCALAPPDATA%";
    public const string ProductDirectoryName = "SteamShim";
    public const string GamesDirectoryName = "Games";
    public const string ArtworkDirectoryName = "Artwork";
    public const string ShortcutIconsDirectoryName = "ShortcutIcons";
    public const string MetadataDirectoryName = "Metadata";

    public static string LocalRoot =>
        Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify
            ),
            ProductDirectoryName
        );

    public static string GamesRoot => Path.Combine(LocalRoot, GamesDirectoryName);

    public static string GameFolder(uint appId) =>
        Path.Combine(GamesRoot, appId.ToString(CultureInfo.InvariantCulture));

    public static string ArtworkFolder(uint appId) => Path.Combine(GameFolder(appId), ArtworkDirectoryName);

    public static string ShortcutIconsFolder(uint appId) =>
        Path.Combine(GameFolder(appId), ShortcutIconsDirectoryName);

    public static string MetadataFolder(uint appId) => Path.Combine(GameFolder(appId), MetadataDirectoryName);

    internal static string DefaultDataDirectory(uint appId) =>
        Path.Combine(
            LocalAppDataToken,
            ProductDirectoryName,
            GamesDirectoryName,
            appId.ToString(CultureInfo.InvariantCulture)
        );
}
