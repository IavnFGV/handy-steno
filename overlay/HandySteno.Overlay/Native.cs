using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace HandySteno.Overlay;

/// <summary>Windows functions that WPF does not offer.</summary>
internal static class Native
{
    private const int HotkeyMessage = 0x0312, ShowWithoutFocus = 4, MinimizeWithoutFocus = 7, NoRepeat = 0x4000, Id = 1;

    /// <summary>Runs an action on a system-wide shortcut. False when the text is wrong or the shortcut is taken.</summary>
    public static bool OnHotkey(Window window, string shortcut, Action action)
    {
        KeyGesture gesture;
        try { gesture = (KeyGesture)new KeyGestureConverter().ConvertFromInvariantString(shortcut)!; }
        catch (Exception error) when (error is NotSupportedException or ArgumentException) { return false; }
        var source = (HwndSource)PresentationSource.FromVisual(window);
        // ModifierKeys has the same values as the MOD_ flags of Windows.
        if (!RegisterHotKey(source.Handle, Id, (uint)gesture.Modifiers | NoRepeat, (uint)KeyInterop.VirtualKeyFromKey(gesture.Key)))
            return false;
        source.AddHook((IntPtr _, int message, IntPtr id, IntPtr _, ref bool handled) =>
        {
            if (message != HotkeyMessage || id != Id) return IntPtr.Zero;
            handled = true;
            action();
            return IntPtr.Zero;
        });
        return true;
    }

    /// <summary>A message that does not need the window to work and does not hold it up.</summary>
    /// <param name="hide">Keep it out of screen sharing, like the windows of the program.</param>
    public static void Warn(bool hide, string text, string title) => Notice(hide, text, title, warning: true);

    public static void Notice(bool hide, string text, string title, bool warning = false, Action? yes = null, Action? closed = null)
    {
        const uint information = 0x40, caution = 0x30, topmost = 0x40000, yesNoDefaultNo = 0x104;
        new Thread(() =>
        {
            using var privacy = new ScreenPrivacy(); // Works for the windows of its own thread.
            if (hide) privacy.Set(true);
            var answer = MessageBox(IntPtr.Zero, text, title,
                (warning ? caution : information) | topmost | (yes == null ? 0 : yesNoDefaultNo));
            if (answer == 6) yes?.Invoke();
            closed?.Invoke();
        }) { IsBackground = true }.Start();
    }

    /// <summary>Brings a minimized window back and leaves the keyboard with the program in use.</summary>
    public static void ShowQuietly(Window window) => ShowWindow(new WindowInteropHelper(window).Handle, ShowWithoutFocus);

    /// <summary>Minimizes the window. WPF would take the keyboard away from the program in use.</summary>
    public static void HideQuietly(Window window)
    {
        if (window.IsActive) window.WindowState = WindowState.Minimized;
        else ShowWindow(new WindowInteropHelper(window).Handle, MinimizeWithoutFocus);
    }

    /// <summary>False when the point is on a monitor that is no longer connected.</summary>
    public static bool OnScreen(Point pixel) => MonitorFromPoint(new NativePoint((int)pixel.X, (int)pixel.Y), 0) != IntPtr.Zero;

    internal static bool Cloak(Window window, bool cloak)
    {
        var handle = cloak ? new WindowInteropHelper(window).EnsureHandle() : new WindowInteropHelper(window).Handle;
        var value = cloak ? 1 : 0;
        return handle != IntPtr.Zero && DwmSetWindowAttribute(handle, 13, ref value, sizeof(int)) == 0;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    internal static IReadOnlyList<(System.Drawing.Rectangle Screen, System.Drawing.Rectangle Work, double Scale)> FlightMonitors()
    {
        var monitors = new List<(System.Drawing.Rectangle, System.Drawing.Rectangle, double)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96.0 : 1;
                monitors.Add((info.Screen.Rectangle, info.Work.Rectangle, scale));
            }
            return true;
        }, IntPtr.Zero);
        return monitors;
    }

    /// <summary>Whether the middle of this header, in units of WPF, is on some monitor.</summary>
    public static bool Reachable(Rect header)
    {
        var scale = GetDpiForSystem() / 96.0;
        return OnScreen(new Point((header.Left + header.Width / 2) * scale, (header.Top + header.Height / 2) * scale));
    }

    /// <summary>How much of a maximized window is beyond the screen.</summary>
    public static Thickness HiddenEdge(Window window)
    {
        const int sizeFrame = 32, paddedBorder = 92;
        var dpi = GetDpiForWindow(new WindowInteropHelper(window).Handle) is var own && own > 0 ? own : 96;
        return new Thickness((GetSystemMetricsForDpi(sizeFrame, dpi) + GetSystemMetricsForDpi(paddedBorder, dpi)) * 96.0 / dpi);
    }

    public static void PlaceSettings(Window window, Window owner, Size minimum, bool preferLeft = false)
    {
        const uint noSize = 0x0001, noZOrder = 0x0004, noActivate = 0x0010;
        var parent = new WindowInteropHelper(owner).Handle;
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromWindow(parent, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info) || !GetWindowRect(parent, out var ownerRect)) return;
        var scale = GetDpiForWindow(parent) / 96.0;
        var work = info.Work.Rectangle;
        window.MinWidth = Math.Min(minimum.Width, work.Width / scale);
        window.MinHeight = Math.Min(minimum.Height, work.Height / scale);
        var size = new System.Drawing.Size((int)Math.Round(window.Width * scale), (int)Math.Round(window.Height * scale));
        var place = SettingsPlacement.Beside(ownerRect.Rectangle, work, size, (int)Math.Round(-4 * scale), preferLeft);
        // Move to the owner's monitor first so WPF can handle its DPI change before the final resize.
        if (MonitorFromWindow(handle, 2) != monitor)
            SetWindowPos(handle, IntPtr.Zero, place.X, place.Y, 0, 0, noZOrder | noActivate | noSize);
        SetWindowPos(handle, IntPtr.Zero, place.X, place.Y, place.Width, place.Height, noZOrder | noActivate);
    }

    /// <summary>Puts the menu next to the icon near the clock, in pixels of the icon's monitor. Returns the side it slides in from.</summary>
    public static (double X, double Y) PlaceOver(Window window, System.Drawing.Rectangle icon)
    {
        const uint noZOrder = 0x0004, noActivate = 0x0010, noSize = 0x0001;
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromPoint(new NativePoint(icon.X + icon.Width / 2, icon.Y + icon.Height / 2), 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return (0, 16);
        // Move onto that monitor first, so WPF takes its DPI before the size is measured.
        if (MonitorFromWindow(handle, 2) != monitor)
            SetWindowPos(handle, IntPtr.Zero, icon.X, icon.Y, 0, 0, noZOrder | noActivate | noSize);
        window.UpdateLayout();
        var scale = GetDpiForWindow(handle) / 96.0;
        var size = new System.Drawing.Size((int)Math.Round(window.ActualWidth * scale), (int)Math.Round(window.ActualHeight * scale));
        var place = TrayMenuPlacement.Beside(icon, info.Work.Rectangle, size, (int)Math.Round(12 * scale));
        SetWindowPos(handle, IntPtr.Zero, place.X, place.Y, 0, 0, noZOrder | noActivate | noSize);
        return TrayMenuPlacement.Slide(icon, info.Work.Rectangle);
    }

    internal static void UseDemoTaskbar() => SetCurrentProcessExplicitAppUserModelID("HandySteno.Demo");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    /// <summary>The program's own taskbar button (UI Automation), or the square around the cursor when it is not found.</summary>
    public static async Task<Rect?> TaskbarButtonOrCursor()
    {
        var cursor = CursorBounds();
        System.Drawing.Rectangle? button = null;
        try { button = await Task.Run(FindTaskbarButton).WaitAsync(TimeSpan.FromMilliseconds(700)); }
        catch (Exception error) when (error is TimeoutException or System.Windows.Automation.ElementNotAvailableException
            or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        var screen = new System.Drawing.Rectangle(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
        var pick = TaskbarButtonChoice.Pick(button, screen, cursor is { } c
            ? new System.Drawing.Rectangle((int)c.X, (int)c.Y, (int)c.Width, (int)c.Height) : null);
        return pick is { } r ? new Rect(r.X, r.Y, r.Width, r.Height) : null;
    }

    internal static System.Drawing.Rectangle? FindTaskbarButton()
    {
        var tray = FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) return null;
        var root = System.Windows.Automation.AutomationElement.FromHandle(tray);
        var buttons = root.FindAll(System.Windows.Automation.TreeScope.Descendants, new System.Windows.Automation.PropertyCondition(
            System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.Button));
        foreach (System.Windows.Automation.AutomationElement item in buttons)
        {
            // Windows names the button after the executable ("HandySteno - 1 running window"), not the window title.
            var name = item.Current.Name;
            if (!name.StartsWith("HandySteno", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("Стенограф", StringComparison.OrdinalIgnoreCase)) continue;
            var box = item.Current.BoundingRectangle;
            if (box.IsEmpty) continue;
            return new System.Drawing.Rectangle((int)box.X, (int)box.Y, (int)box.Width, (int)box.Height);
        }
        return null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string? title);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    public static Rect? CursorBounds() => GetCursorPos(out var point) ? new Rect(point.X - 12, point.Y - 12, 24, 24) : null;

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);

    public static System.Drawing.Point? WindowLocation(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        return GetWindowRect(handle, out var rect) ? rect.Rectangle.Location : null;
    }

    public static System.Drawing.Point? StripPosition(Window window, double width)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromWindow(handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var dpi = GetDpiForWindow(handle);
        return dpi != 0 && GetMonitorInfo(monitor, ref info)
            ? StripPlacement.AtTop(info.Work.Rectangle, width, dpi) : null;
    }

    /// <summary>Moves in screen pixels and reports whether the DPI stayed the same for animation.</summary>
    public static bool MoveTo(Window window, System.Drawing.Point position)
    {
        const uint noSize = 0x0001, noZOrder = 0x0004, noActivate = 0x0010;
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromWindow(handle, 2);
        var dpi = GetDpiForWindow(handle);
        SetWindowPos(handle, IntPtr.Zero, position.X, position.Y, 0, 0, noSize | noZOrder | noActivate);
        return monitor == MonitorFromWindow(handle, 2) && dpi == GetDpiForWindow(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly System.Drawing.Rectangle Rectangle => System.Drawing.Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Screen, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] internal static extern uint GetDoubleClickTime();
    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)] private static extern int MessageBox(IntPtr window, string text, string title, uint kind);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr data);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
