using SteamShim;

unsafe partial class Program
{
    static void TestConfigurationAndGuard(FixConfiguration config, string iniPath)
    {
        Check(
            config.Owns(5472080) && config.Owns(5473560) && !config.Owns(42),
            "configured app/DLC ownership"
        );
        Check(new FixConfiguration { RealAppId = 1, UnlockAllDlc = true }.Owns(42), "unlock all");
        Check(
            config.InitialEnvironment()["SteamAppId"] == "5472080"
                && config.InitialEnvironment()["SteamOverlayGameId"] == "480",
            "initial IDs"
        );
        Check(config.ConnectedEnvironment()["SteamAppId"] == "480", "connected IDs");
        Check(
            config.RewriteFriendGame(480) == 5472080 && config.RewriteFriendGame(123) == 123,
            "friend game rewrite"
        );
        Check(
            config.RewriteFriendGame(0x02000001_000001e0UL) == 5472080,
            "complete game ID replaced as in native sample"
        );
        Check(config.InstallDir.Length > 0 && config.SourceDirectory.Length > 0, "directories resolved");

        // One-time welcome PER GAME BUILD: the marker stores the target
        // executable's fingerprint ( size + mtime ). A changed build makes
        // the welcome reappear exactly once; the check is two stat calls,
        // no hashing, so it stays off the startup path's critical cost.
        var welcomeDirectory = Path.Combine(
            Path.GetTempPath(),
            "steamshim-welcome-test-" + Guid.NewGuid().ToString("N")
        );
        var gameExe = Path.Combine(welcomeDirectory, "game.exe");
        Directory.CreateDirectory(welcomeDirectory);
        File.WriteAllText(gameExe, "build-1");
        var welcome = new FakeWelcome();
        WelcomeGuard.RunOnce(welcomeDirectory, gameExe, welcome);
        Check(
            welcome.Shown == 1
                && File.Exists(Path.Combine(welcomeDirectory, "welcome.mark"))
                && File.ReadAllText(Path.Combine(welcomeDirectory, "welcome.mark"))
                    == WelcomeGuard.BuildFingerprint(gameExe),
            "welcome shows once per build and persists the fingerprint"
        );
        WelcomeGuard.RunOnce(welcomeDirectory, gameExe, welcome);
        Check(welcome.Shown == 1, "unchanged build suppresses the welcome");

        // A rebuilt/updated executable ( different size or mtime ) shows the
        // welcome exactly once again.
        File.WriteAllText(gameExe, "build-2-longer");
        WelcomeGuard.RunOnce(welcomeDirectory, gameExe, welcome);
        Check(
            welcome.Shown == 2
                && File.ReadAllText(Path.Combine(welcomeDirectory, "welcome.mark"))
                    == WelcomeGuard.BuildFingerprint(gameExe),
            "changed build shows the welcome once and updates the marker"
        );
        WelcomeGuard.RunOnce(welcomeDirectory, gameExe, welcome);
        Check(welcome.Shown == 2, "updated marker suppresses repeats again");

        // A missing executable never crashes the guard and still welcomes.
        WelcomeGuard.RunOnce(welcomeDirectory, Path.Combine(welcomeDirectory, "does-not-exist.exe"), welcome);
        Check(welcome.Shown == 3, "unreadable executable still shows the welcome instead of crashing");
        Check(
            WelcomeGuard.Caption == "SteamShim" && WelcomeGuard.Message.Contains("once per game build"),
            "welcome caption and message"
        );
    }
}
