using System.Globalization;
using System.Net;

namespace SteamShim.DesktopUI;

// The URL is built exclusively from a positive numeric ID. No local paths leave the machine.
internal sealed class CoverStore(
    HttpClient http,
    TimeProvider? clock = null,
    string? directory = null,
    Func<byte[], bool>? decodable = null,
    long diskBudget = 192L * 1024 * 1024,
    Action<string, Exception>? diagnose = null
)
{
    internal static HttpClient NewClient() =>
        new HttpClient(
            new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 3,
            }
        )
        {
            Timeout = TimeSpan.FromSeconds(7),
            MaxResponseContentBufferSize = 5 * 1024 * 1024,
        };

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim[] lanes = Enumerable
        .Range(0, 12)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();
    private readonly Dictionary<(uint, bool), Entry> entries = [];

    private sealed record Entry(byte[]? Bytes, long Created, long Used);

    private int size;
    internal const int Budget = 24 * 1024 * 1024;
    internal int Count
    {
        get
        {
            lock (entries)
                return entries.Count;
        }
    }
    internal int Size
    {
        get
        {
            lock (entries)
                return size;
        }
    }
    private readonly object diskGate = new();

    private void KeepOnDisk(string path, byte[] bytes)
    {
        if (directory == null)
            return;
        lock (diskGate)
        {
            AtomicFile.Write(path, bytes);
            var files = new DirectoryInfo(directory)
                .EnumerateFiles("*.jpg")
                .Where(file =>
                    file.Name.Split('.') is [var first, "cover" or "hero", "jpg"]
                    && uint.TryParse(first, out _)
                )
                .OrderBy(file => file.LastWriteTimeUtc)
                .ToArray();
            long total = files.Sum(file => file.Length);
            foreach (var file in files)
            {
                if (total <= diskBudget)
                    break;
                if (file.FullName == path)
                    continue;
                try
                {
                    var length = file.Length;
                    file.Delete();
                    total -= length;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A viewer may hold an old image open. Continue with the next oldest file.
                    diagnose?.Invoke("artwork-evict", e);
                }
            }
        }
    }

    private bool Valid(byte[] bytes) =>
        bytes is [0xff, 0xd8, 0xff, ..]
        && bytes.Length <= 5 * 1024 * 1024
        && (decodable?.Invoke(bytes) ?? true);

    internal async Task<byte[]?> LoadAsync(
        string id,
        bool hero,
        CancellationToken cancel,
        bool refresh = false
    )
    {
        if (
            !uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number == 0
        )
            return null;
        var key = (number, hero);
        var lane = lanes[number % (uint)lanes.Length];
        await lane.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            lock (entries)
            {
                if (
                    !refresh
                    && entries.TryGetValue(key, out var item)
                    && (item.Bytes != null || time.GetElapsedTime(item.Created) < TimeSpan.FromMinutes(2))
                )
                {
                    entries[key] = item with { Used = time.GetTimestamp() };
                    return item.Bytes;
                }
            }
            byte[]? bytes = null;
            var path =
                directory == null
                    ? null
                    : Path.Combine(directory, number + (hero ? ".hero.jpg" : ".cover.jpg"));
            if (!refresh && path != null && File.Exists(path))
            {
                if (new FileInfo(path).Length > 5 * 1024 * 1024)
                    return null;
                bytes = await File.ReadAllBytesAsync(path, cancel).ConfigureAwait(false);
                if (!Valid(bytes))
                    return null;
            }
            else
                try
                {
                    bytes = await Fetch(number, hero ? "library_hero.jpg" : "library_600x900.jpg", cancel)
                        .ConfigureAwait(false)
                        ?? await Fetch(number, "header.jpg", cancel).ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                    if (bytes != null && path != null)
                    {
                        try
                        {
                            KeepOnDisk(path, bytes);
                        }
                        catch (Exception failure)
                            when (!refresh && failure is IOException or UnauthorizedAccessException)
                        {
                            diagnose?.Invoke("artwork-cache", failure);
                        }
                    }
                }
                catch (Exception e)
                    when ((e is HttpRequestException or OperationCanceledException)
                        && !cancel.IsCancellationRequested
                    )
                {
                    if (refresh)
                        diagnose?.Invoke("artwork-refresh", e);
                }
            if (refresh && bytes == null)
                return null;
            cancel.ThrowIfCancellationRequested();
            lock (entries)
            {
                if (entries.Remove(key, out var old))
                    size -= old.Bytes?.Length ?? 0;
                while (entries.Count >= 96 || size + (bytes?.Length ?? 0) > Budget)
                {
                    var first = entries.MinBy(entry => entry.Value.Used);
                    size -= first.Value.Bytes?.Length ?? 0;
                    entries.Remove(first.Key);
                }
                var stamp = time.GetTimestamp();
                entries[key] = new(bytes, stamp, stamp);
                size += bytes?.Length ?? 0;
            }
            return bytes;
        }
        finally
        {
            lane.Release();
        }
    }

    private async Task<byte[]?> Fetch(uint id, string name, CancellationToken cancel)
    {
        using var response = await http.GetAsync(
                $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{id}/{name}",
                cancel
            )
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        if (
            response.Content.Headers.ContentType?.MediaType != "image/jpeg"
            || response.Content.Headers.ContentLength > 5 * 1024 * 1024
        )
            return null;
        var bytes = await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
        return Valid(bytes) ? bytes : null;
    }
}
