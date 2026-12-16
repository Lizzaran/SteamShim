using System.Text;
using System.Text.Json;

namespace SteamShim;

public sealed partial class SchemaCatalog
{
    private static readonly Lazy<HttpClient> Client = new(() =>
        new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        }
    );

    // Small local caches remain immediately available. Only network loading is
    // asynchronous. Existing getters retain their original wait-for-load contract;
    // polling callers can use TryGetSnapshot without blocking.
    public SchemaCatalog(FixConfiguration configuration)
    {
        // [Storage] is the section name since the debrand; profiles written by
        // earlier builds keep the legacy [Reconstruction] name - both are read.
        var cache =
            configuration.SourceIni.Get("Storage", "SchemaCache").Length != 0
                ? configuration.SourceIni.Get("Storage", "SchemaCache")
                : configuration.SourceIni.Get("Reconstruction", "SchemaCache");
        if (cache.Length != 0)
        {
            try
            {
                var path = Path.GetFullPath(cache, configuration.SourceDirectory);
                snapshot = Parse(ReadLocalBytes(path));
            }
            catch (Exception error) when (IsLoadFailure(error))
            {
                snapshot = Failed(error);
            }
            loadTask = Task.CompletedTask;
        }
        else
        {
            loadTask = LoadAsync(() => DownloadAsync(configuration));
        }
    }

    private static async Task<ReadOnlyMemory<byte>> DownloadAsync(FixConfiguration configuration)
    {
        var apiKey = configuration.SourceIni.Get("Main", "SteamWebApiKey");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new SchemaDataException("SteamWebApiKey is not configured.");
        }

        var url =
            $"https://api.steampowered.com/ISteamUserStats/GetSchemaForGame/v2/?key={Uri.EscapeDataString(apiKey)}&appid={configuration.RealAppId}&l=english";
        // ResponseHeadersRead ends HttpClient's header phase before the body is
        // consumed. One explicit deadline covers both headers and all body reads.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await Client
            .Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumSchemaBytes)
        {
            throw SchemaTooLarge();
        }
        await using var input = await response
            .Content.ReadAsStreamAsync(deadline.Token)
            .ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }
            if (output.Length + count > MaximumSchemaBytes)
            {
                throw SchemaTooLarge();
            }
            output.Write(buffer, 0, count);
        }
        return output.GetBuffer().AsMemory(0, checked((int)output.Length));
    }
}
