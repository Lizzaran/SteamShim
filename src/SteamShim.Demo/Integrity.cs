using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace SteamShim.Demo;

internal sealed record Integrity(
    string Executable,
    string Signature,
    string SteamApi,
    string Raylib,
    WindowsProtection Windows
)
{
    // Pinned to the win-x64 assets in packages.lock.json. Review on dependency upgrades.
    const string SteamHash = "8DE54D32508E216C9135B8BF025749243D44E404C1C22A8E5FE35ACECABE7A9C";
    const string RaylibHash = "708EF14BDCA37A75AD8BE13D7DA6B351DC04A1C3223D27D6BF41C7586C07286D";

    public bool NativeAot => !RuntimeFeature.IsDynamicCodeSupported;
    public bool ManagedDebuggerAttached => Debugger.IsAttached;
    public string NativeDebugger => "notChecked";
    public string SteamDrmWrapper => "notApplied";
    public string Hooking => "notChecked";
    public string DllInjection => "notChecked";
    public string Emulator => "notChecked";

    // A publish has a per-build public key. It must never take the development path.
    private static bool SignedBuild => Product.PublicKey.Length != 0;
    public string? Failure => Evaluate(NativeAot, SignedBuild);

    internal string? Evaluate(bool nativeAot, bool signedBuild) =>
        nativeAot != signedBuild ? "buildType"
        : Executable != (signedBuild ? "match" : "development") ? "executable"
        : Signature != (signedBuild ? "valid" : "development") ? "signature"
        : !Windows.DllRestrictionsActive ? "dllRestrictions"
        : nativeAot && !Windows.ControlFlowGuard ? "controlFlowGuard"
        : Raylib != "match" ? "raylib"
        : SteamApi != "match" ? "steamApi"
        : null;

    public bool Passed => Failure == null;

    // The verified graphics library may still display a missing Steam dependency.
    internal bool CanRender => Failure is null or "steamApi";

    public static Integrity Inspect(PackageFiles files, WindowsProtection windows)
    {
        var (hash, signature) = SignedBuild
            ? files.CheckExecutable(Environment.ProcessPath!, Product.PublicKey)
            : ("development", "development");
        return new(
            hash,
            signature,
            files.CheckHash(Path.Combine(AppContext.BaseDirectory, "steam_api64.dll"), SteamHash),
            files.CheckHash(Path.Combine(AppContext.BaseDirectory, "raylib.dll"), RaylibHash),
            windows
        );
    }
}
