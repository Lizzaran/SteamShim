using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;

public sealed partial class ShellTests
{
    [TestMethod]
    public void CheckIni()
    {
        var file = Path.Combine(root.FullName, "sample.ini");
        const string input = "; Grüße\r\n[General]\nName=Elise\r\nMode=dark";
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
        unrepresentable.Set("General", "Name", "東京");
        var before = File.ReadAllBytes(file);
        Throws<EncoderFallbackException>(() => unrepresentable.Save(file), "reject lossy re-encoding");
        Check(File.ReadAllBytes(file).SequenceEqual(before), "failed encoding preserves original");
        Check(
            IniDocument.Parse("\uFEFF [General]\nName=Elise").Get("general", "name") == "Elise",
            "BOM and whitespace"
        );
        Check(IniSchema.FromIni("ON") && !IniSchema.FromIni("off"), "editor handles legacy boolean spelling");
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

        using var start = new Barrier(2);
        bool TrySave(IniFile ini)
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Concurrent writers did not start.");
            }
            try
            {
                ini.Save(file);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        var results = await Task.WhenAll(Task.Run(() => TrySave(left)), Task.Run(() => TrySave(right)));
        Check(results[0] != results[1], "exactly one competing save may succeed");
        Check(
            IniFile.Load(file).Get("General", "Name") == (results[0] ? "left" : "right"),
            "the accepted edit remains on disk"
        );
    }
}
