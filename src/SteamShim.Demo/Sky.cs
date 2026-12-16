using System.Numerics;
using Raylib_cs;
using static System.MathF;
using static Raylib_cs.Raylib;
using static SteamShim.Demo.Flight;

namespace SteamShim.Demo;

internal static class Sky
{
    static readonly Vector2[] Dust = CreateDust();

    static Vector2[] CreateDust()
    {
        Random random = new(2048);
        return Enumerable
            .Range(0, 170)
            .Select(_ => new Vector2(random.Next(Width), random.Next(200)))
            .ToArray();
    }

    internal static Color Rgb(int rgb) => new(rgb >> 16, (rgb >> 8) & 255, rgb & 255);

    public static void Draw(Flight flight, float time)
    {
        bool ice = flight.Bonus;
        var light = Rgb(ice ? 0x78FFE6 : 0xFFB36B);
        var glow = Rgb(ice ? 0x15B8B8 : 0xFF665A);
        var haze = Rgb(ice ? 0x1D697E : 0x884574);
        var dark = Rgb(ice ? 0x0C1737 : 0x1A133C);

        DrawRectangleGradientV(0, 0, Width, 179, dark, haze);
        DrawRectangleGradientV(0, 179, Width, 75, haze, glow);
        DrawCircleGradient(493, 190, 245, Fade(glow, 0.9f), Fade(glow, 0));
        for (int i = 0; i < Dust.Length; i++)
        {
            var p = Dust[i];
            var color = Fade(Color.White, 0.55f + 0.35f * Sin(i + time * 1.5f));
            DrawCircleV(p, i % 8 == 0 ? 1.3f : 0.7f, color);
            if (i % 23 == 0)
            {
                DrawLineV(p - Vector2.UnitX * 3, p + Vector2.UnitX * 3, color);
                DrawLineV(p - Vector2.UnitY * 3, p + Vector2.UnitY * 3, color);
            }
        }

        // A striped setting sun, with the last few bands hidden by the ridges.
        DrawCircleGradient(491, 187, 127, light, Fade(light, 0));
        for (int y = -71; y <= 71; y++)
        {
            if (y > -6 && (y + 6) % 10 <= (y + 10) / 12)
                continue;
            int half = (int)Sqrt(71 * 71 - y * y);
            var col = ColorLerp(Rgb(0xFFF9C7), glow, (y + 71) / 145f);
            DrawRectangle(491 - half, 187 + y, half * 2, 1, col);
        }

        // Thin bands of cloud, tinted by the horizon.
        for (int i = 0; i < 32; i++)
        {
            float x = ((i * 193 + time * (2 + i % 3)) % 890) - 65;
            DrawEllipse((int)x, 143 + i * 43 % 90, 15 + i * 53 % 89, 0.6f + i % 3, Fade(light, 0.19f));
        }

        Ridge(
            [169, 147, 174, 191, 170, 196, 209, 195, 220, 228, 205, 184, 155, 181, 170],
            ice ? 0x36688B : 0x984773,
            0.17f
        );
        Ridge(
            [173, 194, 212, 187, 193, 223, 239, 213, 230, 242, 222, 197, 182, 203, 172],
            ice ? 0x264373 : 0x62396B,
            0.13f
        );
        Ridge(
            [198, 208, 229, 212, 234, 239, 245, 253, 244, 251, 243, 230, 217, 196, 205],
            ice ? 0x132C51 : 0x392659,
            0.09f
        );

        DrawRectangleGradientV(0, 254, Width, 104, haze, dark);
        for (int i = 0; i < 85; i++)
        {
            float distance = i * 1.17f;
            float offset = Sin(i * 7.3f + time * 1.4f) * (distance * 0.33f + 10);
            float length = (1 + Cos(i * 3.8f + time)) * (41 - distance * 0.28f);
            var tint = Fade(light, (1 - i / 85f) * 0.76f);
            DrawRectangle((int)(491 + offset - length), 254 + (int)distance, (int)length * 2, 1, tint);
            DrawRectangle(i * 187 % 740, 255 + (i * 13 % 102), 10 + i % 47, 1, Fade(light, 0.14f));
        }
        Ridge([215, 232, 247, 257, 276, 289, 307, 326, 350, 370, 353, 316, 289, 259, 228], 0x211B40, 0.06f);
        Ridge([251, 248, 275, 305, 296, 321, 344, 363, 377, 386, 371, 346, 323, 307, 277], 0x100F29, 0.05f);
        DrawRectangleGradientV(0, 0, Width, 76, Fade(Rgb(0x080C24), 0.70f), Fade(dark, 0));

        for (int i = 0; i < flight.Stars.Count; i++)
        {
            Vector2 star = flight.Stars[i];
            star.Y += 2.5f * Sin(time * 2.5f + i);
            Crystal(star, time + i);
        }
        Ship(flight.Position, flight.Heading, time, ice);
    }

    private static void Ridge(ReadOnlySpan<int> heights, int tint, float highlight)
    {
        var baseColor = Rgb(tint);
        var edgeColor = ColorLerp(baseColor, Rgb(0xF5A89E), highlight);
        int last = heights[0];
        for (int x = 0; x < Width; x++)
        {
            float t = (heights.Length - 1) * (float)x / Width;
            int k = (int)t;
            float y = heights[k] + (heights[k + 1] - heights[k]) * (t - k);
            int top = (int)(y + 3 * Sin(x * 0.23f + heights[0]) + 1.5f * Sin(x * 0.51f));
            DrawRectangle(x, top, 1, Height - top, baseColor);
            if (top >= last && x < 495 || top < last && x >= 495)
                DrawRectangle(x, top, 1, 2 + (int)(4 * (1 + Sin(x * 0.11f))), edgeColor);
            last = top;
        }
    }

    private static void Crystal(Vector2 p, float time)
    {
        var gold = Rgb(0xFFCD56);
        DrawCircleGradient((int)p.X, (int)p.Y, 26, gold, Fade(gold, 0));
        DrawCircleLinesV(p, 14 + Sin(time * 3), Fade(gold, 0.68f));
        var v = new Vector2(0, 11);
        var h = new Vector2(7, 0);
        DrawTriangle(p - v, p - h, p + v, Rgb(0xFFFACC));
        DrawTriangle(p - v, p + v, p + h, Rgb(0xFFAF24));
        DrawTriangle(p - v, p, p + h, Rgb(0xFFF36A));
    }

    private static void Ship(Vector2 p, Vector2 forward, float time, bool bonus)
    {
        Vector2 side = new(-forward.Y, forward.X);
        Vector2 At(float x, float y) => p + forward * x + side * y;
        var cyan = Rgb(bonus ? 0xFF78D2 : 0x58F5FF);

        DrawCircleGradient((int)p.X, (int)p.Y, 40, Fade(cyan, 0.48f), Fade(cyan, 0));
        DrawTriangle(At(-10, -5), At(-41 - 6 * Sin(time * 37), 0), At(-10, 5), Fade(cyan, 0.74f));
        DrawTriangle(At(-10, -3), At(-29, 0), At(-10, 3), Color.White);
        DrawTriangle(At(23, 0), At(-18, -16), At(-10, 0), Rgb(0xF0F9FF));
        DrawTriangle(At(23, 0), At(-10, 0), At(-18, 16), Rgb(0x89A5DF));
        DrawTriangle(At(13, 0), At(-13, -9), At(-5, 0), Rgb(0x212359));
        DrawTriangle(At(13, 0), At(-5, 0), At(-13, 9), Rgb(0x344787));
        DrawTriangle(At(10, 0), At(-4, -3), At(-4, 3), cyan);
    }
}
