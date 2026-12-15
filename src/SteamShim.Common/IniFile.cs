namespace SteamShim;

/// <summary>
/// Lossless INI round-trip: comments, blank lines and unknown keys are kept
/// byte-identical; only the keys managed by the configurator are replaced in
/// their own lines or appended at the end of their section.
/// </summary>
public sealed class IniFile
{
    private readonly List<Line> _lines = [];

    private enum LineKind
    {
        Raw,
        KeyValue,
    }

    private sealed class Line
    {
        public LineKind Kind = LineKind.Raw;
        public string Text = "";
        public string Section = "";
        public string Key = "";
    }

    public string Path { get; private set; } = "";

    public static IniFile Load(string path)
    {
        var ini = new IniFile { Path = path };
        string section = "";
        foreach (string raw in File.ReadAllLines(path))
        {
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("[") && trimmed.EndsWith("]") && trimmed.Length > 2)
            {
                section = trimmed[1..^1].Trim();
                ini._lines.Add(new Line { Text = raw, Kind = LineKind.Raw });
                continue;
            }

            int eq = trimmed.IndexOf('=');
            if (eq > 0 && !trimmed.StartsWith(";") && !trimmed.StartsWith("#"))
            {
                ini._lines.Add(
                    new Line
                    {
                        Kind = LineKind.KeyValue,
                        Text = raw,
                        Section = section,
                        Key = trimmed[..eq].Trim(),
                    }
                );
            }
            else
            {
                ini._lines.Add(new Line { Text = raw, Kind = LineKind.Raw });
            }
        }

        return ini;
    }

    public string? Get(string section, string key)
    {
        foreach (Line line in _lines)
        {
            if (
                line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase)
                && string.Equals(line.Key, key, StringComparison.OrdinalIgnoreCase)
            )
            {
                int eq = line.Text.IndexOf('=');
                return eq < 0 ? "" : line.Text[(eq + 1)..].Trim().Trim('"');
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
            Remove(section, key);
            return;
        }

        int lastIndexOfSection = -1;
        for (int i = 0; i < _lines.Count; i++)
        {
            Line line = _lines[i];
            if (line.Kind == LineKind.Raw && IsSectionHeader(line.Text, section))
            {
                lastIndexOfSection = i;
            }

            if (
                line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase)
                && string.Equals(line.Key, key, StringComparison.OrdinalIgnoreCase)
            )
            {
                int eq = line.Text.IndexOf('=');
                string prefix = eq < 0 ? line.Text : line.Text[..eq];
                line.Text = prefix + "=" + value;
                return;
            }
        }

        if (lastIndexOfSection < 0)
        {
            _lines.Add(new Line { Text = "", Kind = LineKind.Raw });
            _lines.Add(new Line { Text = "[" + section + "]", Kind = LineKind.Raw });
            _lines.Add(
                new Line
                {
                    Kind = LineKind.KeyValue,
                    Section = section,
                    Key = key,
                    Text = key + "=" + value,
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
            if (line.Kind == LineKind.Raw && IsAnySectionHeader(line.Text))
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
                Text = key + "=" + value,
            }
        );
    }

    public void Remove(string section, string key)
    {
        for (int i = _lines.Count - 1; i >= 0; i--)
        {
            Line line = _lines[i];
            if (
                line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase)
                && string.Equals(line.Key, key, StringComparison.OrdinalIgnoreCase)
            )
            {
                _lines.RemoveAt(i);
            }
        }
    }

    public bool HasSection(string section) =>
        _lines.Any(l => l.Kind == LineKind.Raw && IsSectionHeader(l.Text, section));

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
            if (line.Kind == LineKind.Raw && IsAnySectionHeader(line.Text))
            {
                var name = line.Text.Trim()[1..^1].Trim();
                if (seen.Add(name))
                {
                    yield return name;
                }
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
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Line line in _lines)
        {
            if (
                line.Kind == LineKind.KeyValue
                && string.Equals(line.Section, section, StringComparison.OrdinalIgnoreCase)
                && seen.Add(line.Key)
            )
            {
                int eq = line.Text.IndexOf('=');
                yield return new(line.Key, eq < 0 ? "" : line.Text[(eq + 1)..].Trim());
            }
        }
    }

    public void Save(string path)
    {
        File.WriteAllLines(path, _lines.Select(l => l.Text));
        Path = path;
    }

    private static bool IsAnySectionHeader(string text)
    {
        string trimmed = text.Trim();
        return trimmed.StartsWith("[") && trimmed.EndsWith("]") && trimmed.Length > 2;
    }

    private static bool IsSectionHeader(string text, string section)
    {
        return IsAnySectionHeader(text)
            && string.Equals(text.Trim()[1..^1].Trim(), section, StringComparison.OrdinalIgnoreCase);
    }
}
