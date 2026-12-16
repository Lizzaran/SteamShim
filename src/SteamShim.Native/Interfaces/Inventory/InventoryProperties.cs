using System.Globalization;

namespace SteamShim;

public static unsafe partial class Native
{
    // StartUpdateProperties; native slot 30.
    private static ulong InventoryStartUpdateProperties(
        LocalInventory inventory,
        CallbackDispatcher callbacks
    )
    {
        // The recovered body allocated an update object but never appended
        // it to the result list, so SetProperty/SubmitUpdateProperties
        // failed on the returned handle. Register the update handle as a
        // REAL inventory result - the same registration the local test
        // behavior relies on ( inventory.Create ): the property setters and
        // the submit accept registered results only. The update result
        // starts EMPTY; SetPropertyCore adds exactly the touched item ids,
        // so a submitted update reports the items it actually changed.
        return (ulong)inventory.Create(callbacks, []);
    }

    // RemoveProperty; native slot 31.
    private static byte InventoryRemoveProperty(
        LocalInventory inventory,
        ulong handle,
        ulong itemId,
        nint propertyNamePointer
    )
    {
        if (propertyNamePointer == 0)
        {
            return 0;
        }

        return ToNativeBool(inventory.RemoveProperty(handle, itemId, ReadUtf8String(propertyNamePointer)));
    }

    /// <summary>
    /// Shared shape for every SetProperty overload: reject a null name
    /// pointer, forward the pre-formatted value, map the result to the native
    /// boolean. The overloads only differ in how they stringify the value.
    /// </summary>
    private static byte SetProperty(
        LocalInventory inventory,
        ulong handle,
        ulong itemId,
        nint propertyNamePointer,
        string value
    )
    {
        if (propertyNamePointer == 0)
        {
            return 0;
        }

        return ToNativeBool(
            inventory.SetProperty(handle, itemId, ReadUtf8String(propertyNamePointer), value)
        );
    }

    // SetProperty; native slot 32.
    private static byte InventorySetPropertyFloat(
        LocalInventory inventory,
        ulong handle,
        ulong itemId,
        nint propertyNamePointer,
        float value
    ) =>
        SetProperty(
            inventory,
            handle,
            itemId,
            propertyNamePointer,
            value.ToString("F6", CultureInfo.InvariantCulture)
        );

    // SetProperty; native slot 33.
    private static byte InventorySetPropertyInt64(
        LocalInventory inventory,
        ulong handle,
        ulong itemId,
        nint propertyNamePointer,
        long value
    ) =>
        SetProperty(
            inventory,
            handle,
            itemId,
            propertyNamePointer,
            value.ToString(CultureInfo.InvariantCulture)
        );

    // SetProperty; native slot 34.
    private static byte InventorySetPropertyBool(
        LocalInventory inventory,
        ulong handle,
        ulong itemId,
        nint propertyNamePointer,
        byte value
    ) => SetProperty(inventory, handle, itemId, propertyNamePointer, value == 0 ? "false" : "true");

    // SetProperty; native slot 35.
    private static byte InventorySetPropertyString(
        LocalInventory inventory,
        ulong handle,
        ulong itemId,
        nint propertyNamePointer,
        nint propertyValuePointer
    )
    {
        if (propertyValuePointer == 0)
        {
            return 0;
        }

        return SetProperty(
            inventory,
            handle,
            itemId,
            propertyNamePointer,
            ReadUtf8String(propertyValuePointer)
        );
    }

    // SubmitUpdateProperties; native slot 36.
    private static byte InventorySubmitUpdateProperties(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        ulong handle,
        nint resultHandlePointer
    )
    {
        if (resultHandlePointer == 0 || !inventory.Submit(callbacks, handle))
        {
            return 0;
        }

        *(int*)resultHandlePointer = unchecked((int)handle);
        return 1;
    }

    // InspectItem; native slot 37.
    private static byte InventoryInspectItem(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultHandlePointer,
        nint itemTokenPointer
    )
    {
        if (itemTokenPointer == 0)
        {
            return 0;
        }

        return CreateAllInventoryItems(inventory, callbacks, resultHandlePointer);
    }
}
