using System.Buffers.Binary;

namespace SteamShim;

/// <summary>
/// Local session-ticket handling. The original fix's SERVER-backed ticket
/// emulation ( downloading tickets from a remote host ) was removed - no
/// server exists in this project. What remains is genuinely local:
/// Photon games read the AppID from the ticket, so
/// PhotonIntegration=true rewrites our RealAppId into the original ticket;
/// everything else passes through the real client untouched.
/// </summary>
public sealed class TicketService(FixConfiguration configuration)
{
    public uint ProcessSession(Span<byte> ticket, ref uint length, uint originalHandle)
    {
        // The ACTUAL ticket length, not the buffer capacity: a short ticket
        // would have its bytes past the real end patched with garbage.
        if (configuration.PhotonIntegration && length >= 0x4c)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(ticket[0x48..], configuration.RealAppId);
        }

        return originalHandle;
    }
}
