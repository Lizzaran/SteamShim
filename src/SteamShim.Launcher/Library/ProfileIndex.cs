using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SteamShim.Shell.Profiles;

namespace SteamShim.Launcher.Library;

internal readonly record struct CardDetails(
    string? Id,
    string? Exe,
    string? Warning,
    QuickValues? Quick = null
)
{
    internal static CardDetails From(Preferences values) =>
        new(values.AppId, values.Executable, null, new(values.Language, values.Overlay, values.Arguments));
}

internal sealed record QuickValues(string Language, bool Overlay, string Arguments);

internal readonly record struct FileStamp(long Size, long Written, long Changed, string? Digest = null)
{
    // Consecutive writes can share both timestamps. Only a settled INI may use
    // metadata alone, and periodically confirm even those entries by content.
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

    internal static FileStamp Read(string path) => Read(path, null, false, out _);

    internal static FileStamp Read(string path, FileStamp? settled, bool keepBytes, out byte[]? bytes)
    {
        bytes = null;
        // A directory occupying a legacy profile name is an error. Reporting it
        // as missing would show embedded defaults that the editor cannot open.
        if (!Path.Exists(path))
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
            long written = 0,
                changed = 0;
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
            {
                written = info.LastWriteTime;
                changed = info.ChangeTime;
                if (
                    settled is { } hit
                    && hit.Size == stream.Length
                    && hit.Written == written
                    && hit.Changed == changed
                )
                    return hit;
            }
            if (!keepBytes)
                return new(stream.Length, written, changed, Convert.ToHexString(SHA256.HashData(stream)));
            if (stream.Length > Array.MaxLength)
                throw new InvalidDataException("Profile is too large to read.");
            bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return new(bytes.Length, written, changed, Convert.ToHexString(SHA256.HashData(bytes)));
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
    private readonly record struct Entry(FileStamp Stamp, CardDetails Details, long Verified)
    {
        internal bool Settled(long now) =>
            Stamp.Changed > 0
            && Verified - Stamp.Changed > 2 * TimeSpan.TicksPerSecond
            && now >= Verified
            && now - Verified < TimeSpan.TicksPerMinute;
    }

    private readonly Dictionary<string, Entry> cache = new(StringComparer.OrdinalIgnoreCase);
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
            var values = GameProfiles.ReadLibraryValues(game);
            values.Validate();
            return CardDetails.From(values);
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
        var standalone = GameProfiles.UsesGameIni(game);
        var missingFolder =
            checkFolder && (!Path.IsPathFullyQualified(game.Folder) || !Directory.Exists(game.Folder));
        if (standalone)
            return missingFolder
                ? new(null, null, "Game folder unavailable")
                : ReadIni(Path.Combine(game.Folder, "SteamShim.ini"), true, default);
        var managed = stored ?? LibraryDetails(game);
        if (game.GuiSettings == null && hasLegacyProfiles)
            managed = ReadIni(GameProfiles.LegacyProfilePath(library, game), false, managed);
        return missingFolder ? managed with { Warning = "Game folder unavailable" } : managed;
    }

    private CardDetails ReadIni(string path, bool standalone, CardDetails fallback)
    {
        try
        {
            var now = DateTime.UtcNow.ToFileTimeUtc();
            Entry prior;
            lock (cache)
                cache.TryGetValue(path, out prior);
            var stamp = FileStamp.Read(path, prior.Settled(now) ? prior.Stamp : null, true, out var bytes);
            if (stamp.Size < 0)
            {
                lock (cache)
                    cache.Remove(path);
                return standalone ? new(null, null, "SteamShim.ini is missing") : fallback;
            }
            if (bytes == null)
                return prior.Details;
            lock (cache)
            {
                if (cache.TryGetValue(path, out var hit) && hit.Stamp.Digest == stamp.Digest)
                {
                    cache[path] = new(stamp, hit.Details, now);
                    return hit.Details;
                }
                Reads++;
            }
            CardDetails details;
            try
            {
                var profile = Profile.ReadIniSnapshot(path, bytes);
                if (standalone && !profile.HasProfileValues)
                    throw new InvalidDataException("No supported settings in the INI");
                details = CardDetails.From(profile.Saved);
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
                cache[path] = new(stamp, details, now);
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
