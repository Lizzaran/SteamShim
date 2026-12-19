namespace SteamShim.Loader;

internal static class ProcessWait
{
    internal static void UntilNoOutstanding(ref int outstanding, TimeSpan limit)
    {
        long deadline = DateTime.UtcNow.Add(limit).Ticks;
        while (Volatile.Read(ref outstanding) > 0 && DateTime.UtcNow.Ticks < deadline)
        {
            Thread.Sleep(50);
        }
    }
}
