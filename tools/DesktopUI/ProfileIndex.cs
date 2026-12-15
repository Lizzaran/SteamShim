using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SteamShim.Shell.Library;
using SteamShim.Shell.ViewModels;

namespace SteamShim.DesktopUI;

internal readonly record struct CardDetails(string? Id, string? Exe, string? Warning);

internal readonly record struct FileStamp(long Size, long Written, long Changed, string? Digest = null)
{
    // On NTFS, setting LastWriteTime back to its previous value still changes ChangeTime.
    // A metadata query avoids reading every INI's contents on every polling cycle.
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal long ChangeTime;
        internal uint Attributes;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetFileInformationByHandleEx(
        SafeFileHandle handle,
        int informationClass,
        out BasicInfo info,
        uint size
    );

    internal static FileStamp Read(string path)
    {
        if (!File.Exists(path))
            return new(-1, 0, 0);
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            const int fileBasicInfo = 0;
            if (
                OperatingSystem.IsWindows()
                && GetFileInformationByHandleEx(
                    stream.SafeFileHandle,
                    fileBasicInfo,
                    out var info,
                    (uint)Marshal.SizeOf<BasicInfo>()
                ) != 0
                && info.ChangeTime > 0
            )
                return new(stream.Length, info.LastWriteTime, info.ChangeTime);

            // Some filesystems do not expose a distinct change timestamp.
            return new(stream.Length, 0, 0, Convert.ToHexString(SHA256.HashData(stream)));
        }
        catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(-1, 0, 0);
        }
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

    internal static bool HasLegacyProfiles(GameLibrary library) =>
        Directory.Exists(Path.Combine(Path.GetDirectoryName(library.LibraryPath)!, "Profiles"));

    // Computed once per library snapshot. A separate legacy INI can take precedence
    // until the user next saves the managed profile to library.json.
    internal static CardDetails LibraryDetails(GameRecord game)
    {
        try
        {
            var values = Profile.ReadLibraryValues(game);
            values.Validate();
            return new(values.AppId, values.Executable, null);
        }
        catch (Exception e)
            when (e
                    is System.Text.Json.JsonException
                        or InvalidDataException
                        or FormatException
                        or ArgumentException
                        or OverflowException
            )
        {
            return new(null, null, "Invalid managed profile");
        }
    }

    internal CardDetails Read(
        GameLibrary library,
        GameRecord game,
        CardDetails? stored = null,
        bool hasLegacyProfiles = true,
        bool checkFolder = true
    )
    {
        var standalone = Profile.UsesGameIni(game);
        var missingFolder =
            checkFolder && (!Path.IsPathFullyQualified(game.Folder) || !Directory.Exists(game.Folder));
        if (standalone)
            return missingFolder
                ? new(null, null, "Game folder unavailable")
                : ReadIni(Path.Combine(game.Folder, "SteamShim.ini"), true, default);
        var managed = stored ?? LibraryDetails(game);
        if (game.GuiSettings == null && hasLegacyProfiles)
            managed = ReadIni(Profile.LegacyProfilePath(library, game), false, managed);
        return missingFolder ? managed with { Warning = "Game folder unavailable" } : managed;
    }

    private CardDetails ReadIni(string path, bool standalone, CardDetails fallback)
    {
        try
        {
            var stamp = FileStamp.Read(path);
            if (stamp.Size < 0)
            {
                lock (cache)
                    cache.Remove(path);
                return standalone ? new(null, null, "SteamShim.ini is missing") : fallback;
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
                var profile = Profile.Open(path);
                if (standalone && !profile.HasProfileValues)
                    throw new InvalidDataException("No supported settings in the INI");
                var saved = profile.Saved;
                details = new(saved.AppId, saved.Executable, null);
            }
            catch (Exception e)
                when (e is InvalidDataException or FormatException or ArgumentException or OverflowException)
            {
                details = new(null, null, standalone ? "Invalid SteamShim.ini" : "Invalid managed profile");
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
            lock (cache)
                cache.Remove(path);
            return new(null, null, "Profile unavailable");
        }
    }
}
