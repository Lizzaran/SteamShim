using System.Buffers.Binary;

namespace SteamShim;

public static unsafe partial class Native
{
    // A game that never calls FileReadAsyncComplete must not grow the
    // per-context request table without bound: the dispatcher's handle
    // space is the hard limit, this cap drops pending requests long before
    // that - their completion then fails cleanly with 0, the game can retry.
    private const int MaximumPendingAsyncReads = 1024;

    internal static ulong FileWriteAsync(nint name, nint data, uint length)
    {
        var written = Runtime.Storage.Write(
            ReadUtf8String(name),
            new ReadOnlySpan<byte>((void*)data, checked((int)length))
        );
        return Runtime.Callbacks.Complete(
            SteamCallbackIds.RemoteStorageFileWriteCompleted,
            BitConverter.GetBytes(written ? 1 : 2),
            failed: !written
        );
    }

    internal static ulong FileReadAsync(nint self, nint name, uint offset, uint length)
    {
        var reads = GetInterfaceContext(self).AsyncReads;
        var path = ReadUtf8String(name);
        if (!Runtime.Storage.Exists(path))
            return 0;
        var remaining = Runtime.Storage.Size64(path) - offset;
        if (remaining < 0 || length > int.MaxValue)
            return 0;
        var count = (uint)Math.Min(remaining, length);
        return Runtime.Callbacks.CompleteWithTransfer(
            SteamCallbackIds.RemoteStorageFileReadCompleted,
            handle =>
            {
                var payload = new byte[24];
                BinaryPrimitives.WriteUInt64LittleEndian(payload, handle);
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), 1);
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(12), offset);
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16), count);
                // Register before publishing the event so a concurrent consumer sees the request.
                if (reads.Count >= MaximumPendingAsyncReads)
                {
                    foreach (var stale in reads.Keys)
                    {
                        reads.TryRemove(stale, out _);
                        if (reads.Count < MaximumPendingAsyncReads / 2)
                        {
                            break;
                        }
                    }

                    DebugLog($"FileReadAsync: capped the pending async reads at {MaximumPendingAsyncReads}.");
                }

                reads[handle] = (path, offset, count);
                return payload;
            }
        );
    }

    internal static byte FileReadAsyncComplete(nint self, ulong handle, nint destination, uint length)
    {
        var reads = GetInterfaceContext(self).AsyncReads;
        if (
            !reads.TryGetValue(handle, out var request)
            || length < request.Count
            || (destination == 0 && request.Count != 0)
            || !reads.TryRemove(new(handle, request))
        )
            return 0;

        try
        {
            var buffer = new Span<byte>((void*)destination, (int)request.Count);
            return ToNativeBool(Runtime.Storage.Read(request.Name, buffer, request.Offset) == request.Count);
        }
        finally
        {
            Runtime.Callbacks.EndTransfer(handle);
        }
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
