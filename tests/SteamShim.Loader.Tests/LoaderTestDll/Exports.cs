using System.Runtime.InteropServices;

namespace SteamShim.Loader.Tests;

internal static class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "LoaderTestPing")]
    public static int Ping() => 42;
}
