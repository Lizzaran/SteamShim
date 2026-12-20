using System.Net;
using System.Text.Json;

namespace SteamShim.Updates;

internal sealed record Release(Version Version, string Notes, long Size, bool HasManifest)
{
    internal string Asset => $"SteamShim-{Version}-win";

    internal static Uri Page(Version version) =>
        new($"https://github.com/Lizzaran/SteamShim/releases/tag/v{version}");
}

internal sealed class GitHubReleases(HttpMessageHandler? handler = null) : IDisposable
{
    private const string Latest = "https://api.github.com/repos/Lizzaran/SteamShim/releases/latest";
    private const int MaxArchive = 128 * 1024 * 1024;
    private readonly HttpClient client = new(handler ?? new HttpClientHandler { UseCookies = false });

    public void Dispose() => client.Dispose();

    // Discovery fetches only GitHub's JSON. Only an explicit user action can request an asset.
    internal async Task<Release> LatestAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var metadata = await ReadAsync(Latest, 1024 * 1024, limit.Token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(metadata);
        var root = document.RootElement;
        var tag = root.GetProperty("tag_name").GetString();
        if (
            root.GetProperty("draft").GetBoolean()
            || root.GetProperty("prerelease").GetBoolean()
            || tag is not ['v', ..]
            || !Version.TryParse(tag.AsSpan(1), out var version)
            || version.Build < 0
            || version.Revision >= 0
            || tag != $"v{version}"
        )
            throw new InvalidDataException("Expected a stable SteamShim release tagged vX.Y.Z.");

        var notes = root.TryGetProperty("body", out var body) ? body.GetString() : null;
        var assets = root.GetProperty("assets")
            .EnumerateArray()
            .ToDictionary(
                a => a.GetProperty("name").GetString()!,
                a => a.GetProperty("size").GetInt64(),
                StringComparer.Ordinal
            );
        var name = $"SteamShim-{version}-win";
        if (!assets.TryGetValue(name + ".zip", out var size) || size is <= 0 or > MaxArchive)
            throw new InvalidDataException($"The release has no supported {name}.zip package.");
        return new(
            version,
            notes?.Trim() ?? "",
            size,
            assets.ContainsKey(name + ".json") && assets.ContainsKey(name + ".json.sig")
        );
    }

    internal async Task<UpdatePackage> DownloadAsync(
        Release release,
        IProgress<double> progress,
        CancellationToken token
    )
    {
        // Never follow a download URL supplied in release notes, a manifest or a launcher argument.
        if (!release.HasManifest)
            throw new InvalidDataException("This release has no signed update manifest.");
        var url =
            $"https://github.com/Lizzaran/SteamShim/releases/download/v{release.Version}/{release.Asset}";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(10));
        var json = await ReadAsync(url + ".json", 32 * 1024, limit.Token).ConfigureAwait(false);
        var signature = await ReadAsync(url + ".json.sig", 256, limit.Token).ConfigureAwait(false);
        var manifest = UpdatePackage.Authenticate(release, json, signature, UpdatePackage.PublicKey);
        var zip = await ReadAsync(url + ".zip", (int)release.Size, limit.Token, progress)
            .ConfigureAwait(false);
        return UpdatePackage.Verify(manifest, zip);
    }

    private async Task<byte[]> ReadAsync(
        string url,
        int maximum,
        CancellationToken token,
        IProgress<double>? progress = null
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("SteamShim-Updater");
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("GitHub refused the request. Try again later.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maximum)
            throw new InvalidDataException("The update response exceeds the expected size.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var result = new MemoryStream(progress == null ? 0 : maximum);
        var buffer = new byte[81920];
        int count;
        var percent = -1;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (result.Length + count > maximum)
                throw new InvalidDataException("The update response exceeds the expected size.");
            result.Write(buffer, 0, count);
            var current = (int)(100 * result.Length / maximum);
            if (current != percent)
                progress?.Report(current);
            percent = current;
        }
        return result.Length == result.Capacity ? result.GetBuffer() : result.ToArray();
    }
}
