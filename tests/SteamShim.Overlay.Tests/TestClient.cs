using SteamShim.Overlay;

internal sealed class TestClient : ISteamClient
{
    internal int Disposals { get; private set; }
    internal Func<int, int>? ReadPipe { get; init; }
    internal Action? OnShutdown { get; set; }
    private int currentPipe;
    public int CurrentPipe
    {
        get => ReadPipe?.Invoke(currentPipe) ?? currentPipe;
        set => currentPipe = value;
    }
    internal int NewPipe { get; set; } = 1;
    internal bool Enabled { get; set; }
    internal bool UtilitiesAvailable { get; set; } = true;
    internal int Starts { get; private set; }
    internal int Stops { get; private set; }
    internal OverlayResult StartupResult { get; set; }
    internal Exception? InitializeError { get; init; }
    internal Exception? ShutdownError { get; init; }

    public OverlayResult Initialize()
    {
        Starts++;
        if (InitializeError is not null)
        {
            throw InitializeError;
        }
        if (StartupResult == OverlayResult.Ok)
        {
            CurrentPipe = NewPipe;
        }

        return StartupResult;
    }

    public OverlayResult CheckOverlay()
    {
        if (!UtilitiesAvailable)
        {
            return OverlayResult.UtilitiesUnavailable;
        }

        return Enabled ? OverlayResult.Enabled : OverlayResult.Ok;
    }

    public void Shutdown()
    {
        Stops++;
        if (ShutdownError is not null)
        {
            throw ShutdownError;
        }

        CurrentPipe = 0;
        OnShutdown?.Invoke();
    }

    public void Dispose() => Disposals++;
}
