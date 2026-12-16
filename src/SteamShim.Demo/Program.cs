using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Demo;

internal sealed record Options(bool Probe, string? Report, int Seconds, string? Capture, bool OpenOverlay)
{
    public static Options Parse(string[] args)
    {
        bool probe = false;
        bool openOverlay = false;
        int seconds = 0;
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
                default:
                    throw new ArgumentException(
                        "SteamShim.Demo [--probe | --seconds 1..3600] [--report FILE.json] [--capture FILE.png] [--open-overlay]"
                    );
            }
        }

        if (probe && (seconds != 0 || capture != null || openOverlay))
            throw new ArgumentException("--probe does not create a window.");
        return new(probe, report, seconds, capture, openOverlay);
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
    public uint ExpectedAppId => Product.AppId;
    public uint DlcAppId => Product.DlcId;
    public DateTime CapturedUtc { get; } = DateTime.UtcNow;
    public int ExitCode =>
        Status switch
        {
            "ready" => 0,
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

    public static Snapshot Read(Integrity files, SteamSession steam, Flight flight, bool paused) =>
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
        try
        {
            var options = Options.Parse(args);
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            var windows = WindowsProtection.Apply();
            using var package = new PackageFiles();
            var files = Integrity.Inspect(package, windows);
            using var steam = new SteamSession();
            steam.Start(files, options.Probe);
            var flight = new Flight();

            bool paused = false;
            if (!options.Probe && steam.Status != "restartRequested")
            {
                if (files.CanRender)
                    paused = GameWindow.Run(options, files, steam, flight);
                else if (options.Seconds == 0)
                    MessageBoxW(
                        0,
                        $"Paketprüfung fehlgeschlagen ({files.Failure}).\n"
                            + $"EXE {files.Executable} · Signatur {files.Signature}\n"
                            + $"Steam-API {files.SteamApi} · raylib.dll {files.Raylib}\n"
                            + $"DLL-Schutz {windows.DllRestrictionsActive} · CFG {windows.ControlFlowGuard}",
                        "Solar Run",
                        16
                    );
            }

            var result = Snapshot.Read(files, steam, flight, paused);
            if (options.Report != null)
                result.Write(options.Report);
            if (options.Probe)
                Console.WriteLine(result.Json());
            return result.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            if (args.Length == 0)
                MessageBoxW(0, ex.Message, "Solar Run", 16);
            return ex is ArgumentException ? 64 : 1;
        }
    }
}
