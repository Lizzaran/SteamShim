namespace SteamShim.Loader;

/// <summary>
/// Tolerant loader view over the shared INI parser ( SteamShim.Common ):
/// values are quote-stripped and keys before the first section land in the
/// section named "". The shared parser keeps every line verbatim; for
/// duplicate keys the LAST occurrence wins ( IniFile.Get scans backwards -
/// generated SteamShim.ini files never duplicate keys ).
/// </summary>
internal static class LoaderIni
{
    public static Dictionary<string, Dictionary<string, string>> Load(string path) =>
        Sections(IniFile.Load(path));

    public static Dictionary<string, Dictionary<string, string>> Parse(string text) =>
        Sections(IniFile.Parse(text));

    private static Dictionary<string, Dictionary<string, string>> Sections(IniFile ini)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ini.Sections())
        {
            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in ini.Section(name))
            {
                keys[key] = value.Trim('"');
            }

            sections[name] = keys;
        }

        return sections;
    }

    /// <summary>
    /// Returns the loader options as a KEY-WISE merge of all three homes, with
    /// ascending precedence: keys before the first section ( flat-INI
    /// fallback ) < '[SteamShim]' ( legacy name ) < '[Loader]' ( the
    /// loader's own options - the name matches the CONSUMER, not the product ).
    /// Merging instead of returning '[Loader]' wholesale keeps legacy values
    /// alive when a generated file adds '[Loader] Exe=' to an older INI.
    /// </summary>
    public static Dictionary<string, string>? GetLoaderSection(
        Dictionary<string, Dictionary<string, string>> sections
    )
    {
        Dictionary<string, string>? merged = null;
        foreach (string sectionName in new[] { "", "SteamShim", "Loader" })
        {
            if (!sections.TryGetValue(sectionName, out var section))
            {
                continue;
            }
            merged ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in section)
            {
                merged[key] = value;
            }
        }
        return merged;
    }
}
