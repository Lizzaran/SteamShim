using System.Buffers.Binary;

namespace SteamShim;

public static unsafe partial class Native
{
    // LoadItemDefinitions; native slot 20.
    private static byte InventoryLoadItemDefinitions(CallbackDispatcher callbacks)
    {
        callbacks.AddEvent(SteamCallbackIds.InventoryDefinitionsUpdated, new byte[1]);
        return 1;
    }

    // RequestEligiblePromoItemDefinitionsIDs; native slot 23.
    private static ulong InventoryRequestEligiblePromoItemDefinitionsIDs(
        CallbackDispatcher callbacks,
        ulong steamId
    )
    {
        var eligible = new byte[20];
        eligible[0] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(eligible.AsSpan(4), steamId);
        return callbacks.Complete(SteamCallbackIds.EligiblePromoItemsReceived, eligible);
    }

    // RequestPrices; native slot 26.
    private static ulong InventoryRequestPrices(CallbackDispatcher callbacks)
    {
        return callbacks.Complete(
            SteamCallbackIds.InventoryPricesReceived,
            new byte[] { 1, 0, 0, 0, 85, 83, 68, 0 }
        );
    }

    // GetNumItemsWithPrices; native slot 27.
    private static uint InventoryGetNumItemsWithPrices(LocalInventory inventory)
    {
        return unchecked((uint)inventory.DefinitionCount);
    }

    // GetItemPrice; native slot 29.
    private static byte InventoryGetItemPrice(
        LocalInventory inventory,
        int definitionId,
        nint currentPricePointer,
        nint basePricePointer
    )
    {
        if (
            currentPricePointer == 0
            || basePricePointer == 0
            || !inventory.DefinitionIds.Contains(definitionId)
        )
        {
            return 0;
        }

        *(ulong*)currentPricePointer = 0;
        *(ulong*)basePricePointer = 0;
        return 1;
    }
}
