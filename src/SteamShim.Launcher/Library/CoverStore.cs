using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SteamShim.Shell.Store;

namespace SteamShim.Launcher.Library;

internal enum ArtworkKind
{
    Cover,
    Hero,
    Icon,
}

// Only numeric app IDs and validated Steam asset names reach the CDN.
internal sealed class CoverStore(
    HttpClient http,
    TimeProvider? clock = null,
    string? gamesRoot = null,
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
    private readonly Dictionary<(uint, ArtworkKind), Entry> entries = [];

    // The image cache handles reuse. A manual refresh needs a fresh icon hash.
    private readonly PublicStoreClient store = new(http, TimeSpan.Zero);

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
    private const string ReceiptDirectory = ".steamshim-artwork-v1";

    private static string FileName(ArtworkKind kind) =>
        kind switch
        {
            ArtworkKind.Hero => "hero.jpg",
            ArtworkKind.Icon => "icon.jpg",
            _ => "cover.jpg",
        };

    private string? ArtworkFolder(uint id) =>
        gamesRoot == null
            ? null
            : Path.Combine(
                gamesRoot,
                id.ToString(CultureInfo.InvariantCulture),
                SteamShimPaths.ArtworkDirectoryName
            );

    private string? ArtworkPath(uint id, ArtworkKind kind) =>
        ArtworkFolder(id) is { } folder ? Path.Combine(folder, FileName(kind)) : null;

    private static bool CacheName(FileInfo file) =>
        (file.Attributes & FileAttributes.ReparsePoint) == 0
        && file.Name is "cover.jpg" or "hero.jpg" or "icon.jpg";

    private static string ReceiptPath(string artworkFolder, string name) =>
        Path.Combine(artworkFolder, ReceiptDirectory, name + ".sha256");

    private void KeepOnDisk(string path, byte[] bytes, bool refresh)
    {
        if (gamesRoot == null)
            return;
        lock (diskGate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (refresh)
                AtomicFile.Write(path, bytes);
            else
                AtomicFile.Create(path, bytes);
            try
            {
                RecordAndTrim(path, bytes);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The JPEG is committed. A bookkeeping failure must not keep the old image in memory.
                diagnose?.Invoke("artwork-cache", error);
            }
        }
    }

    private void RecordAndTrim(string path, byte[] bytes)
    {
        // Existing and user-supplied artwork remains readable. Only evict a file
        // whose name and content still match a download we actually wrote.
        var folder = Path.GetDirectoryName(path)!;
        var owners = Path.Combine(folder, ReceiptDirectory);
        string Receipt(string name) => ReceiptPath(folder, name);
        if ((Directory.CreateDirectory(owners).Attributes & FileAttributes.ReparsePoint) != 0)
            return;
        AtomicFile.Write(Receipt(Path.GetFileName(path)), SHA256.HashData(bytes));
        var files = new List<FileInfo>();
        if (gamesRoot != null)
        {
            foreach (var game in Directory.EnumerateDirectories(gamesRoot))
            {
                var artwork = Path.Combine(game, SteamShimPaths.ArtworkDirectoryName);
                if (!Directory.Exists(artwork))
                    continue;
                var info = new DirectoryInfo(artwork);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                foreach (var file in info.EnumerateFiles("*.jpg"))
                {
                    if (CacheName(file) && File.Exists(ReceiptPath(artwork, file.Name)))
                        files.Add(file);
                }
            }
        }
        var ordered = files.OrderBy(file => file.LastWriteTimeUtc).ToArray();
        var newest = Path.GetFullPath(path);
        long total = ordered.Sum(file => file.Length);
        foreach (var file in ordered)
        {
            if (total <= diskBudget)
                break;
            if (file.FullName.Equals(newest, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var length = file.Length;
                var receipt = ReceiptPath(file.DirectoryName!, file.Name);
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

    internal Task<byte[]?> LoadAsync(string id, bool hero, CancellationToken cancel, bool refresh = false) =>
        LoadAsync(id, hero ? ArtworkKind.Hero : ArtworkKind.Cover, cancel, refresh);

    internal async Task<byte[]?> LoadAsync(
        string id,
        ArtworkKind kind,
        CancellationToken cancel,
        bool refresh = false
    )
    {
        if (!ProfileNumbers.TryId(id, out var number))
            return null;
        var key = (number, kind);
        var lane = lanes[(number + (uint)kind) % (uint)lanes.Length];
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
            var path = ArtworkPath(number, kind);
            if (!refresh && path != null && File.Exists(path))
            {
                bytes = await ReadArtworkAsync(path, cancel).ConfigureAwait(false);
                if (bytes == null)
                    return null;
            }
            else
                try
                {
                    bytes = await FetchAsync(number, kind, cancel).ConfigureAwait(false);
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
                    when ((e is HttpRequestException or OperationCanceledException or JsonException)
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

    private async Task<byte[]?> FetchAsync(uint id, ArtworkKind kind, CancellationToken cancel)
    {
        if (kind == ArtworkKind.Icon)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var hash = await CommunityIconAsync(id, timeout.Token).ConfigureAwait(false);
            return hash == null
                ? null
                : await FetchJpegAsync($"community_assets/images/apps/{id}/{hash}.jpg", timeout.Token)
                    .ConfigureAwait(false);
        }

        var folder = $"store_item_assets/steam/apps/{id}/";
        var name = kind == ArtworkKind.Hero ? "library_hero.jpg" : "library_600x900.jpg";
        return await FetchJpegAsync(folder + name, cancel).ConfigureAwait(false)
            ?? await FetchJpegAsync(folder + "header.jpg", cancel).ConfigureAwait(false);
    }

    private async Task<string?> CommunityIconAsync(uint id, CancellationToken cancel)
    {
        var query = new JsonObject
        {
            ["ids"] = new JsonArray(new JsonObject { ["appid"] = id }),
            ["context"] = new JsonObject
            {
                ["language"] = "english",
                ["country_code"] = StoreSearch.Country(),
            },
            ["data_request"] = new JsonObject { ["include_assets"] = true },
        };
        const string endpoint = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=";
        var doc = await store
            .GetAsync(endpoint + Uri.EscapeDataString(query.ToJsonString()), cancel)
            .ConfigureAwait(false);
        if (
            doc.ValueKind != JsonValueKind.Object
            || !doc.TryGetProperty("response"u8, out var response)
            || response.ValueKind != JsonValueKind.Object
            || !response.TryGetProperty("store_items"u8, out var items)
            || items.ValueKind != JsonValueKind.Array
        )
            return null;
        foreach (var item in items.EnumerateArray())
        {
            if (
                item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("appid"u8, out var app)
                || !PublicStoreClient.TryId(app, out var actual)
                || actual != id
                || !item.TryGetProperty("success"u8, out var success)
                || !PublicStoreClient.TryId(success, out var status)
                || status != 1
                || !item.TryGetProperty("assets"u8, out var assets)
            )
                continue;
            var hash = PublicStoreClient.Text(assets, "community_icon"u8);
            if (hash.Length == 40 && hash.All(char.IsAsciiHexDigit))
                return hash;
        }
        return null;
    }

    private async Task<byte[]?> FetchJpegAsync(string path, CancellationToken cancel)
    {
        using var response = await http.GetAsync("https://shared.fastly.steamstatic.com/" + path, cancel)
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
