using System.Runtime.InteropServices;

namespace SteamShim.Demo;

// These settings affect only this process. Report the effective OS policies, not just our requests.
internal sealed partial record WindowsProtection(
    bool RestrictedDllSearch,
    bool BlockRemoteImages,
    bool BlockLowIntegrityImages,
    bool PreferSystem32,
    bool LegacyExtensionsDisabled,
    bool ControlFlowGuard
)
{
    private enum Policy
    {
        ExtensionPointDisable = 6,
        ControlFlowGuard = 7,
        ImageLoad = 10,
    }

    private const uint ApplicationDirectory = 0x200;
    private const uint SystemDirectory = 0x800;
    private const uint NoRemote = 1,
        NoLowIntegrity = 2,
        SystemFirst = 4;

    [LibraryImport("kernel32.dll")]
    private static partial int SetDefaultDllDirectories(uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial int SetProcessMitigationPolicy(Policy policy, in uint flags, nuint size);

    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessMitigationPolicy(
        nint process,
        Policy policy,
        out uint flags,
        nuint size
    );

    public bool DllRestrictionsActive =>
        RestrictedDllSearch
        && BlockRemoteImages
        && BlockLowIntegrityImages
        && PreferSystem32
        && LegacyExtensionsDisabled;

    public static WindowsProtection Apply()
    {
        bool restricted = SetDefaultDllDirectories(ApplicationDirectory | SystemDirectory) != 0;
        uint images = Enable(Policy.ImageLoad, NoRemote | NoLowIntegrity | SystemFirst);
        uint extensions = Enable(Policy.ExtensionPointDisable, 1);
        return new(
            restricted,
            (images & NoRemote) != 0,
            (images & NoLowIntegrity) != 0,
            (images & SystemFirst) != 0,
            (extensions & 1) != 0,
            ((Read(Policy.ControlFlowGuard) ?? 0) & 1) != 0
        );
    }

    private static uint Enable(Policy policy, uint requested)
    {
        uint? current = Read(policy);
        if (current is null)
            return 0;
        uint combined = current.Value | requested;
        if (current.Value != combined)
            SetProcessMitigationPolicy(policy, in combined, sizeof(uint));
        return Read(policy) ?? 0;
    }

    private static uint? Read(Policy policy) =>
        GetProcessMitigationPolicy(GetCurrentProcess(), policy, out uint flags, sizeof(uint)) != 0
            ? flags
            : null;
}
