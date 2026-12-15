using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SteamShim;

// Configuration accessors for SteamShim vtable slots 1 and 2.
public static unsafe partial class Native
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ReadConfigurationString(nint self, nint section, nint key)
    {
        try
        {
            if (section == 0 || key == 0)
            {
                return 0;
            }

            var entries = Runtime.Configuration.SourceIni.Section(ReadUtf8String(section));
            return entries.TryGetValue(ReadUtf8String(key), out var value) ? AllocateString(value) : 0;
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ReadConfigurationFlag(nint self, nint section, nint key)
    {
        try
        {
            if (section == 0 || key == 0)
            {
                return 0;
            }

            // This ABI also accepts "on"; keep its grammar separate from INI option parsing.
            var value = Runtime
                .Configuration.SourceIni.Get(ReadUtf8String(section), ReadUtf8String(key))
                .ToLowerInvariant();
            return ToNativeBool(value is "1" or "true" or "yes" or "on");
        }
        catch (Exception error)
        {
            RecordError(error);
            return 0;
        }
    }
}
