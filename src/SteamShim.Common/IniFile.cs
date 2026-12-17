using System.Text;

namespace SteamShim;

/// <summary>
/// The editor preserves comments, blank lines and unknown keys. It retains
/// the original encoding unless an edit would cause a Windows-1252 file to reopen
/// with different characters. That case is written as explicit UTF-8.
/// </summary>
public sealed class IniFile
{
    private List<Line> _lines = [];
    private Encoding encoding = new UTF8Encoding(false, true);
    private string newline = Environment.NewLine;
    private bool finalNewline = true;
    private byte[]? originalBytes;

    private enum LineKind
    {
        Raw,
        Header,
        KeyValue,
    }

    // Copies of an open document share unchanged lines. Only an edited line is replaced.
    private sealed record Line
    {
        public LineKind Kind { get; init; }
        public string Text { get; init; } = "";
        public string? Ending { get; init; }
        public string Section { get; init; } = "";
        public string Key { get; init; } = "";

        public static Line Header(string section, string? original = null, string? ending = null) =>
            new()
            {
                Kind = LineKind.Header,
                Section = section,
                Text = original ?? "[" + section + "]",
                Ending = ending,
            };

        public bool IsHeader(string name) =>
            Kind == LineKind.Header && string.Equals(Section, name, StringComparison.OrdinalIgnoreCase);

        public Line WithValue(string value)
        {
            int start = Text.IndexOf('=') + 1;
            if (IniDocument.ReadValue(Text.AsSpan(start)) == value)
                return this;
            return this with { Text = string.Concat(Text.AsSpan(0, start), IniDocument.WriteValue(value)) };
        }
    }

    public string Path { get; private set; } = "";

    public static IniFile Load(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        return FromBytes(path, File.ReadAllBytes(path));
    }

    // The caller supplies an immutable snapshot, also used to detect conflicting edits.
    internal static IniFile FromBytes(string path, byte[] bytes)
    {
        var text = DecodeText(bytes, out var encoding, allowWindows1252: true);
        var ini = Parse(text);
        ini.Path = path;
        ini.encoding = encoding;
        ini.originalBytes = bytes;
        return ini;
    }

    // Both editor formats support Unicode BOMs. Only INI accepts Windows-1252 text.
    internal static string DecodeText(byte[] bytes, out Encoding encoding, bool allowWindows1252)
    {
        encoding = DetectEncoding(bytes, allowWindows1252);
        return encoding.GetString(bytes, encoding.Preamble.Length, bytes.Length - encoding.Preamble.Length);
    }

    private static Encoding DetectEncoding(byte[] bytes, bool allowWindows1252)
    {
        // UTF-32 LE shares its first two bytes with the UTF-16 LE marker.
        foreach (
            var encoding in new Encoding[]
            {
                new UTF32Encoding(false, true, true),
                new UTF32Encoding(true, true, true),
                new UnicodeEncoding(false, true, true),
                new UnicodeEncoding(true, true, true),
                new UTF8Encoding(true, true),
            }
        )
        {
            if (bytes.AsSpan().StartsWith(encoding.Preamble))
            {
                return encoding;
            }
        }

        var utf8 = new UTF8Encoding(false, true);
        if (!allowWindows1252)
            return utf8;
        try
        {
            utf8.GetCharCount(bytes);
            return utf8;
        }
        catch (DecoderFallbackException)
        {
            // Western Windows files. Never silently replace characters on write.
            return CodePagesEncodingProvider.Instance.GetEncoding(
                1252,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback
            ) ?? throw new InvalidDataException("Unsupported INI encoding.");
        }
    }

    public static IniFile Parse(string text)
    {
        var ini = new IniFile { finalNewline = text.Length == 0 || text.EndsWith('\n') };
        var reader = new IniReader(text);
        while (reader.MoveNext())
        {
            if (ini._lines.Count == 0 && reader.Ending != null)
                ini.newline = reader.Ending;
            ini._lines.Add(
                new Line
                {
                    Kind =
                        reader.IsHeader ? LineKind.Header
                        : reader.Key == null ? LineKind.Raw
                        : LineKind.KeyValue,
                    Text = reader.Raw.ToString(),
                    Ending = reader.Ending,
                    Section = reader.Section,
                    Key = reader.Key ?? "",
                }
            );
        }

        return ini;
    }

    /// <summary>Do not silently edit just one occurrence of an ambiguous key.</summary>
    public void ValidateForEditing()
    {
        var sections = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in _lines)
        {
            if (line.Text.AsSpan().ContainsAny('\0', '\r'))
                throw new InvalidDataException("An INI line contains an embedded NUL or carriage return.");
            // A broken header would silently attach all following keys to the previous section.
            if (
                line.Kind != LineKind.Header
                && line.Text.AsSpan().TrimStart().TrimStart('\uFEFF').TrimStart().StartsWith("[")
                && !(line.Kind == LineKind.KeyValue && line.Key.EndsWith(']'))
            )
                throw new InvalidDataException(
                    "Malformed INI section header. Check the square brackets before editing."
                );
            if (line.Kind == LineKind.KeyValue && line.Key.Length == 0)
                throw new InvalidDataException("An INI key cannot be empty.");
            if (line.Kind != LineKind.KeyValue)
            {
                continue;
            }

            if (!sections.TryGetValue(line.Section, out var keys))
            {
                keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                sections.Add(line.Section, keys);
            }
            if (!keys.Add(line.Key))
            {
                throw new InvalidDataException(
                    $"Duplicate key '{line.Key}' in [{line.Section}]. Resolve the duplicate before editing."
                );
            }
        }
    }

    public string? Get(string section, string key)
    {
        // Match IniDocument for read-only access. Editing still rejects duplicate keys.
        for (var index = _lines.Count - 1; index >= 0; index--)
        {
            var line = _lines[index];
            if (
                line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase)
                && string.Equals(line.Key, key, StringComparison.OrdinalIgnoreCase)
            )
            {
                return IniReader.Value(line.Text);
            }
        }

        return null;
    }

    /// <summary>
    /// Updates a key in its existing line (value replaced, comparison is
    /// case-insensitive), otherwise appends it at the end of the section.
    /// Empty values remove the key. A missing section is created at the end
    /// of the file.
    /// </summary>
    public void Set(string section, string key, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            IniDocument.ValidateEntry(section, key, "");
            Remove(section, key);
            return;
        }

        SetValue(section, key, value);
    }

    private int FindForEdit(string section, string key, out int lastIndexOfSection)
    {
        lastIndexOfSection = -1;
        int existing = -1;
        for (int i = 0; i < _lines.Count; i++)
        {
            Line line = _lines[i];
            if (line.IsHeader(section))
            {
                lastIndexOfSection = i;
            }

            if (
                line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase)
                && string.Equals(line.Key, key, StringComparison.OrdinalIgnoreCase)
            )
            {
                if (existing >= 0)
                    throw new InvalidDataException($"Duplicate key '{key}' in [{section}].");
                existing = i;
            }
        }

        return existing;
    }

    /// <summary>Store a value, including an explicit empty value such as a missing display name.</summary>
    public void SetValue(string section, string key, string value)
    {
        IniDocument.ValidateEntry(section, key, value);
        var existing = FindForEdit(section, key, out var lastIndexOfSection);
        if (existing >= 0)
        {
            _lines[existing] = _lines[existing].WithValue(value);
            return;
        }
        var formatted = IniDocument.WriteValue(value);
        if (lastIndexOfSection < 0)
        {
            if (_lines.Count > 0 && _lines[^1].Text.Length > 0)
            {
                _lines.Add(new Line { Text = "", Kind = LineKind.Raw });
            }
            _lines.Add(Line.Header(section));
            _lines.Add(
                new Line
                {
                    Kind = LineKind.KeyValue,
                    Section = section,
                    Key = key,
                    Text = key + "=" + formatted,
                }
            );
            return;
        }

        // Insertion point: after the LAST key of the section; if it has none
        // yet, directly after the header (comment lines stay untouched).
        int insertAt = lastIndexOfSection + 1;
        for (int i = lastIndexOfSection + 1; i < _lines.Count; i++)
        {
            Line line = _lines[i];
            if (line.Kind == LineKind.Header)
            {
                break;
            }

            if (
                line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase)
            )
            {
                insertAt = i + 1;
            }
        }

        _lines.Insert(
            insertAt,
            new Line
            {
                Kind = LineKind.KeyValue,
                Section = section,
                Key = key,
                Text = key + "=" + formatted,
            }
        );
    }

    /// <summary>Replace an ordered section in one pass over its slots, leaving comments and other sections intact.</summary>
    internal void ReplaceSectionValues(string section, IEnumerable<KeyValuePair<string, string>> values)
    {
        if (
            string.IsNullOrWhiteSpace(section)
            || section != section.Trim()
            || section.AsSpan().ContainsAny('\r', '\n', '\0')
        )
            throw new ArgumentException("A section name must fit on one line.", nameof(section));

        bool InSection(Line line) =>
            line.Kind == LineKind.KeyValue
            && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase);
        var old = _lines.Where(InSection).ToDictionary(line => line.Key, StringComparer.OrdinalIgnoreCase);
        var entries = new List<Line>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            if (
                !IniDocument.ValidKey(key)
                || key[0] == '['
                || value.AsSpan().ContainsAny('\r', '\n', '\0')
                || !seen.Add(key)
            )
                throw new InvalidDataException($"Invalid or duplicate key in [{section}].");
            entries.Add(
                old.TryGetValue(key, out var original)
                    ? original.WithValue(value)
                    : new Line
                    {
                        Kind = LineKind.KeyValue,
                        Section = section,
                        Key = key,
                        Text = key + "=" + IniDocument.WriteValue(value),
                    }
            );
        }
        if (entries.Count == 0)
        {
            if (old.Count > 0)
                _lines.RemoveAll(InSection);
            return;
        }

        var result = new List<Line>(_lines.Count - old.Count + entries.Count + 2);
        int next = 0;
        int insertAt = -1;
        foreach (var line in _lines)
        {
            if (InSection(line))
            {
                if (next < entries.Count)
                {
                    var item = entries[next++];
                    result.Add(item.Ending == line.Ending ? item : item with { Ending = line.Ending });
                }
                insertAt = result.Count;
            }
            else
            {
                result.Add(line);
                if (line.IsHeader(section))
                    insertAt = result.Count;
            }
        }
        if (insertAt < 0)
        {
            if (result.Count > 0 && result[^1].Text.Length > 0)
                result.Add(new Line());
            result.Add(Line.Header(section));
            insertAt = result.Count;
        }
        if (next < entries.Count)
            result.InsertRange(insertAt, next == 0 ? entries : entries.GetRange(next, entries.Count - next));
        _lines = result;
    }

    internal void RemoveKeys(Func<string, string, bool> matches) =>
        _lines.RemoveAll(line => line.Kind == LineKind.KeyValue && matches(line.Section, line.Key));

    internal bool AnyKey(Func<string, string, bool> matches) =>
        _lines.Exists(line => line.Kind == LineKind.KeyValue && matches(line.Section, line.Key));

    public void Remove(string section, string key)
    {
        var existing = FindForEdit(section, key, out _);
        if (existing >= 0)
            _lines.RemoveAt(existing);
    }

    public bool HasSection(string section) => _lines.Any(line => line.IsHeader(section));

    /// <summary>
    /// Distinct section names in order of appearance; header-only sections
    /// are included, and the implicit pre-section ("") is listed last when
    /// keys exist before the first header.
    /// </summary>
    public IEnumerable<string> Sections()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Line line in _lines)
        {
            if (line.Kind == LineKind.Header && seen.Add(line.Section))
            {
                yield return line.Section;
            }
        }

        if (!seen.Contains("") && _lines.Any(l => l.Kind == LineKind.KeyValue && l.Section.Length == 0))
        {
            yield return "";
        }
    }

    /// <summary>Lists the key/value pairs of a section (without duplicates).</summary>
    public IEnumerable<KeyValuePair<string, string>> Section(string section)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Line line in _lines)
        {
            if (
                line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase)
            )
                entries[line.Key] = IniReader.Value(line.Text);
        }
        return entries;
    }

    public override string ToString()
    {
        var result = new StringBuilder();
        for (int i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            result.Append(line.Text);
            if (i < _lines.Count - 1 || finalNewline)
            {
                result.Append(line.Ending ?? newline);
            }
        }
        return result.ToString();
    }

    // Editing a copy keeps failed validation or I/O from mutating the open model.
    public IniFile Copy()
    {
        var copy = (IniFile)MemberwiseClone();
        copy._lines = new List<Line>(_lines);
        return copy;
    }

    public void Save(string path) => Save(path, createOnly: false);

    internal byte[] ToBytes() => Encode(out _);

    private byte[] Encode(out Encoding output)
    {
        var text = ToString();
        output = encoding;
        var payload = output.GetBytes(text);
        // An edit can remove the last invalid UTF-8 byte in a Windows-1252 file. A
        // subsequent open would then reinterpret unrelated Windows-1252 text.
        // Mark this ambiguous case explicitly, preserving the decoded characters.
        if (
            output.CodePage == 1252
            && !Ascii.IsValid(payload)
            && DetectEncoding(payload, allowWindows1252: true).CodePage != 1252
        )
        {
            output = new UTF8Encoding(true, true);
            payload = output.GetBytes(text);
        }
        return output.Preamble.IsEmpty ? payload : [.. output.Preamble, .. payload];
    }

    internal void Save(string path, bool createOnly)
    {
        var bytes = Encode(out var output);
        var fullPath = System.IO.Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (createOnly)
            AtomicFile.Create(fullPath, bytes);
        else
            AtomicFile.SaveDocument(
                fullPath,
                bytes,
                fullPath.Equals(Path, comparison) ? originalBytes : null
            );
        // A failed save must keep the original encoding and comparison baseline.
        encoding = output;
        originalBytes = bytes;
        Path = fullPath;
    }
}
