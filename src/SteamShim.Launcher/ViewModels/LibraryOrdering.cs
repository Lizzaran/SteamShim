namespace SteamShim.Launcher.ViewModels;

internal enum LibrarySort
{
    TitleAscending,
    TitleDescending,
    LastPlayed,
    RecentlyAdded,
}

internal static class LibraryOrdering
{
    internal static LibrarySort Restore(string? saved) =>
        Enum.TryParse<LibrarySort>(saved, out var order) && Enum.IsDefined(order)
            ? order
            : LibrarySort.TitleAscending;

    internal static GameCardViewModel[] Apply(this LibrarySort order, IEnumerable<GameCardViewModel> games)
    {
        var pinned = games.OrderByDescending(g => g.IsFavorite);
        var titles = StringComparer.CurrentCultureIgnoreCase;
        var sorted = order switch
        {
            LibrarySort.LastPlayed => pinned
                .ThenByDescending(g => g.Record.LastPlayed)
                .ThenBy(g => g.Title, titles),
            LibrarySort.RecentlyAdded => pinned
                .ThenByDescending(g => g.Record.CreatedAt)
                .ThenBy(g => g.Title, titles),
            LibrarySort.TitleDescending => pinned.ThenByDescending(g => g.Title, titles),
            _ => pinned.ThenBy(g => g.Title, titles),
        };
        return sorted.ThenBy(g => g.Record.Id).ToArray();
    }
}
