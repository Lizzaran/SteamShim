namespace SteamShim.Loader;

/// <summary>
/// Tolerant loader view over the shared INI parser ( SteamShim.Common ):
/// values are quote-stripped and keys before the first section land in the
/// section named "". The shared parser keeps every line verbatim; for
/// duplicate keys the FIRST occurrence wins ( generated SteamShim.ini files
/// never duplicate keys ).
/// </summary>
internal static class LoaderIni
{
    public static Dictionary<string, Dictionary<string, string>> Load(string path)
    {
        var ini = IniFile.Load(path);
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
    /// Returns the '[Loader]' section ( the loader's own options - the name
    /// matches the CONSUMER, not the product ). The historical name
    /// '[SteamShim]' stays honored as a legacy fallback so INIs written by
    /// earlier builds keep working; keys before the first section remain
    /// the flat-INI fallback.
    /// </summary>
    public static Dictionary<string, string>? GetLoaderSection(
        Dictionary<string, Dictionary<string, string>> sections
    )
    {
        if (sections.TryGetValue("Loader", out var loader))
        {
            return loader;
        }

        if (sections.TryGetValue("SteamShim", out var legacy))
        {
            return legacy;
        }

        return sections.TryGetValue("", out var top) ? top : null;
    }
}
