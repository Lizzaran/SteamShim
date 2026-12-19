using System.Runtime.InteropServices;

namespace SteamShim.Demo;

internal sealed class SignatureCache
{
    private readonly Dictionary<string, string> results = new(StringComparer.OrdinalIgnoreCase);

    public string Get(string path)
    {
        if (results.TryGetValue(path, out string? cached))
            return cached;
        string status = SignatureVerifier.Verify(path);
        results[path] = status;
        return status;
    }
}

internal static unsafe class SignatureVerifier
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustFileInfo
    {
        public uint Size;
        public char* FilePath;
        public nint FileHandle;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public WintrustFileInfo* File;
        public uint StateAction;
        public nint StateData;
        public nint UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    internal static string Verify(string path)
    {
        if (!File.Exists(path))
            return "unavailable";
        try
        {
            var action = new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");
            int result;
            fixed (char* filePath = path)
            {
                var file = new WintrustFileInfo
                {
                    Size = (uint)sizeof(WintrustFileInfo),
                    FilePath = filePath,
                };
                var data = new WintrustData
                {
                    Size = (uint)sizeof(WintrustData),
                    UiChoice = 2,
                    RevocationChecks = 0,
                    UnionChoice = 1,
                    File = &file,
                    StateAction = 1,
                    ProviderFlags = 0x1010,
                };
                result = NativeWindows.WinVerifyTrust(0, ref action, (nint)(&data));
                if (data.StateData != 0)
                {
                    data.StateAction = 2;
                    _ = NativeWindows.WinVerifyTrust(0, ref action, (nint)(&data));
                }
            }
            return result == 0 ? "valid" : "invalid";
        }
        catch (Exception ex)
            when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return "unavailable";
        }
    }
}
