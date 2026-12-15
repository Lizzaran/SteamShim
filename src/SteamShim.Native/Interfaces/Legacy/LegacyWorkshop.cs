using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyCheckWorkshopQuery(nint self, ulong queryHandle) =>
        ToNativeBool(GetInterfaceContext(self).Workshop.Exists(queryHandle));

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyGetWorkshopItemInstallInfo(
        nint self,
        ulong publishedFileId,
        nint sizeOnDiskPointer,
        nint folderBuffer,
        uint folderCapacity
    ) =>
        ReadLegacyWorkshopInstallInfo(self, publishedFileId, sizeOnDiskPointer, folderBuffer, folderCapacity);

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyGetWorkshopItemInstallInfoWithUpdate(
        nint self,
        ulong publishedFileId,
        nint sizeOnDiskPointer,
        nint folderBuffer,
        uint folderCapacity,
        nint needsUpdatePointer
    )
    {
        var result = ReadLegacyWorkshopInstallInfo(
            self,
            publishedFileId,
            sizeOnDiskPointer,
            folderBuffer,
            folderCapacity
        );
        if (result != 0 && needsUpdatePointer != 0)
        {
            *(byte*)needsUpdatePointer = 0;
        }

        return result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyGetWorkshopItemUpdateInfo(
        nint self,
        ulong publishedFileId,
        nint needsUpdatePointer,
        nint isDownloadingPointer,
        nint downloadedBytesPointer,
        nint totalBytesPointer
    )
    {
        var info = Runtime.Workshop.InstallInfo(publishedFileId);
        if (info == null)
        {
            return 0;
        }

        if (needsUpdatePointer != 0)
        {
            *(byte*)needsUpdatePointer = 0;
        }

        if (isDownloadingPointer != 0)
        {
            *(byte*)isDownloadingPointer = 0;
        }

        if (downloadedBytesPointer != 0)
        {
            *(ulong*)downloadedBytesPointer = info.Value.Size;
        }

        if (totalBytesPointer != 0)
        {
            *(ulong*)totalBytesPointer = info.Value.Size;
        }

        return 1;
    }
}
