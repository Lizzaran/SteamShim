using System.Text;
using SteamShim;

partial class Program
{
    static void TestPersistenceImprovements(string root)
    {
        var originalDirectory = Environment.CurrentDirectory;
        LocalStats relative;
        try
        {
            Directory.SetCurrentDirectory(root);
            relative = new LocalStats("relative-stats");
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
        }
        relative.SetInt("value", 7);
        relative.Store();
        Check(
            new LocalStats(Path.Combine(root, "relative-stats")).GetInt("value") == 7,
            "relative storage paths remain anchored after a working-directory change"
        );
        var directory = Path.Combine(root, "save-retry");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "Achievements.ini"), "[unicode]\nAchieved=yeſ\n");
        var stats = new LocalStats(directory);
        Check(
            !stats.GetAchievement("unicode").Unlocked,
            "flag parsing retains invariant-lowercase semantics"
        );
        stats.SetInt("score", 1);
        stats.Store();
        Check(stats.LastSaveError is null, "initial save succeeds");
        var path = Path.Combine(directory, "Stats.ini");
        File.WriteAllText(path, "[Stats]\nscore=999\n");
        stats.Store();
        Check(
            new LocalStats(directory).GetInt("score") == 999
                && stats.LastSaveError?.Contains("Stats.ini") == true,
            "Store reports a conflict and preserves external edits"
        );
        stats = new LocalStats(directory);
        using (var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            stats.StoreIfChanged();
            Check(stats.LastSaveError is null, "unchanged documents need no replacement");
            stats.SetInt("score", 2);
            stats.SetAchievement("saved", true, 123);
            stats.Store();
            Check(
                stats.LastSaveError?.Contains("Stats.ini", StringComparison.Ordinal) == true,
                "failed document is diagnosed"
            );
            Check(
                new LocalStats(directory).GetAchievement("saved") == (true, 123u),
                "second document still persists"
            );
        }
        stats.Store();
        Check(
            stats.LastSaveError is null && new LocalStats(directory).GetInt("score") == 2,
            "failed save retries without another mutation"
        );
        var flushed = Path.Combine(directory, "flushed.bin");
        AtomicFile.Write(flushed, [1, 2, 3], flushToDisk: true);
        Check(
            File.ReadAllBytes(flushed).AsSpan().SequenceEqual(new byte[] { 1, 2, 3 }),
            "explicit content flush preserves data"
        );
        var longName = Path.Combine(directory, new string('s', 240) + ".dat");
        AtomicFile.Write(longName, [4, 5]);
        Check(
            File.ReadAllBytes(longName).AsSpan().SequenceEqual(new byte[] { 4, 5 }),
            "valid long target names do not lengthen the temporary filename"
        );
        Check(!Directory.EnumerateFiles(directory, "*.tmp").Any(), "temporary files are cleaned up");
        var storage = new LocalStorage(Path.Combine(root, "writer-index"));
        var first = storage.OpenStream("a");
        var second = storage.OpenStream("b");
        storage.WriteStream(first, [1]);
        storage.WriteStream(second, [2]);
        var data = new byte[1];
        Check(storage.Read("b", data) == 1 && data[0] == 2, "writer index supports multiple paths");
        storage.CloseStream(first);
        storage.CloseStream(second);
        using (
            var external = File.Open(
                Path.Combine(storage.Root, "a"),
                FileMode.Open,
                FileAccess.Write,
                FileShare.ReadWrite
            )
        )
        {
            ExpectException<IOException>(
                () => storage.Read("a", data),
                "closing a writer removes its relaxed sharing entry"
            );
        }
        _ = storage.Files();
        File.WriteAllBytes(Path.Combine(storage.Root, "external"), []);
        Check(storage.Files().Contains("external"), "fresh enumeration sees external changes");
    }

    static void TestSchemaSnapshots(string root)
    {
        var source = new TaskCompletionSource<ReadOnlyMemory<byte>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var catalog = new SchemaCatalog(() => source.Task);
        Check(
            catalog.IsLoading
                && !catalog.TryGetSnapshot(out var pendingStats, out var pendingAchievements)
                && pendingStats.Count == 0
                && pendingAchievements.Count == 0,
            "explicit snapshot polling does not wait for an unfinished load"
        );
        IReadOnlyList<string>? observed = null;
        Exception? readerFailure = null;
        var reader = new Thread(() =>
        {
            try
            {
                observed = catalog.Stats;
            }
            catch (Exception error)
            {
                readerFailure = error;
            }
        })
        {
            IsBackground = true,
        };
        reader.Start();
        var waiting = SpinWait.SpinUntil(
            () => (reader.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0 || !reader.IsAlive,
            TimeSpan.FromSeconds(5)
        );
        Check(waiting && reader.IsAlive, "existing schema getters retain wait-for-load semantics");
        source.SetResult(
            Encoding.UTF8.GetBytes(
                """{"game":{"availableGameStats":{"stats":[{"name":"score"}],"achievements":[{"name":"a","displayName":"first"},{"name":"a","displayName":"second"}]}}}"""
            )
        );
        catalog.Completion.GetAwaiter().GetResult();
        Check(
            reader.Join(TimeSpan.FromSeconds(5))
                && readerFailure is null
                && observed?.SequenceEqual(new[] { "score" }) == true,
            "waiting getter receives the completed data"
        );
        Check(
            !catalog.IsLoading && catalog.LastError is null && catalog.Stats.SequenceEqual(new[] { "score" }),
            "completed schema is published"
        );
        Check(catalog.Attribute("a", "name") == "first", "name index keeps the first duplicate");
        Check(
            catalog.TryGetSnapshot(out var readyStats, out var readyAchievements)
                && readyStats.Count == 1
                && readyAchievements.Count == 2,
            "ready snapshot publishes both lists together"
        );
        var failed = new SchemaCatalog(() =>
            Task.FromException<ReadOnlyMemory<byte>>(new HttpRequestException("do-not-retain"))
        );
        failed.Completion.GetAwaiter().GetResult();
        Check(
            failed.Stats.Count == 0
                && failed.LastError is { } error
                && !error.Contains("do-not-retain", StringComparison.Ordinal),
            "failure diagnostics omit request details"
        );
        Check(!failed.TryGetSnapshot(out _, out _), "failed loads are not reported as ready");
        var unconfigured = new SchemaCatalog(new FixConfiguration());
        unconfigured.Completion.GetAwaiter().GetResult();
        Check(
            unconfigured.LastError == "SteamWebApiKey is not configured.",
            "missing credentials cause no download"
        );
        var file = Path.Combine(root, "utf16-schema.json");
        File.WriteAllText(
            file,
            """{"game":{"availableGameStats":{"stats":[{"name":"BOM"}]}}}""",
            Encoding.Unicode
        );
        var ini = new IniDocument();
        ini.Set("Reconstruction", "SchemaCache", file);
        var unicode = new SchemaCatalog(new FixConfiguration { SourceDirectory = root, SourceIni = ini });
        Check(
            unicode.Stats.SequenceEqual(new[] { "BOM" }),
            "local cache preserves BOM-based encoding support"
        );
    }
}
