using SteamShim;

partial class Program
{
    static void TestLocalData(string root)
    {
        TestIniRoundTrip(root);
        TestIniSyntax();
        TestStoragePathsAndStreams(root);
        TestStorageRootWithTrailingSeparator(root);
        TestStatsFallbacks(root);
        TestLocalSchemas(root);
    }

    static void TestIniRoundTrip(string root)
    {
        var ini = IniDocument.Parse(
            " root = x=y\n; ignore\n\uFEFF[ MIXED ]\nFlag = yes\nflag=on\n# ignored\n[Empty]\n"
        );
        Check(ini.Get("", "ROOT") == "x=y", "first equals sign separates an unsectioned value");
        Check(
            ini.Get("mixed", "FLAG") == "on" && ini.Section("Mixed").Count == 1,
            "duplicate keys overwrite without regard to case"
        );
        var path = Path.Combine(root, "roundtrip.ini");
        ini.Save(path);
        var newline = Environment.NewLine;
        var expected = string.Join(newline, "[]", "root=x=y", "", "[MIXED]", "Flag=on", "", "");
        Check(File.ReadAllText(path) == expected, "INI order, spelling and blank lines");
    }

    static void TestStoragePathsAndStreams(string root)
    {
        var saves = new LocalStorage(Path.Combine(root, "files"));
        saves.Write("z/a", [1]);
        saves.Write("a/z", [2]);
        saves.Write("A.txt", []);
        Check(
            saves.Files().SequenceEqual(new[] { "A.txt", "a/z", "z/a" }),
            "ordinal paths with forward slashes"
        );
        foreach (var invalid in new[] { "../a", "a//b", @"a\.\b", "C:relative", " " })
        {
            ExpectException<ArgumentException>(() => saves.Exists(invalid), $"reject path {invalid}");
        }
        var pending = saves.OpenStream("pending");
        try
        {
            saves.WriteStream(pending, [5, 6, 7]);
            Span<byte> partial = stackalloc byte[3];
            Check(
                saves.Read("pending", partial, 1) == 2 && partial[0] == 6 && partial[1] == 7,
                "read a flushed chunk before the writer closes"
            );
            Check(saves.Read("pending", partial, 3) == 0, "an offset at the end returns zero bytes");
        }
        finally
        {
            saves.CloseStream(pending);
        }
        var stream = saves.OpenStream("stream");
        Check(
            !saves.WriteStream(stream, [])
                && saves.WriteStream(stream, [1])
                && saves.CloseStream(stream)
                && !saves.CloseStream(stream)
                && !saves.WriteStream(stream, [2]),
            "stream lifetime and empty write"
        );
    }

    static void TestStorageRootWithTrailingSeparator(string root)
    {
        var directory = Path.Combine(root, "saves");
        var path = directory + Path.DirectorySeparatorChar;
        var saves = new LocalStorage(path);
        const string file = "nested/slot.dat";

        Check(saves.Root == Path.GetFullPath(path), "preserve the public storage root");
        // Bound the first lookup so a regression cannot hang the entire test suite.
        var lookup = Task.Run(() => saves.Exists(file));
        Check(
            lookup.Wait(TimeSpan.FromSeconds(5)) && !lookup.Result,
            "missing file under a trailing separator"
        );

        byte[] expected = [1, 2, 3];
        saves.Write(file, expected);
        var bytes = new byte[expected.Length];
        Check(
            saves.Read(file, bytes) == bytes.Length && bytes.SequenceEqual(expected),
            "read and write a nested save under a trailing separator"
        );
        Check(new LocalStorage(directory).Exists(file), "both root spellings resolve the same save");
        ExpectException<ArgumentException>(
            () => saves.Exists("../escape"),
            "reject traversal under a trailing separator"
        );
        Check(saves.Delete(file) && !saves.Exists(file), "delete under a trailing separator");
    }

    static void TestIniSyntax()
    {
        var ini = IniDocument.Parse(
            "\uFEFF\uFEFF[ Ä ]\r\n=empty key\r\nA=first=second # literal\nB=\u3000\n"
                + "bad line\n[foo=bar]\n Name = Grüße 😀\n[ä]\nX=1\rY=2\n"
        );
        Check(ini.Get("ä", "") == "empty key", "the empty key remains valid");
        Check(ini.Get("Ä", "a") == "first=second # literal", "comment markers in values are literal");
        Check(ini.Get("Ä", "B", "missing") == "", "Unicode whitespace trims to an empty value");
        Check(ini.Get("foo=bar", "NAME") == "Grüße 😀", "section syntax takes priority over equals");
        Check(ini.Get("Ä", "X") == "1\rY=2", "only line feeds split INI records");
        Check(ini.Section("Ä").Count == 4, "a repeated section keeps earlier entries");
        Check(IniDocument.Parse("").Get("", "key", "missing") == "missing", "empty document fallback");
    }

    static void TestStatsFallbacks(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "stats-edge")).FullName;
        var statsPath = Path.Combine(directory, "Stats.ini");
        File.WriteAllText(statsPath, "[Stats]\nlarge=2147483648\nbad=1.2.3");
        File.WriteAllText(
            Path.Combine(directory, "Achievements.ini"),
            "[first]\nAchieved=ON\ntimestamp=invalid"
        );
        var stats = new LocalStats(directory);
        Check(
            stats.GetInt("large") == 0 && stats.GetFloat("bad") == 0 && stats.GetFloat("missing") == 0,
            "invalid, missing and out-of-range numbers fall back to zero"
        );
        Check(stats.GetAchievement("FIRST") == (true, 0u), "legacy flags tolerate malformed timestamps");
        stats.SetAchievement("first", false);
        Check(stats.GetAchievement("first") == (false, 0u), "relocking removes the complete section");
        File.Delete(statsPath);
        Directory.CreateDirectory(statsPath);
        stats.SetAchievement("second", true, 123);
        stats.Store();
        Check(
            new LocalStats(directory).GetAchievement("second") == (true, 123u),
            "failure to store stats does not prevent achievement persistence"
        );
    }

    static void TestLocalSchemas(string root)
    {
        SchemaCatalog LoadCache(string json)
        {
            var file = Path.GetRandomFileName();
            File.WriteAllText(Path.Combine(root, file), json);
            var ini = new IniDocument();
            ini.Set("Reconstruction", "SchemaCache", file);
            return new SchemaCatalog(new FixConfiguration { SourceDirectory = root, SourceIni = ini });
        }

        foreach (
            var json in new[]
            {
                "malformed",
                "{}",
                """{"game":{}}""",
                """{"game":{"availableGameStats":{}}}""",
            }
        )
        {
            var empty = LoadCache(json);
            Check(empty.Stats.Count == 0 && empty.Achievements.Count == 0, "missing or malformed cache");
        }
        var statsOnly = LoadCache(
            """{"game":{"availableGameStats":{"stats":[{},{"name":null},{"name":"A"}]}}}"""
        );
        Check(
            statsOnly.Stats.SequenceEqual(new[] { "steamshim", "", "A" })
                && statsOnly.Achievements.Count == 0,
            "missing and null names have distinct defaults"
        );
        var achievementsOnly = LoadCache(
            """{"game":{"availableGameStats":{"achievements":[{"name":"a","hidden":-1}]}}}"""
        );
        Check(
            achievementsOnly.Stats.Count == 0
                && achievementsOnly.Attribute("a", "hidden") == "1"
                && achievementsOnly.Attribute("missing", "hidden") == "",
            "independent achievements and nonzero flags"
        );
        var invalid = LoadCache("""{"game":{"availableGameStats":{"stats":{},"achievements":[]}}}""");
        Check(
            invalid.Achievements.Count == 0 && invalid.LastError is not null,
            "invalid array produces a diagnosed empty snapshot"
        );
        var wrongKind = LoadCache("""{"game":{"availableGameStats":{"achievements":[{"hidden":true}]}}}""");
        Check(
            wrongKind.Stats.Count == 0 && wrongKind.LastError is not null,
            "invalid hidden type does not escape through getters"
        );
    }
}
