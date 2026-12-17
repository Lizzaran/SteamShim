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
        if (
            !GetFileInformationByHandle(handle, out ByHandleFileInformation info)
            || (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0
            || !HandlePathInsideRoot(handle)
        )
        {
            handle.Dispose();
            throw new IOException("Links are not allowed in the storage path");
        }
        return handle;
    }

    private bool HandlePathInsideRoot(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        uint length;
        while (true)
        {
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0)
                return false;
            if (length < buffer.Capacity)
                break;
            buffer = new StringBuilder((int)length + 1);
        }
        string finalPath = buffer.ToString();
        if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            finalPath = @"\\" + finalPath[8..];
        else if (finalPath.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            finalPath = finalPath[4..];
        string trimmedFinal = finalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string trimmedRoot = Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return finalPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
            || trimmedFinal.Equals(trimmedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private bool VerifyDirectory(string directory)
    {
        using var handle = TryOpenVerified(
            directory,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            OPEN_EXISTING,
            directory: true,
            out int error
        );
        if (handle is null)
            throw new IOException("Could not open storage directory.", new Win32Exception(error));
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
        Directory.CreateDirectory(directory);
        using var dirHandle = TryOpenVerified(
            directory,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            OPEN_EXISTING,
            directory: true,
            out int dirError
        );
        if (dirHandle is null)
            throw new IOException("Could not open storage directory.", new Win32Exception(dirError));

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
