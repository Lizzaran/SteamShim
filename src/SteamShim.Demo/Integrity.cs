using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace SteamShim.Demo;

internal sealed record Integrity(
    string Executable,
    string Signature,
    string SteamApi,
    string Raylib,
    WindowsProtection Windows
)
{
    // Pinned to the matching x86/x64 assets in packages.lock.json. Review on dependency upgrades.
#if DEMO_X86
    const string SteamHash = "0EB196AF5D9B12F19AD838770C82420C5B799862B0D0B041C1FA142B2199AC95";
    const string RaylibHash = "E03A3AA168998269DE2D193189E2A56B4A98275FBE5F2EC764AA95041E1C863C";
#else
    const string SteamHash = "8DE54D32508E216C9135B8BF025749243D44E404C1C22A8E5FE35ACECABE7A9C";
    const string RaylibHash = "708EF14BDCA37A75AD8BE13D7DA6B351DC04A1C3223D27D6BF41C7586C07286D";
#endif

    public bool NativeAot => !RuntimeFeature.IsDynamicCodeSupported;
    public bool ManagedDebuggerAttached => Debugger.IsAttached;

    [JsonIgnore]
    public RuntimeProtection? Runtime { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ShimCheck[]? Checks { get; init; }

    public string NativeDebugger => Runtime?.Status.NativeDebugger ?? "unavailable";
    public string SteamDrmWrapper => "notApplied";
    public string Hooking => Runtime?.Status.Hooking ?? "unavailable";
    public string DllInjection => Runtime?.Status.DllInjection ?? "unavailable";
    public string CodeIntegrity => Runtime?.Status.CodeIntegrity ?? "unavailable";
    public string SteamApiSignature => Runtime?.Status.SteamApiSignature ?? "unavailable";
    public string Emulator => Runtime?.Status.Emulator ?? "unavailable";
    public string? ProtectionFinding => Runtime?.Status.Finding;

    // A publish has a per-build public key. It must never take the development path.
    private static bool SignedBuild => Product.PublicKey.Length != 0;

    [JsonIgnore]
    public string? PackageFailure => Evaluate(NativeAot, SignedBuild, null);
    public string? Failure =>
        Evaluate(NativeAot, SignedBuild, Runtime?.Status)
        ?? (
            Checks is { Length: > 0 } checks && checks.Any(check => check.Status != "passed")
                ? "exposure"
                : null
        )
        ?? (ManagedDebuggerAttached ? "debugger" : null);

    internal string? Evaluate(bool nativeAot, bool signedBuild, ProtectionStatus? protection = null) =>
        nativeAot != signedBuild ? "buildType"
        : Executable != (signedBuild ? "match" : "development") ? "executable"
        : Signature != (signedBuild ? "valid" : "development") ? "signature"
        : !Windows.DllRestrictionsActive ? "dllRestrictions"
        : nativeAot && !Windows.ControlFlowGuard ? "controlFlowGuard"
        : Raylib != "match" ? "raylib"
        : SteamApi != "match" ? "steamApi"
        : protection?.Failure;

    public bool Passed => Failure == null;

    // The verified graphics library may still display a missing Steam dependency.
    internal bool CanRender => PackageFailure is null or "steamApi";

    public static Integrity Inspect(PackageFiles files, WindowsProtection windows)
    {
        var (hash, signature) = SignedBuild
            ? files.CheckExecutable(Environment.ProcessPath!, Product.PublicKey)
            : ("development", "development");
        return new(
            hash,
            signature,
            files.CheckHash(
                Path.Combine(AppContext.BaseDirectory, SteamShim.Demo.SteamApi.Library),
                SteamHash
            ),
            files.CheckHash(Path.Combine(AppContext.BaseDirectory, "raylib.dll"), RaylibHash),
            windows
        );
    }
}
