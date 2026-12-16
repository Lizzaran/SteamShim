using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Shell.Profiles;
using SteamShim.Shell.Store;

public sealed partial class ShellTests
{
    [TestMethod]
    public void CheckConcurrentStats()
    {
        var dir = root.CreateSubdirectory("competing-stats").FullName;
        var first = new LocalStats(dir);
        var second = new LocalStats(dir);
        first.SetInt("score", 10);
        first.StoreIfChanged();
        second.SetInt("score", 5);
        second.StoreIfChanged();
        Check(
            second.LastSaveError != null && new LocalStats(dir).GetInt("score") == 10,
            "a newly created file cannot be overwritten by a stale session"
        );
        var other = new LocalStats(dir);
        first.SetInt("score", 11);
        first.Store();
        other.SetInt("score", 12);
        other.SetAchievement("notes", true, 123);
        other.Store();
        var saved = new LocalStats(dir);
        Check(
            other.LastSaveError?.Contains("Stats.ini") == true && saved.GetInt("score") == 11,
            "edited document conflict is visible and the first write survives"
        );
        Check(saved.GetAchievement("notes") == (true, 123u), "separate document can still be saved");
        other.StoreIfChanged();
        Check(
            other.LastSaveError != null && new LocalStats(dir).GetInt("score") == 11,
            "retry alone cannot discard an external change"
        );
    }

    private sealed class Clock : TimeProvider
    {
        public long Elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed;
    }

    private sealed class RequestStub : HttpMessageHandler
    {
        internal int Calls;
        internal readonly TaskCompletionSource Ready = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        internal readonly TaskCompletionSource Stopped = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        internal HttpStatusCode? First;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req,
            CancellationToken token
        )
        {
            int call = Interlocked.Increment(ref Calls);
            try
            {
                await Ready.Task.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                Stopped.TrySetResult();
                throw;
            }
            return new HttpResponseMessage(call == 1 ? First ?? HttpStatusCode.OK : HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":7}"""),
            };
        }
    }

    [TestMethod]
    public async Task CheckStoreTransport()
    {
        var time = new Clock();
        const string url = "https://example.invalid/items";
        var stub = new RequestStub();
        using var http = new HttpClient(stub);
        var store = new PublicStoreClient(http, TimeSpan.FromSeconds(10), time);
        using var stop = new CancellationTokenSource();
        var waiter = store.GetAsync(url, stop.Token);
        var requests = Enumerable.Range(0, 20).Select(_ => store.GetAsync(url, default)).ToArray();
        stop.Cancel();
        try
        {
            await waiter;
        }
        catch (OperationCanceledException) { }
        Check(
            waiter.IsCanceled && !stub.Stopped.Task.IsCompleted && stub.Calls == 1,
            "one caller can cancel independently"
        );
        stub.Ready.SetResult();
        var result = await Task.WhenAll(requests);
        Check(
            result.All(row => row.GetProperty("value").GetInt32() == 7) && stub.Calls == 1,
            "concurrent requests are combined"
        );
        await store.GetAsync(url, default);
        Check(stub.Calls == 1, "fresh public result reused");
        time.Elapsed = TimeSpan.FromSeconds(11).Ticks;
        await store.GetAsync(url, default);
        Check(stub.Calls == 2, "expired result reloaded");
        for (int i = 0; i < 34; i++)
        {
            time.Elapsed++;
            await store.GetAsync(url + "/" + i, default);
        }
        await store.GetAsync(url, default);
        Check(stub.Calls == 37, "bounded cache evicts old entries");
        var retry = new RequestStub { First = HttpStatusCode.ServiceUnavailable };
        retry.Ready.SetResult();
        using var retryHttp = new HttpClient(retry);
        await new PublicStoreClient(retryHttp).GetAsync(url, default);
        Check(retry.Calls == 2, "transient server failure retried once");
        var canceled = new RequestStub();
        using var pendingClient = new HttpClient(canceled);
        using var cancelLast = new CancellationTokenSource();
        var pending = new PublicStoreClient(pendingClient).GetAsync(url, cancelLast.Token);
        cancelLast.Cancel();
        try
        {
            await pending;
        }
        catch (OperationCanceledException) { }
        await canceled.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(pending.IsCanceled, "last canceled consumer stops the outgoing request");
    }
}
