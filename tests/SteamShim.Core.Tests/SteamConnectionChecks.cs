using SteamShim;

partial class Program
{
    static void TestSteamConnectionGuard()
    {
        var guard = new SteamConnectionGuard();
        var failed = new List<string>();
        guard.Failed += failed.Add;

        Check(
            guard.Observe("ConnectToGlobalUser", 7, 8) && !guard.HasFailed && failed.Count == 0,
            "a nonzero pipe and user handle is a working Steam connection"
        );

        Check(
            !guard.Observe("ConnectToGlobalUser", 0, 8)
                && guard.HasFailed
                && failed.SequenceEqual(["ConnectToGlobalUser"]),
            "a zero pipe handle raises one connection failure"
        );
        Check(
            !guard.Observe("ConnectToGlobalUser", 0, 0) && failed.Count == 1,
            "a failed connection raises its event only once"
        );

        var zeroUser = new SteamConnectionGuard();
        var userFailures = new List<string>();
        zeroUser.Failed += userFailures.Add;
        Check(
            !zeroUser.Observe("ConnectToGlobalUser", 7, 0) && userFailures.Count == 1,
            "a zero user handle raises a connection failure"
        );
    }
}
