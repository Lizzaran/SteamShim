namespace SteamShim.Overlay;

/// <summary>
/// Allocation-free enumeration of the remaining steam_api candidates for
/// the cold path where the first match cannot be bound or is inactive.
/// Each MoveNext result is a fresh +1 reference that the consumer must
/// transfer into a binding or release; candidates that were never yielded
/// were never pinned. Combining the standard names and the cached
/// additional modules avoids the array/list that would break the idle-poll
/// allocation contract.
/// </summary>
internal struct AlternativeModuleEnumerator : ISteamApiModuleAlternatives, IDisposable
{
    private readonly nint exclude;
    private int standardIndex;
    private string[]? renamed;
    private int renamedIndex;
    private bool exhausted;
    private nint yielded1;
    private nint yielded2;

    internal AlternativeModuleEnumerator(nint exclude)
    {
        this.exclude = exclude;
        standardIndex = 0;
        renamed = null;
        renamedIndex = 0;
        exhausted = false;
        yielded1 = 0;
        yielded2 = 0;
    }

    public bool MoveNext(out nint module)
    {
        module = 0;
        if (exhausted)
        {
            return false;
        }

        while (standardIndex < SteamApiLocator.StandardNames.Length)
        {
            var name = SteamApiLocator.StandardNames[standardIndex++];
            // flags = 0: increments the module's reference count.
            if (SteamApiLocator.GetModuleHandleExW(0, name, out var handle) && handle != 0)
            {
                if (AlreadySeen(handle))
                {
                    SteamApiLocator.FreeLibrary(handle);
                    continue;
                }
                Remember(handle);
                module = handle;
                return true;
            }
        }

        renamed ??= SteamApiLocator.GetRenamedModules();
        while (renamedIndex < renamed.Length)
        {
            var path = renamed[renamedIndex++];
            if (SteamApiLocator.GetModuleHandleExW(0, path, out var handle) && handle != 0)
            {
                if (AlreadySeen(handle))
                {
                    SteamApiLocator.FreeLibrary(handle);
                    continue;
                }
                Remember(handle);
                module = handle;
                return true;
            }
        }

        exhausted = true;
        return false;
    }

    public void Dispose() => exhausted = true;

    private readonly bool AlreadySeen(nint handle) =>
        handle == exclude || handle == yielded1 || handle == yielded2;

    private void Remember(nint handle)
    {
        if (yielded1 == 0)
        {
            yielded1 = handle;
        }
        else
        {
            yielded2 = handle;
        }
    }
}
