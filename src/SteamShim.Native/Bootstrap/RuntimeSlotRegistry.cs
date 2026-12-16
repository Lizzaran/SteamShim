using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // Live slot registry: extracts ( family, method ) -> vtable slot at RUNTIME
    // from the GAME'S OWN steam_api64.dll - the same thunk analysis as
    // tools/generate_flat_registry.py, just inside the target process. Even
    // brand-new interface versions are handled correctly right away: the
    // authoritative source ( the flat thunks of the DLL the game links
    // against ) travels along in the game process. If it is missing, the
    // checked-in registry remains in force.

    private static Dictionary<string, Dictionary<string, int>>? liveSlots;
    private static Dictionary<string, string>? livePins;
    private static bool liveScanAttempted;

    /// <summary>Family pin from the live registry ( e.g. "ISteamFriends" -> "SteamFriends017" ).</summary>
    internal static string? GetLivePinnedVersion(string familyName)
    {
        EnsureLiveScan();
        return livePins != null && livePins.TryGetValue(familyName, out var pin) ? pin : null;
    }

    /// <summary>Slot verification against the family's live registry.</summary>
    internal static int? GetLiveSlotForFamily(string familyName, string method)
    {
        EnsureLiveScan();
        if (
            liveSlots != null
            && liveSlots.TryGetValue(familyName, out var methods)
            && methods.TryGetValue(method, out var slot)
        )
        {
            return slot;
        }

        return null;
    }

    private static void EnsureLiveScan()
    {
        if (liveScanAttempted)
        {
            return;
        }

        liveScanAttempted = true;
        try
        {
            ScanSteamApiModule();
        }
        catch (Exception error)
        {
            DebugLog($"Live slot registry: scan failed ({error.Message}) - keeping the checked-in registry.");
        }
    }

    private static void ScanSteamApiModule()
    {
        var module = GetModuleHandleW("steam_api64.dll");
        if (module == 0)
        {
            module = GetModuleHandleW("steam_api.dll");
        }

        if (module == 0)
        {
            DebugLog("Live-Slot-Registry: no steam_api loaded - staying with the checked-in registry.");
            return;
        }

        var slots = new Dictionary<string, Dictionary<string, int>>();
        var pins = new Dictionary<string, string>();
        var baseAddress = (byte*)module;
        if (baseAddress[0] != 0x4D || baseAddress[1] != 0x5A)
        {
            return;
        }

        var peOffset = *(int*)(baseAddress + 0x3C);
        var ntHeaders = baseAddress + peOffset;
        if (ntHeaders[0] != 0x50 || ntHeaders[1] != 0x45)
        {
            return;
        }

        var optionalHeader = ntHeaders + 24;
        // The export directory sits at OptionalHeader+112 for PE32+ but at
        // +96 for PE32 - reading the fixed PE32+ offset parsed the resource
        // directory as exports on 32-bit modules.
        var magic = *(ushort*)optionalHeader;
        var exportRva = *(uint*)(optionalHeader + (magic == 0x20B ? 112 : 96));
        if (exportRva == 0)
        {
            return;
        }

        var exportDir = baseAddress + exportRva;
        var numberOfNames = *(uint*)(exportDir + 0x18);
        var namesRva = *(uint*)(exportDir + 0x20);
        var ordinalsRva = *(uint*)(exportDir + 0x24);
        var functionsRva = *(uint*)(exportDir + 0x1C);
        var names = (uint*)(baseAddress + namesRva);
        var ordinals = (ushort*)(baseAddress + ordinalsRva);
        var functions = (uint*)(baseAddress + functionsRva);
        var slotsFound = 0;

        for (uint i = 0; i < numberOfNames && i < 4096; i++)
        {
            var name = ReadAnsi(baseAddress + names[i]);
            if (name.Length == 0)
            {
                continue;
            }

            if (name.StartsWith("SteamAPI_I", StringComparison.Ordinal))
            {
                // Flat thunk: SteamAPI_<IFamily>_<Method> - the family ends at
                // the next underscore, the remainder is the method name.
                var familyStart = "SteamAPI_".Length;
                var familyEnd = name.IndexOf('_', familyStart);
                if (familyEnd <= familyStart)
                {
                    continue;
                }

                var family = name[familyStart..familyEnd];
                if (!family.StartsWith("ISteam", StringComparison.Ordinal))
                {
                    continue;
                }

                var method = name[(familyEnd + 1)..];
                if (method.Length == 0 || method.StartsWith("v", StringComparison.Ordinal))
                {
                    // vNNN suffixes ( overloads of a method ) are not target
                    // slots - the real thunk has no suffix.
                    continue;
                }

                var ordinal = ordinals[i];
                var functionAddress = baseAddress + functions[ordinal];
                var slot = ReadThunkSlot(functionAddress);
                if (slot is null)
                {
                    continue;
                }

                if (!slots.TryGetValue(family, out var familySlots))
                {
                    familySlots = slots[family] = new Dictionary<string, int>();
                }

                // First entry wins ( consistent with the offline merge logic;
                // overloads can carry different slots ).
                if (!familySlots.ContainsKey(method))
                {
                    familySlots[method] = slot.Value;
                    slotsFound++;
                }

                continue;
            }

            if (
                name.StartsWith("SteamAPI_Steam", StringComparison.Ordinal)
                && name.EndsWith("v", StringComparison.Ordinal) is false
            )
            {
                // Versioned accessor: SteamAPI_Steam<Family>_vNNN pins the
                // version of this DLL for the family.
                var rest = name["SteamAPI_".Length..];
                var separator = rest.IndexOf("_v", StringComparison.Ordinal);
                if (separator > 0 && rest.Length == separator + 5)
                {
                    var family = "I" + rest[..separator];
                    var digits = rest[(separator + 2)..];
                    if (
                        digits.Length == 3
                        && char.IsAsciiDigit(digits[0])
                        && char.IsAsciiDigit(digits[1])
                        && char.IsAsciiDigit(digits[2])
                    )
                    {
                        pins.TryAdd(family, rest[..separator] + digits);
                    }
                }
            }
        }

        // ISteamClient has no versioned accessor - the pin sits as an ASCII
        // string in the DLL's data section ( e.g. "SteamClient017" ).
        if (!pins.ContainsKey("ISteamClient"))
        {
            var clientPin = FindAsciiPattern(baseAddress, ntHeaders);
            if (clientPin is { Length: > 0 })
            {
                pins.TryAdd("ISteamClient", clientPin);
            }
        }

        if (slotsFound > 0 || pins.Count > 0)
        {
            liveSlots = slots;
            livePins = pins;
            DebugLog(
                $"Live-Slot-Registry from steam_api: {slots.Count} families, "
                    + $"{slotsFound} slots, {pins.Count} pins ({pins.GetValueOrDefault("ISteamClient")})."
            );
        }
        else
        {
            DebugLog(
                "Live-Slot-Registry: no thunks extractable ( e.g. 32-bit API ) - the checked-in registry stays active."
            );
        }
    }

    private static string ReadAnsi(byte* address)
    {
        var end = address;
        while (*end != 0)
        {
            end++;
        }

        return System.Text.Encoding.ASCII.GetString(address, (int)(end - address));
    }

    /// <summary>
    /// Flat thunk pattern ( x64 ): mov (%rcx),%rax; jmp *(%rax) / *0xXX(%rax) /
    /// *0xXXXXXXXX(%rax). The slot sits in the jump displacement.
    /// </summary>
    private static int? ReadThunkSlot(byte* function)
    {
        if (function[0] != 0x48 || function[1] != 0x8B || function[2] != 0x01)
        {
            return null;
        }

        if (function[3] == 0x48 && function[4] == 0xFF && function[5] == 0x20)
        {
            return 0;
        }

        if (function[3] == 0x48 && function[4] == 0xFF && function[5] == 0x60)
        {
            var displacement = function[6];
            if (displacement % 8 == 0)
            {
                return displacement / 8;
            }

            return null;
        }

        if (function[3] == 0x48 && function[4] == 0xFF && function[5] == 0xA0)
        {
            var displacement = *(uint*)(function + 7);
            if (displacement % 8 == 0 && displacement < 0x800)
            {
                return (int)(displacement / 8);
            }
        }

        return null;
    }

    /// <summary>Bounded search for an ASCII string in the loaded module's data sections.</summary>
    private static string? FindAsciiPattern(byte* baseAddress, byte* ntHeaders)
    {
        var sectionCount = *(ushort*)(ntHeaders + 6);
        var optionalHeaderSize = *(ushort*)(ntHeaders + 20);
        var sectionTable = ntHeaders + 24 + optionalHeaderSize;
        for (int i = 0; i < sectionCount && i < 16; i++)
        {
            var section = sectionTable + i * 40;
            var virtualSize = *(uint*)(section + 8);
            var virtualAddress = *(uint*)(section + 12);
            if (virtualSize == 0 || virtualSize > 0x200000)
            {
                continue;
            }

            var region = baseAddress + virtualAddress;
            for (uint offset = 0; offset + 14 < virtualSize; offset++)
            {
                if (region[offset] != (byte)'S')
                {
                    continue;
                }

                var candidate = ReadAnsi(region + offset);
                if (
                    candidate.Length == 14
                    && candidate.StartsWith("SteamClient0", StringComparison.Ordinal)
                    && char.IsAsciiDigit(candidate[11])
                    && char.IsAsciiDigit(candidate[12])
                    && char.IsAsciiDigit(candidate[13])
                )
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
