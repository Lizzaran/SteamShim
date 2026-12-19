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
        Check(
            Classify(@"C:\Windows\SysWOW64\kernel32.dll", signature: false) == null,
            "OS module in SysWOW64"
        );
        Check(
            Classify(
                @"C:\Windows\WinSxS\amd64_microsoft.windows.c.._neutral__abc\ntdll.dll",
                signature: false
            ) == null,
            "OS module in WinSxS"
        );
        Check(
            Classify(@"C:\Windows\System32\DriverStore\FileRepository\vendor.dll", signature: false)
                == "untrustedWindowsModule",
            "Unsigned module in the DriverStore tree is not trusted without a signature"
        );
        Check(
            Classify(@"C:\Windows\System32\DriverStore\FileRepository\vendor.dll", signature: true) == null,
            "Signed vendor module in the DriverStore tree is allowed"
        );
        Check(
            Classify(@"C:\Windows\System32\spool\drivers\color\payload.dll", signature: false)
                == "untrustedWindowsModule",
            "Unsigned module in the user-writable System32 color profile directory is not trusted"
        );
        Check(
            Classify(@"C:\Windows\System32\spool\drivers\color\payload.dll", signature: true) == null,
            "Validly signed vendor module in the System32 color profile directory is allowed"
        );
        Check(
            Classify(@"C:\Windows\System32\spool\drivers\color\vendor.dll", signature: true) == null,
            "Signed vendor driver DLL in a System32 subdirectory is allowed"
        );
        Check(
            Classify(@"C:\Windows\System32\Tasks\payload.dll", signature: false) == "untrustedWindowsModule",
            "Unsigned module in the System32 Tasks directory is not trusted"
        );
        Check(
            Classify(@"C:\Windows\SysWOW64\spool\drivers\color\payload.dll", signature: false)
                == "untrustedWindowsModule",
            "Unsigned module in a SysWOW64 subdirectory is not trusted"
        );
        Check(
            Classify(@"C:\Windows\System32\spool\..\..\Temp\payload.dll", signature: false)
                == "untrustedWindowsModule",
            "Traversal through a System32 subdirectory into Windows Temp is normalized"
        );
        Check(
            Classify(@"C:\Windows\System32\spool\..\ntdll.dll", signature: false) == null,
            "Traversal back to a direct System32 child is evaluated as a system module"
        );
        Check(
            Classify(@"C:/Windows/System32/spool/drivers/color/payload.dll", signature: false)
                == "untrustedWindowsModule",
            "Forward slashes are normalized before the System32 subdirectory decision"
        );
        Check(
            Classify(@"C:\Windows\Temp\payload.dll", signature: false) == "untrustedWindowsModule",
            "Unsigned module in the writable Windows temp directory"
        );
        Check(
            Classify(@"C:\Windows\Tasks\payload.dll", signature: false) == "untrustedWindowsModule",
            "Unsigned module in the Windows tasks directory"
        );
        Check(
            Classify(@"C:\Windows\Temp\ntdll.dll", signature: false) == "untrustedWindowsModule",
            "Renamed system module copy outside the system directories"
        );
        Check(
            Classify(@"C:\Windows\payload.dll", signature: false) == "untrustedWindowsModule",
            "Unsigned module directly in the Windows directory"
        );
        Check(
            Classify(@"C:\Windows\Temp\vendor.dll", signature: true) == null,
            "Validly signed external module in a Windows subdirectory"
        );
        Check(
            Classify(@"C:\Windows\System32\..\Temp\payload.dll", signature: false)
                == "untrustedWindowsModule",
            "Traversal out of System32 is normalized before the trust decision"
        );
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
    public void HookAuditAllowsOnlyValveOverlayAndClientTargets()
    {
        nint code = Marshal.AllocHGlobal(0x1000);
        try
        {
            LoadedModule[] modules =
            [
                new(code, 0x100, "kernel32.dll", @"C:\Windows\System32\kernel32.dll"),
                new(
                    code + 0x400,
                    0x300,
                    "gameoverlayrenderer64.dll",
                    @"C:\Program Files (x86)\Steam\gameoverlayrenderer64.dll"
                ),
                new(
                    code + 0x800,
                    0x300,
                    "steamclient64.dll",
                    @"C:\Program Files (x86)\Steam\steamclient64.dll"
                ),
                new(code + 0xC00, 0x300, "SteamShim.dll", @"C:\Game\SteamShim.dll"),
            ];

            void NearJump(nint target)
            {
                Marshal.WriteByte(code, 0, 0xE9);
                Marshal.WriteInt32(code + 1, unchecked((int)(target - (code + 5))));
            }

            NearJump(code + 0x440);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, out string? owner)
                    && owner == @"C:\Program Files (x86)\Steam\gameoverlayrenderer64.dll",
                "A near jump into a Valve-signed gameoverlayrenderer module is the overlay's own hook"
            );
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => false, out _),
                "An overlay-shaped target without a valid Valve signature is not trusted"
            );

            NearJump(code + 0x840);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, out string? clientOwner)
                    && clientOwner == @"C:\Program Files (x86)\Steam\steamclient64.dll",
                "A near jump into a Valve-signed steamclient module is the client's own hook"
            );

            NearJump(code + 0xC40);
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "A hook into SteamShim.dll remains a finding"
            );

            NearJump(code + 0x300);
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "An unbacked hook target remains a finding"
            );
            NearJump(code + 0x120);
            Marshal.WriteByte(code + 0x120, 0xE9);
            Marshal.WriteInt32(code + 0x121, unchecked((int)(code + 0x440 - (code + 0x120 + 5))));
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, out string? relayOwner)
                    && relayOwner == @"C:\Program Files (x86)\Steam\gameoverlayrenderer64.dll",
                "A relay stub before the signed overlay module is attributed to the overlay"
            );
            Marshal.WriteInt32(code + 0x121, unchecked((int)(code + 0xC40 - (code + 0x120 + 5))));
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "A relay stub ending at the shim remains a finding"
            );

            Marshal.WriteByte(code, 0, 0xEB);
            Marshal.WriteByte(code + 1, 0x1E);
            LoadedModule[] nearOverlay =
            [
                new(code + 0x20, 0x20, "GameOverlayRenderer.dll", @"C:\Steam\GameOverlayRenderer.dll"),
            ];
            Check(
                HookAudit.IsValveOverlayHook(code, nearOverlay, _ => true, out _),
                "A short jump into the 32-bit overlay renderer is allowed"
            );

            Marshal.WriteByte(code, 0, 0x48);
            Marshal.WriteByte(code + 1, 0xB8);
            Marshal.WriteIntPtr(code + 2, code + 0x440);
            Marshal.WriteByte(code + 10, 0xFF);
            Marshal.WriteByte(code + 11, 0xE0);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "An absolute rax jump into the overlay is allowed"
            );

            nint slot = code + 0x80;
            Marshal.WriteIntPtr(slot, code + 0x440);
            Marshal.WriteByte(code, 0, 0x48);
            Marshal.WriteByte(code + 1, 0xFF);
            Marshal.WriteByte(code + 2, 0x25);
            Marshal.WriteInt32(code + 3, unchecked((int)(slot - (code + 7))));
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "An indirect rip-relative jump slot pointing into the overlay is allowed"
            );

            Marshal.WriteIntPtr(slot, code + 0xC40);
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "An indirect jump slot pointing into the shim remains a finding"
            );

            Marshal.WriteIntPtr(code + 0x300, code + 0x440);
            Marshal.WriteInt32(code + 3, 0x300 - 7);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "A readable unbacked indirect slot pointing into the signed overlay is allowed"
            );

            Marshal.WriteIntPtr(code + 0x300, code + 0xC40);
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "A readable unbacked indirect slot pointing into the shim remains a finding"
            );

            // Steam's x64 overlay was observed to hook LoadLibrary* with an E9
            // to unbacked memory containing FF 25 00 00 00 00 and a following
            // pointer into gameoverlayrenderer64.dll.
            NearJump(code + 0x200);
            Marshal.WriteByte(code + 0x200, 0xFF);
            Marshal.WriteByte(code + 0x201, 0x25);
            Marshal.WriteInt32(code + 0x202, 0);
            Marshal.WriteIntPtr(code + 0x206, code + 0x440);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, out string? relaySlotOwner)
                    && relaySlotOwner == @"C:\Program Files (x86)\Steam\gameoverlayrenderer64.dll",
                "An E9 through an FF 25 00 00 00 00 unbacked relay stub into the signed overlay is allowed"
            );
            Marshal.WriteIntPtr(code + 0x206, code + 0xC40);
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "An FF 25 relay stub ending at the shim remains a finding"
            );

            Marshal.WriteByte(code, 0, 0xCC);
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, out _),
                "An unrecognized prologue remains a finding"
            );
            Check(
                HookAudit.IsOverlayOrClientName("gameoverlayrenderer64.dll")
                    && HookAudit.IsOverlayOrClientName("steamclient.dll")
                    && !HookAudit.IsOverlayOrClientName("SteamShim.Overlay.dll")
                    && !HookAudit.IsOverlayOrClientName("kernel32.dll"),
                "Only overlay/client module names are eligible hook owners"
            );
        }
        finally
        {
            Marshal.FreeHGlobal(code);
        }
    }

    [TestMethod]
    public void HookAuditDecodesX86Encodings()
    {
        nint code = AllocateLowPages(0x2000);
        try
        {
            const string overlayPath = @"C:\Program Files (x86)\Steam\gameoverlayrenderer.dll";
            LoadedModule[] modules =
            [
                new(code, 0x100, "kernel32.dll", @"C:\Windows\System32\kernel32.dll"),
                new(code + 0x400, 0x300, "gameoverlayrenderer.dll", overlayPath),
                new(code + 0xC00, 0x300, "steamclient.dll", @"C:\Program Files (x86)\Steam\steamclient.dll"),
                new(code + 0x1000, 0x100, "SteamShim.dll", @"C:\Game\SteamShim.dll"),
            ];
            nint target = code + 0x440;
            nint shim = code + 0x1040;

            void Clear() => Marshal.Copy(new byte[12], 0, code, 12);
            void AbsoluteSlot(nint slot)
            {
                Clear();
                Marshal.WriteByte(code, 0xFF);
                Marshal.WriteByte(code + 1, 0x25);
                Marshal.WriteInt32(code + 2, unchecked((int)(uint)slot));
            }
            void MovEaxJump(nint destination)
            {
                Clear();
                Marshal.WriteByte(code, 0xB8);
                Marshal.WriteInt32(code + 1, unchecked((int)(uint)destination));
                Marshal.WriteByte(code + 5, 0xFF);
                Marshal.WriteByte(code + 6, 0xE0);
            }

            Clear();
            Marshal.WriteByte(code, 0xE9);
            Marshal.WriteInt32(code + 1, unchecked((int)(target - (code + 5))));
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: false, out string? nearOwner)
                    && nearOwner == overlayPath,
                "An x86 near jump into the signed overlay is attributed to the overlay"
            );

            Clear();
            Marshal.WriteByte(code, 0xEB);
            Marshal.WriteByte(code + 1, 0x1E);
            LoadedModule[] nearOverlay =
            [
                new(code + 0x20, 0x20, "GameOverlayRenderer.dll", @"C:\Steam\GameOverlayRenderer.dll"),
            ];
            Check(
                HookAudit.IsValveOverlayHook(code, nearOverlay, _ => true, is64Bit: false, out _),
                "An x86 short jump into the 32-bit overlay renderer is allowed"
            );

            nint slot = code + 0x80;
            Marshal.WriteInt32(slot, unchecked((int)(uint)target));
            AbsoluteSlot(slot);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: false, out string? slotOwner)
                    && slotOwner == overlayPath,
                "An x86 FF 25 jump uses the absolute 32-bit slot address, not a rip-relative displacement"
            );

            Marshal.WriteInt32(slot, unchecked((int)(uint)shim));
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: false, out _),
                "An x86 FF 25 slot pointing into the shim remains a finding"
            );

            nint unbackedSlot = code + 0x300;
            Marshal.WriteInt32(unbackedSlot, unchecked((int)(uint)target));
            AbsoluteSlot(unbackedSlot);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: false, out _),
                "An x86 FF 25 slot in readable unbacked memory pointing into the overlay is allowed"
            );
            Marshal.WriteInt32(unbackedSlot, unchecked((int)(uint)shim));
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: false, out _),
                "An x86 unbacked FF 25 slot pointing into the shim remains a finding"
            );

            MovEaxJump(target);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: false, out string? movOwner)
                    && movOwner == overlayPath,
                "An x86 mov eax, imm32; jmp eax sequence into the overlay is allowed"
            );
            MovEaxJump(shim);
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: false, out _),
                "An x86 mov eax, imm32; jmp eax sequence into the shim remains a finding"
            );

            Clear();
            Marshal.WriteByte(code, 0x68);
            Marshal.WriteInt32(code + 1, unchecked((int)(uint)target));
            Marshal.WriteByte(code + 5, 0xC3);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: false, out _),
                "An x86 push imm32; ret sequence into the overlay is allowed"
            );

            Clear();
            Marshal.WriteByte(code, 0x48);
            Marshal.WriteByte(code + 1, 0xB8);
            Marshal.WriteInt64(code + 2, unchecked((long)(uint)target));
            Marshal.WriteByte(code + 10, 0xFF);
            Marshal.WriteByte(code + 11, 0xE0);
            Check(
                !HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: false, out _),
                "The x64 48 B8 form is not decoded as an x86 jump"
            );

            MovEaxJump(target);
            Check(
                HookAudit.IsValveOverlayHook(code, modules, _ => true, is64Bit: true, out _),
                "A zero-extended mov eax, imm32; jmp eax target is decoded for the x64 decoder"
            );
        }
        finally
        {
            FreePages(code);
        }
    }

    [TestMethod]
    public void HookAuditReadsUnmappedExecuteOnlyAndPageCrossingTargetsSafely()
    {
        nint pages = AllocatePages(0x2000);
        nint executeOnlyPage = 0;
        nint freedPage = 0;
        try
        {
            const string overlayPath = @"C:\Steam\gameoverlayrenderer64.dll";
            LoadedModule[] modules =
            [
                new(pages, 0x100, "kernel32.dll", @"C:\Windows\System32\kernel32.dll"),
                new(pages + 0x400, 0x300, "gameoverlayrenderer64.dll", overlayPath),
            ];
            nint target = pages + 0x440;

            Marshal.WriteByte(pages, 0xAB);
            byte[] bytes = new byte[4];
            Check(
                HookAudit.TryReadBytes(pages, bytes) && bytes[0] == 0xAB,
                "A readable range is read with a full-length copy"
            );
            Check(
                !HookAudit.TryReadBytes(pages, Span<byte>.Empty) && !HookAudit.TryReadBytes(0, bytes),
                "Empty buffers and null addresses are rejected"
            );

            freedPage = AllocatePages(0x1000);
            nint unmapped = freedPage;
            FreePages(freedPage);
            freedPage = 0;
            Check(!HookAudit.TryReadBytes(unmapped, new byte[4]), "A freed (unmapped) page is not read");
            Marshal.WriteByte(pages, 0xE9);
            Marshal.WriteInt32(pages + 1, unchecked((int)(unmapped - (pages + 5))));
            Check(
                !HookAudit.IsValveOverlayHook(pages, modules, _ => true, out _),
                "A jump to an unmapped target ends the chain without crashing the audit"
            );

            // A jump whose displacement starts in the readable page and ends in
            // the next, no-access page. Its full prologue is not readable.
            Marshal.WriteByte(pages + 0xFFE, 0xE9);
            Marshal.WriteInt32(pages + 0xFFF, unchecked((int)(target - (pages + 0xFFE + 5))));
            ProtectPages(pages + 0x1000, 0x1000, PageNoAccess);
            Check(
                !HookAudit.IsValveOverlayHook(pages + 0xFFE, modules, _ => true, out _),
                "A jump whose displacement crosses into an inaccessible page is not decoded"
            );

            // A complete jump that ends exactly at the page boundary must not
            // be rejected by an over-read into the protected page.
            Marshal.WriteByte(pages + 0xFFB, 0xE9);
            Marshal.WriteInt32(pages + 0xFFC, unchecked((int)(target - (pages + 0xFFB + 5))));
            Check(
                HookAudit.IsValveOverlayHook(pages + 0xFFB, modules, _ => true, out string? edgeOwner)
                    && edgeOwner == overlayPath,
                "A complete jump ending at the page boundary is decoded without over-reading"
            );
            Check(
                !HookAudit.TryReadBytes(pages + 0xFFC, new byte[8]),
                "A read that spans an inaccessible page fails the full-read check"
            );

            executeOnlyPage = AllocatePages(0x1000);
            Marshal.WriteByte(executeOnlyPage, 0xE9);
            Marshal.WriteInt32(executeOnlyPage + 1, unchecked((int)(target - (executeOnlyPage + 5))));
            ProtectPages(executeOnlyPage, 0x1000, PageExecute);
            Check(
                !HookAudit.IsValveOverlayHook(executeOnlyPage, modules, _ => true, out _),
                "An execute-only prologue is not treated as readable"
            );
            Check(
                !HookAudit.TryReadBytes(executeOnlyPage, new byte[1]),
                "A read from an execute-only page fails instead of faulting"
            );
            Marshal.WriteByte(pages + 0x200, 0xE9);
            Marshal.WriteInt32(pages + 0x201, unchecked((int)(executeOnlyPage - (pages + 0x205))));
            Check(
                !HookAudit.IsValveOverlayHook(pages + 0x200, modules, _ => true, out _),
                "A jump chain ending in an execute-only page ends without crashing"
            );

            Marshal.WriteByte(pages + 0x300, 0xCC);
            Check(
                !HookAudit.IsValveOverlayHook(pages + 0x300, modules, _ => true, out _),
                "An unrecognized prologue remains a finding"
            );
            Marshal.WriteByte(pages + 0x320, 0xE9);
            Marshal.WriteInt32(pages + 0x321, unchecked((int)(pages + 0x300 - (pages + 0x325))));
            Check(
                !HookAudit.IsValveOverlayHook(pages + 0x320, modules, _ => true, out _),
                "A jump chain ending in a garbage prologue ends without a match"
            );
            Check(
                !HookAudit.IsValveOverlayHook(0, modules, _ => true, out _),
                "A null hook address is rejected"
            );
        }
        finally
        {
            FreePages(pages);
            FreePages(executeOnlyPage);
            FreePages(freedPage);
        }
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
