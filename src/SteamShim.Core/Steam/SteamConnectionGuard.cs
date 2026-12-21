namespace SteamShim;

/// <summary>
/// Tracks the result of the real Steam client's connection handshake
/// (CreateSteamPipe followed by ConnectToGlobalUser). The Native host
/// subscribes to <see cref="Failed"/> to present the user-visible error.
/// </summary>
internal sealed class SteamConnectionGuard
{
    private int failed;

    internal bool HasFailed => Volatile.Read(ref failed) != 0;

    internal event Action<string>? Failed;

    /// <summary>
    /// Records one connection handshake. A zero pipe or user handle means the
    /// connection does not work; the failure event is raised only once.
    /// </summary>
    internal bool Observe(string operation, int pipe, int user)
    {
        if (pipe != 0 && user != 0)
        {
            return true;
        }
        if (Interlocked.Exchange(ref failed, 1) != 0)
        {
            return false;
        }
        Failed?.Invoke(operation);
        return false;
    }
}
