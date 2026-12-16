using System.Net;
using System.Text.Json;

namespace SteamShim.Shell.Store;

// Shared only by the public store readers. All cached data stays in memory.
internal sealed class PublicStoreClient(
    HttpClient http,
    TimeSpan? lifetime = null,
    TimeProvider? clock = null
)
{
    internal static HttpClient CreateClient(HttpMessageHandler? handler = null) =>
        new(
            handler
                ?? new SocketsHttpHandler
                {
                    UseCookies = false,
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.All,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                }
        )
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 8 * 1024 * 1024,
        };

    private const int CacheBytes = 8 * 1024 * 1024;
    private readonly object gate = new();
    private readonly TimeSpan ttl = lifetime ?? TimeSpan.FromMinutes(2);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Cached> cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Request> requests = new(StringComparer.Ordinal);
    private int size;

    private sealed record Cached(JsonElement Value, long Created, int Size);

    private sealed class Request
    {
        public readonly CancellationTokenSource Stop = new(TimeSpan.FromSeconds(15));
        public readonly TaskCompletionSource<JsonElement> Result = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public int Users;
    }

    internal Task<JsonElement> GetStoreAsync(string query, string country, CancellationToken token) =>
        GetAsync($"https://store.steampowered.com/api/{query}&l=english&cc={country}", token);

    internal async Task<JsonElement> GetAsync(string url, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Request request;
        bool start = false;
        lock (gate)
        {
            if (cache.TryGetValue(url, out var item))
            {
                if (time.GetElapsedTime(item.Created) < ttl)
                    return item.Value;
                size -= item.Size;
                cache.Remove(url);
            }

            if (!requests.TryGetValue(url, out request!))
            {
                requests.Add(url, request = new Request());
                start = true;
            }
            request.Users++;
        }
        if (start)
            _ = FetchAsync(url, request);
        try
        {
            return await request.Result.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            bool cancel;
            lock (gate)
            {
                cancel = --request.Users == 0 && !request.Result.Task.IsCompleted;
                if (cancel && requests.GetValueOrDefault(url) == request)
                    requests.Remove(url);
            }
            // One canceled waiter must not abort the request for the remaining consumers.
            if (cancel)
            {
                try
                {
                    request.Stop.Cancel();
                }
                catch (ObjectDisposedException) { } // Completed just after the caller stopped waiting.
            }
        }
    }

    private async Task FetchAsync(string url, Request request)
    {
        var token = request.Stop.Token;
        try
        {
            var bytes = await DownloadAsync(url, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var value = JsonElement.Parse(bytes);
            lock (gate)
            {
                if (
                    requests.GetValueOrDefault(url) == request
                    && ttl > TimeSpan.Zero
                    && bytes.Length <= CacheBytes
                    && value.ValueKind == JsonValueKind.Object
                )
                {
                    while (cache.Count >= 32 || size + bytes.Length > CacheBytes)
                    {
                        var oldest = cache.MinBy(item => item.Value.Created);
                        size -= oldest.Value.Size;
                        cache.Remove(oldest.Key);
                    }
                    cache[url] = new(value, time.GetTimestamp(), bytes.Length);
                    size += bytes.Length;
                }
                request.Result.TrySetResult(value);
            }
        }
        catch (OperationCanceledException)
        {
            request.Result.TrySetCanceled(token);
        }
        catch (Exception error)
        {
            request.Result.TrySetException(error);
        }
        finally
        {
            lock (gate)
            {
                if (requests.GetValueOrDefault(url) == request)
                    requests.Remove(url);
            }
            request.Stop.Dispose();
        }
    }

    private async Task<byte[]> DownloadAsync(string url, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await http.GetAsync(url, token).ConfigureAwait(false);
                // Respect throttling and explicit server-directed delays.
                if (
                    attempt != 0
                    || response.Headers.RetryAfter != null
                    || response.StatusCode
                        is not (
                            HttpStatusCode.RequestTimeout
                            or HttpStatusCode.InternalServerError
                            or HttpStatusCode.BadGateway
                            or HttpStatusCode.ServiceUnavailable
                            or HttpStatusCode.GatewayTimeout
                        )
                )
                {
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                }
            }
            catch (HttpRequestException e)
                when (attempt == 0
                    && e.StatusCode == null
                    && e.HttpRequestError
                        is HttpRequestError.ConnectionError
                            or HttpRequestError.ResponseEnded
                )
            {
                // One short retry within the original request deadline.
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), token).ConfigureAwait(false);
        }
    }

    internal static bool TryAppData(JsonElement root, string id, out JsonElement data)
    {
        data = default;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(id, out var app)
            && app.ValueKind == JsonValueKind.Object
            && app.TryGetProperty("data"u8, out data)
            && data.ValueKind == JsonValueKind.Object;
    }

    internal static bool TryId(JsonElement value, out uint id)
    {
        id = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out id) && id > 0;
    }

    internal static string Name(JsonElement value) => Text(value, "name"u8);

    internal static string Text(JsonElement value, ReadOnlySpan<byte> key) =>
        value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(key, out var field)
        && field.ValueKind == JsonValueKind.String
            ? field.GetString()!.Replace('\r', ' ').Replace('\n', ' ').Trim()
            : "";
}
