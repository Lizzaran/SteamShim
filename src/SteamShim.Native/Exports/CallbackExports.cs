using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [ThreadStatic]
    private static nint currentCallbackBuffer;

    [ThreadStatic]
    private static bool isCurrentCallbackLocal;

    [UnmanagedCallersOnly(EntryPoint = "Steam_BGetCallback", CallConvs = [typeof(CallConvCdecl)])]
    public static byte GetCallback(int pipe, nint message)
    {
        try
        {
            if (
                message != 0
                && Runtime != null
                && Runtime.Callbacks.TryDequeue(out var result)
                && result != null
            )
            {
                // Clear the field immediately after freeing: if the new
                // allocation or copy below throws, the stale pointer must not
                // be freed again by the next callback call.
                var previous = currentCallbackBuffer;
                currentCallbackBuffer = 0;
                isCurrentCallbackLocal = false;
                if (previous != 0)
                    NativeMemory.Free((void*)previous);

                var payload = result.Payload;
                var id = result.CallbackId;
                if (result.Handle != 0)
                {
                    payload = new byte[16];
                    id = SteamCallbackIds.ApiCallCompleted;
                    BinaryPrimitives.WriteUInt64LittleEndian(payload, result.Handle);
                    BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), result.CallbackId);
                    BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(12), result.Payload.Length);
                }

                var buffer = (nint)NativeMemory.Alloc((nuint)payload.Length);
                try
                {
                    payload.CopyTo(new Span<byte>((void*)buffer, payload.Length));
                }
                catch
                {
                    NativeMemory.Free((void*)buffer);
                    throw;
                }
                currentCallbackBuffer = buffer;
                *(NativeCallbackMessage*)message = new NativeCallbackMessage
                {
                    User = 1,
                    CallbackId = id,
                    Payload = currentCallbackBuffer,
                    PayloadSize = payload.Length,
                };
                isCurrentCallbackLocal = true;
                return 1;
            }

            isCurrentCallbackLocal = false;
            // A local buffer that FreeLastCallback never consumed would stay
            // allocated forever once this thread forwards callbacks instead.
            if (currentCallbackBuffer != 0)
            {
                NativeMemory.Free((void*)currentCallbackBuffer);
                currentCallbackBuffer = 0;
            }
            if (steamClientHandle == 0)
            {
                return 0;
            }

            var forwarded = (
                (delegate* unmanaged[Cdecl]<int, nint, byte>)
                    NativeLibrary.GetExport(steamClientHandle, "Steam_BGetCallback")
            )(pipe, message);
            if (forwarded != 0)
            {
                PatchWebApiTicketCallback(message);
            }

            return forwarded;
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    private static void PatchWebApiTicketCallback(nint message)
    {
        if (Runtime == null || message == 0)
        {
            return;
        }

        var callback = (NativeCallbackMessage*)message;
        if (
            callback->CallbackId != SteamCallbackIds.TicketForWebApiResponse
            || callback->Payload == 0
            || callback->PayloadSize <= 0
        )
        {
            return;
        }

        try
        {
            Runtime.Tickets.ProcessWebApiResponse(
                new Span<byte>((void*)callback->Payload, callback->PayloadSize)
            );
        }
        catch (Exception error)
        {
            // A malformed or unexpected ticket must never suppress the
            // callback that Steam delivered to the game.
            RecordError(error);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "Steam_FreeLastCallback", CallConvs = [typeof(CallConvCdecl)])]
    public static void FreeCallback(int pipe)
    {
        try
        {
            if (isCurrentCallbackLocal)
            {
                NativeMemory.Free((void*)currentCallbackBuffer);
                currentCallbackBuffer = 0;
                isCurrentCallbackLocal = false;
                return;
            }

            if (steamClientHandle != 0)
            {
                (
                    (delegate* unmanaged[Cdecl]<int, void>)
                        NativeLibrary.GetExport(steamClientHandle, "Steam_FreeLastCallback")
                )(pipe);
            }
        }
        catch (Exception error)
        {
            RecordError(error);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "Steam_GetAPICallResult", CallConvs = [typeof(CallConvCdecl)])]
    public static byte GetCallResult(
        int pipe,
        ulong handle,
        nint destination,
        int capacity,
        int expected,
        nint failedPointer
    )
    {
        try
        {
            if (Runtime != null && Runtime.Callbacks.IsLocalCall(handle))
            {
                if (capacity < 0 || destination == 0 || failedPointer == 0)
                {
                    return 0;
                }

                var done = Runtime.Callbacks.TryGet(
                    handle,
                    expected,
                    new Span<byte>((void*)destination, capacity),
                    out var failed
                );
                if (done)
                {
                    *(byte*)failedPointer = ToNativeBool(failed);
                }

                return ToNativeBool(done);
            }

            if (steamClientHandle == 0)
            {
                return 0;
            }

            return (
                (delegate* unmanaged[Cdecl]<int, ulong, nint, int, int, nint, byte>)
                    NativeLibrary.GetExport(steamClientHandle, "Steam_GetAPICallResult")
            )(pipe, handle, destination, capacity, expected, failedPointer);
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }
}
