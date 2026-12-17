using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;

public sealed partial class ShellTests
{
    [TestMethod]
    public async Task CheckLocalCatalog()
    {
        const string schema = """
            {"game":{"availableGameStats":{
                "stats":[{},{"name":null},{"name":"Score 😀"}],
                "achievements":[{"name":"a","displayName":"Size × 2","description":"Description ★","hidden":-1},
                                {"name":"a","displayName":"second"}]
            }}}
            """;
        var file = Path.Combine(root.FullName, "local-schema.json");
        SchemaCatalog Load() => new(() => Task.FromResult(SchemaCatalog.ReadLocalBytes(file)));
        foreach (var encoding in UnicodeEncodings)
        {
            File.WriteAllText(file, schema, encoding);
            var catalog = Load();
            await catalog.Completion;
            Check(
                catalog.TryGetSnapshot(out var stats, out var fields)
                    && fields.Count == 2
                    && stats.SequenceEqual(new[] { "steamshim", "", "Score 😀" }),
                $"schema data preserved for {encoding.WebName}"
            );
            Check(
                catalog.Attribute("a", "name") == "Size × 2"
                    && catalog.Attribute("a", "desc") == "Description ★"
                    && catalog.Attribute("a", "hidden") == "1",
                "first name wins in the lookup index"
            );
        }
        foreach (
            var invalid in new[]
            {
                "not JSON",
                """{"game":{"availableGameStats":{"stats":{}}}}""",
                """{"game":{"availableGameStats":{"stats":[{"name":"unused"}],"achievements":[{"hidden":true}]}}}""",
            }
        )
        {
            File.WriteAllText(file, invalid);
            var bad = Load();
            Check(
                !bad.TryGetSnapshot(out var stats, out var fields)
                    && bad.LastError != null
                    && stats.Count == 0
                    && fields.Count == 0,
                "invalid catalogs never expose a partial result"
            );
        }
        using (var large = File.Create(file))
            large.SetLength(4 * 1024 * 1024 + 1);
        Check(Load().LastError?.Contains("4 MiB") == true, "oversized local file is rejected");
        File.WriteAllText(file, new string('雪', 1500000), Encoding.Unicode);
        Check(Load().LastError?.Contains("4 MiB") == true, "limit also applies after transcoding");
        var delayed = new TaskCompletionSource<ReadOnlyMemory<byte>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pending = new SchemaCatalog(() => delayed.Task);
        Check(pending.IsLoading && !pending.TryGetSnapshot(out _, out _), "incomplete load is not ready");
        delayed.SetResult(Encoding.UTF8.GetBytes(schema));
        await pending.Completion;
        Check(
            !pending.IsLoading
                && pending.TryGetSnapshot(out var ready, out var items)
                && ready.Count == 3
                && items.Count == 2,
            "both lists become available at once"
        );
        var canceled = new SchemaCatalog(() =>
            Task.FromCanceled<ReadOnlyMemory<byte>>(new CancellationToken(true))
        );
        await canceled.Completion;
        Check(
            !canceled.IsLoading && !canceled.TryGetSnapshot(out _, out _) && canceled.LastError != null,
            "a canceled load is not published as a successful empty catalog"
        );
    }
}
