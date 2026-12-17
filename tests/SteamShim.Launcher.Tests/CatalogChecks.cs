using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;

public sealed partial class LauncherTests
{
    private enum CatalogFailure
    {
        DelayRequest,
        DelayNames,
        Disconnect,
        TimeoutNames,
    }

    private sealed class DelayedCatalog(CatalogFailure failure = CatalogFailure.DelayRequest)
        : HttpMessageHandler
    {
        public readonly TaskCompletionSource Started = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req,
            CancellationToken token
        )
        {
            if (failure != CatalogFailure.DelayRequest)
            {
                if (!req.RequestUri!.Query.Contains("filters=basic"))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"17":{"data":{"dlc":[42]}}}"""),
                    };
                if (failure == CatalogFailure.Disconnect)
                    throw new HttpRequestException("offline");
                if (failure == CatalogFailure.TimeoutNames)
                    throw new TaskCanceledException("Optional request timed out.");
            }
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Request was expected to be canceled.");
        }
    }

    [TestMethod]
    public async Task CheckOptionalNameTimeoutAndCallerCancellation()
    {
        using var timed = new SteamCatalog(new DelayedCatalog(CatalogFailure.TimeoutNames));
        var partial = await timed.FetchDlcAsync(17, default);
        Check(partial.Single() == new DlcEntry(42, ""), "an optional timeout keeps the IDs");

        var handler = new DelayedCatalog(CatalogFailure.DelayNames);
        using var catalog = new SteamCatalog(handler);
        using var stop = new CancellationTokenSource();
        var pending = catalog.FetchDlcAsync(17, stop.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        try
        {
            await pending;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(pending.IsCanceled, "caller cancellation during an optional request still propagates");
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

        using var offline = new SteamCatalog(new DelayedCatalog(CatalogFailure.Disconnect));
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
