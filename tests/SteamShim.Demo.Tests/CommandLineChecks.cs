public sealed partial class DemoTests
{
    [TestMethod]
    public void WindowAndProbeOptionsResolvePathsFromTheCaller()
    {
        Check(Options.Parse([]) == new Options(false, null, 0, null, false), "Default interactive launch");
        const string report = "test output/Übersicht.JSON";
        const string image = "test output/flight.PnG";
        Check(
            Options.Parse(["--report", report, "--probe"])
                == new Options(true, Path.GetFullPath(report), 0, null, false),
            "Probe with report"
        );
        foreach (var seconds in new[] { 1, 3600 })
        {
            var options = Options.Parse([
                "--open-overlay",
                "--capture",
                image,
                "--seconds",
                seconds.ToString(),
                "--report",
                report,
            ]);
            Check(
                options
                    == new Options(false, Path.GetFullPath(report), seconds, Path.GetFullPath(image), true),
                $"Window options for {seconds} seconds"
            );
        }
    }

    [TestMethod]
    public void ProbeRejectsWindowOnlyFlagsInEitherOrder()
    {
        string[][] flags =
        [
            ["--capture", "x.png"],
            ["--seconds", "8"],
            ["--open-overlay"],
        ];
        foreach (var args in flags)
        {
            Throws<ArgumentException>(() => Options.Parse(["--probe", .. args]), $"Probe then {args[0]}");
            Throws<ArgumentException>(() => Options.Parse([.. args, "--probe"]), $"{args[0]} then probe");
        }
    }

    [TestMethod]
    public void InvalidOrIncompleteOptionsAreRejected()
    {
        string[][] invalid =
        [
            ["--unknown"],
            ["--report"],
            ["--capture"],
            ["--seconds"],
            ["--seconds", "-1"],
            ["--seconds", "0"],
            ["--seconds", "3601"],
            ["--seconds", "2147483648"],
            ["--seconds", "1.5"],
            ["--seconds", "--probe"],
            ["--report", "x.exe"],
            ["--report", "x.json.bak"],
            ["--capture", "x.json"],
            ["--report", "--flag.json"],
            ["--capture", "--flag.png"],
        ];
        foreach (var args in invalid)
            Throws<ArgumentException>(() => Options.Parse(args), $"Accepted {string.Join(' ', args)}");
    }
}
