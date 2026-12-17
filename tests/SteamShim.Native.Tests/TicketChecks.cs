using SteamShim;

unsafe partial class Program
{
    static void TestTickets()
    {
        // The original ticket from the real client is kept; only the AppID
        // field is replaced with our RealAppId.
        var tickets = new TicketService(new FixConfiguration { RealAppId = 5472080 });
        var target = new byte[128];
        target[0x48] = 0x11;
        uint ticketLength = 128;
        Check(
            tickets.ProcessSession(target, ref ticketLength, 17) == 17
                && BitConverter.ToUInt32(target, 0x48) == 5472080,
            "session ticket app ID patch"
        );

        // A ticket too short for the AppID field is left untouched.
        var ticket = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        uint length = 0x4b;
        Check(
            tickets.ProcessSession(ticket, ref length, 29) == 29 && ticket[0x48] == 0x48,
            "short session ticket passes through untouched"
        );
    }
}
