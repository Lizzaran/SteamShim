using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Desktop;

namespace SteamShim.Launcher.Views;

/// <summary>
/// Turns the icon the library tile shows into a shortcut icon location.
/// Keep the precedence in sync with <see cref="GameImage.LoadTileAsync"/>:
/// community icon, executable icon, then cover artwork.
/// </summary>
internal static class GameIcon
{
    private static readonly int[] Sizes = [16, 32, 48, 256];
    private static readonly TimeSpan LookupBudget = TimeSpan.FromSeconds(2);

    internal static async Task<ShortcutIcon?> ForShortcutAsync(
        string appId,
        string folder,
        string executable,
        CoverStore covers,
        CancellationToken token,
        string? gamesRoot = null
    )
    {
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(token);
        lookup.CancelAfter(LookupBudget);
        var validId = ProfileNumbers.TryId(appId, out var id);
        if (
            validId
            && await LoadAsync(covers, id, ArtworkKind.Icon, token, lookup.Token) is { } community
            && await SaveAsync(gamesRoot, id, community, token) is { } communityPath
        )
            return new ShortcutIcon(communityPath, 0);

        token.ThrowIfCancellationRequested();
        if (TryExecutable(folder, executable, out var executablePath))
            return new ShortcutIcon(executablePath, 0);

        token.ThrowIfCancellationRequested();
        if (
            validId
            && await LoadAsync(covers, id, ArtworkKind.Cover, token, lookup.Token) is { } cover
            && await SaveAsync(gamesRoot, id, cover, token) is { } coverPath
        )
            return new ShortcutIcon(coverPath, 0);
        return null;
    }

    private static async Task<byte[]?> LoadAsync(
        CoverStore covers,
        uint id,
        ArtworkKind kind,
        CancellationToken token,
        CancellationToken lookup
    )
    {
        try
        {
            return await covers
                .LoadAsync(id.ToString(CultureInfo.InvariantCulture), kind, lookup)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Shortcut creation should not wait for a slow artwork download.
            return null;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            DesktopInfo.Record(kind == ArtworkKind.Icon ? "shortcut-icon" : "shortcut-cover", error);
            return null;
        }
    }

    private static async Task<string?> SaveAsync(
        string? gamesRoot,
        uint id,
        byte[] image,
        CancellationToken token
    )
    {
        var hash = Convert.ToHexString(SHA256.HashData(image).AsSpan(0, 16));
        var folder =
            gamesRoot == null
                ? SteamShimPaths.ShortcutIconsFolder(id)
                : Path.Combine(
                    gamesRoot,
                    id.ToString(CultureInfo.InvariantCulture),
                    SteamShimPaths.ShortcutIconsDirectoryName
                );
        var path = Path.Combine(folder, hash + ".ico");
        try
        {
            if (IsIcon(path))
                return path;
            var bytes = await Task.Run(() => CreateIcon(image), token).ConfigureAwait(false);
            if (bytes == null)
                return null;
            Directory.CreateDirectory(folder);
            AtomicFile.Write(path, bytes);
            return path;
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or NotSupportedException
                        or ArgumentException
                        or PathTooLongException
            )
        {
            DesktopInfo.Record("shortcut-icon", error);
            return null;
        }
    }

    private static bool IsIcon(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            Span<byte> header = stackalloc byte[6];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return stream.Read(header) == header.Length
                && header[0] == 0
                && header[1] == 0
                && header[2] == 1
                && header[3] == 0
                && (header[4] != 0 || header[5] != 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryExecutable(string folder, string executable, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(executable))
            return false;
        string target;
        try
        {
            target = Path.GetFullPath(executable, folder);
        }
        catch (Exception error)
            when (error is ArgumentException or IOException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(target))
            return false;
        try
        {
            if (!FileSymbol.HasIcon(folder, executable))
                return false;
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or NotSupportedException
                        or ArgumentException
            )
        {
            return false;
        }
        path = target;
        return true;
    }

    private static byte[]? CreateIcon(byte[] image)
    {
        try
        {
            using var source = SKBitmap.Decode(image);
            if (source == null)
                return null;
            var side = Math.Min(source.Width, source.Height);
            if (side <= 0)
                return null;
            var crop = new SKRect(
                (source.Width - side) / 2f,
                (source.Height - side) / 2f,
                (source.Width + side) / 2f,
                (source.Height + side) / 2f
            );
            using var scaledSource = SKImage.FromBitmap(source);
            if (scaledSource == null)
                return null;
            var images = new List<(int Size, byte[] Bytes)>();
            foreach (var size in Sizes)
            {
                var png = Render(scaledSource, crop, size);
                if (png != null)
                    images.Add((size, png));
            }
            if (images.Count == 0)
                return null;
            using var output = new MemoryStream();
            using (var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)images.Count);
                var offset = 6 + images.Count * 16;
                foreach (var (size, bytes) in images)
                {
                    writer.Write((byte)(size >= 256 ? 0 : size));
                    writer.Write((byte)(size >= 256 ? 0 : size));
                    writer.Write((byte)0);
                    writer.Write((byte)0);
                    writer.Write((ushort)1);
                    writer.Write((ushort)32);
                    writer.Write((uint)bytes.Length);
                    writer.Write((uint)offset);
                    offset += bytes.Length;
                }
                foreach (var (_, bytes) in images)
                    writer.Write(bytes);
            }
            return output.ToArray();
        }
        catch (Exception error)
            when (error is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static byte[]? Render(SKImage source, SKRect crop, int size)
    {
        var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var target = new SKBitmap(info);
        using (var canvas = new SKCanvas(target))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(
                source,
                crop,
                new SKRect(0, 0, size, size),
                new SKSamplingOptions(SKCubicResampler.Mitchell),
                null
            );
        }
        using var data = target.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray();
    }
}
