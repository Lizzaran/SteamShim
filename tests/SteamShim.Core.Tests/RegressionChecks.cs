using SteamShim;

partial class Program
{
    static void TestRegressions(string root)
    {
        Check(
            LocalWorkshop.SumFileSizes([3L * 1024 * 1024 * 1024, 17]) == 3UL * 1024 * 1024 * 1024 + 17,
            "workshop size accounting retains 64-bit file lengths"
        );
        ExpectException<OverflowException>(
            () => LocalWorkshop.SumFileSizes([long.MaxValue, long.MaxValue, 2]),
            "workshop totals cannot wrap"
        );

        var storage = new LocalStorage(Path.Combine(root, "file-races"));
        Check(
            storage.Size64("missing") == 0 && storage.Timestamp("missing") == 0,
            "missing metadata returns zero"
        );
        var racePath = Path.Combine(storage.Root, "racy.bin");
        var writer = Task.Run(() =>
        {
            for (int index = 0; index < 500; index++)
            {
                try
                {
                    File.WriteAllBytes(racePath, [1]);
                    File.Delete(racePath);
                }
                catch (IOException)
                { /* Another open reader may deny replacement. */
                }
            }
        });
        var reader = Task.Run(() =>
        {
            var bytes = new byte[1];
            for (int index = 0; index < 1500; index++)
            {
                try
                {
                    storage.Read("racy.bin", bytes);
                    _ = storage.Size("racy.bin");
                    _ = storage.Timestamp("racy.bin");
                }
                catch (IOException error)
                    when (error is not FileNotFoundException and not DirectoryNotFoundException)
                {
                    // Sharing errors remain visible; only disappearance is an empty result.
                }
            }
        });
        Check(
            Task.WaitAll([writer, reader], TimeSpan.FromSeconds(15)),
            "external file changes do not escape as missing-file errors"
        );

        var callbacks = new CallbackDispatcher();
        var boards = new LocalLeaderboards(callbacks);
        boards.Create("first", 1, 1);
        var mutate = Task.Run(() =>
        {
            for (int index = 0; index < 500; index++)
            {
                boards.Create("b" + index, 1, 1);
                boards.Download(1338);
            }
        });
        var query = Task.Run(() =>
        {
            for (int index = 0; index < 3000; index++)
            {
                _ = boards.Find(1338);
                _ = boards.Entry(ulong.MaxValue, 0);
            }
        });
        Check(
            Task.WaitAll([mutate, query], TimeSpan.FromSeconds(15)),
            "leaderboard lookups and enumeration tolerate concurrent writes"
        );

        var schema = Path.Combine(root, "runtime-schema.json");
        File.WriteAllText(schema, "{}");
        var ini = new IniDocument();
        // [Storage] is the current section name; the other two schema-cache
        // checks keep [Reconstruction] to prove the legacy fallback path.
        ini.Set("Storage", "SchemaCache", schema);
        var configuration = new FixConfiguration { SourceDirectory = root, SourceIni = ini };
        var originalDirectory = Environment.CurrentDirectory;
        FixRuntime runtime;
        try
        {
            Directory.SetCurrentDirectory(root);
            runtime = new FixRuntime(configuration, "runtime-relative");
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
        }
        var handle = runtime.Inventory.Create(runtime.Callbacks, [1]);
        runtime.Inventory.SetProperty((ulong)handle, 1, "note", "local");
        runtime.Inventory.Submit(runtime.Callbacks, (ulong)handle);
        Check(
            File.Exists(Path.Combine(runtime.DataDirectory, "inventory.json")),
            "runtime persistence uses the anchored data directory"
        );
    }
}
