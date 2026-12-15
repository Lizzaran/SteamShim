namespace SteamShim;

public static unsafe partial class Native
{
    private const uint CommitAndReserveMemory = 0x3000;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteRead = 0x20;
    private const uint PageExecuteReadWrite = 0x40;
    private const nuint ForwardingThunkAllocationBytes = 4096;
}
