using System.Collections.ObjectModel;
using System.Text;
using IniSection = System.Collections.Generic.Dictionary<string, string>;

namespace SteamShim;

/// <summary>Ordered, case-insensitive INI data. Comments begin with # or ;.</summary>
public sealed class IniDocument
{
    private static readonly IReadOnlyDictionary<string, string> EmptySection = new ReadOnlyDictionary<
        string,
        string
    >(new IniSection(StringComparer.OrdinalIgnoreCase));
    private readonly Dictionary<string, IniSection> sections = new(StringComparer.OrdinalIgnoreCase);

    public static IniDocument Parse(string text)
    {
        var document = new IniDocument();
        if (text.Length == 0)
        {
            return document;
        }

        var currentSection = "";
        var source = text.AsSpan();
        foreach (var range in source.Split('\n'))
        {
            // Trim before removing the BOM. Whitespace after a BOM is significant here.
            var line = source[range].Trim().TrimStart('\uFEFF');
            if (line.IsEmpty || line[0] is ';' or '#')
            {
                continue;
            }

            if (line[0] == '[' && line[^1] == ']')
            {
                currentSection = line[1..^1].Trim().ToString();
                continue;
            }

            var separatorIndex = line.IndexOf('=');
            if (separatorIndex < 0)
            {
                continue;
            }

            var key = line[..separatorIndex].Trim();
            var value = line[(separatorIndex + 1)..].Trim();
            document.Set(currentSection, key.ToString(), value.ToString());
        }

        return document;
    }

    public static IniDocument Load(string path) => File.Exists(path) ? Parse(File.ReadAllText(path)) : new();

    public string Get(string section, string key, string fallback = "") =>
        sections.TryGetValue(section, out var entries) && entries.TryGetValue(key, out var value)
            ? value
            : fallback;

    public IReadOnlyDictionary<string, string> Section(string section) =>
        sections.TryGetValue(section, out var entries) ? entries : EmptySection;

    public void Set(string section, string key, string value)
    {
        if (!sections.TryGetValue(section, out var entries))
        {
            entries = new(StringComparer.OrdinalIgnoreCase);
            sections[section] = entries;
        }

        entries[key] = value;
    }

    public void RemoveSection(string section) => sections.Remove(section);

    public void Save(string path) => AtomicFile.Write(path, ToUtf8Bytes());

    /// <summary>
    /// Normalized UTF-8 form ( sections in insertion order, comments dropped ).
    /// Public contract: the stats persistence in Core serializes through it.
    /// </summary>
    public byte[] ToUtf8Bytes()
    {
        var text = new StringBuilder();
        foreach (var (section, entries) in sections)
        {
            text.Append('[').Append(section).AppendLine("]");
            foreach (var (key, value) in entries)
            {
                text.Append(key).Append('=').AppendLine(value);
            }

            text.AppendLine();
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }
}
