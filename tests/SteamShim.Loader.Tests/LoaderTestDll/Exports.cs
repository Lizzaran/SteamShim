using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim.Loader.Tests;

internal static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestPing")]
    public static int Ping() => 42;

    // Bootstrap-style export ( same contract as SteamShim_Attach: called by the
    // loader on a Windows thread AFTER the module was loaded, receives the
    // module base ). Writes a marker so scenarios can prove that the bootstrap
    // call actually happened inside the target - including the debug loop path.
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestBootstrap", CallConvs = [typeof(CallConvCdecl)])]
    public static int Bootstrap(IntPtr module)
    {
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, $"bootstrap_{Environment.ProcessId}.txt"),
                $"module=0x{module:X}"
            );
            return 1;
        }
        catch
        {
            return 0;
        }
    }
}
