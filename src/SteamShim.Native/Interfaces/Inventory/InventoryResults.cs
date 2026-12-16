namespace SteamShim;

public static unsafe partial class Native
{
    // GetResultStatus; native slot 0.
    private static int InventoryGetResultStatus(LocalInventory inventory, int resultHandle)
    {
        return inventory.Find(resultHandle) != null ? 1 : 8;
    }

    // GetResultTimestamp; native slot 3.
    private static uint InventoryGetResultTimestamp(LocalInventory inventory, int resultHandle)
    {
        return inventory.Find(resultHandle)?.Timestamp ?? 0;
    }

    // CheckResultSteamID; native slot 4.
    private static byte InventoryHasResult(LocalInventory inventory, int resultHandle)
    {
        return ToNativeBool(inventory.Find(resultHandle) != null);
    }

    // DestroyResult; native slot 5.
    private static void InventoryDestroyResult(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        int resultHandle
    )
    {
        inventory.Destroy(callbacks, resultHandle);
    }
}
