using System.Buffers.Binary;
using System.Globalization;

namespace SteamShim;

public sealed record WorkshopItem(ulong Id, string Title, string Folder);

public sealed partial class LocalWorkshop
{
    public const int DetailsSize = 0x2638;
    public const int DetailsCallbackSize = 0x2640;

    // Live queries keep item snapshots and callback groups alive until the
    // game releases them. Bound the table so leaked handles cannot grow it
    // without limit; creation beyond the limit reports the invalid handle.
    internal const int MaximumLiveQueries = 4096;
    private const int Success = 1;
    private const int Failure = 2;

    private static class QueryLayout
    {
        internal const int Size = 280;
        internal const int Result = 8;
        internal const int ReturnedCount = 12;
        internal const int TotalCount = 16;
    }

    private ulong nextQuery = 2000;
    private readonly object gate = new();

    private sealed class Query(IReadOnlyList<WorkshopItem> items)
    {
        internal readonly IReadOnlyList<WorkshopItem> Items = items;
        internal readonly Dictionary<CallbackDispatcher, CallbackDispatcher.Group> Groups = [];
    }

    private readonly Dictionary<ulong, Query> queries = [];
    private readonly Dictionary<ulong, WorkshopItem> byId = [];
    public IReadOnlyList<WorkshopItem> Items { get; }

    public LocalWorkshop(string root, IniDocument configuration)
    {
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (
                var folder in Directory.EnumerateDirectories(root, "*", options).Order(StringComparer.Ordinal)
            )
            {
                var name = Path.GetFileName(folder);
                if (ulong.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    byId.TryAdd(id, new(id, configuration.Get("UGC", name, name), Path.GetFullPath(folder)));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Workshop content is optional. Do not disable other local data services.
        }
        Items = Array.AsReadOnly(byId.Values.OrderBy(item => item.Id).ToArray());
    }

    private LocalWorkshop(LocalWorkshop source)
    {
        Items = source.Items;
        byId = source.byId;
    }

    public LocalWorkshop NewContext() => new(this);

    private WorkshopItem? FindItem(ulong id) => byId.GetValueOrDefault(id);

    public ulong Create(ulong[]? details = null)
    {
        // Snapshot the actual matches once, preserving requested order.
        var matches = details == null ? Items : details.Select(FindItem).OfType<WorkshopItem>().ToArray();
        lock (gate)
        {
            if (queries.Count >= MaximumLiveQueries)
                return ulong.MaxValue;
            var id = nextQuery++;
            queries.Add(id, new Query(matches));
            return id;
        }
    }

    internal int LiveQueryCount
    {
        get
        {
            lock (gate)
                return queries.Count;
        }
    }

    private IReadOnlyList<WorkshopItem>? Lookup(ulong query)
    {
        lock (gate)
            return queries.GetValueOrDefault(query)?.Items;
    }

    public bool Exists(ulong query) => Lookup(query) != null;

    public bool Release(ulong query)
    {
        Query? removed;
        lock (gate)
            if (!queries.Remove(query, out removed))
                return false;
        // Never hold the query lock while entering a dispatcher.
        foreach (var group in removed.Groups.Values)
            group.Close();
        return true;
    }

    public ulong Send(CallbackDispatcher callbacks, ulong query)
    {
        CallbackDispatcher.Group group;
        int count;
        lock (gate)
        {
            if (!queries.TryGetValue(query, out var current))
                return 0;
            if (!current.Groups.TryGetValue(callbacks, out group!))
                current.Groups.Add(callbacks, group = new(callbacks));
            count = current.Items.Count;
        }
        // Complete copies the payload. Zero the unused fields and padding before publishing it.
        Span<byte> payload = stackalloc byte[QueryLayout.Size];
        payload.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(payload, query);
        BinaryPrimitives.WriteInt32LittleEndian(payload[QueryLayout.Result..], Success);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[QueryLayout.ReturnedCount..], (uint)count);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[QueryLayout.TotalCount..], (uint)count);
        return group.Complete(SteamCallbackIds.UgcQueryCompleted, payload);
    }

    public bool QueryResult(ulong query, uint index, Span<byte> destination, uint appId, ulong steamId)
    {
        var matches = Lookup(query);
        if (matches == null)
        {
            return false;
        }

        // A known query with an invalid index still reports failure in the caller's buffer.
        BinaryPrimitives.WriteInt32LittleEndian(destination[DetailsLayout.Result..], Failure);
        if (index >= matches.Count)
        {
            return false;
        }

        FillDetails(destination, matches[(int)index], appId, steamId);
        return true;
    }

    public ulong RequestDetails(CallbackDispatcher callbacks, ulong id, uint appId, ulong steamId)
    {
        var bytes = new byte[DetailsCallbackSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, id);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(DetailsLayout.Result), Failure);
        var item = FindItem(id);
        if (item != null)
        {
            FillDetails(bytes, item, appId, steamId);
        }

        return callbacks.Complete(SteamCallbackIds.UgcDetailsReceived, bytes);
    }

    public (ulong Size, uint Timestamp, string Folder)? InstallInfo(ulong id)
    {
        var item = FindItem(id);
        if (item == null)
        {
            return null;
        }

        try
        {
            var size = ContentSize(item);
            // The timestamp field carries raw directory attributes for compatibility.
            var attributes = File.GetAttributes(item.Folder);
            if (
                (attributes & FileAttributes.ReparsePoint) != 0
                || (attributes & FileAttributes.Directory) == 0
            )
                return null;
            return (size, (uint)attributes, item.Folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ulong ContentSize(WorkshopItem item)
    {
        try
        {
            // Metadata only. A removed item must never be recreated by a query.
            if (
                !Directory.Exists(item.Folder)
                || (File.GetAttributes(item.Folder) & FileAttributes.ReparsePoint) != 0
            )
                return 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            return SumFileSizes(
                new DirectoryInfo(item.Folder).EnumerateFiles("*", options).Select(file => file.Length)
            );
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    internal static ulong SumFileSizes(IEnumerable<long> lengths)
    {
        ulong total = 0;
        foreach (var length in lengths)
        {
            total = checked(total + checked((ulong)length));
        }
        return total;
    }
}
