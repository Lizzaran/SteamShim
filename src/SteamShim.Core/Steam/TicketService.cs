using System.Buffers.Binary;

namespace SteamShim;

/// <summary>
/// Local session-ticket handling. The original fix's SERVER-backed ticket
/// emulation ( downloading tickets from a remote host ) was removed - no
/// server exists in this project. What remains is genuinely local: games such
/// as Photon titles read the AppID from the ticket, so every ticket gets our
/// RealAppId at the AppID offset; everything else passes through untouched.
/// </summary>
public sealed class TicketService(FixConfiguration configuration)
{
    public uint ProcessSession(Span<byte> ticket, ref uint length, uint originalHandle)
    {
        // The ACTUAL ticket length, not the buffer capacity: a short ticket
        // would have its bytes past the real end patched with garbage.
        // The declared length must also fit in the caller's buffer. When it
        // does not ( or the buffer is too small for the patched region ), leave
        // the ticket untouched and return the original handle unchanged.
        if (length >= 0x4c && length <= (uint)ticket.Length)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(ticket[0x48..], configuration.RealAppId);
        }

        return originalHandle;
    }
}
