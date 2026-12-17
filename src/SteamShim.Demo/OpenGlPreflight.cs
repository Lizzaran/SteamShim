using System.Runtime.InteropServices;

namespace SteamShim.Demo;

/// <summary>
/// Raylib initializes an OpenGL 3.3 context and crashes the process when the
/// desktop session only exposes the Windows GDI Generic OpenGL 1.1 fallback
/// (for example a disconnected RDP session). Probe the context first so the
/// demo can report the missing prerequisite instead of terminating with an
/// access violation inside native initialization.
/// </summary>
internal static class OpenGlPreflight
{
    private const int WglContextMajorVersion = 0x2091;
    private const int WglContextMinorVersion = 0x2092;
    private const int WglContextProfileMask = 0x9126;
    private const int WglContextCoreProfileBit = 0x00000001;
    private const uint GlVersion = 0x1F02;
    private const uint GlRenderer = 0x1F01;

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelFormatDescriptor
    {
        public ushort Size;
        public ushort Version;
        public uint Flags;
        public byte PixelType;
        public byte ColorBits;
        public byte RedBits;
        public byte RedShift;
        public byte GreenBits;
        public byte GreenShift;
        public byte BlueBits;
        public byte BlueShift;
        public byte AlphaBits;
        public byte AlphaShift;
        public byte AccumBits;
        public byte AccumRedBits;
        public byte AccumGreenBits;
        public byte AccumBlueBits;
        public byte AccumAlphaBits;
        public byte DepthBits;
        public byte StencilBits;
        public byte AuxBuffers;
        public byte LayerType;
        public byte Reserved;
        public uint LayerMask;
        public uint VisibleMask;
        public uint DamageMask;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint CreateContextAttribs(nint dc, nint shareContext, [In] int[] attributes);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        uint exStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        nint parent,
        nint menu,
        nint instance,
        nint parameter
    );

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int ChoosePixelFormat(nint dc, ref PixelFormatDescriptor format);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPixelFormat(nint dc, int format, ref PixelFormatDescriptor descriptor);

    [DllImport("opengl32.dll", SetLastError = true)]
    private static extern nint wglCreateContext(nint dc);

    [DllImport("opengl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool wglMakeCurrent(nint dc, nint context);

    [DllImport("opengl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool wglDeleteContext(nint context);

    [DllImport("opengl32.dll", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern nint wglGetProcAddress(string name);

    [DllImport("opengl32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern nint glGetString(uint name);

    internal static void Verify()
    {
        var window = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 1, 1, 0, 0, 0, 0);
        if (window == 0)
            throw new InvalidOperationException("Die OpenGL-Vorprüfung konnte kein Fenster erstellen.");

        nint dc = 0;
        nint legacy = 0;
        nint modern = 0;
        bool legacyCurrent = false;
        bool modernCurrent = false;
        try
        {
            dc = GetDC(window);
            if (dc == 0)
                throw new InvalidOperationException(
                    "Die OpenGL-Vorprüfung konnte keinen Gerätekontext öffnen."
                );

            var descriptor = new PixelFormatDescriptor
            {
                Size = (ushort)Marshal.SizeOf<PixelFormatDescriptor>(),
                Version = 1,
                Flags = 0x00000004 | 0x00000020 | 0x00000001,
                PixelType = 0,
                ColorBits = 32,
            };
            var format = ChoosePixelFormat(dc, ref descriptor);
            if (format == 0 || !SetPixelFormat(dc, format, ref descriptor))
                throw new InvalidOperationException(
                    "Die OpenGL-Vorprüfung konnte kein Pixelformat auswählen."
                );

            legacy = wglCreateContext(dc);
            if (legacy == 0 || !wglMakeCurrent(dc, legacy))
                throw new InvalidOperationException(
                    "Für die Demo wird ein OpenGL-3.3-Kontext benötigt. Die aktuelle Sitzung stellt keinen OpenGL-Kontext bereit."
                );
            legacyCurrent = true;

            var address = wglGetProcAddress("wglCreateContextAttribsARB");
            if (address == 0)
                throw new InvalidOperationException(
                    "Für die Demo wird ein OpenGL-3.3-Kontext benötigt. Die aktuelle Sitzung unterstützt wglCreateContextAttribsARB nicht (z. B. GDI Generic in einer getrennten RDP-Sitzung)."
                );
            var create = Marshal.GetDelegateForFunctionPointer<CreateContextAttribs>(address);
            int[] attributes =
            [
                WglContextMajorVersion,
                3,
                WglContextMinorVersion,
                3,
                WglContextProfileMask,
                WglContextCoreProfileBit,
                0,
            ];
            modern = create(dc, 0, attributes);
            if (modern == 0 || !wglMakeCurrent(dc, modern))
                throw new InvalidOperationException(
                    "Für die Demo wird ein OpenGL-3.3-Kontext benötigt. Die aktuelle Sitzung kann keinen solchen Kontext erstellen."
                );
            modernCurrent = true;

            var version = ReadString(GlVersion);
            var renderer = ReadString(GlRenderer);
            if (!SupportsVersion(version))
                throw new InvalidOperationException(
                    $"Für die Demo wird OpenGL 3.3 oder neuer benötigt (gefunden: {version}, {renderer}). Die Demo benötigt eine aktive Desktop-Sitzung mit hardwarebeschleunigtem OpenGL."
                );
        }
        finally
        {
            if (modernCurrent || legacyCurrent)
                _ = wglMakeCurrent(0, 0);
            if (modern != 0)
                _ = wglDeleteContext(modern);
            if (legacy != 0)
                _ = wglDeleteContext(legacy);
            if (dc != 0)
                _ = ReleaseDC(window, dc);
            _ = DestroyWindow(window);
        }
    }

    internal static bool SupportsVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;
        var token = version.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        var parts = token.Split('.');
        if (
            parts.Length < 2
            || !int.TryParse(parts[0], out var major)
            || !int.TryParse(parts[1], out var minor)
        )
            return false;
        return major > 3 || major == 3 && minor >= 3;
    }

    private static string ReadString(uint name)
    {
        var pointer = glGetString(name);
        return pointer == 0 ? "unbekannt" : Marshal.PtrToStringAnsi(pointer) ?? "unbekannt";
    }
}
