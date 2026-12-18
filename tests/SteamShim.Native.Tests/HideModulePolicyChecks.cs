using SteamShim;

unsafe partial class Program
{
    // HideModule suppresses the one-time welcome dialog AND its marker by
    // default, without introducing an environment marker. Without HideModule
    // the historical per-build welcome behavior is unchanged.
    static void TestHideModulePolicies()
    {
        var root = Path.Combine(Path.GetTempPath(), "steamshim-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var executable = Path.Combine(root, "game.exe");
            File.WriteAllBytes(executable, []);
            var hiddenIni = Path.Combine(root, "hidden.ini");
            File.WriteAllText(hiddenIni, "[Main]\nRealAppId=480\nFakeAppId=480\n[Misc]\nHideModule=true\n");
            var visibleIni = Path.Combine(root, "visible.ini");
            File.WriteAllText(visibleIni, "[Main]\nRealAppId=480\nFakeAppId=480\n[Misc]\nHideModule=false\n");
            var hidden = FixConfiguration.Load(hiddenIni);
            var visible = FixConfiguration.Load(visibleIni);
            Check(hidden.HideModule && !visible.HideModule, "HideModule fixture values");

            var hiddenData = Path.Combine(root, "hidden-data");
            var hiddenWelcome = new FakeWelcome();
            Native.RunWelcomeForConfiguration(hidden, hiddenData, executable, hiddenWelcome);
            Check(
                hiddenWelcome.Shown == 0 && !File.Exists(Path.Combine(hiddenData, "welcome.mark")),
                "HideModule=true suppresses the welcome dialog and welcome.mark by default"
            );

            var visibleData = Path.Combine(root, "visible-data");
            var visibleWelcome = new FakeWelcome();
            Native.RunWelcomeForConfiguration(visible, visibleData, executable, visibleWelcome);
            var marker = Path.Combine(visibleData, "welcome.mark");
            Check(
                visibleWelcome.Shown == 1
                    && File.Exists(marker)
                    && File.ReadAllText(marker) == WelcomeGuard.BuildFingerprint(executable),
                "HideModule=false keeps the historical welcome dialog and marker"
            );
            Native.RunWelcomeForConfiguration(visible, visibleData, executable, visibleWelcome);
            Check(
                visibleWelcome.Shown == 1,
                "HideModule=false still shows the welcome only once per executable build"
            );
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best-effort test cleanup.
            }
        }
    }
}
