using System.Globalization;

namespace SteamShim;

public sealed class LocalStats
{
    private const string StatsSection = "Stats";
    private const string AchievedKey = "Achieved";
    private const string TimestampKey = "timestamp";
    private const string StoredFloatFormat = "F6";

    private readonly object gate = new();
    private readonly object storeGate = new();
    private readonly string statsPath;
    private readonly string achievementsPath;
    private IniDocument stats;
    private IniDocument achievements;
    private long statsVersion;
    private long achievementsVersion;

    // Loaded documents start clean. StoreCore checks missing files separately.
    private long savedStatsVersion;
    private long savedAchievementsVersion;
    private byte[]? statsOriginal;
    private byte[]? achievementsOriginal;
    private string? lastSaveError;

    public string? LastSaveError
    {
        get
        {
            lock (gate)
            {
                return lastSaveError;
            }
        }
    }

    public LocalStats(string root)
    {
        var directory = Path.GetFullPath(Path.Combine(root, "."));
        statsPath = Path.Combine(directory, "Stats.ini");
        achievementsPath = Path.Combine(directory, "Achievements.ini");
        stats = Load(statsPath, out statsOriginal);
        achievements = Load(achievementsPath, out achievementsOriginal);
    }

    private static IniDocument Load(string path, out byte[]? original)
    {
        if (!File.Exists(path))
        {
            original = null;
            return new();
        }
        original = File.ReadAllBytes(path);
        using var reader = new StreamReader(
            new MemoryStream(original),
            detectEncodingFromByteOrderMarks: true
        );
        return IniDocument.Parse(reader.ReadToEnd());
    }

    public void SetInt(string name, int value)
    {
        lock (gate)
        {
            SetStat(name, value.ToString(CultureInfo.InvariantCulture));
        }
    }

    public void SetFloat(string name, float value)
    {
        lock (gate)
        {
            SetStat(name, value.ToString(StoredFloatFormat, CultureInfo.InvariantCulture));
        }
    }

    // Called with gate held. Versions describe serialized values, including the
    // existing six-decimal float representation, rather than unrounded numbers.
    private void SetStat(string name, string value)
    {
        if (stats.Get(StatsSection, name) != value)
        {
            stats.Set(StatsSection, name, value);
            statsVersion++;
        }
    }

    public int GetInt(string name)
    {
        lock (gate)
        {
            int.TryParse(stats.Get(StatsSection, name), CultureInfo.InvariantCulture, out var value);
            return value;
        }
    }

    public float GetFloat(string name)
    {
        lock (gate)
        {
            float.TryParse(stats.Get(StatsSection, name), CultureInfo.InvariantCulture, out var value);
            return value;
        }
    }

    public (bool Unlocked, uint Time) GetAchievement(string name)
    {
        lock (gate)
        {
            var flag = achievements.Get(name, AchievedKey, "0");
            var unlocked = flag == "1" || IsFlag(flag, "true") || IsFlag(flag, "yes") || IsFlag(flag, "on");
            uint.TryParse(achievements.Get(name, TimestampKey), out var timestamp);
            return (unlocked, timestamp);
        }
    }

    private static bool IsFlag(string value, ReadOnlySpan<char> expected)
    {
        if (value.Length != expected.Length)
        {
            return false;
        }
        for (int index = 0; index < value.Length; index++)
        {
            // Preserve the original invariant-lowercase grammar without
            // allocating a normalized string or broadening Unicode matches.
            if (char.ToLowerInvariant(value[index]) != expected[index])
            {
                return false;
            }
        }
        return true;
    }

    public void SetAchievement(string name, bool unlocked, uint? unixTime = null)
    {
        lock (gate)
        {
            if (!unlocked)
            {
                if (achievements.Section(name).Count != 0)
                {
                    achievements.RemoveSection(name);
                    achievementsVersion++;
                }
                return;
            }

            var timestamp = unixTime ?? (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var text = timestamp.ToString(CultureInfo.InvariantCulture);
            if (achievements.Get(name, AchievedKey) != "true" || achievements.Get(name, TimestampKey) != text)
            {
                achievements.Set(name, AchievedKey, "true");
                achievements.Set(name, TimestampKey, text);
                achievementsVersion++;
            }
        }
    }

    public void Reset(bool resetAchievements)
    {
        lock (gate)
        {
            if (!stats.IsEmpty)
            {
                stats = new();
                statsVersion++;
            }
            if (resetAchievements && !achievements.IsEmpty)
            {
                achievements = new();
                achievementsVersion++;
            }
        }
    }

    // Both paths protect externally modified documents. Store attempts both
    // documents, while StoreIfChanged skips clean files that still exist.
    public void Store() => StoreCore(onlyChanges: false);

    // This opt-in path tracks in-memory edits and missing documents; it does
    // not detect or overwrite external content edits to otherwise unchanged files.
    public void StoreIfChanged() => StoreCore(onlyChanges: true);

    private void StoreCore(bool onlyChanges)
    {
        // Serialize writers, while allowing readers and setters to proceed during
        // disk I/O. A concurrent mutation retains a newer, unsaved version.
        lock (storeGate)
        {
            var missingStats = !File.Exists(statsPath);
            var missingAchievements = !File.Exists(achievementsPath);
            byte[]? statsBytes;
            byte[]? achievementsBytes;
            long statsSnapshotVersion;
            long achievementsSnapshotVersion;
            lock (gate)
            {
                statsSnapshotVersion = statsVersion;
                achievementsSnapshotVersion = achievementsVersion;
                statsBytes =
                    !onlyChanges || statsVersion != savedStatsVersion || missingStats
                        ? stats.ToUtf8Bytes()
                        : null;
                achievementsBytes =
                    !onlyChanges || achievementsVersion != savedAchievementsVersion || missingAchievements
                        ? achievements.ToUtf8Bytes()
                        : null;
            }

            // A failed write must not prevent the second document from being saved.
            var statsFailure = statsBytes is null
                ? null
                : TrySave(statsBytes, statsPath, missingStats ? null : statsOriginal);
            var achievementsFailure = achievementsBytes is null
                ? null
                : TrySave(
                    achievementsBytes,
                    achievementsPath,
                    missingAchievements ? null : achievementsOriginal
                );
            lock (gate)
            {
                if (statsBytes is not null && statsFailure is null)
                {
                    savedStatsVersion = statsSnapshotVersion;
                    statsOriginal = statsBytes;
                }
                if (achievementsBytes is not null && achievementsFailure is null)
                {
                    savedAchievementsVersion = achievementsSnapshotVersion;
                    achievementsOriginal = achievementsBytes;
                }
                lastSaveError =
                    statsFailure is null ? achievementsFailure
                    : achievementsFailure is null ? statsFailure
                    : statsFailure + "; " + achievementsFailure;
            }
        }
    }

    private static string? TrySave(byte[] content, string path, byte[]? original)
    {
        try
        {
            AtomicFile.WriteIfUnchanged(path, content, original);
            return null;
        }
        catch (AtomicFile.DocumentChangedException)
        {
            return $"{Path.GetFileName(path)} changed. Reload before saving.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Fixed document names and error codes avoid retaining arbitrary
            // exception messages, file contents or request credentials.
            return $"{Path.GetFileName(path)}: {error.GetType().Name} (0x{error.HResult:X8})";
        }
    }
}
