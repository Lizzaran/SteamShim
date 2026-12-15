namespace SteamShim;

internal static class Utf8Text
{
    // Keep the copied prefix on an encoded character boundary.
    internal static int GetPrefixLength(byte[] bytes, int maximumBytes)
    {
        var count = Math.Min(bytes.Length, maximumBytes);
        while (count > 0 && count < bytes.Length && (bytes[count] & 0xC0) == 0x80)
        {
            count--;
        }

        return count;
    }
}
