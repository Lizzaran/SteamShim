using System.Numerics;

namespace SteamShim.Demo;

internal sealed class Flight
{
    public const int Width = 744;
    public const int Height = 358;
    static readonly Vector2[] Sunset =
    [
        new(191, 111),
        new(296, 207),
        new(381, 80),
        new(540, 91),
        new(665, 80),
        new(646, 228),
        new(465, 284),
        new(206, 276),
    ];
    static readonly Vector2[] Aurora =
    [
        new(105, 78),
        new(250, 96),
        new(350, 163),
        new(449, 236),
        new(591, 295),
        new(684, 221),
        new(656, 102),
        new(511, 82),
        new(442, 132),
        new(333, 244),
        new(238, 294),
        new(114, 267),
    ];
    public bool Bonus { get; private set; }
    public Vector2 Position { get; private set; } = new(78, 184);
    public Vector2 Heading { get; private set; } = Vector2.UnitX;
    public List<Vector2> Stars { get; } = new(Sunset);
    public int Total => Bonus ? Aurora.Length : Sunset.Length;
    public int Collected => Total - Stars.Count;
    public float Seconds { get; private set; }
    public bool Finished => Stars.Count == 0;

    public void Reset(bool bonus)
    {
        Bonus = bonus;
        Position = new(78, 184);
        Heading = Vector2.UnitX;
        Seconds = 0;
        Stars.Clear();
        Stars.AddRange(bonus ? Aurora : Sunset);
    }

    public void Tick(float dt, Vector2 input, bool playable, bool dlcUnlocked, bool paused)
    {
        if (Bonus && !dlcUnlocked || !playable && (Seconds > 0 || Bonus))
            Reset(false);
        if (
            !playable
            || paused
            || Finished
            || !float.IsFinite(dt)
            || dt <= 0
            || (Seconds == 0 && input == Vector2.Zero)
        )
            return;

        if (input == Vector2.Zero)
        {
            Seconds += dt;
            return;
        }

        Heading = Vector2.Normalize(input);
        // Sample at most 13 pixels apart. Count wall time even when the ship
        // reaches the edge, but stop the clock on the last pickup.
        var start = Position;
        const float maxStep = 0.05f;
        float elapsed = 0;
        while (elapsed < dt)
        {
            elapsed = Math.Min(dt, elapsed + maxStep);
            var previous = Position;
            Position = Vector2.Clamp(
                start + Heading * (260 * elapsed),
                new(22, 52),
                new(Width - 22, Height - 25)
            );
            for (int i = Stars.Count - 1; i >= 0; i--)
                if (Vector2.DistanceSquared(Position, Stars[i]) <= 23 * 23)
                    Stars.RemoveAt(i);
            if (Finished || Position == previous)
                break;
        }
        Seconds += Finished ? elapsed : dt;
    }
}
