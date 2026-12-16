using System.Numerics;
using Raylib_cs;
using static Raylib_cs.Raylib;
using static SteamShim.Demo.Sky;

namespace SteamShim.Demo;

internal sealed class Display : IDisposable
{
    static readonly Color Ink = Rgb(0x0B101E);
    static readonly Color Panel = Rgb(0x131C30);
    static readonly Color Edge = Rgb(0x28354E);
    static readonly Color White = Rgb(0xF5F7FF);
    static readonly Color Soft = Rgb(0xACBBD4);
    static readonly Color Cyan = Rgb(0x72DEFF);
    static readonly Color Gold = Rgb(0xFFD16C);
    static readonly Color Mint = Rgb(0x69E7BD);
    static readonly Color Peach = Rgb(0xFF9479);
    readonly Font text = FontFrom("segoeui.ttf", 28);
    readonly Font bold = FontFrom("segoeuib.ttf", 36);
    readonly Font logo = FontFrom("seguibli.ttf", 48);
    readonly Font mono = FontFrom("consola.ttf", 26);
    public int Page { get; set; }
    internal static readonly Rectangle ProtectionButton = new(568, 535, 182, 28);

    public void NextPage(bool hasShim)
    {
        Page = Page switch
        {
            0 => 1,
            1 => hasShim ? 2 : 0,
            _ => 0,
        };
    }

    private static Font FontFrom(string file, int size)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), file);
        var glyphs = Enumerable.Range(32, 224).Concat(Enumerable.Range(0x400, 256)).ToArray();
        var font = LoadFontEx(path, size, glyphs, glyphs.Length);
        SetTextureFilter(font.Texture, TextureFilter.Bilinear);
        return font;
    }

    private static void Label(
        Font font,
        string value,
        float x,
        float y,
        int size,
        Color color,
        bool right = false,
        int limit = 0,
        float spacing = 0
    )
    {
        value = value.Replace('\n', ' ').Replace('\r', ' ');
        float width = MeasureTextEx(font, value, size, spacing).X;
        if (limit > 0 && width > limit)
        {
            int n = value.Length;
            while (n > 1 && MeasureTextEx(font, value[..n] + "...", size, spacing).X > limit)
                n--;
            value = value[..n] + "...";
            width = MeasureTextEx(font, value, size, spacing).X;
        }
        DrawTextEx(font, value, new(MathF.Round(right ? x - width : x), y), size, spacing, color);
    }

    public void Draw(
        Integrity files,
        SteamSession steam,
        Flight flight,
        bool paused,
        bool hovering,
        float time,
        ShimTestResult? shim = null
    )
    {
        ClearBackground(Ink);
        DrawCircle(50, 45, 20, Peach);
        for (int i = 0; i < 4; i++)
            DrawRectangle(27, 44 + i * 6, 48, 2 + i, Ink);
        DrawTriangle(new(74, 30), new(27, 60), new(43, 61), White);
        Label(logo, "SOLAR", 82, 20, 42, White);
        Label(logo, "RUN", 193, 20, 42, Peach);
        DrawLine(283, 32, 283, 59, Edge);
        Label(text, "Steamworks Demo", 305, 32, 23, Soft);
        Label(mono, $"Lizenzprüfungen {steam.LicenseChecks}", 520, 25, 16, Cyan, limit: 192);
        Label(mono, $"Lizenzereignisse {steam.LicenseEvents}", 520, 46, 16, Soft, limit: 192);
        Label(
            mono,
            (files.NativeAot ? "NATIVE AOT  /  WIN-" : "DEVELOPMENT  /  WIN-")
                + (Environment.Is64BitProcess ? "X64" : "X86"),
            936,
            36,
            17,
            Soft,
            true
        );
        DrawRectangleRounded(new(963, 26, 169, 38), 1, 16, Rgb(0x152338));
        DrawCircle(985, 45, 5, steam.Playable ? Mint : Peach);
        Label(
            bold,
            steam.Playable ? "Lizenz gültig" : "Spiel gesperrt",
            1001,
            32,
            21,
            steam.Playable ? Mint : Peach
        );

        BeginScissorMode(28, 94, Flight.Width, Flight.Height);
        BeginMode2D(new Camera2D(new(28, 94), Vector2.Zero, 0, 1));
        Sky.Draw(flight, time);
        EndMode2D();
        EndScissorMode();
        DrawRectangleLines(28, 94, Flight.Width, Flight.Height, Edge);
        Label(bold, flight.Bonus ? "02    Aurora Pass" : "01    Sunset Ridge", 49, 108, 24, White);
        Label(mono, $"{flight.Collected:D2} / {flight.Total:D2}", 601, 111, 21, Gold, true);
        DrawLine(619, 111, 619, 134, Fade(White, 0.35f));
        Label(mono, $"{flight.Seconds:000.00} s", 750, 111, 21, White, true);

        if (!steam.Playable || flight.Finished || (paused && flight.Seconds > 0))
        {
            string headline =
                !steam.Playable ? Failure(files.Failure ?? steam.Status)
                : flight.Finished ? "Alle Kristalle gesammelt!"
                : "Pause";
            string detail =
                !steam.Playable
                    ? steam.Error
                        ?? (
                            files.PackageFailure is null && files.ProtectionFinding is { } finding
                                ? finding
                                : "Prüfe die Diagnose und starte das Spiel erneut."
                        )
                : flight.Finished ? $"Zeit {flight.Seconds:0.00} s    /    R für einen neuen Flug"
                : steam.OverlayActive ? "Steam-Overlay aktiv"
                : "Zum Weiterspielen ins Fenster wechseln";
            DrawRectangle(28, 94, Flight.Width, Flight.Height, Fade(Ink, 0.68f));
            Label(bold, headline, 66, 223, 35, White);
            Label(text, detail, 68, 274, 21, Soft, limit: 657);
        }
        else if (flight.Seconds == 0)
            Label(bold, $"Sammle alle {flight.Total} Kristalle", 49, 409, 21, White);

        Key(29, "WASD", 67, "Fliegen");
        Key(200, "R", 33, "Neustart");
        Key(353, "TAB", 52, steam.DlcUnlocked ? "Strecke wechseln" : "DLC gesperrt");
        Key(603, "ESC", 50, "Beenden");
        Diagnostics(files, shim);
        SteamPanel(steam, hovering);
    }

    private void Key(int x, string key, int width, string action)
    {
        DrawRectangleRounded(new(x, 471, width, 29), 0.25f, 6, Edge);
        Label(mono, key, x + 10, 476, 18, White);
        Label(text, action, x + width + 10, 472, 21, Soft);
    }

    private static string Failure(string status) =>
        status switch
        {
            "noLicense" => "Lizenz für das Grundspiel fehlt",
            "invalidAccount" => "Steam-Konto nicht verfügbar",
            "accountChanged" => "Kontowechsel · Spiel neu starten",
            "steamIpcFailure" => "Steam-Verbindung unterbrochen",
            "ownerMismatch" => "Lizenzinhaber nicht bestätigt",
            "trialExpired" => "Testzeit abgelaufen",
            "wrongApp" => "Steam meldet eine andere App-ID",
            "invalidAppFile" => "Ungültige steam_appid.txt",
            "integrityFailed" => "Schutzprüfung fehlgeschlagen",
            "buildType" => "Build-Typ nicht veröffentlicht",
            "executable" => "EXE-Prüfsumme abweichend",
            "signature" => "EXE-Signatur ungültig",
            "dllRestrictions" => "DLL-Schutz unvollständig",
            "controlFlowGuard" => "Control Flow Guard fehlt",
            "raylib" => "raylib.dll abweichend",
            "steamApi" => "Steam-API abweichend",
            "debugger" => "Debugger erkannt",
            "hooking" => "API-Hooks erkannt",
            "dllInjection" => "DLL-Injection erkannt",
            "codeIntegrity" => "Code-Manipulation erkannt",
            "steamApiSignature" => "Steam-API-Signatur ungültig",
            "emulator" => "Steam-API manipuliert",
            "apiLoadFailed" => "Steam-API konnte nicht geladen werden",
            _ => "Steam nicht verfügbar",
        };

    private void Diagnostics(Integrity files, ShimTestResult? shim)
    {
        DrawRectangleRounded(new(28, 521, 744, 187), 0.12f, 8, Panel);
        var windows = files.Windows;
        string title = Page switch
        {
            1 => "Windows-Schutz",
            2 => "Shim-Test",
            _ => "Diagnose",
        };
        string next = Page switch
        {
            0 => "F3    Windows-Details",
            1 => shim is null ? "F3    Zur Diagnose" : "F3    Shim-Test",
            _ => "F3    Zur Diagnose",
        };
        Label(bold, title, 50, 534, 25, White);
        if (Page == 2)
        {
            Label(
                bold,
                $"{shim?.PassedCount ?? 0}/{shim?.Checks.Length ?? 0} bestanden",
                398,
                539,
                18,
                shim?.Passed == true ? Mint : Soft,
                true
            );
            Label(
                bold,
                $"{shim?.FailedCount ?? 0} Fehler",
                491,
                539,
                18,
                shim is { FailedCount: 0, Passed: true } ? Mint
                    : shim is null ? Soft
                    : Peach,
                true
            );
        }
        else
        {
            Label(
                bold,
                windows.DllRestrictionsActive ? "DLL-Ladeschutz aktiv" : "DLL-Schutz unvollständig",
                382,
                539,
                18,
                windows.DllRestrictionsActive ? Mint : Peach,
                true
            );
            Label(
                bold,
                windows.ControlFlowGuard ? "CFG aktiv" : "CFG aus",
                491,
                539,
                18,
                windows.ControlFlowGuard ? Mint : Gold,
                true
            );
        }
        DrawRectangleRounded(ProtectionButton, 0.35f, 6, Edge);
        Label(bold, next, 582, 538, 18, Cyan);
        DrawLine(50, 570, 750, 570, Edge);

        void Item(int column, int row, string label, string value)
        {
            int x = 50 + column * 180;
            int y = 580 + row * 59;
            var (caption, color) = value switch
            {
                "match" => ("Stimmt überein", Mint),
                "valid" => ("Gültig", Mint),
                "invalid" => ("Ungültig", Peach),
                "enabled" => ("Aktiv", Mint),
                "blocked" => ("Blockiert", Mint),
                "off" => ("Nicht aktiv", Gold),
                "missing" => ("Datei fehlt", Peach),
                "unreadable" => ("Nicht lesbar", Peach),
                "mismatch" => ("Abweichung", Peach),
                "clear" => ("Nicht erkannt", Mint),
                "detected" => ("Erkannt", Peach),
                "unavailable" => ("Nicht verfügbar", Gold),
                "passed" => ("Bestanden", Mint),
                "failed" => ("Fehler", Peach),
                "development" => ("Dev-Build", Soft),
                "attached" => ("Verbunden", Gold),
                "detached" => ("Nicht verbunden", Soft),
                "notApplied" => ("Nicht aktiv", Soft),
                _ => ("Nicht geprüft", Soft),
            };
            Label(text, label, x, y, 18, Soft);
            Label(bold, caption, x, y + 20, 20, color);
        }

        if (Page == 2)
        {
            if (shim is null)
            {
                Label(text, "Für diesen Lauf nicht ausgeführt.", 50, 590, 20, Soft);
                return;
            }

            string[] categories =
            [
                "setup",
                "native",
                "apps",
                "storage",
                "stats",
                "inventory",
                "workshop",
                "callbacks",
            ];
            for (int index = 0; index < categories.Length; index++)
            {
                string category = categories[index];
                var categoryChecks = shim.Checks.Where(check => check.Category == category).ToArray();
                if (categoryChecks.Length == 0)
                    continue;
                int passed = categoryChecks.Count(check => check.Status == "passed");
                string label = category switch
                {
                    "setup" => "Fixture",
                    "native" => "Native-API",
                    "stats" => "UserStats",
                    _ => char.ToUpperInvariant(category[0]) + category[1..],
                };
                Item(
                    index % 4,
                    index / 4,
                    $"{label}  {passed}/{categoryChecks.Length}",
                    passed == categoryChecks.Length ? "passed" : "failed"
                );
            }
            return;
        }

        if (Page == 1)
        {
            Item(0, 0, "EXE-Signatur (P-256)", files.Signature);
            Item(1, 0, "Control Flow Guard", windows.ControlFlowGuard ? "enabled" : "off");
            Item(2, 0, "Begrenzte DLL-Suche", windows.RestrictedDllSearch ? "enabled" : "off");
            Item(3, 0, "Alte Erweiterungen", windows.LegacyExtensionsDisabled ? "blocked" : "off");
            Item(0, 1, "Netzwerk-DLLs", windows.BlockRemoteImages ? "blocked" : "off");
            Item(1, 1, "Niedrige Integrität", windows.BlockLowIntegrityImages ? "blocked" : "off");
            Item(2, 1, "System32 bevorzugt", windows.PreferSystem32 ? "enabled" : "off");
            Item(3, 1, "Steam-API-Signatur", files.SteamApiSignature);
            return;
        }

        Item(0, 0, "EXE + Signatur", files.Executable == "match" ? files.Signature : files.Executable);
        Item(1, 0, SteamApi.Library, files.SteamApi);
        Item(2, 0, "raylib.dll", files.Raylib);
        if (files.NativeAot)
            Item(3, 0, "Nativer Debugger", files.NativeDebugger);
        else
            Item(3, 0, ".NET-Debugger", files.ManagedDebuggerAttached ? "attached" : "detached");
        Item(0, 1, "Code-Integrität", files.CodeIntegrity);
        Item(1, 1, "DLL-Injection", files.DllInjection);
        Item(2, 1, "Hooks", files.Hooking);
        Item(3, 1, "Emulator / Ersatz-API", files.Emulator);
    }

    private void SteamPanel(SteamSession steam, bool hovering)
    {
        var data = steam.Data;
        DrawRectangleRounded(new(789, 94, 343, 614), 0.04f, 8, Panel);

        void Header(int y, string title, string? value = null, Color? color = null)
        {
            Label(bold, title, 812, y, 23, White);
            if (value != null)
                Label(bold, value, 1107, y + 2, 20, color ?? Cyan, true);
        }
        void Row(int y, string title, string? value, Color? color = null)
        {
            Label(text, title, 812, y, 19, Soft);
            Label(text, value ?? "-", 1107, y, 19, color ?? White, true, 171);
        }
        static string Yes(bool? flag) =>
            flag switch
            {
                true => "Ja",
                false => "Nein",
                _ => "-",
            };
        void Rule(int y) => DrawLine(812, y, 1107, y, Edge);

        Header(
            108,
            "Steam",
            data == null ? "Getrennt"
                : data.LoggedOn ? "Online"
                : "Offline",
            data?.LoggedOn == true ? Mint : Soft
        );
        Row(142, "Spieler", data?.Player);
        Row(168, "SteamID", data?.SteamId);
        Rule(202);

        var launch = steam.Launch switch
        {
            "developmentFile" => "Testdatei",
            "steam" => "Steam",
            _ => "-",
        };
        Header(210, "Grundspiel", $"App {Product.AppId} · {launch}");
        Row(240, "App-ID / Build", data == null ? null : $"{data.AppId} / {data.BuildId}");
        Row(263, "Sprache", data?.Language);
        Row(286, "Abo / Lizenz", $"{Yes(data?.Subscribed)} / {Yes(data?.AppLicensed)}");
        Row(309, "Eigene Lizenz", Yes(data?.OwnLicense));
        Row(332, "Familie / Gratis-WE", $"{Yes(data?.FamilySharing)} / {Yes(data?.FreeWeekend)}");
        Row(
            355,
            "Testzeit",
            data?.Trial is { } trial ? $"{trial.PlayedSeconds} / {trial.AllowedSeconds} s" : "-"
        );
        Rule(384);

        Header(
            394,
            "Aurora Pass",
            steam.DlcUnlocked ? "Freigeschaltet" : "Gesperrt",
            steam.DlcUnlocked ? Mint : Gold
        );
        Row(428, "DLC-ID / Anzahl", $"{Product.DlcId} / {data?.DlcCount.ToString() ?? "-"}");
        Row(454, "Steam-Name", data?.DlcName);
        Row(480, "Lizenz / Installiert", $"{Yes(data?.DlcLicensed)} / {Yes(data?.DlcInstalled)}");
        Rule(516);

        bool enabled = data?.OverlayEnabled == true;
        Header(
            528,
            "Steam-Overlay",
            steam.OverlayActive ? "Offen"
                : enabled ? "Bereit"
                : "Nicht bereit",
            enabled ? Mint : Soft
        );
        Row(562, "Anfrage / Ereignisse", $"{Yes(steam.OverlayRequested)} / {steam.OverlayEvents}");
        Row(588, "Tastenkürzel", "Shift + Tab");
        var button = GameWindow.Friends;
        DrawRectangleRounded(button, 0.36f, 8, enabled ? (hovering ? White : Cyan) : Edge);
        Label(bold, "Freunde öffnen", 835, 637, 22, enabled ? Ink : Soft);
        Label(mono, "F2", 1087, 641, 19, enabled ? Ink : Soft, true);
    }

    public void Dispose()
    {
        UnloadFont(text);
        UnloadFont(bold);
        UnloadFont(logo);
        UnloadFont(mono);
    }
}
