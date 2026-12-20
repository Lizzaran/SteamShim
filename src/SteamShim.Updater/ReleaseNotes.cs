using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace SteamShim.Updater;

// Format the small Markdown subset used in our releases. All content stays inert text,
// including HTML and links. The window owns the one link to the release on GitHub.
internal static partial class ReleaseNotes
{
    [GeneratedRegex(@"\*\*[^*]+\*\*|`[^`]+`")]
    private static partial Regex InlineMarkup();

    internal static void Display(SelectableTextBlock target, string notes)
    {
        if (notes.Length == 0)
            notes = "No release notes were provided.";
        if (notes.Length > 24000)
            notes = notes[..24000] + "\n\nRead the remaining notes on GitHub.";
        var content = new InlineCollection();
        var first = true;
        foreach (var line in notes.ReplaceLineEndings("\n").Split('\n'))
        {
            if (!first)
                content.Add(new LineBreak());
            first = false;
            if (line.StartsWith('#') && line.TrimStart('#').StartsWith(' '))
            {
                content.Add(
                    new Run(line.TrimStart('#').TrimStart())
                    {
                        FontWeight = FontWeight.SemiBold,
                        FontSize = 16,
                        Foreground = Brushes.White,
                    }
                );
                continue;
            }

            var text =
                line.StartsWith("- ", StringComparison.Ordinal)
                || line.StartsWith("* ", StringComparison.Ordinal)
                    ? "•  " + line[2..]
                    : line;
            var offset = 0;
            foreach (var match in InlineMarkup().EnumerateMatches(text))
            {
                if (match.Index > offset)
                    content.Add(new Run(text[offset..match.Index]));
                var token = text.Substring(match.Index, match.Length);
                content.Add(
                    token[0] == '*'
                        ? new Run(token[2..^2])
                        {
                            FontWeight = FontWeight.SemiBold,
                            Foreground = Brushes.White,
                        }
                        : new Run(token[1..^1])
                        {
                            FontFamily = "Consolas",
                            Foreground = Brush.Parse("#C6BDFF"),
                        }
                );
                offset = match.Index + match.Length;
            }
            if (offset < text.Length)
                content.Add(new Run(text[offset..]));
        }
        target.Inlines = content;
    }
}
