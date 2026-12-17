using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;

public sealed partial class ShellTests
{
    [TestMethod]
    public void CheckDefaultSectionRoundTrip()
    {
        var source = new IniDocument();
        source.Set("Display", "Name", "screen");
        source.Set("", "Name", "default");
        var path = Path.Combine(root.FullName, "default-section.ini");
        source.Save(path);
        var editable = IniFile.Load(path);
        Check(
            editable.Get("", "Name") == "default" && editable.Get("Display", "Name") == "screen",
            "an explicit empty header returns to the default section"
        );
        editable.ValidateForEditing();
        Check(
            editable.HasSection("") && editable.Sections().SequenceEqual(new[] { "Display", "" }),
            "the editor lists the explicit default section once"
        );
        editable.Set("Display", "Theme", "dark");
        editable.Set("", "Name", "updated");
        editable.Save(path);
        var reopened = IniDocument.Load(path);
        Check(
            reopened.Get("Display", "Name") == "screen"
                && reopened.Get("Display", "Theme") == "dark"
                && reopened.Get("", "Name") == "updated"
                && reopened.Get("", "Theme") == "",
            "edits next to an empty header remain in the intended section"
        );

        var fresh = IniFile.Parse("[Other]\nx=1");
        fresh.Set("", "x", "2");
        fresh.Save(path);
        var again = IniFile.Load(path);
        Check(
            again.Get("Other", "x") == "1" && again.Get("", "x") == "2",
            "adding a default key to a named section round trips"
        );
        var catalog = IniFile.Parse("[Profile.DLC]\n1=First\n[]\n1=Note\n[Other]\nKey=1");
        catalog.ReplaceSectionValues("Profile.DLC", [KeyValuePair.Create("2", "Second")]);
        Check(
            catalog.ToString() == "[Profile.DLC]\n2=Second\n[]\n1=Note\n[Other]\nKey=1",
            "replacing a catalog preserves keys after the default section marker"
        );
    }

    [TestMethod]
    public void CheckNormalizedDocument()
    {
        var doc = IniDocument.Parse(
            "\uFEFFroot = abc=def\r\n; omitted\n[É]\n Key=one\n[empty]\n[é]\nkEy=two\nname=😀\n"
        );
        Check(
            doc.Section("é").Count == 2 && doc.Get("É", "KEY") == "two",
            "duplicate INI keys keep the last value"
        );
        var expected = new StringBuilder()
            .AppendLine("[]")
            .AppendLine("root=abc=def")
            .AppendLine()
            .AppendLine("[É]")
            .AppendLine("Key=two")
            .AppendLine("name=😀");
        for (int i = 0; i < 2500; i++)
        {
            var value = $" \t{i} = \"quoted\" 雪🪐 ";
            doc.Set("É", $"k{i}", value);
            expected.AppendLine($"k{i}=\" \t{i} = \"\"quoted\"\" 雪🪐 \"");
        }
        expected.AppendLine();
        var bytes = doc.ToUtf8Bytes();
        Check(
            bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(expected.ToString())),
            "normalized bytes preserve ordering, escapes, Unicode and line endings"
        );
        var reloaded = IniDocument.Parse(Encoding.UTF8.GetString(bytes));
        Check(reloaded.ToUtf8Bytes().AsSpan().SequenceEqual(bytes), "normalized INI round trip is stable");
        doc.RemoveSection("É");
        doc.RemoveSection("");
        Check(doc.IsEmpty && doc.ToUtf8Bytes().Length == 0, "empty headers stay omitted");
        Check(reloaded.ToUtf8Bytes().AsSpan().SequenceEqual(bytes), "independent serialization results");
    }

    [TestMethod]
    public void CheckLocalFileListing()
    {
        var path = root.CreateSubdirectory("file-list").FullName;
        var storage = new LocalStorage(path + Path.DirectorySeparatorChar);
        var expected = new List<string> { "A.txt", "a/note", "nested/é/雪.dat", "X/one/two/item", ".hidden" };
        expected.AddRange(Enumerable.Range(0, 100).Select(i => $"set/{i % 5}/file{i}.dat"));
        foreach (var name in expected)
            storage.Write(name, [42]);
        Check(
            storage.Exists(@"X\one/two\item") && storage.Size(@"X/one\two/item") == 1,
            "mixed slash styles refer to the same file"
        );
        foreach (var invalid in new[] { "a//b", @"a\\b", "a/", @"a\.\b", "a/../b" })
            Throws<ArgumentException>(
                () => storage.Exists(invalid),
                "empty and relative segments remain invalid"
            );
        Directory.CreateDirectory(Path.Combine(path, "empty"));
        expected.Sort(StringComparer.Ordinal);
        Check(
            storage.Files().SequenceEqual(expected),
            "recursive listing returns sorted relative file names"
        );
        Check(
            new LocalStorage(path).Files().SequenceEqual(expected),
            "both root spellings yield the same list"
        );
        var snapshot = storage.Files();
        File.WriteAllText(Path.Combine(path, "external"), "test");
        File.Delete(Path.Combine(path, "A.txt"));
        expected.Remove("A.txt");
        expected.Add("external");
        expected.Sort(StringComparer.Ordinal);
        Check(storage.Files().SequenceEqual(expected), "listing picks up external additions and removals");
        Check(
            snapshot.Contains("A.txt") && !snapshot.Contains("external"),
            "previous listing remains independent"
        );
        var stream = storage.OpenStream("nested/live");
        try
        {
            storage.WriteStream(stream, [1, 2, 3]);
            var buffer = new byte[4];
            Check(
                storage.Files().Contains("nested/live")
                    && storage.Read("nested/live", buffer, 1) == 2
                    && buffer[0] == 2
                    && buffer[1] == 3,
                "active streams remain visible and readable"
            );
        }
        finally
        {
            storage.CloseStream(stream);
        }
    }

    [TestMethod]
    public async Task CheckConcurrentLocalFiles()
    {
        var storage = new LocalStorage(root.CreateSubdirectory("parallel-files").FullName);
        var paths = Enumerable.Range(0, 6).Select(n => $"worker{n}/file").ToArray();
        foreach (var path in paths)
            storage.Write(path, []);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Exercise(string path, int worker)
        {
            await start.Task;
            var actual = new byte[2];
            for (byte i = 0; i < 10; i++)
            {
                storage.Write(path, [i, (byte)worker]);
                if (
                    storage.Read(path, actual) != 2
                    || actual[0] != i
                    || actual[1] != worker
                    || !storage.Files().SequenceEqual(paths)
                )
                    return false;
            }
            return true;
        }

        var tasks = paths.Select(Exercise).ToArray();
        start.SetResult();
        Check((await Task.WhenAll(tasks)).All(ok => ok), "concurrent file writes, reads and listings agree");
    }

    [TestMethod]
    public void CheckChangedDocuments()
    {
        var dir = root.CreateSubdirectory("change-tracking").FullName;
        var stats = Path.Combine(dir, "Stats.ini");
        var achievements = Path.Combine(dir, "Achievements.ini");
        const string original = "; keep me\n[Stats]\nx=6\n";
        const string notes = "; no entries\n";
        File.WriteAllText(stats, original);
        File.WriteAllText(achievements, notes);
        var state = new LocalStats(dir);
        state.StoreIfChanged();
        Check(
            File.ReadAllText(stats) == original && File.ReadAllText(achievements) == notes,
            "opening and conditionally saving preserves both files unchanged"
        );
        state.SetInt("X", 6);
        state.SetAchievement("missing", false);
        state.StoreIfChanged();
        Check(
            File.ReadAllText(stats) == original && File.ReadAllText(achievements) == notes,
            "equal value and missing section produce no changes"
        );
        state.SetInt("x", 7);
        state.StoreIfChanged();
        Check(
            new LocalStats(dir).GetInt("x") == 7 && File.ReadAllText(achievements) == notes,
            "only the changed document is saved"
        );
        File.WriteAllText(stats, "[Stats]\nx=99\n");
        state.StoreIfChanged();
        Check(new LocalStats(dir).GetInt("x") == 99, "conditional save leaves external edits alone");
        state.Store();
        Check(
            new LocalStats(dir).GetInt("x") == 99 && state.LastSaveError?.Contains("Stats.ini") == true,
            "explicit save reports a conflict and preserves the external change"
        );
        File.Delete(stats);
        File.Delete(achievements);
        state.StoreIfChanged();
        Check(
            new LocalStats(dir).GetInt("x") == 7 && File.Exists(achievements),
            "conditional save restores missing documents"
        );
        state.Reset(true);
        state.StoreIfChanged();
        Check(new FileInfo(stats).Length == 0, "reset clears existing values");
        File.WriteAllText(stats, notes);
        File.WriteAllText(achievements, notes);
        state.Reset(true);
        state.StoreIfChanged();
        Check(
            File.ReadAllText(stats) == notes && File.ReadAllText(achievements) == notes,
            "reset of already empty documents leaves external edits intact"
        );
    }

    [TestMethod]
    public async Task CheckStorageSnapshotDuringReplacement()
    {
        var path = root.CreateSubdirectory("snapshot").FullName;
        var storage = new LocalStorage(path);
        var pending = Path.Combine(path, "staged.tmp");
        using var started = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        Task<string[]> listing;
        // Hold the writer reservation on this thread until the replacement is visible.
        using (AtomicFile.AcquireStorageWriter(path + Path.DirectorySeparatorChar))
        {
            File.WriteAllText(pending, "content");
            listing = Task.Factory.StartNew(
                () =>
                {
                    started.Set();
                    try
                    {
                        return storage.Files();
                    }
                    finally
                    {
                        finished.Set();
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            Check(started.Wait(TimeSpan.FromSeconds(10)), "reader started on its own thread");
            Check(!finished.Wait(TimeSpan.FromMilliseconds(150)), "a listing waits for the writer");
            File.Move(pending, Path.Combine(path, "save.dat"));
        }
        Check((await listing).SequenceEqual(["save.dat"]), "storage only lists the final file");
    }

    [TestMethod]
    public void CheckConflictSurvivesConditionalSave()
    {
        foreach (var name in new[] { "Stats.ini", "Achievements.ini" })
        {
            var dir = root.CreateSubdirectory("conflict-" + name).FullName;
            var state = new LocalStats(dir);
            state.SetInt("score", 10);
            state.SetAchievement("local", true, 11);
            state.Store();
            var conflict = Path.Combine(dir, name);
            var otherName = name == "Stats.ini" ? "Achievements.ini" : "Stats.ini";
            var other = Path.Combine(dir, otherName);
            var original = File.ReadAllBytes(conflict);
            const string external = "; changed in another editor\n";
            File.WriteAllText(conflict, external);
            state.Store();
            Check(state.LastSaveError?.Contains(name) == true, "an explicit store detects a conflict");
            File.WriteAllText(other, external);
            state.StoreIfChanged();
            Check(
                state.LastSaveError?.Contains(name) == true
                    && !state.LastSaveError.Contains(otherName)
                    && File.ReadAllText(conflict) == external
                    && File.ReadAllText(other) == external,
                "the conflict stays visible and a clean sibling is not retried"
            );
            File.WriteAllBytes(conflict, original);
            state.StoreIfChanged();
            Check(
                state.LastSaveError == null
                    && File.ReadAllBytes(conflict).SequenceEqual(original)
                    && File.ReadAllText(other) == external,
                "only the resolved conflict is retried"
            );
        }
    }

    [TestMethod]
    public void CheckSaveRetry()
    {
        var dir = root.CreateSubdirectory("retry-documents").FullName;
        var state = new LocalStats(dir);
        var path = Path.Combine(dir, "Stats.ini");
        Directory.CreateDirectory(path);
        state.SetInt("value", 8);
        state.SetAchievement("test", true, 42);
        state.StoreIfChanged();
        Check(state.LastSaveError?.Contains("Stats.ini") == true, "failed save is reported");
        Check(
            new LocalStats(dir).GetAchievement("test") == (true, 42u),
            "other document survives a failed save"
        );
        Directory.Delete(path);
        state.StoreIfChanged();
        Check(
            state.LastSaveError == null && new LocalStats(dir).GetInt("value") == 8,
            "retry succeeds without another edit"
        );
        state.SetAchievement("test", false);
        state.StoreIfChanged();
        Check(!new LocalStats(dir).GetAchievement("test").Unlocked, "deleting an existing section persists");
        Check(!Directory.EnumerateFiles(dir, "*.tmp").Any(), "retry leaves no staged file");
    }
}
