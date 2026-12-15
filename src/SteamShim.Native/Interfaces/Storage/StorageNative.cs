using System.Buffers.Binary;

namespace SteamShim;

public static unsafe partial class Native
{
    internal static ulong FileWriteAsync(nint name, nint data, uint length)
    {
        Runtime.Storage.Write(
            ReadUtf8String(name),
            new ReadOnlySpan<byte>((void*)data, checked((int)length))
        );
        return Runtime.Callbacks.Complete(
            SteamCallbackIds.RemoteStorageFileWriteCompleted,
            BitConverter.GetBytes(1)
        );
    }

    internal static ulong FileReadAsync(nint self, nint name, uint offset, uint length)
    {
        // The recovered completion reads from the beginning of the file. The
        // requested offset is reported in the callback but is not applied there.
        var payload = new byte[24];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(12), offset);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16), length);
        var handle = Runtime.Callbacks.CompleteWithHandle(
            SteamCallbackIds.RemoteStorageFileReadCompleted,
            value =>
            {
                BinaryPrimitives.WriteUInt64LittleEndian(payload, value);
                return payload;
            }
        );
        lock (SynchronizationRoot)
        {
            GetInterfaceContext(self).AsyncReadFileNames[handle] = ReadUtf8String(name);
        }

        return handle;
    }

    internal static byte FileReadAsyncComplete(nint self, ulong handle, nint destination, uint length)
    {
        string? name;
        lock (SynchronizationRoot)
        {
            GetInterfaceContext(self).AsyncReadFileNames.TryGetValue(handle, out name);
        }

        return name == null
            ? (byte)0
            : ToNativeBool(
                Runtime.Storage.Read(name, new Span<byte>((void*)destination, checked((int)length))) != 0
            );
    }

    internal static ulong ShareFile(nint name)
    {
        var payload = new byte[280];
        payload[0] = 1;
        fixed (byte* pointer = payload)
        {
            CopyUtf8String(ReadUtf8String(name), (nint)(pointer + 16), 260);
        }

        return Runtime.Callbacks.Complete(SteamCallbackIds.RemoteStorageFileShared, payload);
    }
}
