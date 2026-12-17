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
    /// Returns the options from the '[Loader]' section. This is the only
    /// section the loader reads; keys before the first section and sections
    /// named after other consumers are ignored.
    /// </summary>
    public static Dictionary<string, string>? GetLoaderSection(
        Dictionary<string, Dictionary<string, string>> sections
    )
    {
        if (!sections.TryGetValue("Loader", out var section))
        {
            return null;
        }
        return new Dictionary<string, string>(section, StringComparer.OrdinalIgnoreCase);
    }
}
