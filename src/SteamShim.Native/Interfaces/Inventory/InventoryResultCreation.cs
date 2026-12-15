namespace SteamShim;

public static unsafe partial class Native
{
    // AddPromoItem and TriggerItemDrop both require only a nonzero definition
    // and return all definitions, matching the recovered behavior.
    private static byte CreateAllInventoryItemsForDefinition(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultPointer,
        int definitionId
    )
    {
        if (definitionId == 0)
        {
            return 0;
        }

        return CreateAllInventoryItems(inventory, callbacks, resultPointer);
    }

    private static byte CreateAllInventoryItems(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultPointer
    )
    {
        if (resultPointer == 0)
        {
            return 0;
        }

        *(int*)resultPointer = inventory.Create(callbacks);
        return 1;
    }
}
