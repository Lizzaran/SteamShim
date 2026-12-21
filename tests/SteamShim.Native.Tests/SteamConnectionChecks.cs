using SteamShim;

unsafe partial class Program
{
    static void TestSteamConnectionChecks()
    {
        var previousOverride = Native.SteamConnectionFailureOverride;
        var previousRuntime = Native.Runtime;
        var previousPipe = Native.LastSteamPipe;
        var previousUser = Native.LastSteamUser;
        var directory = Directory.CreateTempSubdirectory("SteamShim.SteamConnection.Tests-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "SteamShim.ini"),
                "[Main]\nRealAppId=70\nFakeAppId=480\n"
            );
            var runtime = new FixRuntime(
                FixConfiguration.Load(Path.Combine(directory, "SteamShim.ini")),
                Path.Combine(directory, "data")
            );
            Native.AttachSteamConnectionHandler(runtime);
            Native.Runtime = runtime;
            var failed = new List<string>();
            Native.SteamConnectionFailureOverride = failed.Add;

            Native.LastSteamPipe = 3;
            Native.LastSteamUser = 5;
            Check(failed.Count == 0, "a successful pipe and user handshake reports no connection failure");

            Native.LastSteamPipe = 0;
            Native.LastSteamUser = 0;
            Check(
                failed.SequenceEqual(["ConnectToGlobalUser"]),
                "a zero pipe reports one connection failure through the Core guard"
            );
            Native.LastSteamUser = 0;
            Check(failed.Count == 1, "a failed connection is reported only once");
            Check(
                Native.SteamConnectionFailureMessage.Contains(
                    "Steam connection failed. Make sure Steam is running",
                    StringComparison.Ordinal
                ),
                "the connection error tells the user to check that Steam is running"
            );
        }
        finally
        {
            Native.SteamConnectionFailureOverride = previousOverride;
            Native.Runtime = previousRuntime;
            Native.LastSteamPipe = previousPipe;
            Native.LastSteamUser = previousUser;
            Directory.Delete(directory, recursive: true);
        }
    }
}
