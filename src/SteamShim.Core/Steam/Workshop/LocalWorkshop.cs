using System.Buffers.Binary;
using System.Globalization;

namespace SteamShim;

public sealed record WorkshopItem(ulong Id, string Title, string Folder);

public sealed partial class LocalWorkshop
{
    public const int DetailsSize = 0x2630;
    public const int DetailsCallbackSize = 0x2638;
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
    private readonly Dictionary<ulong, ulong[]> requestedIdsByQuery = [];
    public IReadOnlyList<WorkshopItem> Items { get; }

    public LocalWorkshop(string root, IniDocument configuration)
    {
        var items = new List<WorkshopItem>();
        Items = items;
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(folder);
            if (ulong.TryParse(name, CultureInfo.InvariantCulture, out var id))
            {
                items.Add(new(id, configuration.Get("UGC", name, name), Path.GetFullPath(folder)));
            }
        }
    }

    private LocalWorkshop(LocalWorkshop source)
    {
        Items = source.Items;
    }

    public LocalWorkshop NewContext() => new(this);

    private WorkshopItem? FindItem(ulong id) => Items.FirstOrDefault(item => item.Id == id);

    public ulong Create(ulong[]? details = null)
    {
        var id = nextQuery++;
        requestedIdsByQuery.Add(id, details ?? []);
        return id;
    }

    public bool Exists(ulong query) => requestedIdsByQuery.ContainsKey(query);

    public bool Release(ulong query) => requestedIdsByQuery.Remove(query);

    public ulong Send(CallbackDispatcher callbacks, ulong query)
    {
        // Complete copies the payload. Zero the unused fields and padding before publishing it.
        Span<byte> payload = stackalloc byte[QueryLayout.Size];
        payload.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(payload, query);
        BinaryPrimitives.WriteInt32LittleEndian(payload[QueryLayout.Result..], Success);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[QueryLayout.ReturnedCount..], (uint)Items.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[QueryLayout.TotalCount..], (uint)Items.Count);
        return callbacks.Complete(SteamCallbackIds.UgcQueryCompleted, payload);
    }

    public bool QueryResult(ulong query, uint index, Span<byte> destination, uint appId, ulong steamId)
    {
        if (!requestedIdsByQuery.TryGetValue(query, out var requestedIds))
        {
            return false;
        }

        // A known query with an invalid index still reports failure in the caller's buffer.
        BinaryPrimitives.WriteInt32LittleEndian(destination[DetailsLayout.Result..], Failure);
        if (index >= Items.Count)
        {
            return false;
        }

        if (index < requestedIds.Length)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(destination, requestedIds[index]);
        }

        FillDetails(destination, Items[(int)index], appId, steamId);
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

        var files = new LocalStorage(item.Folder);
        var size = SumFileSizes(files.Files().Select(files.Size64));

        // The timestamp field carries raw directory attributes for compatibility.
        return (size, (uint)File.GetAttributes(item.Folder), item.Folder);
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
