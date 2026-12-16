using System.Text;

unsafe partial class Program
{
    private const string Utf8DlcName = "Aé€😀B";

    static void TestNativeUtf8DlcNames(nint apps)
    {
        var table = *(nint**)apps;
        var getDlcData = (delegate* unmanaged[Cdecl]<nint, int, nint, nint, nint, int, byte>)table[11];
        var cases = new (int Capacity, string? Prefix)[]
        {
            (-1, null),
            (0, null),
            (1, ""),
            (2, "A"),
            (3, "A"),
            (4, "Aé"),
            (5, "Aé"),
            (6, "Aé"),
            (7, "Aé€"),
            (8, "Aé€"),
            (9, "Aé€"),
            (10, "Aé€"),
            (11, "Aé€😀"),
            (12, Utf8DlcName),
            (16, Utf8DlcName),
        };
        foreach (var (capacity, prefix) in cases)
        {
            var buffer = Enumerable.Repeat((byte)0xa5, 32).ToArray();
            var expected = buffer.ToArray();
            if (capacity > 0)
            {
                Encoding.UTF8.GetBytes(prefix + "\0").CopyTo(expected, 1);
            }

            uint appId = 0;
            byte available = 0;
            byte result;
            fixed (byte* pointer = buffer)
            {
                result = getDlcData(
                    apps,
                    0,
                    (nint)(&appId),
                    (nint)(&available),
                    (nint)(pointer + 1),
                    capacity
                );
            }

            Check(
                result == 1 && appId == 5473560 && available == 1,
                $"DLC UTF-8 outputs at capacity {capacity}"
            );
            Check(
                buffer.SequenceEqual(expected),
                $"DLC UTF-8 prefix, terminator and guard bytes at capacity {capacity}"
            );
        }

        uint nullBufferAppId = 0;
        byte nullBufferAvailable = 0;
        Check(
            getDlcData(apps, 0, (nint)(&nullBufferAppId), (nint)(&nullBufferAvailable), 0, 16) == 1
                && nullBufferAppId == 5473560
                && nullBufferAvailable == 1,
            "DLC UTF-8 null name buffer preserves the recovered success result"
        );
    }
}
