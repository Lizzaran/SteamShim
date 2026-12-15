using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using SteamShim.Launcher.ViewModels;

namespace SteamShim.DesktopUI;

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

// Read only the icon resource. Never start the chosen executable.
internal static class FileSymbol
{
    private const int Edge = 48;

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public int Size,
            Width,
            Height;
        public ushort Planes,
            Bits;
        public int Compression,
            Bytes,
            Horizontal,
            Vertical,
            Used,
            Important;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(
        string path,
        int index,
        out IntPtr large,
        IntPtr small,
        uint count
    );

    [DllImport("user32.dll")]
    private static extern int DestroyIcon(IntPtr icon);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr source);

    [DllImport("gdi32.dll")]
    private static extern int DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int DeleteObject(IntPtr bitmap);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr bitmap);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr dc,
        ref Header header,
        uint mode,
        out IntPtr bits,
        IntPtr section,
        uint offset
    );

    [DllImport("user32.dll")]
    private static extern int DrawIconEx(
        IntPtr dc,
        int x,
        int y,
        IntPtr icon,
        int w,
        int h,
        uint step,
        IntPtr brush,
        uint flags
    );

    internal static Bitmap? Read(string folder, string file)
    {
        if (!OperatingSystem.IsWindows() || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;
        string path;
        try
        {
            path = Path.GetFullPath(file, folder);
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
        if (
            path.StartsWith(@"\\", StringComparison.Ordinal)
            || !File.Exists(path)
            || ExtractIconExW(path, 0, out var icon, IntPtr.Zero, 1) != 1
            || icon == IntPtr.Zero
        )
            return null;
        var dc = IntPtr.Zero;
        var surface = IntPtr.Zero;
        var prior = IntPtr.Zero;
        try
        {
            dc = CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero)
                return null;
            var header = new Header
            {
                Size = Marshal.SizeOf<Header>(),
                Width = Edge,
                Height = -Edge,
                Planes = 1,
                Bits = 32,
            };
            surface = CreateDIBSection(dc, ref header, 0, out var bits, IntPtr.Zero, 0);
            if (surface == IntPtr.Zero || bits == IntPtr.Zero)
                return null;
            prior = SelectObject(dc, surface);
            if (prior == IntPtr.Zero || DrawIconEx(dc, 0, 0, icon, Edge, Edge, 0, IntPtr.Zero, 3) == 0)
                return null;
            return new Bitmap(
                PixelFormat.Bgra8888,
                AlphaFormat.Premul,
                bits,
                new PixelSize(Edge, Edge),
                new Vector(96, 96),
                Edge * 4
            );
        }
        finally
        {
            if (prior != IntPtr.Zero)
                SelectObject(dc, prior);
            if (surface != IntPtr.Zero)
                DeleteObject(surface);
            if (dc != IntPtr.Zero)
                DeleteDC(dc);
            DestroyIcon(icon);
        }
    }
}
