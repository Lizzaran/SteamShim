using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed partial class ShellTests : IsolatedTests
{
    private static readonly Encoding[] UnicodeEncodings =
    [
        new UTF8Encoding(false),
        Encoding.UTF8,
        Encoding.Unicode,
        Encoding.BigEndianUnicode,
        Encoding.UTF32,
        new UTF32Encoding(true, true),
    ];

    public static Task<int> Main() => RunAsync<ShellTests>();
}
