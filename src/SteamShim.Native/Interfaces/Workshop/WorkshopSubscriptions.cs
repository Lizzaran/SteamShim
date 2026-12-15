namespace SteamShim;

public static unsafe partial class Native
{
    // GetNumSubscribedItems; native slot 74.
    private static uint WorkshopGetNumSubscribedItems(LocalWorkshop workshop)
    {
        return unchecked((uint)workshop.Items.Count);
    }

    // GetSubscribedItems; native slot 75.
    private static uint WorkshopGetSubscribedItems(
        LocalWorkshop workshop,
        nint publishedFileIdsPointer,
        uint maxEntries
    )
    {
        return CopyWorkshopItems(workshop, publishedFileIdsPointer, maxEntries);
    }

    // GetItemState; native slot 76.
    private static uint WorkshopGetItemState(LocalWorkshop workshop, ulong publishedFileId)
    {
        return workshop.Items.Any(item => item.Id == publishedFileId) ? 5U : 0U;
    }

    // GetItemInstallInfo; native slot 77.
    private static byte WorkshopGetItemInstallInfo(
        LocalWorkshop workshop,
        ulong publishedFileId,
        nint sizeOnDiskPointer,
        nint folderBuffer,
        uint folderCapacity,
        nint timestampPointer
    )
    {
        var info = workshop.InstallInfo(publishedFileId);
        if (info == null)
        {
            return 0;
        }

        if (sizeOnDiskPointer != 0)
        {
            *(ulong*)sizeOnDiskPointer = info.Value.Size;
        }

        if (timestampPointer != 0)
        {
            *(uint*)timestampPointer = info.Value.Timestamp;
        }

        if (folderBuffer != 0 && folderCapacity != 0)
        {
            CopyUtf8String(info.Value.Folder, folderBuffer, checked((int)folderCapacity));
        }

        return 1;
    }
}
