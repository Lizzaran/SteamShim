using System.Buffers.Binary;
using System.Runtime.InteropServices;

public sealed partial class DemoTests
{
    private static ProtectionStatus ClearProtection() =>
        new("clear", "clear", "clear", "clear", "valid", "clear", null);

    [TestMethod]
    public void RuntimeProtectionStatusesFailClosedAndInOrder()
    {
        var clear = ClearProtection();
        Check(clear.Passed && clear.Failure == null, "All clear checks pass");
        (ProtectionStatus Status, string Failure)[] cases =
        [
            (clear with { NativeDebugger = "detected" }, "debugger"),
            (clear with { NativeDebugger = "unavailable" }, "debugger"),
            (clear with { Hooking = "detected" }, "hooking"),
            (clear with { DllInjection = "unavailable" }, "dllInjection"),
            (clear with { CodeIntegrity = "detected" }, "codeIntegrity"),
            (clear with { SteamApiSignature = "invalid" }, "steamApiSignature"),
            (clear with { SteamApiSignature = "unavailable" }, "steamApiSignature"),
            (clear with { Emulator = "detected" }, "emulator"),
        ];
        foreach (var (status, failure) in cases)
        {
            Check(
                !status.Passed && status.Failure == failure,
                $"Expected failure {failure}, got {status.Failure}"
            );
            var release = Development with { Executable = "match", Signature = "valid" };
            Check(
                release.Evaluate(nativeAot: true, signedBuild: true, status) == failure,
                $"Integrity evaluation reports {failure}"
            );
        }
        var ready = Development with { Executable = "match", Signature = "valid" };
        Check(ready.Evaluate(nativeAot: true, signedBuild: true, clear) == null, "Clear runtime passes");
        var first = clear with { NativeDebugger = "detected", Hooking = "detected" };
        Check(first.Failure == "debugger", "Debugger has priority over hooks");
    }

    [TestMethod]
    public void NativeDebuggerSignalsAreAllDetections()
    {
        var none = new DebuggerSignals(false, false, false, false, false, false, false, false);
        Check(DebuggerChecks.Classify(none, incomplete: false) == "clear", "No signals, complete probes");
        Check(
            DebuggerChecks.Classify(none, incomplete: true) == "unavailable",
            "Incomplete probes fail closed"
        );
        DebuggerSignals[] signals =
        [
            none with
            {
                Api = true,
            },
            none with
            {
                Remote = true,
            },
            none with
            {
                Peb = true,
            },
            none with
            {
                GlobalFlags = true,
            },
            none with
            {
                DebugPort = true,
            },
            none with
            {
                DebugObject = true,
            },
            none with
            {
                DebugFlags = true,
            },
            none with
            {
                HardwareBreakpoint = true,
            },
        ];
        foreach (var signal in signals)
            Check(
                DebuggerChecks.Classify(signal, incomplete: true) == "detected",
                $"Signal must win over incomplete probes: {signal.Describe()}"
            );
    }

    [TestMethod]
    public void ModuleAuditAllowsOnlyExpectedApplicationFiles()
    {
        string windows = @"C:\Windows";
        string app = @"C:\Game";
        string temp = @"C:\Users\Test\AppData\Local\Temp";
        var expected = new HashSet<string>(
            ["SteamShim.Demo.exe", "steam_api64.dll", "raylib.dll"],
            StringComparer.OrdinalIgnoreCase
        );
        string? Classify(string path, bool signature, bool dev = false) =>
            ModulePolicy.Suspicion(
                path,
                Path.GetFileName(path),
                windows,
                app,
                expected,
                signature,
                temp,
                allowAnyAppModule: dev
            );

        Check(Classify(@"C:\Windows\System32\ntdll.dll", signature: false) == null, "OS module");
        Check(Classify(@"C:\Game\raylib.dll", signature: false) == null, "Pinned app library");
        Check(Classify(@"C:\Game\SteamShim.Demo.exe", signature: false) == null, "Main executable");
        Check(
            Classify(@"C:\Program Files\Steam\gameoverlayrenderer64.dll", signature: true) == null,
            "Signed Steam overlay"
        );
        Check(
            Classify(@"C:\Program Files\Steam\gameoverlayrenderer64.dll", signature: false)
                == "untrustedModule",
            "Unsigned external module"
        );
        Check(
            Classify(@"C:\Game\injected.dll", signature: true) == "unexpectedAppModule",
            "Unexpected app-folder library"
        );
        Check(
            Classify(@"C:\Game\injected.dll", signature: true, dev: true) == null,
            "Development runtime directory"
        );
        Check(
            Classify(@"C:\Temp\steam_api64.dll", signature: true) == "unexpectedAppModuleCopy",
            "Steam API copy outside the package"
        );
        Check(
            Classify(@"C:\Users\Test\AppData\Local\Temp\payload.dll", signature: true) == "tempModule",
            "Module loaded from temporary storage"
        );
        Check(
            ModulePolicy.Suspicion("", "ghost.dll", windows, app, expected, true, temp, false)
                == "moduleWithoutPath",
            "Module without a path"
        );

        var expectedX86 = new HashSet<string>(
            ["SteamShim.Demo.exe", "steam_api.dll", "raylib.dll"],
            StringComparer.OrdinalIgnoreCase
        );
        Check(
            ModulePolicy.Suspicion(
                @"C:\Game\steam_api.dll",
                "steam_api.dll",
                windows,
                app,
                expectedX86,
                false,
                temp,
                false
            ) == null,
            "x86 Steam API is a pinned app file"
        );
    }

    [TestMethod]
    public void PeImageDetectsCodeChangesAndResolvesExports()
    {
        CheckSyntheticPe(is64Bit: true);
        CheckSyntheticPe(is64Bit: false);
    }

    private void CheckSyntheticPe(bool is64Bit)
    {
        string architecture = is64Bit ? "x64" : "x86";
        byte[] file = BuildSyntheticPe(is64Bit);
        nint actualBase = is64Bit ? unchecked((nint)0x000001F000000000L) : unchecked((nint)0x10000000);
        var image = PeImage.Parse(file, actualBase, out string error);
        Check(image != null, $"{architecture} synthetic PE parses: {error}");
        Check(image!.SizeOfImage == 0x2000, $"{architecture} SizeOfImage");

        Check(
            image.TryGetExport("Foo", out uint fooRva, out string? fooForwarder, out _),
            $"{architecture} Foo export"
        );
        Check(fooRva == 0x1200 && fooForwarder == null, $"{architecture} Foo is a code export");
        Check(
            image.TryGetExport("Bar", out uint barRva, out string? barForwarder, out _),
            $"{architecture} Bar export"
        );
        Check(barRva == 0x1160 && barForwarder == "KERNEL32.Sleep", $"{architecture} Bar forwarder");
        Check(!image.TryGetExport("Missing", out _, out _, out _), $"{architecture} Missing export");

        int relocationSize = is64Bit ? 8 : 4;
        Check(
            image.TryGetExpectedBytes(0x1208, relocationSize, out byte[] relocated),
            $"{architecture} read relocated bytes"
        );
        ulong relocatedValue = is64Bit
            ? BinaryPrimitives.ReadUInt64LittleEndian(relocated)
            : BinaryPrimitives.ReadUInt32LittleEndian(relocated);
        Check(
            relocatedValue == unchecked((ulong)actualBase),
            $"{architecture} base relocation uses the real load address"
        );
        Check(
            image.TryGetExpectedBytes(0x1000, 0x300, out byte[] sectionBytes),
            $"{architecture} read code section"
        );
        Check(sectionBytes.Length == 0x300, $"{architecture} code section length");

        nint memory = Marshal.AllocHGlobal(0x2000);
        try
        {
            Marshal.Copy(sectionBytes, 0, memory + 0x1000, sectionBytes.Length);
            Check(
                image.MatchesMemory(memory, out string? changed),
                $"{architecture} clean image accepted: {changed}"
            );
            Marshal.WriteByte(memory + 0x1200, 0xCC);
            Check(
                !image.MatchesMemory(memory, out changed) && changed == ".text",
                $"{architecture} modified instruction byte is detected"
            );
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }

        Check(
            PeImage.Parse([.. file[..0x100]], actualBase, out _) == null,
            $"{architecture} truncated image is rejected"
        );
    }

    private static byte[] BuildSyntheticPe(bool is64Bit)
    {
        const int fileSize = 0x500;
        const int rawOffset = 0x200;
        const int sectionRva = 0x1000;
        byte[] image = new byte[fileSize];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x3C), 0x80);

        int pe = 0x80;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(pe), 0x00004550);
        BinaryPrimitives.WriteUInt16LittleEndian(
            image.AsSpan(pe + 4),
            is64Bit ? (ushort)0x8664 : (ushort)0x014C
        );
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(pe + 6), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(pe + 20), 0xF0);

        int opt = pe + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(
            image.AsSpan(opt),
            is64Bit ? (ushort)0x020B : (ushort)0x010B
        );
        if (is64Bit)
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(opt + 24), 0x140000000);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(opt + 28), 0x00400000);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(opt + 32), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(opt + 36), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(opt + 56), 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(opt + 60), 0x200);
        int directoryCountOffset = opt + (is64Bit ? 108 : 92);
        int directoryOffset = opt + (is64Bit ? 112 : 96);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(directoryCountOffset), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(directoryOffset), 0x1100);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(directoryOffset + 4), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(directoryOffset + 5 * 8), 0x1180);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(directoryOffset + 5 * 8 + 4), 0x10);

        int section = opt + 0xF0;
        ".text\0\0\0"u8.CopyTo(image.AsSpan(section));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 8), 0x300);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 12), sectionRva);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 16), 0x300);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 20), rawOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(section + 36), 0x60000020);

        int FileOffset(int rva) => rawOffset + rva - sectionRva;

        int export = FileOffset(0x1100);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(export + 16), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(export + 20), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(export + 24), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(export + 28), 0x1128);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(export + 32), 0x1130);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(export + 36), 0x1138);

        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(FileOffset(0x1128)), 0x1200);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(FileOffset(0x112C)), 0x1160);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(FileOffset(0x1130)), 0x1150);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(FileOffset(0x1134)), 0x1154);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(FileOffset(0x1138)), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(FileOffset(0x113A)), 1);
        "test.dll\0"u8.CopyTo(image.AsSpan(FileOffset(0x1140)));
        "Foo\0"u8.CopyTo(image.AsSpan(FileOffset(0x1150)));
        "Bar\0"u8.CopyTo(image.AsSpan(FileOffset(0x1154)));
        "KERNEL32.Sleep\0"u8.CopyTo(image.AsSpan(FileOffset(0x1160)));

        int relocation = FileOffset(0x1180);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(relocation), 0x1200);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(relocation + 4), 0x10);
        BinaryPrimitives.WriteUInt16LittleEndian(
            image.AsSpan(relocation + 8),
            is64Bit ? (ushort)0xA008 : (ushort)0x3008
        );
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(relocation + 10), 0);

        int code = FileOffset(0x1200);
        image.AsSpan(code, 0x100).Fill(0x90);
        if (is64Bit)
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(FileOffset(0x1208)), 0x140000000);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(FileOffset(0x1208)), 0x00400000);
        return image;
    }
}
