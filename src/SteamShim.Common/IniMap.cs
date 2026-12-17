using System.Buffers.Binary;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim;

/// <summary>
/// In-memory transport for a runtime SteamShim.ini. The launcher creates the
/// mapping for a managed launch; the loader reads it, marks it ready, and hands
/// its name to the injected shim through the environment. No INI file is
/// written for that path. With HideModule the loader instead creates an opaque
/// mapping derived from the target PID; the shim finds it by its own PID and
/// the loader releases it after initialization.
/// </summary>
internal sealed class IniMap : IDisposable
{
    private const int HeaderSize = 8;
    private const int ReadyOffset = 4;
    private const int ConsumedOffset = 5;

    public const string EnvironmentVariable = "STEAMSHIM_INI_MAP";

    private readonly MemoryMappedFile file;
    private readonly MemoryMappedViewAccessor view;

    private IniMap(string name, MemoryMappedFile file, MemoryMappedViewAccessor view)
    {
        Name = name;
        this.file = file;
        this.view = view;
    }

    public string Name { get; }

    public bool IsReady => view.ReadByte(ReadyOffset) != 0;

    public bool IsConsumed => view.ReadByte(ConsumedOffset) != 0;

    public static string NewName() => @"Local\" + Guid.NewGuid().ToString("N");

    // HideModule keeps the per-process transport free of any product name in
    // the object namespace. The shim derives the same name from its own PID so
    // no environment variable has to advertise it.
    internal static string NameForProcess(int processId)
    {
        byte[] hash = SHA256.HashData(
            Encoding.UTF8.GetBytes("SteamShim.IniMap.v1:" + processId.ToString(CultureInfo.InvariantCulture))
        );
        return @"Local\" + Convert.ToHexString(hash.AsSpan(0, 16));
    }

    public static IniMap CreateForProcess(int processId, string text) =>
        Create(NameForProcess(processId), text);

    public static string? ReadForProcess(int processId, bool markConsumed = false)
    {
        try
        {
            if (!markConsumed)
                return Read(NameForProcess(processId));
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Named configuration mappings require Windows.");
            using var file = MemoryMappedFile.OpenExisting(
                NameForProcess(processId),
                MemoryMappedFileRights.ReadWrite
            );
            using var view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            var text = ReadText(view);
            view.Write(ConsumedOffset, (byte)1);
            view.Flush();
            return text;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public static IniMap Create(string name, string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var capacity = HeaderSize + payload.Length;
        var file = MemoryMappedFile.CreateNew(name, capacity, MemoryMappedFileAccess.ReadWrite);
        MemoryMappedViewAccessor? view = null;
        try
        {
            view = file.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.ReadWrite);
            var header = new byte[HeaderSize];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            view.WriteArray(0, header, 0, header.Length);
            view.WriteArray(HeaderSize, payload, 0, payload.Length);
            view.Flush();
            return new IniMap(name, file, view);
        }
        catch
        {
            view?.Dispose();
            file.Dispose();
            throw;
        }
    }

    public static IniMap Open(string name)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Named configuration mappings require Windows.");
        var file = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite);
        MemoryMappedViewAccessor? view = null;
        try
        {
            view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            return new IniMap(name, file, view);
        }
        catch
        {
            view?.Dispose();
            file.Dispose();
            throw;
        }
    }

    public static string Read(string name)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Named configuration mappings require Windows.");
        using var file = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
        using var view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        return ReadText(view);
    }

    public string ReadText() => ReadText(view);

    public void MarkReady()
    {
        view.Write(ReadyOffset, (byte)1);
        view.Flush();
    }

    public void MarkConsumed()
    {
        view.Write(ConsumedOffset, (byte)1);
        view.Flush();
    }

    public void ResetConsumed()
    {
        view.Write(ConsumedOffset, (byte)0);
        view.Flush();
    }

    public void Dispose()
    {
        view.Dispose();
        file.Dispose();
    }

    private static string ReadText(MemoryMappedViewAccessor accessor)
    {
        int length = accessor.ReadInt32(0);
        if (length < 0 || length > accessor.Capacity - HeaderSize)
            throw new InvalidDataException("The runtime configuration mapping is invalid.");
        if (length == 0)
            return "";
        var payload = new byte[length];
        accessor.ReadArray(HeaderSize, payload, 0, length);
        return Encoding.UTF8.GetString(payload);
    }
}
