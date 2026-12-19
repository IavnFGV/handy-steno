using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using AppSupport;
using HandySteno.Client;
using Microsoft.Win32;

namespace HandySteno.Overlay;

public partial class App : Application
{
    private const string Personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private readonly FaultGuard faults = new();
    private readonly ScreenPrivacy privacy = new();
    private bool dark, contrast;
    private SettingsLoss loss;
    private SingleInstance? instance;
    private CallSupport? support;
    private OverlayWindow? window;
    internal Preferences Options { get; private set; } = new();
    internal Palette Palette => Palettes.Find(Options.Palette);
    internal bool Dark => dark;
    internal bool Demo { get; private set; }
    internal bool Contrast => contrast;
    internal ScreenPrivacy Privacy => privacy;

    /// <summary>The colors were replaced. Brushes found in code must be found again.</summary>
    public event Action? ThemeChanged;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = new CultureInfo("ru-RU");
        Preferences.TakeOldFolder();
        (Options, loss) = Preferences.Load(Preferences.File);
        ApplyTheme(first: true);
        privacy.Set(Options.HideFromCapture);
        SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(() => ApplyTheme());
        RayMotion.Current.User = Options.Animation;
        RayMotion.Current.Windows = SystemParameters.ClientAreaAnimation;
        SystemParameters.StaticPropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
                Dispatcher.BeginInvoke(() => RayMotion.Current.Windows = SystemParameters.ClientAreaAnimation);
        };
        // The page that checks the signs of rays needs neither the core nor a call.
        if (e.Args.Contains("--rays"))
        {
            var shots = Array.IndexOf(e.Args, "--shots") is var at and >= 0 && at + 1 < e.Args.Length ? e.Args[at + 1] : null;
            new RaysGallery(shots).Show();
            return;
        }
        // The player with an invented call and invented sound, also without the core.
        if (e.Args.Contains("--player"))
        {
            var shots = Array.IndexOf(e.Args, "--shots") is var at and >= 0 && at + 1 < e.Args.Length ? e.Args[at + 1] : null;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            new PlayerDemo(shots).Start();
            return;
        }
        // The list of recordings and opening files, with invented recordings and without the core.
        if (e.Args.Contains("--recordings"))
        {
            var shots = Array.IndexOf(e.Args, "--shots") is var at and >= 0 && at + 1 < e.Args.Length ? e.Args[at + 1] : null;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            new RecordingsDemo(shots).Start();
            return;
        }
        // An invented call must not get into the journal of real ones.
        var demo = Demo = e.Args.Contains("--demo");
        if (demo) Native.UseDemoTaskbar();
        var menuShotsAt = Array.IndexOf(e.Args, "--shots");
        var menuShots = demo && menuShotsAt >= 0 && menuShotsAt + 1 < e.Args.Length ? e.Args[menuShotsAt + 1] : null;
        var launch = e.Args.Contains("--taskbar-prepare") ? LaunchAction.Prepare
            : e.Args.Contains("--taskbar-records") ? LaunchAction.Records
            : e.Args.Contains("--taskbar-recent") ? LaunchAction.Recent : LaunchAction.Show;
        instance = SingleInstance.Take(demo ? @"Local\HandySteno-demo" : @"Local\HandySteno",
            e.Args.Contains("--updated") ? TimeSpan.FromSeconds(30) : TimeSpan.Zero, launch);
        if (instance == null)
        {
            Shutdown(0);
            return;
        }
        // A plain second launch raises what is there; a taskbar task goes where it points.
        instance.OnSecondCopy(action => Dispatcher.BeginInvoke(() => Guard(() =>
        {
            if (action == LaunchAction.Exit) window?.ExitForInstaller();
            else if (action == LaunchAction.Show) window?.RaiseFromSecondCopy();
            else window?.FromTaskbar(action);
        })));
        var data = Path.Combine(Path.GetDirectoryName(Preferences.File)!, demo ? "support-demo" : "support");
        support = new CallSupport(typeof(App).Assembly, data, Path.Combine(AppContext.BaseDirectory, "report-hub.json"));
        if (demo) support.Updates.UseDemoRelease();
        if (menuShots == null) Guard(() => SetTaskbarMenu(demo));
        AppDomain.CurrentDomain.UnhandledException += (_, crash) =>
        {
            if (crash.ExceptionObject is Exception fault) support.DesignFailed(fault);
            window?.RemoveTrayIcon();
        };
        DispatcherUnhandledException += (_, crash) =>
        {
            // Without a window there is nothing to save yet. A fatal error ends the program and is written down above.
            if (window == null || FaultGuard.Fatal(crash.Exception)) return;
            crash.Handled = true;
            Report(crash.Exception);
        };
        ICoreChannel channel;
        CallClient? demoClient = null;
        Preparation? preparation = null;
        UpdateInstall update;
        Action? afterShow = null;
        try
        {
            // Arguments such as --demo belong to the core.
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            var root = folder is { Name: "app", Parent: { } parent } ? parent.FullName : ProcessChannel.FindRoot();
            update = new UpdateInstall(support.App, support.Journal, root, demo);
            if (update.TakeResult(e.Args.Contains("--updated")) is { } result)
                // After the window: the first visible window must be the program's, not this message.
                afterShow = () =>
            {
                if (result.Error is { } message)
                    Native.Notice(Options.HideFromCapture, message + "\n\nСкачать установщик в браузере?", "Стенограф",
                        warning: true, yes: () => Dispatcher.BeginInvoke(() => Guard(() =>
                            UpdatePage.Open(UpdateChecker.DownloadAddress(support.App, result.Version)))));
                else
                    Native.Notice(Options.HideFromCapture, $"Обновились до версии {UpdatePage.Title(result.Version)}.", "Стенограф");
            };
            if (menuShots != null) (demoClient, channel) = new RecordingsDemo(null).PrepareCore();
            else channel = ProcessChannel.Start(ProcessChannel.FindRoot(), e.Args.Where(arg => arg != "--updated" &&
                !arg.StartsWith("--taskbar-", StringComparison.Ordinal)).ToArray());
            if (!demo) preparation = new Preparation(root);
        }
        catch (Exception error)
        {
            MessageBox.Show($"Не удалось запустить обработку звонка.\n{error.Message}", "Стенограф");
            Shutdown(1);
            return;
        }
        var first = new OverlayWindow(demoClient ?? new CallClient(channel), channel, support, preparation, update, launch == LaunchAction.Show);
        first.Show();
        window = first;
        // The call window closes last, after the call is saved: then the program ends, whatever hidden windows remain.
        first.Closed += (_, _) => Shutdown();
        if (launch != LaunchAction.Show) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => first.FromTaskbar(launch));
        if (menuShots != null) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => first.MenuShots(menuShots));
        if (afterShow != null) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, afterShow);
    }

    private void SetTaskbarMenu(bool demo)
    {
        var exe = Environment.ProcessPath!;
        var list = new JumpList();
        var icons = Path.Combine(Path.GetDirectoryName(Preferences.File)!, demo ? "taskbar-demo-icons" : "taskbar-icons");
        Directory.CreateDirectory(icons);
        var record = TaskbarIcon(icons, MenuIcon.Record);
        var records = TaskbarIcon(icons, MenuIcon.Records);
        foreach (var (title, command, icon) in new[]
        {
            ("Начать стенограмму", "prepare", record),
            ("Все записи", "records", records),
            ("Последняя запись", "recent", records),
        })
            list.JumpItems.Add(new JumpTask
            {
                Title = title, ApplicationPath = exe, Arguments = (demo ? "--demo " : "") + "--taskbar-" + command,
                IconResourcePath = icon, IconResourceIndex = 0,
            });
        JumpList.SetJumpList(this, list);
    }

    private static string TaskbarIcon(string directory, MenuIcon icon)
    {
        const int size = 32;
        var view = new MenuIconView { Icon = icon, Width = size, Height = size };
        view.Measure(new Size(size, size));
        view.Arrange(new Rect(0, 0, size, size));
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var buffer = new MemoryStream();
        png.Save(buffer);
        var path = Path.Combine(directory, icon + ".ico");
        // ICO directory entry for a PNG image.
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write((byte)size);
        writer.Write((byte)size);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write((uint)buffer.Length);
        writer.Write(22u);
        writer.Write(buffer.ToArray());
        return path;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        window?.RemoveTrayIcon();
        instance?.Dispose();
        privacy.Dispose();
        base.OnExit(e);
    }

    /// <summary>Writes down an error of the window and tells about it. The recording goes on in the core.</summary>
    internal void Report(Exception error)
    {
        var (fresh, news) = faults.Add(error, DateTime.UtcNow);
        if (fresh) support?.DesignFailed(error);
        if (news == FaultNews.Nothing) return;
        // Not from inside the failed drawing.
        Dispatcher.BeginInvoke(() =>
        {
            if (news == FaultNews.Note)
                try
                {
                    window?.ShowFault();
                    return;
                }
                catch (Exception second) when (!FaultGuard.Fatal(second)) { } // The window cannot say it itself.
            Native.Warn(Options.HideFromCapture, "Окно программы работает с ошибками. Если шла запись, она продолжается.\n\n" +
                            "Закройте «Стенограф», чтобы сохранить звонок, и откройте снова. Если окно не слушается, " +
                            "нажмите правой кнопкой на значок у часов и выберите выход.", "Стенограф");
        });
    }

    /// <summary>
    /// The client calls the window while it reads the core. An error that got back there would end the reading,
    /// and a core that nobody reads stops recording.
    /// </summary>
    internal void Guard(Action draw)
    {
        try { draw(); }
        catch (Exception error) when (!FaultGuard.Fatal(error)) { Report(error); }
    }

    internal void HideFromCapture(bool hide)
    {
        privacy.Set(hide); // At once, whatever happens to the file.
        if (loss == SettingsLoss.Locked) SaveOptions(Options); // Takes the old choices first, or they would win over this one.
        SaveOptions(Options with { HideFromCapture = hide });
        privacy.Set(hide);
    }

    /// <summary>The file with the settings could not be read at the start.</summary>
    internal bool OptionsLost => loss != SettingsLoss.None;

    /// <summary>The last change lives only until the program is closed.</summary>
    internal bool OptionsUnsaved { get; private set; }

    internal void SaveOptions(Preferences options)
    {
        Options = options;
        if (loss == SettingsLoss.Locked)
        {
            var (stored, still) = Preferences.Load(Preferences.File);
            OptionsUnsaved = still == SettingsLoss.Locked;
            if (OptionsUnsaved) return; // Writing now would wipe out everything chosen before.
            loss = still;
            Options = options.Over(stored);
            privacy.Set(Options.HideFromCapture);
        }
        OptionsUnsaved = !Options.Save(Preferences.File);
        if (!OptionsUnsaved) loss = SettingsLoss.None;
    }

    internal void ChooseAnimation(bool on)
    {
        RayMotion.Current.User = on;
        if (on != Options.Animation) SaveOptions(Options with { Animation = on });
    }

    internal void ChoosePalette(Palette palette)
    {
        if (palette == Palette) return;
        SaveOptions(Options with { Palette = palette.Id });
        ApplyPalette();
    }

    private void ApplyTheme(bool first = false)
    {
        // HANDY_STENO_THEME=light, dark or contrast helps to check a design without changing Windows.
        var theme = Environment.GetEnvironmentVariable("HANDY_STENO_THEME");
        var high = theme is null or "" ? SystemParameters.HighContrast : theme == "contrast";
        var now = high ? IsDark(SystemColors.WindowColor)
            : theme is null or "" ? Registry.GetValue(Personalize, "AppsUseLightTheme", 1) is 0 : theme == "dark";
        if (!first && !high && (high, now) == (contrast, dark)) return; // The colors of high contrast themselves may change.
        (contrast, dark) = (high, now);
        Resources.MergedDictionaries[0] = contrast ? ContrastColors() : new ResourceDictionary
            { Source = new Uri($"Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative) };
        ApplyPalette();
    }

    private static bool IsDark(Color color) => 0.299 * color.R + 0.587 * color.G + 0.114 * color.B < 128;

    /// <summary>Colors the user has chosen in Windows. They are few, so people differ by their names only.</summary>
    private static ResourceDictionary ContrastColors()
    {
        var (back, text) = (SystemColors.WindowColor, SystemColors.WindowTextColor);
        var colors = new ResourceDictionary();
        foreach (var name in new[] { "Surface", "Raised", "WarningTint" }) colors[name] = Solid(back);
        foreach (var name in new[] { "Ink", "Muted", "Warning" }.Concat(Enumerable.Range(1, 6).Select(i => $"Speaker{i}"))) colors[name] = Solid(text);
        colors["MicCut"] = colors["Record"] = Solid(SystemColors.HotTrackColor);
        colors["Line"] = Solid(Color.FromArgb(0x70, text.R, text.G, text.B)); // Also lies under the text of a chosen line.
        return colors;
    }

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void ApplyPalette()
    {
        if (contrast)
        {
            Resources["Accent"] = Solid(SystemColors.HighlightColor);
            Resources["OnAccent"] = Solid(SystemColors.HighlightTextColor);
            Resources["Tint"] = Solid(SystemColors.WindowColor);
            Resources["SoundOthers"] = Resources["AccentText"] = Solid(SystemColors.HotTrackColor);
            ThemeChanged?.Invoke();
            return;
        }
        var colors = Palette.In(dark);
        Resources["Accent"] = Brush(colors.Accent);
        Resources["OnAccent"] = Brush(colors.OnAccent);
        Resources["Tint"] = Brush(colors.Tint);
        Resources["SoundOthers"] = Brush(colors.Others);
        Resources["AccentText"] = Brush(colors.AccentText);
        ThemeChanged?.Invoke();
    }

    internal static SolidColorBrush Brush(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16),
            (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        return brush;
    }
}
