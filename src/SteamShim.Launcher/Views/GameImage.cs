using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using SteamShim.Launcher.Library;
using SteamShim.Launcher.ViewModels;
using SteamShim.Shell.Desktop;

namespace SteamShim.Launcher.Views;

// The ListBox recycles containers. A detached image must release both its request and its bitmap.
public sealed class GameImage : Image
{
    internal static readonly CoverStore Covers = new(
        CoverStore.NewClient(),
        diagnose: DesktopInfo.Record,
        directory: Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SteamShim",
            "Artwork"
        ),
        decodable: bytes =>
        {
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                using var decoded = Bitmap.DecodeToWidth(stream, 32);
                return decoded.PixelSize.Height > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    );

    // Keep a long list of uncached icons from delaying the selected game's banner and cover.
    private static readonly SemaphoreSlim tileSlots = new(4);
    private static readonly SemaphoreSlim detailSlots = new(2);
    public static readonly StyledProperty<bool> HasArtProperty = AvaloniaProperty.Register<GameImage, bool>(
        nameof(HasArt)
    );
    public bool HasArt
    {
        get => GetValue(HasArtProperty);
        private set => SetValue(HasArtProperty, value);
    }
    public bool Hero { get; set; }
    public bool Icon { get; set; }
    private GameCardViewModel? current;
    private CancellationTokenSource? active;
    protected override Type StyleKeyOverride => typeof(Image);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Attach(DataContext as GameCardViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Attach(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            Attach(DataContext as GameCardViewModel);
    }

    private void Attach(GameCardViewModel? card)
    {
        if (current != null)
            current.PropertyChanged -= DetailsChanged;
        current = card;
        if (current != null)
            current.PropertyChanged += DetailsChanged;
        Refresh();
    }

    private void DetailsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GameCardViewModel.Executable) || e.PropertyName == null)
            Refresh();
    }

    internal static async Task<Bitmap?> LoadTileAsync(
        CoverStore covers,
        string id,
        string folder,
        string file,
        CancellationToken token
    )
    {
        try
        {
            var bytes = await covers.LoadAsync(id, ArtworkKind.Icon, token);
            token.ThrowIfCancellationRequested();
            if (bytes != null)
            {
                using var stream = new MemoryStream(bytes, writable: false);
                return new Bitmap(stream);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // An unreadable cached icon must not prevent use of the local executable.
            DesktopInfo.Record("community-icon", e);
        }
        token.ThrowIfCancellationRequested();
        if (file.Length > 0 && FileSymbol.Read(folder, file) is { } icon)
            return icon;
        return await LoadArtworkAsync(covers, id, false, 88, token);
    }

    private static async Task<Bitmap?> LoadArtworkAsync(
        CoverStore covers,
        string id,
        bool hero,
        int width,
        CancellationToken token
    )
    {
        var bytes = await covers.LoadAsync(id, hero, token);
        if (bytes == null || token.IsCancellationRequested)
            return null;
        using var stream = new MemoryStream(bytes, writable: false);
        return Bitmap.DecodeToWidth(stream, width);
    }

    private async void Refresh()
    {
        active?.Cancel();
        var previous = Source as Bitmap;
        Source = null;
        previous?.Dispose();
        Opacity = 0;
        HasArt = false;
        if (current == null || !DesktopInfo.LogToDisk)
            return;
        var id = current.AppIdText;
        var tile = Icon;
        var file = current.Executable;
        var folder = current.Record.Folder;
        var hero = Hero;
        var slots = tile ? tileSlots : detailSlots;
        using var request = new CancellationTokenSource();
        active = request;
        var token = request.Token;
        try
        {
            await Task.Delay(hero ? 100 : 75, token);
            var bitmap = await Task.Run(
                async () =>
                {
                    await slots.WaitAsync(token);
                    try
                    {
                        return tile
                            ? await LoadTileAsync(Covers, id, folder, file, token)
                            : await LoadArtworkAsync(Covers, id, hero, hero ? 1440 : 320, token);
                    }
                    finally
                    {
                        slots.Release();
                    }
                },
                token
            );
            if (token.IsCancellationRequested)
                bitmap?.Dispose();
            else if (bitmap != null)
            {
                Source = bitmap;
                HasArt = true;
                Opacity = 1;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            DesktopInfo.Record("artwork", e);
        }
        finally
        {
            if (active == request)
                active = null;
        }
    }
}
