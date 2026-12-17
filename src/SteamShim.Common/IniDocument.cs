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

    public static IniDocument Parse(string text) => Parse(text, out _);

    // Keep tolerant reads for ambiguous documents. Persistence needs to know when
    // normalizing the parsed values would silently discard or merge entries.
    internal static IniDocument Parse(string text, out bool malformed)
    {
        malformed = false;
        var document = new IniDocument();
        var reader = new IniReader(text);
        IniSection? entries = null;
        while (reader.MoveNext())
        {
            if (reader.IsUnrecognized || reader.Raw.Contains('\r') || reader.Raw.Contains('\0'))
                malformed = true;
            if (reader.IsHeader)
                entries = null;
            else if (reader.Key is { } key)
            {
                entries ??= document.GetOrAddSection(reader.Section);
                var value = IniReader.Value(reader.Raw);
                if (!ValidKey(key))
                    malformed = true;
                if (!entries.TryAdd(key, value))
                {
                    malformed = true;
                    entries[key] = value;
                }
            }
        }
        return document;
    }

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

    public static IniDocument Load(string path) =>
        File.Exists(path)
            ? Parse(IniFile.DecodeText(File.ReadAllBytes(path), out _, allowWindows1252: true))
            : new();

    public string Get(string section, string key, string fallback = "") =>
        sections.TryGetValue(section, out var entries) && entries.TryGetValue(key, out var value)
            ? value
            : fallback;

    public IReadOnlyDictionary<string, string> Section(string section) =>
        sections.TryGetValue(section, out var entries)
            ? new ReadOnlyDictionary<string, string>(entries)
            : EmptySection;

    private IniSection GetOrAddSection(string section)
    {
        if (!sections.TryGetValue(section, out var entries))
        {
            entries = new(StringComparer.OrdinalIgnoreCase);
            sections[section] = entries;
        }

        return entries;
    }

    internal static bool ValidKey(string key) =>
        !string.IsNullOrWhiteSpace(key)
        && key.Length == key.AsSpan().Trim().Length
        && key[0] is not (';' or '#' or '\uFEFF')
        && (key[0] != '[' || key[^1] == ']')
        && !key.AsSpan().ContainsAny('\r', '\n', '=')
        && !key.Contains('\0');

    internal static void ValidateEntry(string section, string key, string value)
    {
        if (section.Length != section.AsSpan().Trim().Length)
            throw new ArgumentException(
                "Section names cannot start or end with whitespace.",
                nameof(section)
            );
        if (!ValidKey(key))
            throw new ArgumentException(
                "Enter a nonempty INI key without a comment prefix, line break or '='.",
                nameof(key)
            );
        if (section.AsSpan().ContainsAny('\r', '\n', '\0') || value.AsSpan().ContainsAny('\r', '\n', '\0'))
            throw new ArgumentException(
                "INI sections and values must fit on one line and contain no NUL characters."
            );
        if (key[0] == '[' && value.EndsWith(']'))
            throw new ArgumentException("This INI entry would be read as a section header.");
    }

    public void Set(string section, string key, string value)
    {
        ValidateEntry(section, key, value);
        GetOrAddSection(section)[key] = value;
    }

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
