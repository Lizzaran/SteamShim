using SteamShim;

unsafe partial class Program
{
    static void TestTickets()
    {
        // PhotonIntegration is the remaining LOCAL ticket path: the original
        // ticket from the real client is kept, only the AppID field is ours.
        var tickets = new TicketService(
            new FixConfiguration { RealAppId = 5472080, PhotonIntegration = true }
        );
        var photon = new byte[128];
        photon[0x48] = 0x11;
        uint ticketLength = 128;
        Check(
            tickets.ProcessSession(photon, ref ticketLength, 17) == 17
                && BitConverter.ToUInt32(photon, 0x48) == 5472080,
            "Photon app ID patch"
        );

        // Without PhotonIntegration the original ticket passes through
        // completely untouched.
        var passthrough = new TicketService(new FixConfiguration { RealAppId = 5472080 });
        var ticket = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        uint length = 128;
        Check(
            passthrough.ProcessSession(ticket, ref length, 29) == 29 && ticket[0x48] == 0x48,
            "session ticket passes through without Photon"
        );
    }
}
