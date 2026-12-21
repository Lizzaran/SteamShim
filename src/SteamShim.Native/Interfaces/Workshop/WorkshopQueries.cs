namespace SteamShim;

public static unsafe partial class Native
{
    private static ulong CreateWorkshopQuery(LocalWorkshop workshop) => workshop.Create();

    private static byte CopyWorkshopPreviewUrl(
        LocalWorkshop workshop,
        FixConfiguration configuration,
        ulong queryHandle,
        nint destinationBuffer,
        uint capacity
    )
    {
        return ToNativeBool(
            workshop.Exists(queryHandle)
                && CopyWorkshopText(
                    $"https://cdn.akamai.steamstatic.com/steam/apps/{configuration.RealAppId}/header.jpg",
                    destinationBuffer,
                    capacity
                )
        );
    }

    private static byte CopyWorkshopAdditionalPreview(
        LocalWorkshop workshop,
        FixConfiguration configuration,
        ulong queryHandle,
        uint index,
        uint previewIndex,
        nint destinationBuffer,
        uint capacity,
        nint originalFileName,
        uint originalFileNameSize,
        nint previewType
    )
    {
        if (previewIndex != 0 || previewType == 0 || !workshop.Exists(queryHandle))
            return 0;
        if (originalFileName != 0)
            CopyWorkshopText("", originalFileName, originalFileNameSize);
        *(int*)previewType = 0; // k_EItemPreviewType_Image
        return CopyWorkshopPreviewUrl(workshop, configuration, queryHandle, destinationBuffer, capacity);
    }

    // The recovered query options and tag/preview counts only report existence.
    // The ABI entry points still receive all SDK arguments and acquire the lock.
    private static byte WorkshopQueryExists(LocalWorkshop workshop, ulong queryHandle) =>
        ToNativeBool(workshop.Exists(queryHandle));

    // CreateQueryUGCDetailsRequest; native slot 3.
    private static ulong WorkshopCreateQueryUGCDetailsRequest(
        LocalWorkshop workshop,
        nint publishedFileIdsPointer,
        uint publishedFileCount
    )
    {
        if (publishedFileIdsPointer == 0 || publishedFileCount == 0)
        {
            return ulong.MaxValue;
        }

        return workshop.Create(
            new ReadOnlySpan<ulong>(
                (void*)publishedFileIdsPointer,
                checked((int)publishedFileCount)
            ).ToArray()
        );
    }

    // SendQueryUGCRequest; native slot 4.
    private static ulong WorkshopSendQueryUGCRequest(LocalWorkshop workshop, ulong handle)
    {
        return workshop.Send(Runtime.Callbacks, handle);
    }

    // GetQueryUGCResult; native slot 5.
    private static byte WorkshopGetQueryUGCResult(
        LocalWorkshop workshop,
        FixConfiguration configuration,
        ulong handle,
        uint index,
        nint detailsBuffer
    )
    {
        return detailsBuffer == 0
            ? (byte)0
            : ToNativeBool(
                workshop.QueryResult(
                    handle,
                    index,
                    new Span<byte>((void*)detailsBuffer, LocalWorkshop.DetailsSize),
                    configuration.RealAppId,
                    Runtime.SteamId
                )
            );
    }

    // GetQueryUGCTag; native slot 7.
    private static byte WorkshopGetQueryUGCTag(
        LocalWorkshop workshop,
        ulong handle,
        nint valueBuffer,
        uint valueCapacity
    )
    {
        return ToNativeBool(
            workshop.Exists(handle) && CopyWorkshopText("sexual", valueBuffer, valueCapacity)
        );
    }

    // GetQueryUGCTagDisplayName; native slot 8.
    private static byte WorkshopGetQueryUGCTagDisplayName(
        LocalWorkshop workshop,
        ulong handle,
        nint valueBuffer,
        uint valueCapacity
    )
    {
        return ToNativeBool(
            workshop.Exists(handle) && CopyWorkshopText("content", valueBuffer, valueCapacity)
        );
    }

    // GetQueryUGCMetadata; native slot 10.
    private static byte WorkshopGetQueryUGCMetadata(
        LocalWorkshop workshop,
        ulong handle,
        nint metadataBuffer,
        uint metadataCapacity
    )
    {
        return ToNativeBool(
            workshop.Exists(handle) && CopyWorkshopText("steamshim", metadataBuffer, metadataCapacity)
        );
    }

    // GetQueryUGCChildren; native slot 11.
    private static byte WorkshopGetQueryUGCChildren(
        LocalWorkshop workshop,
        ulong handle,
        nint publishedFileIdsPointer,
        uint maxEntries
    )
    {
        return ToNativeBool(
            workshop.Exists(handle) && CopyWorkshopItems(workshop, publishedFileIdsPointer, maxEntries) != 0
        );
    }

    // GetQueryUGCStatistic; native slot 12.
    private static byte WorkshopGetQueryUGCStatistic(
        LocalWorkshop workshop,
        ulong handle,
        nint statisticValuePointer
    )
    {
        if (!workshop.Exists(handle) || statisticValuePointer == 0)
        {
            return 0;
        }

        *(ulong*)statisticValuePointer = 1337;
        return 1;
    }

    // GetQueryUGCKeyValueTag; native slot 16.
    private static byte WorkshopGetQueryUGCKeyValueTagByKey(
        LocalWorkshop workshop,
        ulong handle,
        nint keyPointer,
        nint valueBuffer,
        uint valueCapacity
    )
    {
        return ToNativeBool(
            workshop.Exists(handle)
                && keyPointer != 0
                && CopyWorkshopText("steamshim", valueBuffer, valueCapacity)
        );
    }

    // GetQueryUGCKeyValueTag; native slot 17.
    private static byte WorkshopGetQueryUGCKeyValueTagByIndex(
        LocalWorkshop workshop,
        ulong handle,
        nint keyBuffer,
        uint keyCapacity,
        nint valueBuffer,
        uint valueCapacity
    )
    {
        return ToNativeBool(
            workshop.Exists(handle)
                && CopyWorkshopText("steamshim", keyBuffer, keyCapacity)
                && CopyWorkshopText("steamshim", valueBuffer, valueCapacity)
        );
    }

    // ReleaseQueryUGCRequest; native slot 21.
    private static byte WorkshopReleaseQueryUGCRequest(LocalWorkshop workshop, ulong handle)
    {
        return ToNativeBool(workshop.Release(handle));
    }

    // RequestUGCDetails; native slot 43.
    private static ulong WorkshopRequestUGCDetails(
        LocalWorkshop workshop,
        FixConfiguration configuration,
        ulong publishedFileId
    )
    {
        return workshop.RequestDetails(
            Runtime.Callbacks,
            publishedFileId,
            configuration.RealAppId,
            Runtime.SteamId
        );
    }
}
