using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace HandySteno.Overlay;

/// <summary>
/// The sign of rays for the list of recordings, opening a file, the player and replies. Shapes and time are in
/// <see cref="RaySignShape"/> and <see cref="RaySignMotion"/>; this only draws them. Frames are asked for only
/// while something moves, and colors come from the theme, the palette and high contrast.
/// </summary>
public sealed class RaySign : FrameworkElement
{
    private const double FrameSeconds = 1.0 / 30;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly string[] Keys = ["Surface", "Muted", "Accent", "SoundOthers", "Ink",
        "Speaker1", "Speaker2", "Speaker3", "Speaker4", "Speaker5", "Speaker6"];
    private readonly RayTicker ticker;
    private readonly RayMotion policy;
    private RaySignMotion motion;
    private RayPalette? palette;
    private double drawnAt;
    private int? number;
    private double silence;

    internal (FlightBox Row, FlightBox Window, FlightBox Target, double Progress)? FlightRays { get; set; }

    internal double Silence
    {
        get => silence;
        set { silence = Math.Clamp(value, 0, 1); InvalidateVisual(); }
    }

    public RaySign() : this(RayMotion.Current) { }

    internal RaySign(RayMotion policy)
    {
        this.policy = policy;
        motion = new RaySignMotion(new RaySignState(), policy);
        ticker = new RayTicker(() => CompositionTarget.Rendering += Tick, () => CompositionTarget.Rendering -= Tick);
        foreach (var key in Keys) SetResourceReference(ColorProperty(key), key);
        IsVisibleChanged += (_, _) => Refresh();
        Loaded += (_, _) =>
        {
            policy.Changed += PolicyChanged;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            policy.Changed -= PolicyChanged;
            if (ticker.Running) Running--;
            ticker.Want(false);
        };
    }

    /// <summary>Frames drawn by all signs since the start: the page that checks signs shows it.</summary>
    public static long Frames { get; private set; }

    /// <summary>Signs that are asking for frames right now.</summary>
    public static int Running { get; private set; }

    public RaySignState State
    {
        get => motion.State;
        set
        {
            var now = Now;
            if (value.Count != motion.State.Count) motion = new RaySignMotion(value, policy); // A new sign, not a change.
            else motion.Set(value, now, Palette());
            Refresh();
        }
    }

    /// <summary>A number in the middle in the muted color, such as the recordings of a project. Null: none.</summary>
    public int? Number
    {
        get => number;
        set
        {
            number = value;
            InvalidateVisual();
        }
    }

    /// <summary>A peak of sound from 0 to 1, while something sounds.</summary>
    public void Push(double level)
    {
        motion.Push(level, Now);
        Refresh();
    }

    internal bool Ticking => ticker.Running;

    private static double Now => Clock.Elapsed.TotalSeconds;

    private void PolicyChanged()
    {
        motion.Recheck(Now);
        Refresh();
    }

    private void Refresh()
    {
        var moving = IsLoaded && IsVisible && motion.Moving(Now);
        if (moving != ticker.Running) Running += moving ? 1 : -1;
        ticker.Want(moving);
        InvalidateVisual();
    }

    private void Tick(object? sender, EventArgs e)
    {
        var now = Now;
        if (now - drawnAt < FrameSeconds) return;
        drawnAt = now;
        motion.Advance(now);
        ticker.Count();
        Frames++;
        Refresh();
    }

    // Brushes come from the theme through resource references, one property per resource.
    private static readonly Dictionary<string, DependencyProperty> Colors = Keys.ToDictionary(key => key, key =>
        DependencyProperty.Register(key + "Color", typeof(Brush), typeof(RaySign),
            new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender,
                (sign, _) => ((RaySign)sign).palette = null)));

    private static DependencyProperty ColorProperty(string key) => Colors[key];

    private uint Argb(string key) => GetValue(ColorProperty(key)) is SolidColorBrush { Color: var c }
        ? (uint)c.A << 24 | (uint)c.R << 16 | (uint)c.G << 8 | c.B : 0xff808080;

    private RayPalette Palette()
    {
        if (palette != null) return palette;
        var contrast = Application.Current is App { Contrast: true };
        var gray = SystemColors.GrayTextColor;
        return palette = RayPalette.Make(Argb("Surface"), Argb("Muted"), Argb("Accent"), Argb("SoundOthers"), Argb("Ink"),
            Enumerable.Range(1, 6).Select(i => Argb($"Speaker{i}")).ToArray(),
            // High contrast has few colors: rays not reached yet take the gray of disabled text.
            contrast ? 0xff000000u | (uint)gray.R << 16 | (uint)gray.G << 8 | gray.B : null);
    }

    protected override void OnRender(DrawingContext context)
    {
        var radius = Math.Min(ActualWidth, ActualHeight) / 2 / RaySignShape.Reach;
        if (radius <= 0) return;
        var colors = Palette();
        var now = Now;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var shrink = Math.Clamp(silence / .6, 0, 1);
        shrink = shrink * shrink * (3 - 2 * shrink);
        var fade = Math.Clamp((1 - silence) / .45, 0, 1);
        var dot = motion.Dot * fade;
        if (dot > 0)
        {
            var brush = new SolidColorBrush(Color(colors.Unknown)) { Opacity = .7 * dot };
            brush.Freeze();
            context.DrawEllipse(brush, null, center, Math.Max(1, radius * .12), Math.Max(1, radius * .12));
        }
        var rays = motion.Frame(now, colors);
        for (var i = 0; i < rays.Length; i++)
        {
            var (s, ink) = rays[i];
            var opacity = s.Opacity * fade;
            if (opacity <= .01 || s.Width <= 0) continue;
            var middle = center + new Vector(s.X, s.Y) * radius * (1 - .4 * shrink);
            var reach = new Vector(Math.Cos(s.Angle), Math.Sin(s.Angle)) * (s.Half * radius * (1 - shrink));
            var rayScale = 1.0;
            if (FlightRays is { } flight)
            {
                var own = CallFinaleMotion.RayBox(flight.Row, flight.Window, flight.Target,
                    flight.Progress, i, rays.Length - 1);
                var current = FlightMotion.At(flight.Row, flight.Window, flight.Target, 1 - flight.Progress).Sign;
                rayScale = own.Width / current.Width;
                // Ray offsets are in layer units; drawing happens before the sign's render transform.
                middle = new Point((own.X - current.X) * ActualWidth / current.Width,
                    (own.Y - current.Y) * ActualHeight / current.Height) + (Vector)middle * rayScale;
                reach *= rayScale;
            }
            var pen = new Pen(new SolidColorBrush(Color(ink)), Math.Max(1, s.Width * radius * rayScale))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            if (opacity < 1) context.PushOpacity(opacity);
            if (shrink == 1) context.DrawEllipse(pen.Brush, null, middle, pen.Thickness / 2, pen.Thickness / 2);
            else context.DrawLine(pen, middle - reach, middle + reach);
            if (opacity < 1) context.Pop();
        }
        if (number is { } n && fade > 0)
        {
            var text = new FormattedText(n.ToString(CultureInfo.CurrentCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                Math.Max(9, radius * .74), new SolidColorBrush(Color(colors.Unknown)), VisualTreeHelper.GetDpi(this).PixelsPerDip);
            context.PushOpacity(fade);
            context.DrawText(text, center - new Vector(text.Width / 2, text.Height / 2));
            context.Pop();
        }
    }

    private static Color Color(RayColor color)
    {
        var argb = color.ToArgb();
        return System.Windows.Media.Color.FromRgb((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    }
}
