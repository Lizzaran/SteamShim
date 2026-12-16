using System.Security.Cryptography;

namespace SteamShim.Launcher.Library;

/// <summary>Protect existing user files. Only paths supplied by the caller's fixed list are inspected.</summary>
public static class FileOwnership
{
    public static void RequireAbsent(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            throw new IOException($"An existing file or folder would be overwritten: {path}");
        }
    }

    public static string Fingerprint(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static bool IsUnchanged(GameRecord game, string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (
            game.FileHashes is null
            || !game.FileHashes.TryGetValue(fullPath, out var hash)
            || !File.Exists(fullPath)
        )
        {
            return false;
        }
        // A replaced file or parent folder may point outside the original directory.
        for (
            FileSystemInfo? item = new FileInfo(fullPath);
            item is not null;
            item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent
        )
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
        }
        return string.Equals(hash, Fingerprint(fullPath), StringComparison.Ordinal);
    }
}
