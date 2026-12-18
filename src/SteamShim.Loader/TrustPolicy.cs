using System.Runtime.InteropServices;

namespace SteamShim.Loader;

/// <summary>
/// Trust policy for an ELEVATED loader.
///
/// An elevated token must never load code or configuration from a location an
/// unprivileged user can modify ( work directory, game directory, current
/// directory, loader directory, ... ). The policy:
///   * removes the current directory from every search path;
///   * requires DLLs, the target exe, the sibling loader and INI files to
///     live in an administrator-owned location: every path component
///     must be owned by SYSTEM / Administrators / TrustedInstaller ( or a
///     service SID ) and its DACL must not grant write-like access to any
///     untrusted principal. Reparse points are rejected;
///   * covers the shim's own SteamShim.ini sidecar next to SteamShim.dll
///     before the loader derives [Misc] HideModule from it;
///   * holds a read handle without FILE_SHARE_WRITE / FILE_SHARE_DELETE from
///     before the injection/launch until the loader exits, so the file cannot
///     be replaced between validation and LoadLibraryW/CreateProcessW.
///
/// Normal (non-elevated) runs keep the documented search order and behavior.
/// </summary>
internal static unsafe class TrustPolicy
{
    private const string TestElevatedVariable = "STEAMSHIM_LOADER_TEST_ELEVATED";

    // Test-only companion to the elevation simulation: a simulated-elevated
    // run on a token that is NOT actually elevated accepts the invoking user's
    // SID as a trusted owner/ACE, so a private, user-owned fixture directory
    // can stand in for an administrator-owned install location. A real
    // elevated token (or an unknown token state) never honors this hook.
    private const string TestTrustedUserVariable = "STEAMSHIM_LOADER_TEST_TRUSTED_USER";

    // File access rights that allow replacing or modifying code/configuration.
    private const uint FileWriteData = 0x00000002; // also FILE_ADD_FILE on a directory
    private const uint FileAppendData = 0x00000004; // also FILE_ADD_SUBDIRECTORY
    private const uint FileWriteEa = 0x00000010;
    private const uint FileDeleteChild = 0x00000040;
    private const uint FileWriteAttributes = 0x00000100;
    private const uint Delete = 0x00010000;
    private const uint WriteDac = 0x00040000;
    private const uint WriteOwner = 0x00080000;
    private const uint GenericAll = 0x10000000;
    private const uint MaximumAllowed = 0x02000000;
    private const uint GenericWrite = 0x40000000;

    // The file itself and its immediate parent must not be writable at all.
    private const uint DangerousMask =
        FileWriteData
        | FileAppendData
        | FileWriteEa
        | FileDeleteChild
        | FileWriteAttributes
        | Delete
        | WriteDac
        | WriteOwner
        | GenericAll
        | GenericWrite
        | MaximumAllowed;

    // Higher ancestors only matter if an attacker could delete/rename them or
    // take them over. Create-child rights on e.g. C:\ are not a path takeover.
    private const uint AncestorDangerousMask =
        FileDeleteChild | Delete | WriteDac | WriteOwner | GenericAll | MaximumAllowed;

    private const int SeFileObject = 1;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;
    private const byte InheritOnlyAce = 0x08;

    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string TrustedInstallerSid =
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string LocalServiceSid = "S-1-5-19";
    private const string NetworkServiceSid = "S-1-5-20";

    internal const string ElevatedGuidance =
        "An elevated loader only accepts files and working directories in administrator-owned, "
        + "non-user-writable locations "
        + "(owner SYSTEM/Administrators/TrustedInstaller, no write access for other principals). "
        + "Run the loader without administrator rights or move the files to a trusted directory.";

    private static readonly Lazy<bool> RealElevatedState = new(DetectRealElevated);
    private static readonly Lazy<bool> SimulatedElevatedState = new(DetectSimulatedElevated);
    private static readonly Lazy<bool> TestTrustedUserState = new(DetectTestTrustedUser);
    private static readonly Lazy<string?> TestUserSidState = new(DetectCurrentUserSid);
    private static readonly object HandlesSync = new();
    private static readonly List<FileStream> ProtectedHandles = new();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr token,
        int infoClass,
        void* info,
        int length,
        out int returnLength
    );

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfoW(
        string objectName,
        int objectType,
        uint securityInfo,
        out IntPtr owner,
        out IntPtr group,
        out IntPtr dacl,
        out IntPtr sacl,
        out IntPtr securityDescriptor
    );

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    /// <summary>
    /// True when the current token is elevated. If the token state cannot be
    /// determined the loader fails CLOSED (treated as elevated). The test-only
    /// environment hook can only force the policy ON, never off.
    /// </summary>
    internal static bool Elevated => RealElevatedState.Value || SimulatedElevatedState.Value;

    private static bool DetectSimulatedElevated()
    {
        string? simulated = Environment.GetEnvironmentVariable(TestElevatedVariable);
        return simulated == "1" || string.Equals(simulated, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool DetectRealElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            if (
                !OpenProcessToken(Native.GetCurrentProcess(), TokenQuery, out IntPtr token)
                || token == IntPtr.Zero
            )
            {
                return true;
            }
            try
            {
                uint elevation = 0;
                return !GetTokenInformation(token, TokenElevation, &elevation, sizeof(uint), out _)
                    || elevation != 0;
            }
            finally
            {
                Native.CloseHandle(token);
            }
        }
        catch
        {
            return true;
        }
    }

    private static bool DetectTestTrustedUser()
    {
        if (RealElevatedState.Value || !SimulatedElevatedState.Value)
        {
            return false;
        }
        string? flag = Environment.GetEnvironmentVariable(TestTrustedUserVariable);
        return flag == "1" || string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string? DetectCurrentUserSid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            if (
                !OpenProcessToken(Native.GetCurrentProcess(), TokenQuery, out IntPtr token)
                || token == IntPtr.Zero
            )
            {
                return null;
            }
            try
            {
                // TokenOwner is the SID new objects created by this process get
                // as owner (the invoking user for a non-elevated token).
                const int TokenOwner = 4;
                int length = 0;
                GetTokenInformation(token, TokenOwner, null, 0, out length);
                if (length <= 0)
                {
                    return null;
                }
                byte[] buffer = new byte[length];
                fixed (byte* info = buffer)
                {
                    if (!GetTokenInformation(token, TokenOwner, info, length, out _))
                    {
                        return null;
                    }
                    // TOKEN_OWNER starts with the owner PSID.
                    return SidToString(*(IntPtr*)info);
                }
            }
            finally
            {
                Native.CloseHandle(token);
            }
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsTrustedFile(string fullPath, out string reason) =>
        IsTrustedPath(fullPath, mustBeFile: true, out reason);

    internal static bool IsTrustedDirectory(string fullPath, out string reason) =>
        IsTrustedPath(fullPath, mustBeFile: false, out reason);

    private static bool IsTrustedPath(string fullPath, bool mustBeFile, out string reason)
    {
        reason = "";
        if (!OperatingSystem.IsWindows())
        {
            reason = "path trust checks require Windows";
            return false;
        }
        string path;
        try
        {
            path = Path.GetFullPath(fullPath);
        }
        catch (Exception ex)
        {
            reason = $"invalid path ({ex.Message})";
            return false;
        }
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            reason = $"network path '{path}' is not trusted for an elevated loader";
            return false;
        }

        string root = Path.GetPathRoot(path) ?? "";
        string current =
            path.Length > root.Length
                ? path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : path;
        if (current.Length == 0)
        {
            current = path;
        }

        int depth = 0;
        while (true)
        {
            uint mask = depth == 0 || (mustBeFile && depth == 1) ? DangerousMask : AncestorDangerousMask;
            if (!CheckComponent(current, mask, out reason))
            {
                return false;
            }
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current)
            {
                return true;
            }
            current = parent;
            depth++;
        }
    }

    private static bool CheckComponent(string path, uint dangerousMask, out string reason)
    {
        reason = "";
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                reason = $"'{path}' is a reparse point (junction/symlink)";
                return false;
            }
            if ((attributes & FileAttributes.Directory) == 0 && dangerousMask == AncestorDangerousMask)
            {
                reason = $"'{path}' is not a directory";
                return false;
            }
        }
        catch (Exception ex)
        {
            reason = $"'{path}' cannot be inspected ({ex.Message})";
            return false;
        }

        uint error = GetNamedSecurityInfoW(
            path,
            SeFileObject,
            OwnerSecurityInformation | DaclSecurityInformation,
            out IntPtr owner,
            out _,
            out IntPtr dacl,
            out _,
            out IntPtr descriptor
        );
        if (error != 0)
        {
            reason = $"the security descriptor of '{path}' could not be read (Win32 error {error})";
            return false;
        }
        try
        {
            if (owner == IntPtr.Zero)
            {
                reason = $"'{path}' has no owner";
                return false;
            }
            string? ownerSid = SidToString(owner);
            if (ownerSid is null)
            {
                reason = $"the owner of '{path}' could not be resolved";
                return false;
            }
            if (!IsTrustedSid(ownerSid))
            {
                reason = $"'{path}' is owned by the untrusted principal {ownerSid}";
                return false;
            }
            if (dacl == IntPtr.Zero)
            {
                reason = $"'{path}' has a NULL DACL (every principal has access)";
                return false;
            }
            if (!DaclIsTrusted(dacl, dangerousMask, out string? daclReason))
            {
                reason = $"'{path}': {daclReason}";
                return false;
            }
            return true;
        }
        finally
        {
            if (descriptor != IntPtr.Zero)
            {
                LocalFree(descriptor);
            }
        }
    }

    private static bool DaclIsTrusted(IntPtr dacl, uint dangerousMask, out string? reason)
    {
        reason = null;
        byte* acl = (byte*)dacl;
        ushort aclSize = *(ushort*)(acl + 2);
        ushort aceCount = *(ushort*)(acl + 4);
        if (aclSize < 8)
        {
            reason = "invalid DACL size";
            return false;
        }
        int offset = 8;
        for (int i = 0; i < aceCount; i++)
        {
            if (offset + 8 > aclSize)
            {
                reason = "truncated DACL";
                return false;
            }
            byte* ace = acl + offset;
            byte aceType = ace[0];
            byte aceFlags = ace[1];
            ushort aceSize = *(ushort*)(ace + 2);
            if (aceSize < 8 || offset + aceSize > aclSize)
            {
                reason = "invalid ACE size";
                return false;
            }
            // ACCESS_ALLOWED_ACE (0), ACCESS_ALLOWED_OBJECT_ACE (5),
            // ACCESS_ALLOWED_CALLBACK_ACE (9), ACCESS_ALLOWED_CALLBACK_OBJECT_ACE (11).
            bool isAllowed = aceType == 0 || aceType == 5 || aceType == 9 || aceType == 11;
            if (isAllowed && (aceFlags & InheritOnlyAce) == 0)
            {
                uint mask = *(uint*)(ace + 4);
                if ((mask & dangerousMask) != 0)
                {
                    int sidOffset = 8;
                    if (aceType == 5 || aceType == 11)
                    {
                        uint objectFlags = *(uint*)(ace + 8);
                        sidOffset = 12;
                        if ((objectFlags & 1) != 0)
                        {
                            sidOffset += 16;
                        }
                        if ((objectFlags & 2) != 0)
                        {
                            sidOffset += 16;
                        }
                    }
                    if (sidOffset + 8 > aceSize)
                    {
                        reason = "truncated ACE SID";
                        return false;
                    }
                    string? sid = SidToString((IntPtr)(ace + sidOffset));
                    if (sid is null)
                    {
                        reason = "ACE SID could not be resolved";
                        return false;
                    }
                    if (!IsTrustedSid(sid))
                    {
                        reason = $"the untrusted principal {sid} has write-like access (mask 0x{mask:X8})";
                        return false;
                    }
                }
            }
            offset += aceSize;
        }
        return true;
    }

    private static string? SidToString(IntPtr sid)
    {
        if (!ConvertSidToStringSidW(sid, out IntPtr text))
        {
            return null;
        }
        try
        {
            return Marshal.PtrToStringUni(text);
        }
        finally
        {
            LocalFree(text);
        }
    }

    private static bool IsTrustedSid(string sid)
    {
        if (
            sid == SystemSid
            || sid == AdministratorsSid
            || sid == TrustedInstallerSid
            || sid == LocalServiceSid
            || sid == NetworkServiceSid
            // Service SIDs (NT SERVICE\*) are not usable by interactive users.
            || sid.StartsWith("S-1-5-80-", StringComparison.Ordinal)
        )
        {
            return true;
        }
        if (!TestTrustedUserState.Value)
        {
            return false;
        }
        string? testUser = TestUserSidState.Value;
        return testUser is not null && string.Equals(testUser, sid, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Holds a read handle with FileShare.Read (no write/delete sharing) for an
    /// already validated file. No-op for non-elevated runs.
    /// </summary>
    internal static bool TryProtectFile(string fullPath, out string? error)
    {
        error = null;
        if (!Elevated)
        {
            return true;
        }
        try
        {
            var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            lock (HandlesSync)
            {
                ProtectedHandles.Add(stream);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static void ReleaseProtectedFiles()
    {
        FileStream[] streams;
        lock (HandlesSync)
        {
            streams = ProtectedHandles.ToArray();
            ProtectedHandles.Clear();
        }
        foreach (FileStream stream in streams)
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
                // Process teardown - a failing close must not mask the exit code.
            }
        }
    }
}
