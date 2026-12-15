using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Library;

public sealed partial class DataChecks
{
    [TestMethod]
    public async Task CheckLocalCatalog()
    {
        const string schema = """
            {"game":{"availableGameStats":{
                "stats":[{},{"name":null},{"name":"Score 😀"}],
                "achievements":[{"name":"a","displayName":"Größe","description":"説明","hidden":-1},
                                {"name":"a","displayName":"second"}]
            }}}
            """;
        var file = Path.Combine(root.FullName, "local-schema.json");
        SchemaCatalog Load() => new(() => Task.FromResult(SchemaCatalog.ReadLocalBytes(file)));
        foreach (
            var encoding in new Encoding[]
            {
                new UTF8Encoding(false),
                Encoding.UTF8,
                Encoding.Unicode,
                Encoding.BigEndianUnicode,
                Encoding.UTF32,
                new UTF32Encoding(true, true),
            }
        )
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
                catalog.Attribute("a", "name") == "Größe"
                    && catalog.Attribute("a", "desc") == "説明"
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

    private sealed class DelayedCatalog : HttpMessageHandler
    {
        public bool FailNameLookup { get; init; }
        public readonly TaskCompletionSource Started = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req,
            CancellationToken token
        )
        {
            if (FailNameLookup)
            {
                if (req.RequestUri!.Query.Contains("filters=basic"))
                    throw new HttpRequestException("offline");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"17":{"data":{"dlc":[42]}}}"""),
                };
            }
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Request was expected to be canceled.");
        }
    }

    [TestMethod]
    public async Task CheckPublicCatalog()
    {
        var stub = new StoreStub();
        using var catalog = new SteamCatalog(stub, TimeSpan.Zero);
        var token = CancellationToken.None;
        stub.Replies.Enqueue(
            """
            {"items":[null,1,{},{"id":-3,"name":"invalid"},{"id":9999999999999999999999,"name":"overflow"},
                {"id":5,"name":false},{"id":42,"name":" Moon "},{"id":42,"name":"duplicate"},{"id":35,"name":"Day"}]}
            """
        );
        var result = await catalog.SearchAppIdAsync(" Moon & Day ", token);
        Check(
            result.SequenceEqual(new[] { new AppIdSuggestion(42, "Moon"), new AppIdSuggestion(35, "Day") }),
            "malformed and duplicate search hits cannot hide valid results"
        );
        Check(stub.Requests.Single().Query.Contains("term=Moon%20%26%20Day&"), "trim and escape the query");
        Check(
            (await catalog.SearchAppIdAsync("   ", token)).Count == 0 && stub.Requests.Count == 1,
            "no empty queries"
        );
        stub.Replies.Enqueue(
            "{\"items\":[null,"
                + string.Join(
                    ',',
                    Enumerable.Range(1, 25).Select(n => $"{{\"id\":{n},\"name\":\"Game {n}\"}}")
                )
                + "]}"
        );
        var page = await catalog.SearchAppIdAsync("page", token);
        Check(page.Count == 20 && page[^1].AppId == 20, "cap applies to valid, unique suggestions");
        stub.Replies.Enqueue("""{"17":{"data":{"dlc":[0,17,null,-1,42,42,43,44,1.5]}}}""");
        stub.Replies.Enqueue("""{"42":{"data":{"name":"Answer"}},"43":false,"44":{"data":{"name":false}}}""");
        var entries = await catalog.FetchDlcAsync(17, token);
        Check(
            entries.Select(e => e.AppId).SequenceEqual(new long[] { 42, 43, 44 })
                && entries[0].Name == "Answer"
                && entries[1].Name == ""
                && entries[2].Name == "",
            "valid IDs survive bad optional metadata"
        );
        stub.Replies.Enqueue(
            "{\"17\":{\"data\":{\"dlc\":[" + string.Join(',', Enumerable.Range(200, 21)) + "]}}}"
        );
        stub.Replies.Enqueue("invalid");
        stub.Replies.Enqueue("""{"220":{"data":{"name":"Last"}}}""");
        var batches = await catalog.FetchDlcAsync(17, token);
        Check(
            batches.Count == 21 && batches[0].Name == "" && batches[^1].Name == "Last",
            "one failed optional batch does not lose the IDs or later names"
        );

        using var offline = new SteamCatalog(new DelayedCatalog { FailNameLookup = true });
        var partial = await offline.FetchDlcAsync(17, token);
        Check(
            partial.Count == 1 && partial[0].AppId == 42 && partial[0].Name == "",
            "disconnect during optional lookup preserves results"
        );
        var delayed = new DelayedCatalog();
        using var second = new SteamCatalog(delayed);
        using var stop = new CancellationTokenSource();
        var request = second.SearchAppIdAsync("test", stop.Token);
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        try
        {
            await request;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(request.IsCanceled, "cancellation propagates through a running request");
    }
}
