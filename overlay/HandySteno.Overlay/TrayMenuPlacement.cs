using System.Drawing;

namespace HandySteno.Overlay;

internal static class TrayMenuPlacement
{
    /// <summary>
    /// Over the icon near the clock, its right edge in line with the icon. The taskbar may stand on any side,
    /// so the menu goes to whichever side of the icon has room, and never leaves the work area.
    /// </summary>
    public static Rectangle Beside(Rectangle icon, Rectangle workArea, Size size, int gap)
    {
        var width = Math.Min(size.Width, workArea.Width);
        var height = Math.Min(size.Height, workArea.Height);
        int x, y;
        if (icon.Top >= workArea.Bottom - 1) (x, y) = (icon.Right - width, workArea.Bottom - gap - height); // Taskbar below.
        else if (icon.Bottom <= workArea.Top + 1) (x, y) = (icon.Right - width, workArea.Top + gap); // Above.
        else if (icon.Left >= workArea.Right - 1) (x, y) = (workArea.Right - gap - width, icon.Bottom - height); // Right.
        else if (icon.Right <= workArea.Left + 1) (x, y) = (workArea.Left + gap, icon.Bottom - height); // Left.
        else (x, y) = (icon.Right - width, icon.Top - gap - height); // The icon is in the overflow flyout.
        return new Rectangle(Math.Clamp(x, workArea.Left, workArea.Right - width),
            Math.Clamp(y, workArea.Top, workArea.Bottom - height), width, height);
    }

    /// <summary>Like the flyouts of Windows 11: the menu slides in from the taskbar's side, in WPF units.</summary>
    public static (double X, double Y) Slide(Rectangle icon, Rectangle workArea)
    {
        const double step = 16;
        if (icon.Top >= workArea.Bottom - 1) return (0, step); // Taskbar below.
        if (icon.Bottom <= workArea.Top + 1) return (0, -step); // Above.
        if (icon.Left >= workArea.Right - 1) return (step, 0); // Right.
        if (icon.Right <= workArea.Left + 1) return (-step, 0); // Left.
        return (0, step); // The icon is in the overflow flyout, which opens over a bottom taskbar.
    }
}
