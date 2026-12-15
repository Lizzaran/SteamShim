using System.Buffers;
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
    public bool IsEmpty => sections.Count == 0;

    public static IniDocument Parse(string text)
    {
        var document = new IniDocument();
        if (text.Length == 0)
        {
            return document;
        }

        var currentSection = "";
        IniSection? entries = null;
        var source = text.AsSpan();
        foreach (var range in source.Split('\n'))
        {
            var line = source[range].Trim().TrimStart('\uFEFF').TrimStart();
            if (line.IsEmpty || line[0] is ';' or '#')
            {
                continue;
            }

            if (IsSectionHeader(line))
            {
                currentSection = line[1..^1].Trim().ToString();
                entries = null;
                continue;
            }

            var separatorIndex = line.IndexOf('=');
            if (separatorIndex < 0)
            {
                continue;
            }

            var key = line[..separatorIndex].Trim();
            entries ??= document.GetOrAddSection(currentSection);
            entries[key.ToString()] = ReadValue(line[(separatorIndex + 1)..]);
        }

        return document;
    }

    // Both INI readers treat [] as an explicit return to the default section.
    internal static bool IsSectionHeader(ReadOnlySpan<char> trimmed) =>
        trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']';

    // Only strip a single enclosing pair. Preserve embedded or unmatched quotes
    // literally, including a sequence of separately quoted words.
    internal static string ReadValue(ReadOnlySpan<char> raw)
    {
        var value = raw.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            var inner = value[1..^1];
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '"' && (++i >= inner.Length || inner[i] != '"'))
                {
                    return value.ToString();
                }
            }
            return inner.ToString().Replace("\"\"", "\"");
        }
        return value.ToString();
    }

    private static bool NeedsQuotes(string value) =>
        value.Length != value.AsSpan().Trim().Length
        || (value.Length >= 2 && value[0] == '"' && value[^1] == '"');

    internal static string WriteValue(string value) =>
        NeedsQuotes(value) ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

    public static IniDocument Load(string path) => File.Exists(path) ? Parse(File.ReadAllText(path)) : new();

    public string Get(string section, string key, string fallback = "") =>
        sections.TryGetValue(section, out var entries) && entries.TryGetValue(key, out var value)
            ? value
            : fallback;

    public IReadOnlyDictionary<string, string> Section(string section) =>
        sections.TryGetValue(section, out var entries) ? entries : EmptySection;

    private IniSection GetOrAddSection(string section)
    {
        if (!sections.TryGetValue(section, out var entries))
        {
            entries = new(StringComparer.OrdinalIgnoreCase);
            sections[section] = entries;
        }

        return entries;
    }

    public void Set(string section, string key, string value) => GetOrAddSection(section)[key] = value;

    public void RemoveSection(string section) => sections.Remove(section);

    public void Save(string path) => AtomicFile.Write(path, ToUtf8Bytes());

    /// <summary>
    /// Normalized UTF-8 form ( sections in insertion order, comments dropped ).
    /// Public contract: the stats persistence in Core serializes through it.
    /// </summary>
    public byte[] ToUtf8Bytes()
    {
        if (IsEmpty)
            return [];

        var newline = Environment.NewLine;
        int length = 0;
        checked
        {
            foreach (var (section, entries) in sections)
            {
                length += section.Length + 2 + 2 * newline.Length;
                foreach (var (key, value) in entries)
                {
                    length += key.Length + 1 + value.Length + newline.Length;
                    if (NeedsQuotes(value))
                        length += 2 + value.AsSpan().Count('"');
                }
            }
        }

        // Reuse a single scratch buffer and encode the document in one pass.
        var buffer = ArrayPool<char>.Shared.Rent(length);
        int offset = 0;
        void Append(string text)
        {
            text.CopyTo(buffer.AsSpan(offset));
            offset += text.Length;
        }

        try
        {
            foreach (var (section, entries) in sections)
            {
                buffer[offset++] = '[';
                Append(section);
                buffer[offset++] = ']';
                Append(newline);
                foreach (var (key, value) in entries)
                {
                    Append(key);
                    buffer[offset++] = '=';
                    Append(WriteValue(value));
                    Append(newline);
                }
                Append(newline);
            }

            return Encoding.UTF8.GetBytes(buffer, 0, offset);
        }
        finally
        {
            buffer.AsSpan(0, offset).Clear();
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
