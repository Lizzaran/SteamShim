namespace SteamShim.Demo;

// A running game belongs to the first player with a confirmed license.
// Periodic checks also cover offline clients and missed notifications.
internal sealed class LicenseMonitor
{
    private string? player;
    private long nextCheck;
    public SteamData? Data { get; private set; }
    public string? Failure { get; private set; }
    public int Checks { get; private set; }
    public int Events { get; private set; }

    public bool Due(long now) => Failure == null && now >= nextCheck;

    public void OnCallback(int id)
    {
        if (Failure != null)
            return;
        switch (id)
        {
            case 125: // LicensesUpdated_t
            case 1005: // DlcInstalled_t
                Events++;
                nextCheck = 0;
                break;
            case 117: // IPCFailure_t
                Stop("steamIpcFailure");
                break;
            case 704: // SteamShutdown_t
                Stop("steamShutdown");
                break;
        }
    }

    public void Refresh(SteamData data, long now)
    {
        if (Failure != null)
            return;

        Checks++;
        if (player != null && data.SteamId != player && SteamAccount.IsPlayer(data.SteamId))
        {
            Stop("accountChanged");
            return;
        }
        if (data.LicenseStatus == "ready")
            player ??= data.SteamId;
        Data = data;
        nextCheck = now + 1000;
    }

    public void Stop(string reason)
    {
        Failure ??= reason;
        Data = null;
        player = null;
    }
}
