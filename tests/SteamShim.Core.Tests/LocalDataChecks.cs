using System.Diagnostics;
using SteamShim;

partial class Program
{
    static void TestLocalData(string root)
    {
        TestIniRoundTrip(root);
        TestIniSyntax();
        TestStorageDirectoryRecovery(root);
        TestSharedQuota(root);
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

    static void TestStorageDirectoryRecovery(string root)
    {
        var path = Path.Combine(root, "vanished-saves");
        var storage = new LocalStorage(path);
        Directory.Delete(path);
        Check(
            storage.Files().Length == 0
                && storage.AvailableBytes() == LocalStorage.QuotaBytes
                && !Directory.Exists(path),
            "enumerating a missing save folder is read-only and reports no occupied bytes"
        );
        Check(
            storage.Write("nested/save.dat", [7, 8]) && storage.Size("nested/save.dat") == 2,
            "a write can restore a missing storage root"
        );

        var occupied = Path.Combine(root, "blocked-saves");
        File.WriteAllText(occupied, "keep");
        var blocked = new LocalStorage(occupied);
        Check(
            blocked.Files().Length == 0
                && blocked.AvailableBytes() == 0
                && !blocked.Write("one", [1])
                && File.ReadAllText(occupied) == "keep",
            "a file occupying a save folder remains untouched"
        );
        var nestedRoot = Path.Combine(occupied, "parent", "saves") + Path.DirectorySeparatorChar;
        var nested = new LocalStorage(nestedRoot);
        Check(
            nested.AvailableBytes() == 0
                && nested.Files().Length == 0
                && !nested.Write("one", [1])
                && File.ReadAllText(occupied) == "keep",
            "a file blocking a parent folder cannot have free quota"
        );
        File.Delete(occupied);
        Check(
            nested.AvailableBytes() == LocalStorage.QuotaBytes
                && !Directory.Exists(nestedRoot)
                && nested.Write("one", [2])
                && nested.AvailableBytes() == LocalStorage.QuotaBytes - 1,
            "after repair only a write creates the missing parents"
        );
        Check(
            blocked.Write("one", [1]) && blocked.Exists("one"),
            "repair makes the same storage usable again"
        );
    }

    static void TestSharedQuota(string root)
    {
        var first = new LocalStorage(Path.Combine(root, "quota-shared"));
        var second = new LocalStorage(first.Root + Path.DirectorySeparatorChar);
        var chunk = new byte[1024 * 1024];
        using (var large = File.Create(Path.Combine(first.Root, "external")))
            large.SetLength((long)LocalStorage.QuotaBytes - chunk.Length);
        using var start = new Barrier(2);
        bool Write(LocalStorage storage, string name)
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Timed out waiting for second writer");
            return storage.Write(name, chunk);
        }
        var a = Task.Factory.StartNew(() => Write(first, "one"), TaskCreationOptions.LongRunning);
        var b = Task.Factory.StartNew(() => Write(second, "two"), TaskCreationOptions.LongRunning);
        Task.WaitAll(a, b);
        Check(
            a.Result != b.Result
                && first.Exists("one") != second.Exists("two")
                && first.AvailableBytes() == 0,
            "two instances sharing one folder cannot both reserve the last free megabyte"
        );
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
        foreach (
            var invalid in new[]
            {
                "../a",
                "a//b",
                @"a\.\b",
                "C:relative",
                " ",
                "name.",
                "folder /file",
                "folder./file",
                "file ",
            }
        )
        {
            ExpectException<ArgumentException>(() => saves.Exists(invalid), $"reject path {invalid}");
        }
        var quota = new LocalStorage(Path.Combine(root, "quota"));
        quota.Write("file", [1, 2]);
        using (var large = File.Create(Path.Combine(quota.Root, "external")))
            large.SetLength((long)LocalStorage.QuotaBytes - 3);
        Check(
            quota.AvailableBytes() == 1 && quota.Write("file", [3, 4, 5]),
            "overwrites count only file growth"
        );
        Check(
            !quota.Write("file", [6, 7, 8, 9]) && quota.Size("file") == 3 && quota.AvailableBytes() == 0,
            "over-quota replacement leaves prior bytes intact"
        );
        var replacement = quota.OpenStream("file");
        try
        {
            var original = new byte[3];
            Check(
                !quota.WriteStream(replacement, [9, 8, 7, 6])
                    && quota.Read("file", original) == 3
                    && original.AsSpan().SequenceEqual(new byte[] { 3, 4, 5 })
                    && quota.AvailableBytes() == 0,
                "a rejected first stream chunk preserves an existing save"
            );
            Check(
                quota.WriteStream(replacement, [])
                    && quota.WriteStream(replacement, [7])
                    && quota.AvailableBytes() == 2
                    && quota.Size("file") == 1
                    && quota.Read("file", original) == 1
                    && original[0] == 7,
                "successful replacement trims the old tail and credits only the original bytes"
            );
            Check(
                quota.WriteStream(replacement, [8, 9]) && !quota.WriteStream(replacement, [10]),
                "later chunks append without double credit"
            );
        }
        finally
        {
            quota.CloseStream(replacement);
        }
        var unopened = quota.OpenStream("file");
        quota.CloseStream(unopened);
        Check(
            File.ReadAllBytes(Path.Combine(quota.Root, "file")).SequenceEqual(new byte[] { 7, 8, 9 }),
            "opening and closing a stream without data preserves the existing save"
        );
        var chunk = quota.OpenStream("chunk");
        try
        {
            Check(!quota.WriteStream(chunk, [1]), "stream cannot grow beyond the quota");
            Check(
                quota.Delete("file") && quota.WriteStream(chunk, [1, 2, 3]),
                "deleting a file frees storage"
            );
            Check(
                quota.AvailableBytes() == 0 && !quota.WriteStream(chunk, [4]),
                "stream quota tracks flushed chunks"
            );
            var other = new LocalStorage(quota.Root + Path.DirectorySeparatorChar);
            Check(
                other.AvailableBytes() == 0 && !other.Write("extra", [1]),
                "a second instance counts a flushed open file against the same quota"
            );
            var executable = Environment.ProcessPath
                ?? throw new InvalidOperationException("Missing test host path.");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = quota.Root,
            };
            // Support both dotnet run (apphost) and dotnet <test assembly>.
            if (
                Path.GetFileNameWithoutExtension(executable)
                    .Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            )
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("--check-shared-quota");
            using var peer = Process.Start(start)
                ?? throw new InvalidOperationException("Missing test process.");
            Check(
                peer.WaitForExit(30000) && peer.ExitCode == 0,
                "a separate test process sees the flushed size while the stream remains open"
            );
        }
        finally
        {
            quota.CloseStream(chunk);
        }
        Check(quota.Size("chunk") == 3, "rejected chunk leaves prior bytes intact");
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
            saves.WriteStream(stream, [])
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
