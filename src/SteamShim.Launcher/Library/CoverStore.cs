using System.Globalization;
using System.Net;
using System.Security.Cryptography;

namespace SteamShim.Launcher.Library;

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

    private static bool CacheName(FileInfo file) =>
        (file.Attributes & FileAttributes.ReparsePoint) == 0
        && file.Name.Split('.') is [var first, "cover" or "hero", "jpg"]
        && uint.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
        && id > 0
        && first == id.ToString(CultureInfo.InvariantCulture);

    private void KeepOnDisk(string path, byte[] bytes, bool refresh)
    {
        if (directory == null)
            return;
        lock (diskGate)
        {
            if (refresh)
                AtomicFile.Write(path, bytes);
            else
                AtomicFile.Create(path, bytes);
            try
            {
                RecordAndTrim(directory, path, bytes);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The JPEG is committed. A bookkeeping failure must not keep the old image in memory.
                diagnose?.Invoke("artwork-cache", error);
            }
        }
    }

    private void RecordAndTrim(string folder, string path, byte[] bytes)
    {
        // Existing and user-supplied artwork remains readable. Only evict a file
        // whose name and content still match a download we actually wrote.
        var owners = Path.Combine(folder, ".steamshim-artwork-v1");
        string Receipt(string name) => Path.Combine(owners, name + ".sha256");
        if ((Directory.CreateDirectory(owners).Attributes & FileAttributes.ReparsePoint) != 0)
            return;
        AtomicFile.Write(Receipt(Path.GetFileName(path)), SHA256.HashData(bytes));
        var newest = Path.GetFullPath(path);
        var files = new DirectoryInfo(folder)
            .EnumerateFiles("*.jpg")
            .Where(file => CacheName(file) && File.Exists(Receipt(file.Name)))
            .OrderBy(file => file.LastWriteTimeUtc)
            .ToArray();
        long total = files.Sum(file => file.Length);
        foreach (var file in files)
        {
            if (total <= diskBudget)
                break;
            if (file.FullName.Equals(newest, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var length = file.Length;
                var receipt = Receipt(file.Name);
                var marker = new FileInfo(receipt);
                if (
                    length > 5 * 1024 * 1024
                    || (marker.Attributes & FileAttributes.ReparsePoint) != 0
                    || marker.Length != SHA256.HashSizeInBytes
                )
                    continue;
                using (var stream = file.OpenRead())
                {
                    if (!SHA256.HashData(stream).AsSpan().SequenceEqual(File.ReadAllBytes(receipt)))
                        continue;
                }
                file.Delete();
                total -= length;
                File.Delete(receipt);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A viewer may hold an old image open. Continue with the next oldest file.
                diagnose?.Invoke("artwork-evict", e);
            }
        }
    }

    private async Task<byte[]?> ReadArtworkAsync(string path, CancellationToken cancel)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan
        );
        if (stream.Length > 5 * 1024 * 1024)
            return null;
        var data = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(data, cancel).ConfigureAwait(false);
        return Valid(data) ? data : null;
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
                bytes = await ReadArtworkAsync(path, cancel).ConfigureAwait(false);
                if (bytes == null)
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
                            KeepOnDisk(path, bytes, refresh);
                        }
                        catch (IOException) when (!refresh && File.Exists(path))
                        {
                            // Another writer completed first. Only an explicit refresh may replace it.
                            bytes = await ReadArtworkAsync(path, cancel).ConfigureAwait(false);
                            if (bytes == null)
                                return null;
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
