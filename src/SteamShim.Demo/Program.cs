using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Demo;

internal sealed record Options(bool Probe, string? Report, int Seconds, string? Capture, bool OpenOverlay)
{
    public bool ShimTest { get; init; }
    public bool Strict { get; init; }
    public int WaitShimMs { get; init; }
    public int StartDelayMs { get; init; }
    public bool AllowShimModules => ShimTest && !Strict;

    public static Options Parse(string[] args)
    {
        bool probe = false;
        bool openOverlay = false;
        bool shimTest = false;
        bool strict = false;
        int seconds = 0;
        int waitShim = 0;
        int startDelay = 0;
        string? report = null;
        string? capture = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--probe":
                    probe = true;
                    break;
                case "--open-overlay":
                    openOverlay = true;
                    break;
                case "--shim-test":
                    shimTest = true;
                    break;
                case "--strict":
                    strict = true;
                    break;
                case "--report" when i + 1 < args.Length:
                    report = OutputPath(args[++i], ".json");
                    break;
                case "--capture" when i + 1 < args.Length:
                    capture = OutputPath(args[++i], ".png");
                    break;
                case "--seconds"
                    when i + 1 < args.Length
                        && int.TryParse(args[i + 1], out seconds)
                        && seconds is >= 1 and <= 3600:
                    i++;
                    break;
                case "--wait-shim"
                    when i + 1 < args.Length
                        && int.TryParse(args[i + 1], out waitShim)
                        && waitShim is >= 1 and <= 60000:
                    i++;
                    break;
                case "--start-delay"
                    when i + 1 < args.Length
                        && int.TryParse(args[i + 1], out startDelay)
                        && startDelay is >= 0 and <= 60000:
                    i++;
                    break;
                default:
                    throw new ArgumentException(
                        "SteamShim.Demo [--probe | --seconds 1..3600] [--report FILE.json] [--capture FILE.png] [--open-overlay] [--shim-test] [--strict: mandatory exposure checks, exit 3, not combinable with --shim-test] [--wait-shim 1..60000] [--start-delay 0..60000]"
                    );
            }
        }

        if (probe && (seconds != 0 || capture != null || openOverlay))
            throw new ArgumentException("--probe does not create a window.");
        if (strict && shimTest)
            throw new ArgumentException(
                "--strict and --shim-test select different profiles and cannot be combined."
            );
        if (!shimTest && (waitShim != 0 || startDelay != 0))
            throw new ArgumentException("--wait-shim and --start-delay require --shim-test.");
        return new(probe, report, seconds, capture, openOverlay)
        {
            ShimTest = shimTest,
            Strict = strict,
            WaitShimMs = waitShim,
            StartDelayMs = startDelay,
        };
    }

    private static string OutputPath(string value, string extension)
    {
        if (
            !Path.GetExtension(value).Equals(extension, StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("--")
        )
            throw new ArgumentException($"Expected an output path ending in {extension}");
        return Path.GetFullPath(value);
    }
}

internal sealed record Snapshot(
    string Status,
    string Launch,
    string? Error,
    Integrity Integrity,
    SteamData? Steam,
    bool OverlayRequested,
    bool OverlayActive,
    int OverlayEvents,
    bool Playable,
    bool DlcUnlocked,
    string Course,
    int Collected,
    int Total,
    float Seconds,
    bool Finished,
    bool Paused
)
{
    public int SchemaVersion => 1;
    public int LicenseChecks { get; init; }
    public int LicenseEvents { get; init; }
    public ShimTestResult? Shim { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StrictAuditResult? Strict { get; init; }

    public uint ExpectedAppId => Product.AppId;
    public uint DlcAppId => Product.DlcId;
    public string Architecture => Environment.Is64BitProcess ? "x64" : "x86";
    public DateTime CapturedUtc { get; } = DateTime.UtcNow;
    public int ExitCode =>
        Status switch
        {
            "ready" => Strict is { Passed: false } ? 3
            : Shim is { Passed: false } ? ShimTest.FailureExitCode
            : 0,
            "integrityFailed" => 3,
            "wrongApp"
            or "noLicense"
            or "invalidAccount"
            or "accountChanged"
            or "ownerMismatch"
            or "trialExpired" => 4,
            "restartRequested" => 5,
            _ => 2,
        };

    public static Snapshot Read(
        Integrity files,
        SteamSession steam,
        Flight flight,
        bool paused,
        ShimTestResult? shim = null
    ) =>
        new(
            steam.Status,
            steam.Launch,
            steam.Error,
            files,
            steam.Data,
            steam.OverlayRequested,
            steam.OverlayActive,
            steam.OverlayEvents,
            steam.Playable,
            steam.DlcUnlocked,
            flight.Bonus ? "aurora" : "sunset",
            flight.Collected,
            flight.Total,
            flight.Seconds,
            flight.Finished,
            paused
        )
        {
            LicenseChecks = steam.LicenseChecks,
            LicenseEvents = steam.LicenseEvents,
            Shim = shim,
            Strict = files.Strict,
        };

    public string Json() => JsonSerializer.Serialize(this, ReportJson.Default.Snapshot);

    public void Write(string path)
    {
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = Path.Combine(directory.FullName, Path.GetRandomFileName());
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
                JsonSerializer.Serialize(output, this, ReportJson.Default.Snapshot);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}

[JsonSerializable(typeof(Snapshot))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class ReportJson : JsonSerializerContext;

internal static class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(nint window, string text, string title, uint flags);

    public static int Main(string[] args)
    {
        ShimTest.TraceStartup("Main entered");
        try
        {
            var options = Options.Parse(args);
            ShimTest.TraceStartup(
                $"options parsed: shim-test={options.ShimTest}, wait-shim={options.WaitShimMs}, start-delay={options.StartDelayMs}"
            );
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            ShimTest.TraceStartup($"base directory set: {AppContext.BaseDirectory}");
            if (options.ShimTest)
            {
                ShimTest.TraceStartup("module wait stage");
                if (options.WaitShimMs > 0)
                    ShimTest.WaitForModule(options.WaitShimMs);
                ShimTest.TraceStartup("module wait complete");
                ShimTest.TraceStartup($"start delay stage: {options.StartDelayMs} ms");
                if (options.StartDelayMs > 0)
                    Thread.Sleep(options.StartDelayMs);
                ShimTest.TraceStartup("start delay complete");
            }
            ShimTest.TraceStartup("Windows protection stage");
            var windows = WindowsProtection.Apply();
            ShimTest.TraceStartup(
                $"Windows protection complete: DLL restrictions={windows.DllRestrictionsActive}, CFG={windows.ControlFlowGuard}"
            );
            ShimTest.TraceStartup("package/integrity stage");
            using var package = new PackageFiles();
            var files = Integrity.Inspect(package, windows);
            ShimTest.TraceStartup(
                $"integrity complete: packageFailure={files.PackageFailure ?? "none"}, failure={files.Failure ?? "none"}"
            );
            ShimTest.TraceStartup("runtime protection initial stage");
            files = files with { Runtime = RuntimeProtection.Create(files, options.AllowShimModules) };
            files.Runtime!.Refresh();
            ShimTest.TraceStartup(
                $"runtime protection initial complete: finding={files.ProtectionFinding ?? "none"}, failure={files.Failure ?? "none"}"
            );
            ShimTest.TraceStartup("Steam session stage");
            using var steam = new SteamSession();
            steam.Start(files, options.Probe);
            ShimTest.TraceStartup(
                $"Steam session complete: status={steam.Status}, error={steam.Error ?? "none"}"
            );
            files.Runtime.Refresh();
            ShimTest.TraceStartup(
                $"runtime protection post-Steam complete: finding={files.ProtectionFinding ?? "none"}, failure={files.Failure ?? "none"}"
            );
            if (options.Strict)
            {
                StrictAuditResult strict = files.Passed
                    ? ExposureAudit.RunStrict(steam, files.Runtime)
                    : StrictAuditResult.NotRun($"integrity failed first ({files.Failure ?? "unknown"})");
                files = files with { Strict = strict };
                ShimTest.TraceStartup(
                    $"strict exposure profile complete: passed={strict.Passed}, failed={strict.FailedCount}"
                );
            }
            if (!files.Passed)
                steam.HaltIntegrity();
            ShimTestResult? shim = null;
            if (options.ShimTest)
            {
                ShimTest.TraceStartup("shim test stage");
                shim = files.Passed
                    ? ShimTest.Run(steam, files.Runtime)
                    : ShimTest.NotRun($"integrity:{files.Failure}");
                ShimTest.TraceStartup($"shim test stage complete: passed={shim.Passed}");
            }
            ShimTest.TraceStartup("flight stage");
            var flight = new Flight();
            ShimTest.TraceStartup("flight stage complete");

            bool paused = false;
            if (!options.Probe && steam.Status != "restartRequested")
            {
                if (files.CanRender && (files.Passed || files.PackageFailure is not null))
                    paused = GameWindow.Run(options, files, steam, flight, shim);
                else if (options.Seconds == 0)
                {
                    string message =
                        files.PackageFailure is not null
                            ? $"Package verification failed ({files.Failure}).\n"
                                + $"EXE {files.Executable} · Signature {files.Signature}\n"
                                + $"Steam API {files.SteamApi} · raylib.dll {files.Raylib}\n"
                                + $"DLL protection {windows.DllRestrictionsActive} · CFG {windows.ControlFlowGuard}"
                        : files.Failure == "strict" && files.Strict is { Passed: false } strict
                            ? $"Strict exposure profile detected {strict.FailedCount} problem(s).\n"
                                + string.Join(
                                    "\n",
                                    strict
                                        .Checks.Where(check => check.Status != "passed")
                                        .Select(check => $"{check.Name}: {check.Detail}")
                                        .Take(8)
                                )
                        : $"Runtime protection detected a problem ({files.Failure}).\n"
                            + files.ProtectionFinding;
                    MessageBoxW(0, message, "Solar Run", 16);
                }
            }

            ShimTest.TraceStartup("snapshot stage");
            var result = Snapshot.Read(files, steam, flight, paused, shim);
            ShimTest.TraceStartup("snapshot stage complete");
            if (options.Report != null)
                result.Write(options.Report);
            ShimTest.TraceStartup("report write complete");
            if (options.Probe)
                Console.WriteLine(result.Json());
            ShimTest.TraceStartup("probe output complete");
            ShimTest.TraceStartup("Main completing");
            return result.ExitCode;
        }
        catch (Exception ex)
        {
            ShimTest.TraceStartup($"exception: {ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine(ex.Message);
            if (args.Length == 0)
                MessageBoxW(0, ex.Message, "Solar Run", 16);
            return ex is ArgumentException ? 64 : 1;
        }
        finally
        {
            ShimTest.TraceStartup("Main exit");
        }
    }
}
