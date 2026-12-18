public sealed partial class DemoTests
{
    [TestMethod]
    public void WindowAndProbeOptionsResolvePathsFromTheCaller()
    {
        Check(
            Options.Parse([]) == new Options(false, null, 0, null, false),
            "Default interactive launch uses the default audit"
        );
        const string report = "test output/Overview ★.JSON";
        const string image = "test output/flight.PnG";
        Check(
            Options.Parse(["--report", report, "--probe"])
                == new Options(true, Path.GetFullPath(report), 0, null, false),
            "Probe with report uses the default audit"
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
            ["--strict"],
            ["--probe", "--strict"],
        ];
        foreach (var args in invalid)
            Throws<ArgumentException>(() => Options.Parse(args), $"Accepted {string.Join(' ', args)}");
    }

    [TestMethod]
    public void ShimTestOptionsAreExplicitAndValidated()
    {
        Check(
            Options.Parse(["--probe", "--shim-test", "--wait-shim", "1500"])
                is { Probe: true, ShimTest: true, Compatibility: false, WaitShimMs: 1500, StartDelayMs: 0 },
            "Probe accepts the shim test and a module wait"
        );
        Check(
            Options.Parse(["--shim-test", "--start-delay", "2000"])
                is { Probe: false, ShimTest: true, Compatibility: false, WaitShimMs: 0, StartDelayMs: 2000 },
            "Window test accepts a startup delay"
        );
        Check(!Options.Parse([]).ShimTest, "Normal launches do not run the shim test");
        Check(
            Options.Parse(["--shim-test"])
                is { ShimTest: true, Compatibility: false, AllowShimModules: true },
            "The existing shim test keeps its module whitelist"
        );
        Check(
            Options.Parse([]) is { ShimTest: false, Compatibility: false, AllowShimModules: false },
            "Normal launches keep the shim whitelist off"
        );
        Check(
            Options.Parse(["--probe"])
                is { Probe: true, ShimTest: false, Compatibility: false, AllowShimModules: false },
            "Probe launches keep the shim whitelist off"
        );
        Check(
            Options.Parse(["--compat"]) is { ShimTest: false, Compatibility: true, AllowShimModules: false },
            "--compat disables the default audit for functional compatibility runs"
        );
        Check(
            Options.Parse(["--probe", "--compat"])
                is { Probe: true, ShimTest: false, Compatibility: true, AllowShimModules: false },
            "--compat is accepted with --probe"
        );
        Check(
            Options.Parse(["--shim-test", "--compat"])
                is { ShimTest: true, Compatibility: true, AllowShimModules: true },
            "--compat with --shim-test restores the legacy optional exposure split"
        );
        string[][] invalid =
        [
            ["--wait-shim", "1500"],
            ["--start-delay", "1500"],
            ["--shim-test", "--wait-shim"],
            ["--shim-test", "--wait-shim", "0"],
            ["--shim-test", "--wait-shim", "60001"],
            ["--shim-test", "--wait-shim", "1.5"],
            ["--shim-test", "--start-delay"],
            ["--shim-test", "--start-delay", "-1"],
            ["--shim-test", "--start-delay", "60001"],
            ["--probe", "--shim-test", "--wait-shim", "1", "--start-delay", "1", "--seconds", "1"],
        ];
        foreach (var args in invalid)
            Throws<ArgumentException>(() => Options.Parse(args), $"Accepted {string.Join(' ', args)}");
    }
}
