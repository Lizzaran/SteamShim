namespace SteamShim;

public static unsafe partial class Native
{
    private const uint CommitAndReserveMemory = 0x3000;
    private const uint MemCommit = 0x1000;
    private const uint PageNoAccess = 0x01;
    private const uint PageExecute = 0x10;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteRead = 0x20;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageExecuteWriteCopy = 0x80;
    private const uint PageGuard = 0x100;
    private const nuint ForwardingThunkAllocationBytes = 4096;
}
