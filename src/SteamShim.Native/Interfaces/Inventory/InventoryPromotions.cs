namespace SteamShim;

public static unsafe partial class Native
{
    // AddPromoItems; native slot 13.
    private static byte InventoryAddPromoItems(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultHandlePointer,
        nint itemDefinitionsPointer,
        uint itemCount
    )
    {
        if (itemDefinitionsPointer == 0 || itemCount == 0)
        {
            return 0;
        }

        return CreateAllInventoryItems(inventory, callbacks, resultHandlePointer);
    }

    // ConsumeItem; native slot 14.
    private static byte InventoryConsumeItem(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultHandlePointer,
        ulong itemId,
        uint quantity
    )
    {
        if (itemId == 0 || quantity == 0)
        {
            return 0;
        }

        return CreateAllInventoryItems(inventory, callbacks, resultHandlePointer);
    }

    // ExchangeItems; native slot 15.
    private static byte InventoryExchangeItems(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultHandlePointer,
        nint generatedItemsPointer,
        nint generatedQuantitiesPointer,
        uint generatedItemCount,
        nint destroyedItemsPointer,
        nint destroyedQuantitiesPointer,
        uint destroyedItemCount
    )
    {
        if (
            resultHandlePointer == 0
            || generatedItemsPointer == 0
            || generatedQuantitiesPointer == 0
            || generatedItemCount == 0
            || destroyedItemsPointer == 0
            || destroyedQuantitiesPointer == 0
            || destroyedItemCount == 0
        )
        {
            // The SDK contract only writes a result handle on success:
            // reporting success without one ( the recovered body's
            // behavior ) left the game with an undefined handle. Fail
            // cleanly instead, consistent with the sibling methods.
            return 0;
        }

        return CreateAllInventoryItems(inventory, callbacks, resultHandlePointer);
    }

    // TransferItemQuantity; native slot 16.
    private static byte InventoryTransferItemQuantity(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultHandlePointer,
        ulong sourceItemId,
        uint quantity,
        ulong destinationItemId
    )
    {
        if (sourceItemId == 0 || quantity == 0 || destinationItemId == 0)
        {
            return 0;
        }

        return CreateAllInventoryItems(inventory, callbacks, resultHandlePointer);
    }

    // TradeItems; native slot 19.
    private static byte InventoryTradeItems(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        nint resultHandlePointer,
        nint givenItemsPointer,
        nint givenQuantitiesPointer,
        uint givenItemCount,
        nint receivedItemsPointer,
        nint receivedQuantitiesPointer,
        uint receivedItemCount
    )
    {
        if (
            givenItemsPointer == 0
            || givenQuantitiesPointer == 0
            || givenItemCount == 0
            || receivedItemsPointer == 0
            || receivedQuantitiesPointer == 0
            || receivedItemCount == 0
        )
        {
            return 0;
        }

        return CreateAllInventoryItems(inventory, callbacks, resultHandlePointer);
    }
}
