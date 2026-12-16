namespace SteamShim.Loader.Tests;

// Fake sibling for the timeout scenario: ignores its arguments and simply
// sleeps. Placed as the x86 sibling loader it forces the 30 s timeout path of
// InjectionServiceSibling - which must TERMINATE this process.
internal static class Program
{
    private static int Main()
    {
        Console.WriteLine($"[LoaderTestSleep] pid={Environment.ProcessId} sleeping 60 s ...");
        Thread.Sleep(60000);
        return 0;
    }
}
