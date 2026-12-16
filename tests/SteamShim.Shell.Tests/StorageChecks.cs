using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Profiles;

public sealed partial class ShellTests
{
    [TestMethod]
    public void CheckProfileEncoding()
    {
        var file = Path.Combine(root.FullName, "encoding.gui.json");
        const string text = """{"Language":"Grüße 世界"}""";
        foreach (var encoding in UnicodeEncodings)
        {
            File.WriteAllText(file, text, encoding);
            Check(Profile.Open(file).Saved.Language == "Grüße 世界", "valid profile " + encoding.WebName);
            var bytes = File.ReadAllBytes(file);
            int offset = encoding.GetPreamble().Length + encoding.GetByteCount("{\"Language\":\"");
            // Corrupt one character within the string while keeping the JSON delimiters intact.
            byte[] invalid = encoding.CodePage switch
            {
                1200 => [0x00, 0xdc],
                1201 => [0xdc, 0x00],
                12000 or 12001 => [0xff, 0xff, 0xff, 0xff],
                _ => [0xff],
            };
            invalid.CopyTo(bytes, offset);
            File.WriteAllBytes(file, bytes);
            Throws<InvalidDataException>(() => Profile.Open(file), "invalid profile " + encoding.WebName);
            Check(File.ReadAllBytes(file).SequenceEqual(bytes), "preserve malformed text for repair");
        }
    }

    [TestMethod]
    public void CheckOrderedCatalog()
    {
        var path = Path.Combine(root.FullName, "ordered.ini");
        const string prefix = "; first\r\n[Profile.DLC]\n";
        const string middle = "; keep\r\n[Other]\n11=untouched\r\n[profile.dlc]\n";
        const string suffix = "; end\n[Last]\r\nKeep = yes";
        const string original = prefix + "11=one\r\n" + middle + "22 =two\n" + suffix;
        File.WriteAllText(path, original, Encoding.Unicode);
        var editor = Profile.Open(path);
        AddOn[] ordered = [new("22", "two"), new("33", ""), new("11", "quoted \"x\" = value")];
        editor.Save(path, editor.Saved with { Dlc = ordered });
        var text = File.ReadAllText(path);
        Check(
            File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.Unicode.Preamble),
            "catalog retains UTF-16 BOM"
        );
        Check(
            text.StartsWith(prefix + "22 =two\r\n" + middle) && text.EndsWith(suffix),
            "reorder preserves comments, spelling, other sections and line endings"
        );
        Check(
            Profile.Open(path).Saved.Dlc.SequenceEqual(ordered),
            "reopen preserves replaced list order and names"
        );
        editor.Save(path, editor.Saved with { BuildId = "17" });
        Check(File.ReadAllText(path).StartsWith(text), "independent edit leaves catalog intact");
        var before = File.ReadAllBytes(path);
        Throws<InvalidDataException>(
            () => editor.Save(path, editor.Saved with { Dlc = [new("4", "bad\nline")] }),
            "invalid multiline title rejected"
        );
        Check(File.ReadAllBytes(path).SequenceEqual(before), "invalid change leaves original bytes intact");
        editor.Saved.Dlc[0] = new("22", "Updated");
        editor.Save(path, editor.Saved);
        Check(
            Profile.Open(path).Saved.Dlc[0].Name == "Updated",
            "reused arrays are compared to the last saved contents"
        );

        var source = IniFile.Parse(original);
        var copy = source.Copy();
        copy.Set("Other", "11", "edited");
        copy.ReplaceSectionValues("Profile.DLC", [KeyValuePair.Create("11", "changed")]);
        Check(
            source.ToString() == original && copy.Section("Profile.DLC").Single().Value == "changed",
            "editing a copy leaves original lines unchanged"
        );

        var many = Enumerable
            .Range(1, 2500)
            .Reverse()
            .Select(i => new AddOn(i.ToString(), $"Entry {i}"))
            .ToArray();
        editor.Save(path, editor.Saved with { Dlc = many });
        Check(Profile.Open(path).Saved.Dlc.SequenceEqual(many), "large replacement retains requested order");
        editor.Save(path, editor.Saved with { Dlc = [] });
        Check(
            Profile.Open(path).Saved.Dlc.Length == 0 && File.ReadAllText(path).Contains(middle + suffix),
            "clearing a large list retains adjacent sections"
        );
    }

    [TestMethod]
    public async Task CheckParallelProfileSaves()
    {
        var file = Path.Combine(root.FullName, "concurrent.gui.json");
        new Profile().Save(file, new Preferences { Arguments = new string('x', 64000) });
        var first = Profile.Open(file);
        var second = Profile.Open(file);
        using var start = new Barrier(2);
        bool TrySave(Profile editor, string name)
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Concurrent writers did not start.");
            try
            {
                editor.Save(file, editor.Saved with { Language = name });
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        var results = await Task.WhenAll(
            Task.Run(() => TrySave(first, "one")),
            Task.Run(() => TrySave(second, "two"))
        );
        Check(results[0] != results[1], "exactly one JSON profile save succeeds");
        Check(Profile.Open(file).Saved.Language == (results[0] ? "one" : "two"), "winning JSON edit on disk");
        var stale = results[0] ? second : first;
        var alias = Path.Combine(root.FullName, ".", Path.GetFileName(file));
        Throws<IOException>(
            () => stale.Save(alias, stale.Saved),
            "alternate spelling cannot bypass stale edit check"
        );
    }
}
