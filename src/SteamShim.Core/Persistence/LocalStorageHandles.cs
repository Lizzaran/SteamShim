using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SteamShim;

public sealed partial class LocalStorage
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint DELETE = 0x00010000;
    private const uint FILE_READ_ATTRIBUTES = 0x00000080;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint CREATE_NEW = 1;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int FileDispositionInfo = 4;
    private const int FileRenameInfo = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation
    );

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        nint lpFileInformation,
        uint dwBufferSize
    );

    [StructLayout(LayoutKind.Sequential)]
    private struct NtIoStatusBlock
    {
        public nint Status;
        public nint Information;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(
        SafeFileHandle fileHandle,
        out NtIoStatusBlock ioStatusBlock,
        nint fileInformation,
        uint length,
        int fileInformationClass
    );

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);

    private SafeFileHandle? TryOpenVerified(
        string path,
        uint desiredAccess,
        uint share,
        uint creation,
        bool directory,
        out int error
    )
    {
        error = 0;
        uint flags = FILE_FLAG_OPEN_REPARSE_POINT | (directory ? FILE_FLAG_BACKUP_SEMANTICS : 0);
        var handle = CreateFileW(path, desiredAccess, share, nint.Zero, creation, flags, nint.Zero);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return null;
        }
        var created = creation == CREATE_NEW;
        try
        {
            if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info))
                throw new StoragePathException(
                    StoragePathFailure.QueryFailed,
                    "Could not query the storage path.",
                    new Win32Exception(Marshal.GetLastWin32Error())
                );
            if ((info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new StoragePathException(
                    StoragePathFailure.ReparsePoint,
                    "Links are not allowed in the storage path"
                );
            if (!TryGetFinalPathName(handle, out var finalPath))
                throw new StoragePathException(
                    StoragePathFailure.QueryFailed,
                    "Could not resolve the storage path.",
                    new Win32Exception(Marshal.GetLastWin32Error())
                );
            if (!IsFinalPathInsideTrustedRoot(finalPath))
                throw new StoragePathException(
                    StoragePathFailure.OutsideRoot,
                    "The storage path resolves outside the storage root."
                );
            return handle;
        }
        catch
        {
            // A newly created object must not remain outside the storage root
            // when its handle fails verification.
            if (created)
                TryDeleteHandle(handle);
            handle.Dispose();
            throw;
        }
    }

    private static void TryDeleteHandle(SafeFileHandle handle)
    {
        try
        {
            SetFileDisposition(handle, delete: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup of a just-created, unverified object.
        }
    }

    private bool TryGetFinalPathName(SafeFileHandle handle, out string finalPath)
    {
        var buffer = new StringBuilder(512);
        while (true)
        {
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0)
            {
                finalPath = "";
                return false;
            }
            if (length < buffer.Capacity)
                break;
            buffer = new StringBuilder((int)length + 1);
        }
        finalPath = NormalizeFinalPath(buffer.ToString());
        return true;
    }

    private static string NormalizeFinalPath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            return path[4..];
        return path;
    }

    private bool IsFinalPathInsideTrustedRoot(string finalPath)
    {
        var trimmedFinal = TrimDirectorySeparators(finalPath);
        return finalPath.StartsWith(trustedRootPrefix, StringComparison.OrdinalIgnoreCase)
            || trimmedFinal.Equals(trustedRootTrimmed, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimDirectorySeparators(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    // A link at or above the configured Root is part of the trusted location:
    // the user selected that path. Resolve it once through a handle so 8.3
    // names, mapped drives/UNC and junctioned roots compare consistently with
    // the final paths of handles opened below Root.
    private void RefreshTrustedRoot()
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (TryResolveTrustedRoot(out var prefix, out var trimmed))
        {
            trustedRootPrefix = prefix;
            trustedRootTrimmed = trimmed;
        }
    }

    private bool TryResolveTrustedRoot(out string prefix, out string trimmed)
    {
        prefix = rootPrefix;
        trimmed = trustedRootTrimmed;
        var missing = new List<string>();
        string current = Path.TrimEndingDirectorySeparator(Root);
        while (!Directory.Exists(current))
        {
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current)
                return false;
            string name = Path.GetFileName(current);
            if (name.Length == 0)
                return false;
            missing.Add(name);
            current = parent;
        }
        using var handle = TryOpenDirectoryFollowingLinks(current, FILE_READ_ATTRIBUTES, out _);
        if (handle is null || !TryGetFinalPathName(handle, out var finalPath))
            return false;
        var combined = TrimDirectorySeparators(finalPath);
        for (int index = missing.Count - 1; index >= 0; index--)
            combined = Path.Combine(combined, missing[index]);
        trimmed = TrimDirectorySeparators(combined);
        prefix = trimmed + Path.DirectorySeparatorChar;
        return true;
    }

    private static SafeFileHandle? TryOpenDirectoryFollowingLinks(
        string path,
        uint desiredAccess,
        out int error
    )
    {
        error = 0;
        var handle = CreateFileW(
            path,
            desiredAccess,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nint.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            nint.Zero
        );
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return null;
        }
        if (
            !GetFileInformationByHandle(handle, out ByHandleFileInformation info)
            || (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0
        )
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    private bool IsStorageRoot(string directory)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return TrimDirectorySeparators(directory).Equals(TrimDirectorySeparators(Root), comparison);
    }

    // Opens a directory without trusting links below Root. The configured root
    // itself is trusted even when it is a junction; its final path must still
    // match the canonical root captured at construction.
    private SafeFileHandle OpenVerifiedDirectory(string directory)
    {
        if (IsStorageRoot(directory))
        {
            var rootHandle = TryOpenDirectoryFollowingLinks(
                Path.TrimEndingDirectorySeparator(Root),
                GENERIC_READ | GENERIC_WRITE,
                out int rootError
            );
            if (rootHandle is null)
                throw new IOException("Could not open storage directory.", new Win32Exception(rootError));
            if (
                !TryGetFinalPathName(rootHandle, out var rootFinal)
                || !TrimDirectorySeparators(rootFinal)
                    .Equals(trustedRootTrimmed, StringComparison.OrdinalIgnoreCase)
            )
            {
                rootHandle.Dispose();
                throw new StoragePathException(
                    StoragePathFailure.OutsideRoot,
                    "The storage path resolves outside the storage root."
                );
            }
            return rootHandle;
        }
        var handle = TryOpenVerified(
            directory,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            OPEN_EXISTING,
            directory: true,
            out int error
        );
        if (handle is null)
            throw new IOException("Could not open storage directory.", new Win32Exception(error));
        return handle;
    }

    // Create missing directory components one at a time and verify each newly
    // created component through a handle. A failed verification removes the
    // empty directory just created; this bounds the residual path-creation
    // race to the handle verification window ( no file content is written
    // through an unverified handle ).
    private void EnsureDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }
        if (!Directory.Exists(Root) && !TryEnsureRoot())
            throw new IOException("Could not create the storage root directory.");
        if (IsStorageRoot(directory))
        {
            using var rootHandle = OpenVerifiedDirectory(directory);
            return;
        }
        var relative = Path.GetRelativePath(Root, directory);
        if (relative == ".")
        {
            using var rootHandle = OpenVerifiedDirectory(directory);
            return;
        }
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new ArgumentException("Path outside the storage root");
        var current = Path.TrimEndingDirectorySeparator(Root);
        foreach (
            var part in relative.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries
            )
        )
        {
            current = Path.Combine(current, part);
            if (Directory.Exists(current))
            {
                using var existing = OpenVerifiedDirectory(current);
                continue;
            }
            BeforeDirectoryCreateForTests?.Invoke(current);
            Directory.CreateDirectory(current);
            try
            {
                using var created = OpenVerifiedDirectory(current);
            }
            catch
            {
                TryDeleteEmptyDirectory(current);
                throw;
            }
        }
    }

    private static void TryDeleteEmptyDirectory(string directory)
    {
        try
        {
            using var handle = CreateFileW(
                directory,
                DELETE | FILE_READ_ATTRIBUTES,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                nint.Zero,
                OPEN_EXISTING,
                FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,
                nint.Zero
            );
            if (!handle.IsInvalid)
                SetFileDisposition(handle, delete: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup of a directory created in a raced path.
        }
    }

    private bool VerifyDirectory(string directory)
    {
        using var handle = OpenVerifiedDirectory(directory);
        return true;
    }

    private static bool SetFileDisposition(SafeFileHandle handle, bool delete)
    {
        nint buffer = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(buffer, 0, delete ? (byte)1 : (byte)0);
            return SetFileInformationByHandle(handle, FileDispositionInfo, buffer, 1);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void WriteAtomicWindows(string path, ReadOnlySpan<byte> bytes)
    {
        string directory = Path.GetDirectoryName(path)!;
        EnsureDirectory(directory);
        using var dirHandle = OpenVerifiedDirectory(directory);

        // The temporary name is still composed as a path under the verified
        // directory. TryOpenVerified deletes the new file through its handle
        // if a concurrent directory swap makes it resolve outside the root.
        string tempPath = Path.Combine(directory, $".atomic-{Guid.NewGuid():N}.tmp");
        var tempHandle = TryOpenVerified(
            tempPath,
            GENERIC_WRITE | DELETE,
            share: 0,
            CREATE_NEW,
            directory: false,
            out int error
        );
        if (tempHandle is null)
            throw new IOException("Could not create storage temporary file.", new Win32Exception(error));
        bool renamed = false;
        try
        {
            RandomAccess.Write(tempHandle, bytes, 0);
            RenameHandleRelative(tempHandle, dirHandle, Path.GetFileName(path));
            renamed = true;
        }
        finally
        {
            if (!renamed)
            {
                try
                {
                    SetFileDisposition(tempHandle, delete: true);
                }
                catch (Exception)
                {
                    // Best-effort cleanup of the temporary handle.
                }
            }
            tempHandle.Dispose();
        }
    }

    private static void RenameHandleRelative(SafeFileHandle file, SafeFileHandle directory, string newName)
    {
        byte[] nameBytes = Encoding.Unicode.GetBytes(newName);
        int rootOffset = IntPtr.Size == 8 ? 8 : 4;
        int lengthOffset = IntPtr.Size == 8 ? 16 : 8;
        int nameOffset = IntPtr.Size == 8 ? 20 : 12;
        // Include a trailing NUL ( not counted in FileNameLength ) and keep
        // the buffer at least as large as the SDK's sizeof(FILE_RENAME_INFO).
        int size = nameOffset + nameBytes.Length + 2;
        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            // Zero the header padding, then write the union (ReplaceIfExists),
            // root directory handle, UTF-16 length in bytes and file name.
            for (int index = 0; index < nameOffset; index++)
                Marshal.WriteByte(buffer, index, 0);
            Marshal.WriteInt32(buffer, 0, 1);
            Marshal.WriteIntPtr(buffer, rootOffset, directory.DangerousGetHandle());
            Marshal.WriteInt32(buffer, lengthOffset, nameBytes.Length);
            for (int index = 0; index < nameBytes.Length; index++)
                Marshal.WriteByte(buffer, nameOffset + index, nameBytes[index]);
            Marshal.WriteInt16(buffer, nameOffset + nameBytes.Length, 0);
            // SetFileInformationByHandle rejects a non-NULL RootDirectory with
            // ERROR_INVALID_PARAMETER; the underlying NtSetInformationFile
            // supports the directory-relative rename, which keeps the target
            // inside the verified directory handle even if the path is
            // swapped concurrently.
            int status = NtSetInformationFile(file, out _, buffer, (uint)size, FileRenameInfoNt);
            if (status != 0)
            {
                throw new IOException(
                    "Could not replace storage file.",
                    new Win32Exception((int)RtlNtStatusToDosError(status))
                );
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int FileRenameInfoNt = 10; // FileRenameInformation
}

internal enum StoragePathFailure
{
    ReparsePoint,
    OutsideRoot,
    QueryFailed,
}

internal sealed class StoragePathException : IOException
{
    internal StoragePathFailure Failure { get; }

    internal StoragePathException(
        StoragePathFailure failure,
        string message,
        Exception? innerException = null
    )
        : base(message, innerException)
    {
        Failure = failure;
    }
}
