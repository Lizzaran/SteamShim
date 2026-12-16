using System.Globalization;

namespace SteamShim;

// Use the same unsigned decimal grammar for INI, JSON profiles and library imports.
// The numeric TryParse methods alone also accept trailing NUL characters.
internal static class ProfileNumbers
{
    internal static bool TryUInt32(string? text, out uint value)
    {
        value = 0;
        return !string.IsNullOrEmpty(text)
            && !text.Contains('\0')
            && uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    internal static bool TryId(string? text, out uint value) => TryUInt32(text, out value) && value != 0;

    internal static bool TryNonNegativeInt(string? text, out int value)
    {
        value = 0;
        if (!TryUInt32(text, out var number) || number > int.MaxValue)
            return false;
        value = (int)number;
        return true;
    }
}
