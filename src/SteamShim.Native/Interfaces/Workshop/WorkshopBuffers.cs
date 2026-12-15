namespace SteamShim;

public static unsafe partial class Native
{
    private static bool CopyWorkshopText(string value, nint destinationPointer, uint capacity)
    {
        if (destinationPointer == 0 || capacity == 0)
        {
            return false;
        }

        CopyUtf8String(value, destinationPointer, checked((int)capacity));
        return true;
    }

    private static uint CopyWorkshopItems(LocalWorkshop workshop, nint publishedFileIdsPointer, uint capacity)
    {
        if (publishedFileIdsPointer == 0 || capacity == 0)
        {
            return 0;
        }

        var count = (uint)Math.Min(capacity, (ulong)workshop.Items.Count);
        for (int i = 0; i < count; i++)
        {
            ((ulong*)publishedFileIdsPointer)[i] = workshop.Items[i].Id;
        }

        return count;
    }

    private static byte ReadLegacyWorkshopInstallInfo(
        nint self,
        ulong publishedFileId,
        nint sizeOnDiskPointer,
        nint folderBuffer,
        uint folderCapacity
    )
    {
        lock (SynchronizationRoot)
        {
            var workshop = GetInterfaceContext(self).Workshop;
            // Retain the configuration read for its initialization/error behavior.
            var configuration = Runtime.Configuration;
            return WorkshopGetItemInstallInfo(
                workshop,
                publishedFileId,
                sizeOnDiskPointer,
                folderBuffer,
                folderCapacity,
                0
            );
        }
    }
}
