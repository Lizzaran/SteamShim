using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace SteamShim.Launcher.Views;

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
        if (!TryPath(folder, file, out var path))
            return null;
        if (ExtractIconExW(path, 0, out var icon, IntPtr.Zero, 1) != 1 || icon == IntPtr.Zero)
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

    internal static bool HasIcon(string folder, string file)
    {
        if (!TryPath(folder, file, out var path))
            return false;
        if (ExtractIconExW(path, 0, out var icon, IntPtr.Zero, 1) != 1 || icon == IntPtr.Zero)
            return false;
        DestroyIcon(icon);
        return true;
    }

    private static bool TryPath(string folder, string file, out string path)
    {
        path = "";
        if (!OperatingSystem.IsWindows() || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            path = Path.GetFullPath(file, folder);
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
        return !path.StartsWith(@"\\", StringComparison.Ordinal) && File.Exists(path);
    }
}
