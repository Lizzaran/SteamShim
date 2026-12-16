using SteamShim.Shell.Store;

namespace SteamShim.Shell.ViewModels;

public sealed class StoreChoice(StoreItem item, bool available, Action changed) : ObservableObject
{
    private bool chosen;
    public StoreItem Item => item;
    public bool Available => available;
    public bool Chosen
    {
        get => chosen;
        set => Set(ref chosen, Available && value, changed);
    }
}
