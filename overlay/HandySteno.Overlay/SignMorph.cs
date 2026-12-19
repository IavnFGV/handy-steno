namespace HandySteno.Overlay;

internal readonly record struct SignMorph(double Value, double Target)
{
    internal const double Duration = .6;
    internal static SignMorph Icon => new(0, 0);
    internal SignMorph Hover(bool hovered, bool allowed) => allowed ? this with { Target = hovered ? 1 : 0 } : Icon;
    internal static SignMorph Daisy => new(1, 1);
    internal bool Moving => Value != Target;

    internal SignMorph Toggle(bool allowed) => allowed ? this with { Target = 1 - Target } : Daisy;

    internal SignMorph Advance(double seconds)
    {
        // MenuIconView already eases the rays along this path.
        var step = Math.Max(0, seconds) / Duration;
        return this with { Value = Target == 1 ? Math.Min(1, Value + step) : Math.Max(0, Value - step) };
    }
}

internal readonly record struct SignLife(double Phase, double Strength)
{
    internal const double Lap = 2.4;
    internal const double Fade = .2;

    internal SignLife Advance(double seconds, SignMorph morph, bool hovered, bool allowed)
    {
        if (!allowed) return default;
        var active = hovered && !morph.Moving;
        var strength = Math.Clamp(Strength + (active ? 1 : -1) * seconds / Fade, 0, 1);
        if (strength == 0) return default;
        var phase = active && Strength == 1 ? (Phase + seconds / Lap) % 1 : Phase;
        return new(phase, strength);
    }
}
