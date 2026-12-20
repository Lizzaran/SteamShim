using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Launcher;

internal sealed record UpdatePreferences
{
    public bool CheckOnStartup { get; init; } = true;
    public string? Skipped { get; init; }
    public string? Available { get; init; }
    public bool HasManifest { get; init; }
    public DateTimeOffset LastCheck { get; init; }

    internal bool Due(DateTimeOffset now) =>
        CheckOnStartup && (now < LastCheck || now - LastCheck >= TimeSpan.FromHours(12));

    internal bool ShouldPrompt(Version installed, Version latest, bool manual) =>
        latest > installed && (manual || (CheckOnStartup && latest.ToString() != Skipped));

    internal static UpdatePreferences Load(string path) =>
        File.Exists(path)
            ? JsonSerializer.Deserialize(
                File.ReadAllBytes(path),
                UpdatePreferencesContext.Default.UpdatePreferences
            ) ?? new()
            : new();

    internal void Save(string path) =>
        AtomicFile.Write(
            path,
            JsonSerializer.SerializeToUtf8Bytes(this, UpdatePreferencesContext.Default.UpdatePreferences)
        );
}

[JsonSerializable(typeof(UpdatePreferences))]
internal sealed partial class UpdatePreferencesContext : JsonSerializerContext;
