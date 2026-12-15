using System.Runtime.InteropServices;

namespace SteamShim.LoaderChecks;

internal static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestPing")]
    public static int Ping() => 42;
}
