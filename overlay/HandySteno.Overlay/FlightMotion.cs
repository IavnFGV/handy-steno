namespace HandySteno.Overlay;

using System.Drawing;

internal readonly record struct FlightBox(double X, double Y, double Width, double Height);
internal readonly record struct FlightFrame(FlightBox Window, FlightBox Sign, double WindowOpacity);

internal static class FlightMotion
{
    internal const double SignLift = 32;

    public static FlightFrame At(FlightBox row, FlightBox window, FlightBox target, double progress, FlightBox? sourceSign = null)
    {
        var t = Math.Clamp(progress, 0, 1);
        var eased = t * t * (3 - 2 * t);
        var sign = Between(sourceSign ?? row, target, eased);
        sign = sign with { Y = sign.Y - SignLift * Math.Sin(Math.PI * eased) };
        return new(Between(row, window, eased), sign, Math.Min(1, t * 4));
    }

    public static FlightBox IconIn(FlightBox button)
    {
        var size = Math.Min(button.Width, button.Height);
        return new(button.X, button.Y + (button.Height - size) / 2, size, size);
    }

    public static double MenuMorph(double progress) => Math.Clamp(progress * 2, 0, 1);

    internal static FlightBox Between(FlightBox a, FlightBox b, double t) => new(
        Mix(a.X, b.X, t), Mix(a.Y, b.Y, t), Mix(a.Width, b.Width, t), Mix(a.Height, b.Height, t));

    internal static double Mix(double a, double b, double t) => a + (b - a) * t;
}

internal static class FlightLayerBounds
{
    internal static Rectangle Of(IReadOnlyList<Rectangle> boxes,
        IReadOnlyList<(Rectangle Screen, Rectangle Work, double Scale)> monitors, bool liftsSign)
    {
        var bounds = boxes.Aggregate(Rectangle.Union);
        bounds.Inflate(24, 24);
        var touched = monitors.Where(m => m.Screen.IntersectsWith(bounds)).ToArray();
        if (touched.Length == 0) return Rectangle.Empty;
        // The sign takes an upward arc in WPF units, including on high-DPI monitors.
        var lift = liftsSign ? (int)Math.Ceiling(FlightMotion.SignLift * touched.Max(m => m.Scale)) : 0;
        bounds = Rectangle.FromLTRB(bounds.Left, bounds.Top - lift, bounds.Right, bounds.Bottom);
        var clipped = Rectangle.Empty;
        foreach (var monitor in monitors)
        {
            var part = Rectangle.Intersect(bounds, monitor.Work);
            if (part.Width > 0 && part.Height > 0)
                clipped = clipped.IsEmpty ? part : Rectangle.Union(clipped, part);
        }
        return clipped;
    }
}

internal static class FlightPreparation
{
    internal const long LifetimeMilliseconds = 5000;

    internal static bool IsFresh(long preparedAt, long now) => now - preparedAt < LifetimeMilliseconds;
}
