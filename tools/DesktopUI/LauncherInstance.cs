namespace SteamShim.DesktopUI;

// Created before Avalonia starts. Only the owning STA thread releases the mutex.
internal sealed class LauncherInstance : IDisposable
{
    private readonly Mutex mutex;
    private readonly EventWaitHandle activation;
    private RegisteredWaitHandle? listener;
    public bool IsPrimary { get; }

    internal LauncherInstance(string name)
    {
        var scope = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true };
        activation = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Activate", scope);
        mutex = new Mutex(false, name, scope);
        try
        {
            IsPrimary = mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            IsPrimary = true;
        }

        if (!IsPrimary)
            activation.Set();
    }

    internal void OnActivation(Action activate)
    {
        listener = ThreadPool.RegisterWaitForSingleObject(
            activation,
            static (state, _) => ((Action)state!).Invoke(),
            activate,
            Timeout.Infinite,
            false
        );
    }

    public void Dispose()
    {
        listener?.Unregister(null);
        if (IsPrimary)
            mutex.ReleaseMutex();
        mutex.Dispose();
        activation.Dispose();
    }
}
