using System.Diagnostics;

namespace SteamShim.Launcher.Library;

/// <summary>The game and loader process started by one library entry.</summary>
internal sealed record GameLaunch(DateTime StartedAt, string Folder, string Exe, string LoaderPath);

/// <summary>
/// Resolves the current settings mode and starts a library game through the
/// loader. The launcher window and desktop shortcuts share this path, so a
/// shortcut keeps working after switching between managed and standalone.
/// </summary>
internal static class GameLauncher
{
    internal static GameLaunch Start(GameLibrary library, long gameId)
    {
        GameProfiles.RecoverInterruptedMove(library);
        RuntimeBundle.Recover(library, gameId);
        var game = library.LoadGames().FirstOrDefault(entry => entry.Id == gameId)
            ?? throw new InvalidOperationException("This game is no longer in the library.");
        if (!Directory.Exists(game.Folder))
            throw new DirectoryNotFoundException($"The game folder is missing.\n\n{game.Folder}");

        var standalone = GameProfiles.UsesGameIni(game);
        var launch = GameProfiles.ForLaunch(game, library);
        if (!standalone && string.IsNullOrWhiteSpace(launch.Exe))
            throw new InvalidOperationException("Choose a game executable in Game settings first.");

        // The loader may correct the standalone [Loader] Exe value and thereby
        // change the receipt of the game INI. Persist that change while the
        // caller still owns the library.
        var loaderFolder = standalone ? launch.Folder : GameRunner.DefaultBundleFolder();
        var startedAt = DateTime.UtcNow;
        using var process = standalone
            ? GameRunner.LaunchStandalone(launch)
            : GameRunner.LaunchManaged(launch, loaderFolder);
        if (standalone && !GameProfiles.SameReceipts(launch.FileHashes, game.FileHashes))
        {
            game.FileHashes = launch.FileHashes is null
                ? null
                : new Dictionary<string, string>(launch.FileHashes, StringComparer.OrdinalIgnoreCase);
            library.Update(game);
        }
        library.MarkPlayed(game.Id);
        return new GameLaunch(
            startedAt,
            launch.Folder,
            launch.Exe,
            Path.Combine(loaderFolder, "SteamShim.Loader.exe")
        );
    }
}
