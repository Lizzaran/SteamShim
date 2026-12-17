using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyGetItemsWithPrices(nint self, nint definitionIds, nint itemPrices, uint count)
    {
        if (
            definitionIds == 0
            || itemPrices == 0
            || count == 0
            || count
                > (uint)Math.Min(Runtime.Inventory.DefinitionCount, Runtime.Inventory.DefinitionIds.Length)
        )
        {
            return 0;
        }

        for (int i = 0; i < count; i++)
        {
            ((int*)definitionIds)[i] = Runtime.Inventory.DefinitionIds[i];
            ((ulong*)itemPrices)[i] = 0;
        }

        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(STEAMSHIM_CONV)])]
    private static byte LegacyGetItemPrice(nint self, int definitionId, nint itemPrice)
    {
        if (itemPrice == 0 || !Runtime.Inventory.DefinitionIds.Contains(definitionId))
        {
            return 0;
        }

        *(ulong*)itemPrice = 0;
        return 1;
    }
}
