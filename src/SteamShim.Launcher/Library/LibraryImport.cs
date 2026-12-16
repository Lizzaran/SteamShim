namespace SteamShim.Launcher.Library;

/// <summary>Reject an import if its proposed edit would change unrelated user settings.</summary>
public static class LibraryImport
{
    public static void ValidateChanges(
        string original,
        string proposed,
        long appId,
        IEnumerable<DlcRecord> entries
    )
    {
        var before = IniFile.Parse(original);
        var after = IniFile.Parse(proposed);
        before.ValidateForEditing();
        after.ValidateForEditing();

        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (!names.TryAdd(entry.AppId.ToString(), entry.Name))
            {
                throw new InvalidDataException("The selected entries contain duplicate IDs.");
            }
        }

        // Check both directions to catch deleted keys, prefix matches and new
        // entries accidentally appended to the last section in the document.
        var sections = before.Sections().Union(after.Sections(), StringComparer.OrdinalIgnoreCase);
        foreach (var section in sections)
        {
            var oldValues = before.Section(section).ToDictionary(StringComparer.OrdinalIgnoreCase);
            var newValues = after.Section(section).ToDictionary(StringComparer.OrdinalIgnoreCase);
            foreach (var key in oldValues.Keys.Union(newValues.Keys, StringComparer.OrdinalIgnoreCase))
            {
                if (oldValues.GetValueOrDefault(key) == newValues.GetValueOrDefault(key))
                {
                    continue;
                }
                if (
                    appId > 0
                    && section.Equals("Main", StringComparison.OrdinalIgnoreCase)
                    && key.Equals("RealAppId", StringComparison.OrdinalIgnoreCase)
                )
                {
                    continue;
                }
                if (section.Equals("DLC", StringComparison.OrdinalIgnoreCase) && names.ContainsKey(key))
                {
                    continue;
                }
                throw new InvalidDataException(
                    $"Import would change the unrelated key '{key}' in [{section}]. No data was saved."
                );
            }
        }
        if (
            (appId > 0 && after.Get("Main", "RealAppId") != appId.ToString())
            || names.Any(entry => after.Get("DLC", entry.Key) != entry.Value)
        )
        {
            throw new InvalidDataException(
                "The imported sections conflict with the form. No data was saved."
            );
        }
    }
}
