namespace SteamShim.Loader;

internal enum PeMachine : ushort
{
    I386 = 0x014C,
    Amd64 = 0x8664,
    Arm = 0x01C4,
    Arm64 = 0xAA64,
}

internal static class PeInfo
{
    /// <summary>Reads the target architecture from the PE header (Machine field).</summary>
    public static PeMachine? TryReadMachine(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D)
            {
                return null;
            }
            fs.Position = 0x3C;
            uint lfanew = br.ReadUInt32();
            if (lfanew + 6 > fs.Length)
            {
                return null;
            }
            fs.Position = lfanew;
            if (br.ReadUInt32() != 0x00004550)
            {
                return null;
            }
            ushort machine = br.ReadUInt16();
            return (PeMachine)machine switch
            {
                PeMachine.I386 => PeMachine.I386,
                PeMachine.Amd64 => PeMachine.Amd64,
                PeMachine.Arm => PeMachine.Arm,
                PeMachine.Arm64 => PeMachine.Arm64,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    public static bool Is32Bit(PeMachine m) => m == PeMachine.I386 || m == PeMachine.Arm;

    private const ushort SubsystemWindowsGui = 2;

    /// <summary>
    /// True if the target has the GUI subsystem (games). Console targets start without
    /// parent spoofing: they initialize their console through the real parent process,
    /// and a spoofed console-less parent would kill them with a DLL init error.
    /// </summary>
    public static bool IsWindowsGui(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D)
            {
                return false;
            }
            fs.Position = 0x3C;
            uint lfanew = br.ReadUInt32();
            if (lfanew + 0x60 > fs.Length)
            {
                return false;
            }

            fs.Position = lfanew + 0x5C; // OptionalHeader.Subsystem (PE32 and PE32+)
            return br.ReadUInt16() == SubsystemWindowsGui;
        }
        catch
        {
            return false;
        }
    }

    public static string Describe(PeMachine? m) =>
        m switch
        {
            PeMachine.I386 => "x86 (32-bit)",
            PeMachine.Amd64 => "x64 (64-bit)",
            PeMachine.Arm => "ARM32",
            PeMachine.Arm64 => "ARM64",
            _ => "unknown",
        };
}
