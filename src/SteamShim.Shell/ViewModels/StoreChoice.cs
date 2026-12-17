using SteamShim.Shell.Store;

namespace SteamShim.Shell.ViewModels;

public sealed class StoreChoice(StoreItem item, bool available, Action changed) : ObservableObject
{
    private bool chosen;
    public StoreItem Item => item;
    public string DisplayName => string.IsNullOrWhiteSpace(item.Name) ? "Unnamed DLC" : item.Name;
    public bool Available => available;
    public bool Chosen
    {
        get => chosen;
        set => Set(ref chosen, Available && value, changed);
    }
}
