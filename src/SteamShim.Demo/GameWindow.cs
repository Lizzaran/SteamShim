using System.Numerics;
using Raylib_cs;
using static Raylib_cs.Raylib;

namespace SteamShim.Demo;

internal static class GameWindow
{
    internal const int Width = 1160;
    internal const int Height = 736;
    internal static readonly Rectangle Friends = new(813, 629, 294, 46);

    public static bool Run(
        Options options,
        Integrity files,
        SteamSession steam,
        Flight flight,
        ShimTestResult? shim = null
    )
    {
        OpenGlPreflight.Verify();
        SetTraceLogLevel(TraceLogLevel.Error);
        SetConfigFlags(ConfigFlags.Msaa4xHint | ConfigFlags.AlwaysRunWindow);
        InitWindow(Width, Height, "Solar Run  /  SteamShim.Demo");
        if (!IsWindowReady())
            throw new InvalidOperationException("OpenGL-Fenster konnte nicht geöffnet werden.");

        bool paused = false;
        try
        {
            SetTargetFPS(60);
            using var view = new Display { Page = shim is null ? 0 : 2 };
            var start = GetTime();
            double reportAt = 0;
            double protectAt = 0;
            bool captured = false;
            while (!WindowShouldClose())
            {
                steam.Update();
                if (steam.Status == "steamShutdown")
                {
                    flight.Reset(false);
                    break;
                }
                double elapsed = GetTime() - start;
                if (elapsed >= protectAt)
                {
                    files.Runtime?.Refresh();
                    if (!files.Passed)
                        steam.HaltIntegrity();
                    protectAt = elapsed + 1;
                }
                if (options.OpenOverlay && elapsed >= 1 && !steam.OverlayRequested)
                    steam.OpenFriends();
                paused = steam.OverlayActive || !IsWindowFocused();
                bool hovering = CheckCollisionPointRec(GetMousePosition(), Friends);
                if (!paused)
                {
                    if (
                        IsKeyPressed(KeyboardKey.F3)
                        || (
                            IsMouseButtonPressed(MouseButton.Left)
                            && CheckCollisionPointRec(GetMousePosition(), Display.ProtectionButton)
                        )
                    )
                        view.NextPage(shim is not null);
                    if (IsKeyPressed(KeyboardKey.F2) || hovering && IsMouseButtonPressed(MouseButton.Left))
                        steam.OpenFriends();
                    if (IsKeyPressed(KeyboardKey.R))
                        flight.Reset(flight.Bonus);
                    if (IsKeyPressed(KeyboardKey.Tab) && steam.DlcUnlocked)
                        flight.Reset(!flight.Bonus);
                }

                var input = new Vector2(
                    Key(KeyboardKey.D, KeyboardKey.Right) - Key(KeyboardKey.A, KeyboardKey.Left),
                    Key(KeyboardKey.S, KeyboardKey.Down) - Key(KeyboardKey.W, KeyboardKey.Up)
                );
                flight.Tick(
                    Math.Min(GetFrameTime(), 0.05f),
                    input,
                    steam.Playable,
                    steam.DlcUnlocked,
                    paused
                );

                BeginDrawing();
                view.Draw(files, steam, flight, paused, hovering, (float)elapsed, shim);
                EndDrawing();

                if (options.Report != null && elapsed >= reportAt)
                {
                    Snapshot.Read(files, steam, flight, paused, shim).Write(options.Report);
                    reportAt = elapsed + 0.5;
                }
                if (!captured && options.Capture != null && elapsed >= 0.75)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(options.Capture)!);
                    var image = LoadImageFromScreen();
                    bool ok = ExportImage(image, options.Capture);
                    UnloadImage(image);
                    if (!ok)
                        throw new IOException("PNG konnte nicht gespeichert werden.");
                    captured = true;
                }

                if (options.Seconds > 0 && elapsed >= options.Seconds)
                    break;
            }
        }
        finally
        {
            CloseWindow();
        }
        return paused;
    }

    private static int Key(KeyboardKey letter, KeyboardKey arrow) =>
        IsKeyDown(letter) || IsKeyDown(arrow) ? 1 : 0;
}
