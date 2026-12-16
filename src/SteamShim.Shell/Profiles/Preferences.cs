using System.Globalization;

namespace SteamShim.Shell.Profiles;

public sealed record AddOn(string Id, string Name);

public sealed record Preferences
{
    public string Language { get; init; } = "english";
    public string BuildId { get; init; } = "0";
    public string InstallDir { get; init; } = "";
    public string DataDirectory { get; init; } = "";
    public string Executable { get; init; } = "";
    public string WorkingFolder { get; init; } = "";
    public string Arguments { get; init; } = "";
    public string AppId { get; init; } = "";

    // Matches the template default ( [Misc] Overlay=true in the INI ): the
    // overlay session is a proven-on-the-matrix default for the common set.
    public bool Overlay { get; init; } = true;

    // Steam fix ( [Main]/[Misc] in the INI ). The defaults match the
    // documented template config\SteamShim.ini: cloaking and the overlay are
    // proven-on-the-matrix defaults that work with the common game set.
    public string FakeAppId { get; init; } = "480";
    public bool UnlockAllDlc { get; init; }
    public bool HideModule { get; init; } = true;
    public bool PhotonIntegration { get; init; }

    // Loader options ( [Loader] in the INI, legacy [SteamShim] honored on read ).
    public string Method { get; init; } = "auto";
    public string Dlls { get; init; } = "";
    public string Inject { get; init; } = "";
    public string Bootstrap { get; init; } = "";
    public string SpoofParent { get; init; } = "";
    public string Log { get; init; } = "";
    public string PollMs { get; init; } = "25";
    public string Linger { get; init; } = "5";
    public bool Verify { get; init; } = true;
    public bool Debug { get; init; }
    public bool Hidden { get; init; }
    public bool Minimize { get; init; }
    public bool NoWait { get; init; }
    public bool Verbose { get; init; }
    public bool Quiet { get; init; }
    public bool RemoveSteamAppId { get; init; }

    public string[] Interfaces { get; init; } = [];
    public AddOn[] Dlc { get; init; } = [];

    public void Validate()
    {
        if (
            Language == null
            || InstallDir == null
            || DataDirectory == null
            || Executable == null
            || WorkingFolder == null
            || Arguments == null
            || AppId == null
            || FakeAppId == null
            || Method == null
            || Dlls == null
            || Inject == null
            || Bootstrap == null
            || SpoofParent == null
            || Log == null
            || PollMs == null
            || Linger == null
            || Interfaces == null
            || Dlc == null
            || Dlc.Any(x => x == null || x.Name == null || x.Id == null)
        )
            throw new InvalidDataException("This profile is missing values.");
        if (BuildError(BuildId) is { } buildError)
            throw new InvalidDataException(buildError);
        if (AppError(AppId) is { } appError)
            throw new InvalidDataException(appError);
        if (FakeAppError(FakeAppId) is { } fakeAppError)
            throw new InvalidDataException(fakeAppError);
        if (MethodError(Method) is { } methodError)
            throw new InvalidDataException(methodError);
        if (PollError(PollMs) is { } pollError)
            throw new InvalidDataException(pollError);
        if (LingerError(Linger) is { } lingerError)
            throw new InvalidDataException(lingerError);
        var ids = new HashSet<uint>();
        foreach (var item in Dlc)
        {
            if (!Number(item.Id, out var id) || id == 0 || !ids.Add(id))
                throw new InvalidDataException("Each DLC entry needs a unique positive numeric ID.");
        }
        if (
            Interfaces.Except(Profile.InterfaceNames).Any()
            || Interfaces.Distinct().Count() != Interfaces.Length
        )
            throw new InvalidDataException("This profile contains an unknown or duplicate interface.");
    }

    internal static string? BuildError(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? null
            : "Enter a whole number from 0 to 2147483647.";

    internal static string? AppError(string value) =>
        value.Length == 0 || Number(value, out var id) && id > 0
            ? null
            : "Enter a positive App ID or leave it blank.";

    // A blank FakeAppId cannot round-trip: a missing key reads back as the
    // default 480, so the export consistency check would reject it.
    internal static string? FakeAppError(string value) =>
        Number(value, out var id) && id > 0 ? null : "Enter a positive Fake App ID. The default is 480.";

    internal static readonly string[] LoaderMethods = ["auto", "loadlib", "nt", "apc", "hijack"];

    internal static string? MethodError(string value) =>
        LoaderMethods.Contains(value, StringComparer.OrdinalIgnoreCase)
            ? null
            : "Choose one of: " + string.Join(", ", LoaderMethods) + ".";

    internal static string? PollError(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var poll)
        && poll >= 10
        && poll <= 5000
            ? null
            : "Enter a whole number from 10 to 5000.";

    internal static string? LingerError(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var linger) && linger >= 0
            ? null
            : "Enter a whole number of seconds ( 0 or more ).";

    internal static bool Number(string? text, out uint value) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
