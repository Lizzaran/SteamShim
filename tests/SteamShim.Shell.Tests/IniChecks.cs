using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;

public sealed partial class ShellTests
{
    [TestMethod]
    public void CheckLegacyEncodingAfterEdit()
    {
        var file = Path.Combine(root.FullName, "legacy.ini");
        var legacy = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        // The last non-UTF-8 byte is in a different entry from the ambiguous byte pair.
        const string text = "[User]\r\nNote=\u00c2\u00a9\r\nLanguage=Café\r\n";
        File.WriteAllBytes(file, legacy.GetBytes(text));
        var doc = IniFile.Load(file);
        var note = doc.Get("User", "Note");
        Check(note == "\u00c2\u00a9", "read legacy characters literally");
        doc.SetValue("User", "Language", "english");
        // A sharing conflict during replacement can surface as access denied on Windows.
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                doc.Save(file);
                Assert.Fail("Locked destination must block the encoding transition.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Check(
                    !Directory.EnumerateFiles(root.FullName, ".atomic-*.tmp").Any(),
                    "the rejected replacement leaves no temporary file"
                );
            }
        }
        Check(
            File.ReadAllBytes(file).SequenceEqual(legacy.GetBytes(text)),
            "failed transition leaves bytes intact"
        );
        doc.SetValue("User", "Language", "Japanese あ");
        Throws<EncoderFallbackException>(
            () => doc.Save(file),
            "a failed transition keeps the loaded encoding"
        );
        doc.SetValue("User", "Language", "english");
        doc.Save(file);
        Check(
            File.ReadAllBytes(file).AsSpan().StartsWith(Encoding.UTF8.Preamble),
            "ambiguous legacy text is explicitly marked as Unicode"
        );
        Check(
            IniFile.Load(file).Get("User", "Note") == note
                && IniDocument.Load(file).Get("User", "Note") == note,
            "an unrelated edit cannot change the interpretation of untouched characters"
        );
        doc.SetValue("User", "Language", "Japanese あ");
        doc.Save(file);
        Check(
            IniFile.Load(file).Get("User", "Language") == "Japanese あ"
                && IniFile.Load(file).Get("User", "Note") == note,
            "the successful transition to Unicode is retained by the open editor"
        );
    }

    [TestMethod]
    public void CheckIniReaderParity()
    {
        foreach (
            var source in new[]
            {
                "\uFEFFroot = abc=def\r\n; omitted=yes\n[É]\n Key=one\n[empty]\n[é]\nkEy=two\nname=😀\n",
                "[foo=bar]\r\n[attribute]=\"a \"\"quote\"\"\"\n# ignored=1\n[]\r\nkey=last",
                "\uFEFF\uFEFF [ S ]\n=legacy\nbad\nk=one\rtwo=2\nx=  #literal\n",
            }
        )
        {
            var editor = IniFile.Parse(source);
            var document = IniDocument.Parse(source);
            Check(editor.ToString() == source, "preserve raw lines and line endings");
            foreach (var section in new[] { "", "é", "empty", "foo=bar", "s" })
            {
                var entries = document.Section(section);
                Check(
                    editor.Section(section).SequenceEqual(entries),
                    "same ordered section and duplicate policy"
                );
                foreach (var (key, value) in entries)
                    Check(editor.Get(section, key) == value, "same INI value in both models");
            }
        }
    }

    [TestMethod]
    public void CheckIni()
    {
        var file = Path.Combine(root.FullName, "sample.ini");
        const string input = "; Café\r\n[General]\nName=Elise\r\nMode=dark";
        foreach (
            var encoding in UnicodeEncodings.Append(CodePagesEncodingProvider.Instance.GetEncoding(1252)!)
        )
        {
            File.WriteAllText(file, input, encoding);
            var original = File.ReadAllBytes(file);
            var ini = IniFile.Load(file);
            ini.Save(file);
            Check(original.SequenceEqual(File.ReadAllBytes(file)), $"unchanged {encoding.WebName}");
            ini.Set("General", "Name", "Amélie");
            ini.Save(file);
            Check(
                File.ReadAllText(file, encoding) == input.Replace("Elise", "Amélie"),
                "edit preserves other lines"
            );
        }
        var unrepresentable = IniFile.Load(file);
        unrepresentable.Set("General", "Name", "Tokyo ★");
        var before = File.ReadAllBytes(file);
        Throws<EncoderFallbackException>(() => unrepresentable.Save(file), "reject lossy re-encoding");
        Check(File.ReadAllBytes(file).SequenceEqual(before), "failed encoding preserves original");
        Check(
            IniDocument.Parse("\uFEFF [General]\nName=Elise").Get("general", "name") == "Elise",
            "BOM and whitespace"
        );
        Check(IniSchema.FromIni("ON") && !IniSchema.FromIni("off"), "editor handles legacy boolean spelling");
        foreach (
            var text in new[] { "[Main\nName=A", "[Main]\n =value", "[Main]\nName=a\0b", "[Main]\nName=a\rb" }
        )
            Throws<InvalidDataException>(
                () => IniFile.Parse(text).ValidateForEditing(),
                "malformed header or empty key"
            );
        foreach (var key in new[] { "", "  ", "x=y", "#comment", "name\nother", "name\0other" })
            Throws<ArgumentException>(
                () => unrepresentable.SetValue("General", key, "value"),
                "invalid editor key"
            );
        const string duplicate = "[A]\nk=1\n[a]\nK=2";
        Check(
            IniFile.Parse(duplicate).Get("A", "k") == "2"
                && IniDocument.Parse(duplicate).Get("A", "k") == "2",
            "both readers use the final value before rejecting ambiguous edits"
        );
        var ambiguous = IniFile.Parse(duplicate);
        Throws<InvalidDataException>(() => ambiguous.SetValue("a", "k", "3"), "ambiguous update");
        Throws<InvalidDataException>(() => ambiguous.Set("a", "k", null), "ambiguous deletion");
        Check(ambiguous.ToString() == duplicate, "no partial mutation on error");
        var opened = IniFile.Load(file);
        File.WriteAllText(file, "external change");
        Throws<IOException>(() => opened.Save(file), "external edits detected");
        Check(File.ReadAllText(file) == "external change", "external edits preserved");
        Throws<InvalidDataException>(
            () => IniFile.Parse("[A]\nk=1\n[a]\nK=2").ValidateForEditing(),
            "ambiguous duplicate"
        );
        Throws<ArgumentException>(() => opened.Set("General", "Name", "A\n[B]"), "no embedded line breaks");
        Check(
            !root.EnumerateFiles(".atomic-*.tmp", SearchOption.AllDirectories).Any(),
            "temporary files cleaned up"
        );
    }

    [TestMethod]
    public async Task CheckParallelIniSaves()
    {
        var file = Path.Combine(root.FullName, "concurrent.ini");
        File.WriteAllText(file, "[General]\nName=original\n;" + new string('x', 128000));
        var left = IniFile.Load(file);
        var right = IniFile.Load(file);
        left.Set("General", "Name", "left");
        right.Set("General", "Name", "right");

        var leftWon = await FirstWriterWonAsync(() => left.Save(file), () => right.Save(file));
        Check(
            IniFile.Load(file).Get("General", "Name") == (leftWon ? "left" : "right"),
            "the accepted edit remains on disk"
        );
    }

    [TestMethod]
    public void CheckCliPreviewKeepsDisabledFlags()
    {
        // The loader's defaults are active ( Options.cs ); an INI value of
        // 'off' disables them. The preview must keep the flag explicit so
        // a command line run without the INI has the same semantics.
        var disabled = IniSchema.BuildCli(
            "SteamShim.Loader.exe",
            "Game.exe",
            dll: "",
            inject: "",
            method: "auto",
            bootstrap: "off",
            spoofParent: "off",
            verify: false,
            debug: false,
            args: "",
            skip: "",
            linger: 5,
            showConsole: false,
            noWait: false,
            log: ""
        );
        Check(
            disabled.Contains("--bootstrap=off", StringComparison.Ordinal)
                && disabled.Contains("--spoof-parent=off", StringComparison.Ordinal),
            "a disabled option stays explicit in the preview"
        );

        var active = IniSchema.BuildCli(
            "SteamShim.Loader.exe",
            "Game.exe",
            dll: "",
            inject: "",
            method: "auto",
            bootstrap: "SteamShim_Attach",
            spoofParent: "explorer.exe",
            verify: false,
            debug: false,
            args: "",
            skip: "",
            linger: 5,
            showConsole: true,
            noWait: false,
            log: ""
        );
        Check(
            active.Contains("--bootstrap=SteamShim_Attach", StringComparison.Ordinal)
                && active.Contains("--spoof-parent=explorer.exe", StringComparison.Ordinal)
                && active.Contains("--show-console", StringComparison.Ordinal),
            "active values keep rendering"
        );
    }
}
