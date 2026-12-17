using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.Views;

public sealed partial class LauncherTests
{
    private sealed class MissingArtworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static byte[] TestJpeg(byte shade)
    {
        using var bitmap = new SKBitmap(8, 8, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
            canvas.Clear(new SKColor(shade, shade, shade));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    [TestMethod]
    public async Task CheckShortcutIconUsesLauncherPriority()
    {
        var home = root.CreateSubdirectory("shortcut-icons").FullName;
        var games = Path.Combine(home, "games");
        var artwork = Directory.CreateDirectory(Path.Combine(games, "70", "Artwork")).FullName;
        File.WriteAllBytes(Path.Combine(artwork, "icon.jpg"), TestJpeg(20));
        File.WriteAllBytes(Path.Combine(artwork, "cover.jpg"), TestJpeg(220));
        using var http = new HttpClient(new MissingArtworkHandler());
        var store = new CoverStore(http, gamesRoot: games, decodable: _ => true);
        var executable = Path.Combine(Environment.SystemDirectory, "notepad.exe");

        var icon = await GameIcon.ForShortcutAsync("70", root.FullName, executable, store, default, games);
        Check(
            icon is { Index: 0 }
                && icon.Path.StartsWith(
                    Path.Combine(games, "70", "ShortcutIcons"),
                    StringComparison.OrdinalIgnoreCase
                )
                && icon.Path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase),
            "the community icon wins over the executable and cover artwork"
        );
        var bytes = File.ReadAllBytes(icon!.Path);
        Check(
            BitConverter.ToUInt16(bytes, 0) == 0
                && BitConverter.ToUInt16(bytes, 2) == 1
                && BitConverter.ToUInt16(bytes, 4) == 4
                && bytes.AsSpan().IndexOf(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) >= 0,
            "the shortcut icon is a multi-size Windows icon with embedded PNG images"
        );
        var repeated = await GameIcon.ForShortcutAsync(
            "70",
            root.FullName,
            executable,
            store,
            default,
            games
        );
        Check(
            repeated?.Path == icon.Path
                && Directory
                    .GetFiles(
                        Path.Combine(games, "70", "ShortcutIcons"),
                        "*.ico",
                        SearchOption.AllDirectories
                    )
                    .Length == 1,
            "the same image reuses its cached icon file"
        );
    }

    [TestMethod]
    public async Task CheckShortcutIconFallsBackToExecutableThenCover()
    {
        var home = root.CreateSubdirectory("shortcut-icon-fallbacks").FullName;
        var games = Path.Combine(home, "games");
        var coverFolder = Directory.CreateDirectory(Path.Combine(games, "72", "Artwork")).FullName;
        File.WriteAllBytes(Path.Combine(coverFolder, "cover.jpg"), TestJpeg(180));
        using var http = new HttpClient(new MissingArtworkHandler());
        var store = new CoverStore(http, gamesRoot: games, decodable: _ => true);
        var executable = Path.Combine(Environment.SystemDirectory, "notepad.exe");

        var exeIcon = await GameIcon.ForShortcutAsync("71", root.FullName, executable, store, default, games);
        Check(
            exeIcon == new ShortcutIcon(Path.GetFullPath(executable), 0),
            "without downloaded artwork the executable icon is used"
        );
        var coverIcon = await GameIcon.ForShortcutAsync("72", root.FullName, "", store, default, games);
        Check(
            coverIcon is { Index: 0 }
                && coverIcon.Path.StartsWith(
                    Path.Combine(games, "72", "ShortcutIcons"),
                    StringComparison.OrdinalIgnoreCase
                )
                && File.Exists(coverIcon.Path),
            "the cover artwork is converted when there is no executable icon"
        );
        var none = await GameIcon.ForShortcutAsync("", root.FullName, "", store, default, games);
        Check(none == null, "without any icon source the shortcut keeps the launcher icon");
    }
}
