using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;

namespace HandySteno.Overlay;

/// <summary>Draws a static <see cref="MenuIcon"/> from rays, with its tail in the sign color.</summary>
public sealed class MenuIconView : FrameworkElement
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(MenuIcon), typeof(MenuIconView),
        new FrameworkPropertyMetadata(MenuIcon.Record, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(
        nameof(Ink), typeof(Brush), typeof(MenuIconView),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TailInkProperty = DependencyProperty.Register(
        nameof(TailInk), typeof(Brush), typeof(MenuIconView),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OthersInkProperty = DependencyProperty.Register(
        nameof(OthersInk), typeof(Brush), typeof(MenuIconView),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>0 is the icon, 1 the sign; animate it to turn one into the other.</summary>
    public static readonly DependencyProperty MorphProperty = DependencyProperty.Register(
        nameof(Morph), typeof(double), typeof(MenuIconView),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private SignLife live;
    internal SignLife Live
    {
        get => live;
        set
        {
            if (live == value) return;
            live = value;
            InvalidateVisual();
        }
    }

    private readonly object? defaultInk;
    internal RayHover? Hover { get; private set; }

    internal static void UpdateDot(Button gear, FrameworkElement dot, bool newer)
    {
        dot.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
        var name = newer ? "Настройки, есть новая версия" : "Настройки";
        gear.ToolTip = name;
        System.Windows.Automation.AutomationProperties.SetName(gear, name);
    }

    private void AttachHover()
    {
        if (Hover != null) return;
        for (var parent = VisualTreeHelper.GetParent(this); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is Button or ListBoxItem)
            {
                Hover = new RayHover(this, (FrameworkElement)parent);
                break;
            }
        }
    }

    public MenuIconView()
    {
        Loaded += (_, _) => AttachHover();
        IsHitTestVisible = false;
        Focusable = false;
        SetResourceReference(InkProperty, "Ink");
        // SetResourceReference stores a local expression; keep it to tell the default from an explicit Ink.
        defaultInk = ReadLocalValue(InkProperty);
        SetResourceReference(TailInkProperty, "Accent");
        SetResourceReference(OthersInkProperty, "SoundOthers");
    }

    public MenuIcon Icon { get => (MenuIcon)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public Brush Ink { get => (Brush)GetValue(InkProperty); set => SetValue(InkProperty, value); }
    public Brush TailInk { get => (Brush)GetValue(TailInkProperty); set => SetValue(TailInkProperty, value); }
    public Brush OthersInk { get => (Brush)GetValue(OthersInkProperty); set => SetValue(OthersInkProperty, value); }
    public double Morph { get => (double)GetValue(MorphProperty); set => SetValue(MorphProperty, value); }

    protected override void OnRender(DrawingContext context)
    {
        var radius = Math.Min(ActualWidth, ActualHeight) / 2 / 1.3;
        if (radius <= 0) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var localInk = ReadLocalValue(InkProperty);
        var useRecord = Icon == MenuIcon.Record &&
            (ReferenceEquals(localInk, defaultInk) || localInk == DependencyProperty.UnsetValue);
        var record = useRecord ? TryFindResource("Record") as Brush ?? Brushes.Red : null;
        Brush body = record ?? Ink, tail = record ?? TailInk;
        var morph = Math.Clamp(Morph, 0, 1);
        var strokes = MenuIconShape.Frame(Icon, morph, Live);
        var eased = MenuIconMorph.Ease(morph);
        for (var i = 0; i < strokes.Length; i++)
        {
            var s = strokes[i];
            if (s.Opacity <= .01 || s.Width <= 0) continue;
            var middle = center + new Vector(s.X, s.Y) * radius;
            var reach = new Vector(Math.Cos(s.Angle), Math.Sin(s.Angle)) * (s.Half * radius);
            var isTail = i == strokes.Length - 1;
            var ink = isTail ? tail : body;
            if (morph > 0)
            {
                var angle = MenuIconShape.InkAngle(i, strokes.Length);
                ink = Between(ink, RingInk(angle), eased);
            }
            var pen = new Pen(ink, Math.Max(1.5 - .5 * eased, s.Width * radius))
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (pen.CanFreeze) pen.Freeze();
            if (s.Opacity < 1) context.PushOpacity(s.Opacity);
            context.DrawLine(pen, middle - reach, middle + reach);
            if (s.Opacity < 1) context.Pop();
        }
    }

    private Brush RingInk(double angle)
    {
        if (TailInk is not SolidColorBrush accent || OthersInk is not SolidColorBrush others) return TailInk;
        uint Argb(Color c) => (uint)c.A << 24 | (uint)c.R << 16 | (uint)c.G << 8 | c.B;
        return App.Brush(RayPalette.Work(RayColor.FromArgb(Argb(accent.Color)), RayColor.FromArgb(Argb(others.Color)), angle).ToArgb());
    }

    private static Brush Between(Brush from, Brush to, double p)
    {
        if (from is not SolidColorBrush { Color: var a } || to is not SolidColorBrush { Color: var b }) return p < .5 ? from : to;
        byte Mix(byte x, byte y) => (byte)Math.Round(x + (y - x) * p);
        var brush = new SolidColorBrush(Color.FromArgb(Mix(a.A, b.A), Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B)));
        brush.Freeze();
        return brush;
    }
}
