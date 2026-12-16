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
    private static readonly SemaphoreSlim slots = new(4);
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
        var file = Icon ? current.Executable : "";
        var folder = current.Record.Folder;
        var hero = Hero;
        var width =
            hero ? 1440
            : Icon ? 88
            : 320;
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
                        if (file.Length > 0 && FileSymbol.Read(folder, file) is { } icon)
                            return icon;
                        var bytes = await Covers.LoadAsync(id, hero, token);
                        if (bytes == null || token.IsCancellationRequested)
                            return null;
                        using var stream = new MemoryStream(bytes, writable: false);
                        return Bitmap.DecodeToWidth(stream, width);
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
