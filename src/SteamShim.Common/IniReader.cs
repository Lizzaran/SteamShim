namespace SteamShim;

// One lexical pass for both the normalized document and the lossless editor.
// Raw text and delimiters stay available without allocating copies on runtime reads.
internal ref struct IniReader(ReadOnlySpan<char> source)
{
    private ReadOnlySpan<char> remaining = source;
    internal ReadOnlySpan<char> Raw { get; private set; }
    internal string? Ending { get; private set; }
    internal string Section { get; private set; } = "";
    internal bool IsHeader { get; private set; }
    internal bool IsUnrecognized { get; private set; }
    internal string? Key { get; private set; }

    internal bool MoveNext()
    {
        if (remaining.IsEmpty)
            return false;

        var lf = remaining.IndexOf('\n');
        var crlf = lf > 0 && remaining[lf - 1] == '\r';
        Raw = lf < 0 ? remaining : remaining[..(crlf ? lf - 1 : lf)];
        Ending =
            lf < 0 ? null
            : crlf ? "\r\n"
            : "\n";
        remaining = lf < 0 ? default : remaining[(lf + 1)..];

        var text = Raw.Trim().TrimStart('\uFEFF').TrimStart();
        Key = null;
        IsUnrecognized = false;
        IsHeader = text.Length >= 2 && text[0] == '[' && text[^1] == ']';
        if (IsHeader)
            Section = text[1..^1].Trim().ToString();
        else if (!text.IsEmpty && text[0] is not (';' or '#'))
        {
            var equals = text.IndexOf('=');
            // Preserve a legacy empty key on read. Editing such a file requires repair.
            if (equals >= 0)
                Key = text[..equals].Trim().ToString();
            else
                IsUnrecognized = true;
        }
        return true;
    }

    internal static string Value(ReadOnlySpan<char> line) =>
        IniDocument.ReadValue(line[(line.IndexOf('=') + 1)..]);
}
