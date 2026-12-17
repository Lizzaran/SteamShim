public sealed partial class DemoTests
{
    [TestMethod]
    public void OpenGlVersionCheckRequires33OrNewer()
    {
        Check(OpenGlPreflight.SupportsVersion("4.6.0 NVIDIA 581.80"), "current desktop OpenGL is supported");
        Check(OpenGlPreflight.SupportsVersion("3.3.0"), "OpenGL 3.3 is supported");
        Check(OpenGlPreflight.SupportsVersion("3.3"), "short OpenGL version strings are supported");
        Check(
            !OpenGlPreflight.SupportsVersion("1.1 Microsoft GDI Generic"),
            "the GDI Generic fallback is rejected"
        );
        Check(!OpenGlPreflight.SupportsVersion("3.2.1"), "OpenGL 3.2 is rejected");
        Check(!OpenGlPreflight.SupportsVersion(null), "missing version information is rejected");
        Check(!OpenGlPreflight.SupportsVersion("unbekannt"), "unreadable version information is rejected");
    }
}
