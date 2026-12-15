using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    private static uint GetLegacyAuthSessionTicket(
        nint self,
        nint ticketBuffer,
        int bufferCapacity,
        nint ticketLengthPointer,
        int originalSlot
    )
    {
        var handle = (
#if STEAMSHIM_X86
            (delegate* unmanaged[Thiscall]<nint, nint, int, nint, uint>)GetOriginalMethod(self, originalSlot)
#else
            (delegate* unmanaged[Cdecl]<nint, nint, int, nint, uint>)GetOriginalMethod(self, originalSlot)
#endif
        )(GetOriginalInterface(self), ticketBuffer, bufferCapacity, ticketLengthPointer);
        if (ticketBuffer != 0 && ticketLengthPointer != 0 && bufferCapacity >= 0)
        {
            // Fault tolerance: a failure while rewriting the ticket must never
            // escape into the game - the raw original handle stays valid.
            try
            {
                return Runtime.Tickets.ProcessSession(
                    new Span<byte>((void*)ticketBuffer, bufferCapacity),
                    ref *(uint*)ticketLengthPointer,
                    handle
                );
            }
            catch (Exception error)
            {
                DebugLog($"Auth session ticket rewrite failed: {error.Message}");
                RecordError(error);
            }
        }

        return handle;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static uint LegacyGetAuthSessionTicketAtSlot11(
        nint self,
        nint ticketBuffer,
        int bufferCapacity,
        nint ticketLengthPointer
    ) => GetLegacyAuthSessionTicket(self, ticketBuffer, bufferCapacity, ticketLengthPointer, 11);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static uint LegacyGetAuthSessionTicketAtSlot12(
        nint self,
        nint ticketBuffer,
        int bufferCapacity,
        nint ticketLengthPointer
    ) => GetLegacyAuthSessionTicket(self, ticketBuffer, bufferCapacity, ticketLengthPointer, 12);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static uint LegacyGetAuthSessionTicketAtSlot13(
        nint self,
        nint ticketBuffer,
        int bufferCapacity,
        nint ticketLengthPointer
    ) => GetLegacyAuthSessionTicket(self, ticketBuffer, bufferCapacity, ticketLengthPointer, 13);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static int LegacyInitiateGameConnection(
        nint self,
        nint authBlob,
        int bufferCapacity,
        ulong steamId,
        nint gameIdPointer,
        uint serverIp,
        ushort serverPort,
        byte secure
    )
    {
        // A null gameID pointer must never crash the host - Steam itself
        // dereferences it, but our emulation reports failure instead of
        // taking the process down ( games probe capabilities this way ).
        if (gameIdPointer == 0)
        {
            DebugLog("InitiateGameConnection: null gameID pointer - returning failure.");
            return 0;
        }

        return (
#if STEAMSHIM_X86
            (delegate* unmanaged[Thiscall]<
#else
            (delegate* unmanaged[Cdecl]<
#endif
                nint,
                nint,
                int,
                ulong,
                ulong,
                uint,
                ushort,
                byte,
                int>)GetOriginalMethod(self, 3)
        )(
            GetOriginalInterface(self),
            authBlob,
            bufferCapacity,
            steamId,
            *(ulong*)gameIdPointer,
            serverIp,
            serverPort,
            secure
        );
    }
}
