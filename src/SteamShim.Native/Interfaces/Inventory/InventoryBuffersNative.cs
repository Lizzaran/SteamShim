namespace SteamShim;

// Native buffer layouts and copy operations used by the inventory adapters.
public static unsafe partial class Native
{
    private static byte ReadInventoryItems(
        LocalInventory inventory,
        int resultHandle,
        nint itemsPointer,
        nint countPointer
    )
    {
        var result = inventory.Find(resultHandle);
        if (resultHandle == 0 || countPointer == 0 || result == null)
        {
            return 0;
        }

        var count = (uint*)countPointer;
        if (itemsPointer == 0 || *count < result.Items.Length)
        {
            *count = (uint)result.Items.Length;
            return 1;
        }

        for (int i = 0; i < result.Items.Length; i++)
        {
            ((NativeInventoryItem*)itemsPointer)[i] = new NativeInventoryItem
            {
                InstanceId = unchecked((uint)result.Items[i]),
                DefinitionId = result.Items[i],
                Quantity = 1,
                Flags = 1,
            };
        }

        *count = (uint)result.Items.Length;
        return 1;
    }

    private static byte CreateInventoryItemsById(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultPointer,
        nint idsPointer,
        uint count
    )
    {
        if (resultPointer == 0 || idsPointer == 0 || count == 0)
        {
            return 0;
        }

        var ids = new int[checked((int)count)];
        var source = (ulong*)idsPointer;
        for (int i = 0; i < ids.Length; i++)
        {
            // SteamItemInstanceID_t is 64-bit. The local model keys items by
            // their 32-bit definition id: reject ids that would not survive
            // the narrowing losslessly instead of silently truncating a
            // foreign instance id into a wrong definition.
            if (source[i] > int.MaxValue)
            {
                return 0;
            }

            ids[i] = (int)source[i];
        }

        *(int*)resultPointer = inventory.Create(callbacks, ids);
        return 1;
    }

    private static byte SerializeInventoryResult(
        LocalInventory inventory,
        int resultHandle,
        nint bufferPointer,
        nint sizePointer
    )
    {
        if (resultHandle == 0 || sizePointer == 0)
        {
            return 0;
        }

        var bytes = inventory.Serialize(resultHandle);
        if (bytes == null)
        {
            return 0;
        }

        if (bufferPointer == 0 || *(uint*)sizePointer < bytes.Length)
        {
            *(uint*)sizePointer = (uint)bytes.Length;
        }
        else
        {
            bytes.CopyTo(new Span<byte>((void*)bufferPointer, bytes.Length));
            *(uint*)sizePointer = (uint)bytes.Length;
        }

        return 1;
    }

    private static byte DeserializeInventoryResult(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultPointer,
        nint bufferPointer,
        uint bufferSize
    )
    {
        if (resultPointer == 0 || bufferPointer == 0 || bufferSize == 0)
        {
            return 0;
        }

        var decoded = inventory.Deserialize(
            callbacks,
            new ReadOnlySpan<byte>((void*)bufferPointer, checked((int)bufferSize))
        );
        if (decoded == 0)
        {
            return 0;
        }

        *(int*)resultPointer = decoded;
        return 1;
    }

    private static byte CopyInventoryDefinitionIds(
        LocalInventory inventory,
        nint idsPointer,
        nint countPointer
    )
    {
        if (countPointer == 0)
        {
            return 0;
        }

        var capacity = (uint*)countPointer;
        // Defensive bound: never index past the actual ID list even if the two
        // inventory counters ever diverge again.
        var count = Math.Min(inventory.DefinitionCount, inventory.DefinitionIds.Length);
        if (idsPointer == 0)
        {
            *capacity = (uint)count;
            return 1;
        }
        if (*capacity < (uint)count)
        {
            *capacity = (uint)count;
            return 0;
        }

        for (int i = 0; i < count; i++)
        {
            ((int*)idsPointer)[i] = inventory.DefinitionIds[i];
        }

        *capacity = (uint)count;
        return 1;
    }

    private static byte CopyInventoryDefinitionProperty(
        LocalInventory inventory,
        int definitionId,
        nint propertyPointer,
        nint valuePointer,
        nint sizePointer
    )
    {
        if (definitionId == 0)
        {
            return 0;
        }

        return CopyInventoryPropertyValue(
            inventory.DefinitionProperty(
                definitionId,
                propertyPointer == 0 ? null : ReadUtf8String(propertyPointer)
            ),
            valuePointer,
            sizePointer
        );
    }

    private static byte CopyInventoryPropertyValue(string value, nint valuePointer, nint sizePointer)
    {
        if (sizePointer == 0)
        {
            return 0;
        }

        var required = System.Text.Encoding.UTF8.GetByteCount(value) + 1;
        if (valuePointer == 0 || *(uint*)sizePointer < required)
        {
            *(uint*)sizePointer = (uint)required;
        }
        else
        {
            CopyUtf8String(value, valuePointer, checked((int)*(uint*)sizePointer));
            *(uint*)sizePointer = (uint)required;
        }

        return 1;
    }

    private static byte InventoryGetResultItemProperty(
        LocalInventory inventory,
        int resultHandle,
        uint itemIndex,
        nint propertyPointer,
        nint valuePointer,
        nint sizePointer
    )
    {
        var result = inventory.Find(resultHandle);
        if (result is null || itemIndex >= (uint)result.Items.Length)
        {
            return 0;
        }

        return CopyInventoryPropertyValue(
            inventory.ResultItemProperty(
                result.Items[(int)itemIndex],
                propertyPointer == 0 ? null : ReadUtf8String(propertyPointer)
            ),
            valuePointer,
            sizePointer
        );
    }

    private static byte CopyInventoryPrices(
        LocalInventory inventory,
        nint idsPointer,
        nint currentPricesPointer,
        nint basePricesPointer,
        uint count
    )
    {
        if (
            idsPointer == 0
            || currentPricesPointer == 0
            || basePricesPointer == 0
            || count == 0
            || count > (uint)Math.Min(inventory.DefinitionCount, inventory.DefinitionIds.Length)
        )
        {
            return 0;
        }

        for (int i = 0; i < (int)count; i++)
        {
            ((int*)idsPointer)[i] = inventory.DefinitionIds[i];
            ((ulong*)currentPricesPointer)[i] = 0;
            ((ulong*)basePricesPointer)[i] = 0;
        }

        return 1;
    }
}
