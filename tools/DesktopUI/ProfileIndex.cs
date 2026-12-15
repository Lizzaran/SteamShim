using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

namespace SteamShim.DesktopUI;

internal readonly record struct CardDetails(string? Id, string? Exe, string? Warning);

internal readonly record struct FileStamp(long Size, long Changed)
{
    internal static FileStamp Read(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(file.Length, file.LastWriteTimeUtc.Ticks) : new(-1, 0);
    }
}

// One per library. A folder relocation cannot reuse the previous folder's entry.
internal sealed class ProfileIndex
{
    private readonly Dictionary<string, (FileStamp Stamp, CardDetails Details)> cache = new(
        StringComparer.OrdinalIgnoreCase
    );
    internal int Reads { get; private set; }

    internal void Clear()
    {
        lock (cache)
            cache.Clear();
    }

    internal void Forget(string folder)
    {
        lock (cache)
            cache.Remove(Path.Combine(folder, "SteamShim.ini"));
    }

    internal CardDetails Read(GameLibrary library, GameRecord game)
    {
        string? path = null;
        try
        {
            if (!Path.IsPathFullyQualified(game.Folder) || !Directory.Exists(game.Folder))
                return new(null, null, "Game folder unavailable");
            if (!Profile.UsesGameIni(game))
                return default;
            path = Path.Combine(game.Folder, "SteamShim.ini");
            var stamp = FileStamp.Read(path);
            if (stamp.Size < 0)
            {
                lock (cache)
                    cache.Remove(path);
                return new(null, null, "SteamShim.ini is missing");
            }
            lock (cache)
            {
                if (cache.TryGetValue(path, out var hit) && hit.Stamp == stamp)
                    return hit.Details;
                Reads++;
            }
            CardDetails details;
            try
            {
                var profile = Profile.ForGame(game, library);
                if (!profile.HasProfileValues)
                    throw new InvalidDataException("No supported settings in the INI");
                var saved = profile.Saved;
                details = new(saved.AppId, saved.Executable, null);
            }
            catch (Exception e)
                when (e is InvalidDataException or FormatException or ArgumentException or OverflowException)
            {
                details = new(null, null, "Invalid SteamShim.ini");
            }
            lock (cache)
            {
                if (cache.Count >= 8192)
                    cache.Clear();
                cache[path] = (stamp, details);
            }
            return details;
        }
        catch (Exception e)
            when (e
                    is IOException
                        or UnauthorizedAccessException
                        or NotSupportedException
                        or ArgumentException
                        or InvalidDataException
            )
        {
            if (path != null)
                lock (cache)
                    cache.Remove(path);
            return new(null, null, "Profile unavailable");
        }
    }
}
