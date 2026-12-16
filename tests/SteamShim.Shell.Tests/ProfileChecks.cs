using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Profiles;

public sealed partial class ShellTests
{
    [TestMethod]
    public void CheckDesktopProfile()
    {
        var folder = root.CreateSubdirectory("profiles").FullName;
        var path = Path.Combine(folder, "profile.ini");
        var legacy = Path.Combine(folder, "old.gui.json");
        File.WriteAllText(
            legacy,
            """{"Language":"german","BuildId":"7","InstallDir":"","DataDirectory":""}"""
        );
        var profile = Profile.Open(legacy);
        Check(
            profile.Saved.Language == "german" && profile.Saved.Dlc.Length == 0,
            "load existing GUI profile"
        );
        var settings = profile.Saved with
        {
            Arguments = "one two",
            Interfaces = ["Apps", "Friends"],
            Dlc = [new AddOn("12", "A = B")],
        };
        profile.Save(path, settings);
        File.AppendAllText(path, "\n; saved comment\n[Other]\nExtra=value\n");
        var opened = Profile.Open(path);
        Check(opened.Saved.Language == "german" && opened.Saved.Arguments == "one two", "INI preferences");
        Check(opened.Saved.Interfaces.SequenceEqual(settings.Interfaces), "INI interface selections");
        Check(opened.Saved.Dlc.SequenceEqual(settings.Dlc), "INI catalog names");
        opened.Save(path, opened.Saved with { Language = "english", Dlc = [] });
        Check(Profile.Open(path).Saved.Dlc.Length == 0, "removed entries stay removed");
        var text = File.ReadAllText(path);
        Check(
            text.Contains("; saved comment") && text.Contains("Extra=value"),
            "preserve unrelated INI data"
        );
        Throws<IOException>(() => profile.Save(path, settings), "reject outdated INI edits");
        Throws<IOException>(
            () => new Profile(path).Save(path, settings),
            "never replace an unseen game profile"
        );
        Throws<InvalidDataException>(
            () => opened.Save(path, settings with { Dlc = [new("7", "A"), new("007", "B")] }),
            "duplicate add-on IDs"
        );
        Check(File.ReadAllText(path) == text, "rejected profile edits preserved the original");
    }

    [TestMethod]
    public async Task CheckImplicitIniDestination()
    {
        var source = Path.Combine(root.FullName, "copy-source.ini");
        var target = Path.Combine(root.FullName, "copy-target.ini");
        var original = "; keep me\r\n[Main]\r\nLanguage=french\r\n";
        File.WriteAllText(source, original, System.Text.Encoding.Unicode);
        File.WriteAllText(target, "[Main]\nLanguage=italian\n");
        var before = File.ReadAllBytes(target);
        var edit = Profile.Open(source);
        var values = edit.Saved with { Language = "german" };
        var sourceBytes = File.ReadAllBytes(source);
        Throws<IOException>(
            () => edit.Save(source, values, requireNew: true),
            "implicit path cannot replace open INI"
        );
        Check(sourceBytes.SequenceEqual(File.ReadAllBytes(source)), "implicit path preserves open INI");
        Throws<IOException>(
            () => edit.Save(target, values, requireNew: true),
            "unconfirmed target is protected"
        );
        Check(
            edit.Path == source
                && edit.Saved.Language == "french"
                && before.SequenceEqual(File.ReadAllBytes(target)),
            "collision does not retarget editor or replace file"
        );
        File.Delete(target);
        using var start = new ManualResetEventSlim();
        bool Copy(string language)
        {
            var other = Profile.Open(source);
            start.Wait();
            try
            {
                other.Save(target, values with { Language = language }, requireNew: true);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        var first = Task.Run(() => Copy("one"));
        var second = Task.Run(() => Copy("two"));
        start.Set();
        var result = await Task.WhenAll(first, second);
        Check(result[0] != result[1], "only one concurrent creation succeeds");
        var winner = result[0] ? "one" : "two";
        Check(Profile.Open(target).Saved.Language == winner, "losing writer did not replace new file");
        Check(
            File.ReadAllBytes(target).AsSpan().StartsWith(System.Text.Encoding.Unicode.Preamble)
                && File.ReadAllText(target).Contains("; keep me"),
            "new copy preserves existing encoding and comments"
        );
        Check(
            File.ReadAllText(source) == original
                && !Directory.EnumerateFiles(root.FullName, ".atomic-*.tmp").Any(),
            "copy leaves source intact and no temporary files"
        );
    }
}
