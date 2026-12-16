namespace SteamShim.Loader.Tests;

// GUI test target (WinExe): only writes its marker and then sleeps. No console
// output - the loader is expected to activate parent spoofing here because the
// target has the Windows GUI subsystem (PeInfo.IsWindowsGui).
internal static class Program
{
    private static void Main()
    {
        string dir = Path.Combine(Path.GetTempPath(), "SteamShim.Loader.Tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"gui_{Environment.ProcessId}.txt"), "gui");
        Thread.Sleep(6000);
    }
}
