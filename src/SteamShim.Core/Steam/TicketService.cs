using System.Buffers.Binary;

namespace SteamShim;

/// <summary>
/// Local session-ticket handling. The original fix's SERVER-backed ticket
/// emulation ( downloading tickets from a remote host ) was removed - no
/// server exists in this project. What remains is genuinely local: games such
/// as Photon titles read the AppID from the ticket, so every ticket ( the
/// synchronous session ticket and the asynchronous
/// GetTicketForWebApiResponse_t callback ) gets our RealAppId at the AppID
/// offset; everything else passes through untouched.
/// </summary>
public sealed class TicketService(FixConfiguration configuration)
{
    private const int TicketAppIdOffset = 0x48;
    private const int MinimumTicketLength = 0x4c;
    private const int WebApiTicketHeaderSize = 12;
    private const int EResultOffset = 4;
    private const int TicketLengthOffset = 8;
    private const int EResultOk = 1;

    public uint ProcessSession(Span<byte> ticket, ref uint length, uint originalHandle)
    {
        // The ACTUAL ticket length, not the buffer capacity: a short ticket
        // would have its bytes past the real end patched with garbage.
        // The declared length must also fit in the caller's buffer. When it
        // does not ( or the buffer is too small for the patched region ), leave
        // the ticket untouched and return the original handle unchanged.
        if (length >= MinimumTicketLength && length <= (uint)ticket.Length)
        {
            WriteAppId(ticket);
        }

        return originalHandle;
    }

    /// <summary>
    /// Patches the AppID inside a GetTicketForWebApiResponse_t callback payload.
    /// Layout: HAuthTicket ( 4 ), EResult ( 4 ), int32 ticket length ( 4 ), then
    /// the ticket bytes. Web API tickets use the same auth-ticket plus
    /// app-ticket layout as session tickets, so the AppID is at the same 0x48
    /// offset. Only successful callbacks whose declared length covers the
    /// AppID are touched; malformed or failed responses stay unchanged.
    /// </summary>
    internal bool ProcessWebApiResponse(Span<byte> response)
    {
        if (response.Length < WebApiTicketHeaderSize)
        {
            return false;
        }

        if (BinaryPrimitives.ReadInt32LittleEndian(response.Slice(EResultOffset, 4)) != EResultOk)
        {
            return false;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(response.Slice(TicketLengthOffset, 4));
        if (length < MinimumTicketLength || length > response.Length - WebApiTicketHeaderSize)
        {
            return false;
        }

        WriteAppId(response[WebApiTicketHeaderSize..]);
        return true;
    }

    private void WriteAppId(Span<byte> ticket)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(ticket[TicketAppIdOffset..], configuration.RealAppId);
    }
}
