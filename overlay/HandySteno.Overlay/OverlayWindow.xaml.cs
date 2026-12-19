using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AppSupport;
using HandySteno.Client;

namespace HandySteno.Overlay;

/// <summary>Draws <see cref="CallClient"/> and turns clicks into its commands. Call data is never kept here.</summary>
public partial class OverlayWindow : Window
{
    private sealed record Keeper(MinutesModel? Model)
    {
        public override string ToString() => Model?.Name ?? "Не вести";
    }

    private const double BarWidth = 652, BarHeight = 86; // With 16 on each side for the shadow.
    private readonly CallClient client;
    private readonly ICoreChannel channel;
    private readonly DispatcherTimer failureTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly App app = (App)Application.Current;
    private readonly CallSupport support;
    private readonly Preparation? preparation;
    private readonly SettingsWindow settings;
    private Task listening = Task.CompletedTask;
    private Size panel;
    private Point panelPosition;
    private System.Drawing.Point? panelPixels;
    private (bool Mic, bool System)? recordingTracks;
    private long heardMic = Stopwatch.GetTimestamp(), heardSystem = Stopwatch.GetTimestamp();
    private readonly DispatcherTimer faultTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private bool bar, setup, starting, closing, closed, ended, fault;
    private (double Width, double Height)? barSize;
    private bool firstRun;
    private TrayIcon? tray;
    private TrayMenu? trayMenu;
    private string failure = "";
    private IReadOnlyList<Stage>? drawnStages;
    private IReadOnlyList<MinutesModel>? offered;
    private readonly Listening sound;
    private readonly FileDesk files;
    private MinutesWindow? minutes;
    private MeetingMinutesWindow? meeting;
    private bool meetingDismissed, meetingHidden;
    private Rect? meetingOrigin; // the button the minutes window grows out of, once
    private string? meetingCall;
    private bool hadCall, exitRequested, exitConfirmed, loaded;
    private bool savingShown, finalizingCall;
    private Task gathering = Task.CompletedTask;
    private ShownWindows hiddenWindows;
    private string? statusTold, loadingTold;

    /// <param name="preparation">Null for an invented call, which needs no models.</param>
    public OverlayWindow(CallClient client, ICoreChannel channel, CallSupport support, Preparation? preparation, UpdateInstall update, bool showRecords = true)
    {
        (this.client, this.channel, this.support, this.preparation) = (client, channel, support, preparation);
        InitializeComponent();
        // First of all and apart from the window: a failed drawing must not hide that a recording goes on.
        client.PropertyChanged += (_, _) => DrawTray();
        settings = new SettingsWindow(client, preparation, support)
        {
            TrayTarget = () => DesktopFlight.TrayBounds(tray?.Bounds() ?? demoTrayPlace),
        };
        settings.ConnectUpdate(update, () => UpdateWork.Busy(closing, starting, preparation is { Busy: true },
                client.RequestsWaiting, client.Phase, client.FileJob is { Active: true }, client.Minutes?.State),
            () =>
            {
                if (closing || starting || preparation is { Busy: true } || !client.TryBeginUpdate()) return false;
                if (preparation != null) preparation.Installing = true;
                Draw();
                return true;
            }, () =>
            {
                client.CancelUpdate();
                if (preparation != null) preparation.Installing = false;
                Draw();
            }, RestartAfterUpdate);
        client.UpdateWorkChanged += () => app.Guard(settings.UpdateWorkChanged);
        client.PropertyChanged += (_, _) => app.Guard(settings.UpdateWorkChanged);
        settings.UpdateChanged += Draw;
        if (preparation != null)
        {
            PreparationScreen.Use(preparation);
            preparation.Changed += Draw;
            preparation.Changed += settings.UpdateWorkChanged;
            preparation.Changed += () => app.Guard(ModelsArrived);
        }
        support.Watch(client);
        sound = new Listening(client, () => starting);
        Feed.Use(client, Run, sound);
        sound.Failed += Fail;
        MinutesStrip.Use(client, Run);
        MicStrip.Use(client, Run, BarMicMark);
        MicStrip.Changed += () => app.Guard(Draw);
        MicStrip.Report += (button, text) => OpenSettings(button, SettingsSection.Feedback, text);
        settings.MicCheckStarted += () =>
        {
            ShowFromTray();
            if (bar) SetBar(false);
        };
        MinutesStrip.Connect += button => OpenSettings(button, SettingsSection.Minutes);
        MinutesStrip.Opening += () =>
        {
            meetingOrigin = MinutesStrip.ButtonBounds();
            meetingDismissed = false;
            DrawMeeting();
        };
        LocationChanged += (_, _) => PlaceMeeting();
        SizeChanged += (_, _) => PlaceMeeting();
        files = new FileDesk(client, () => preparation is { Ready: false } ? "Сначала скачайте модели. Без них файл не расшифровать." : null);
        files.Changed += Draw;
        FileStrip.Use(client, files, Run, reads: false);
        FileStrip.Opening += call => Run(async () =>
        {
            if (minutes?.RaiseDetached(call) == true) return;
            sound.Stop();
            await client.OpenCallAsync(call);
            OpenMinutes(calls: false);
        });
        FilePicker.AcceptDrops(Card, Import, Fail);
        var preferences = app.Options;
        (Width, Height) = (preferences.Width ?? Width, preferences.Height ?? Height);
        PlaceInCorner();
        if (preferences is { Left: { } left, Top: { } top }) (Left, Top) = (left, top);
        client.PropertyChanged += (_, _) => app.Guard(Draw);
        client.Metered += (mic, system) => app.Guard(() => Meter(mic, system));
        failureTimer.Tick += (_, _) => Fail("");
        faultTimer.Tick += (_, _) => ForgetFault();
        app.Privacy.Changed += Draw;
        app.ThemeChanged += Draw;
        app.ThemeChanged += DesktopFlight.ClearPrepared;
        RayMotion.Current.Changed += () =>
        {
            if (!RayMotion.Current.Allows(RayRole.Morph))
            {
                DesktopFlight.ClearPrepared();
                meeting?.FinishMotion();
                FinishBarMotion();
                if (client.Phase == Phase.Saving) Draw();
                MicRing.RenderTransform = System.Windows.Media.Transform.Identity;
                SystemRing.RenderTransform = System.Windows.Media.Transform.Identity;
                Loading.BeginAnimation(OpacityProperty, null);
                if (client.Phase != Phase.Loading && client.Phase != Phase.Saving) Show(Loading, false);
            }
        };
        StateChanged += (_, _) => Draw();
        IsVisibleChanged += (_, _) => DrawTray();
        PreviewKeyDown += Shortcut;
        Loaded += async (_, _) =>
        {
            if (loaded) return;
            loaded = true;
            if (!Native.OnScreen(Card.PointToScreen(new Point(Card.ActualWidth / 2, 26)))) PlaceInCorner();
            if (Native.OnHotkey(this, preferences.Hotkey, ToggleHidden))
                HideButton.ToolTip = $"Спрятать или вернуть: {preferences.Hotkey}";
            else
                Fail($"Сочетание {preferences.Hotkey} занято другой программой, спрятать окно им не получится.");
            // A build made by hand asks only when the update screen is opened.
            if (support.App.Version.Released) _ = settings.CheckUpdatesAsync();
            // Nothing is shown until it is known whether the models are there (#121).
            Opacity = 0;
            listening = Listen();
            if (preparation != null) await preparation.LoadAsync();
            if (preparation is { Ready: false })
            {
                // Transition 1: the first launch shows the download, not an empty list.
                firstRun = true;
                Opacity = 1;
                WindowAppear.Play(this);
            }
            else
            {
                Hide();
                Opacity = 1;
                if (showRecords) { OpenMinutes(calls: true); WindowAppear.Play(Minutes()); }
            }
            await listening;
        };
        tray = new TrayIcon(DescribeTray, FromTray);
        Draw();
    }

    private async Task Listen()
    {
        try { await client.RunAsync(); }
        catch (IOException) { } // Shown as a lost core.
        catch (Exception error) when (!FaultGuard.Fatal(error))
        {
            app.Report(error);
            // The core still records. With nobody reading its messages it would stop before the call is saved.
            try { await foreach (var _ in channel.ReadAsync()) { } }
            catch (IOException) { }
        }
        ended = true;
        app.Guard(Draw);
        await support.CoreEndedAsync(channel);
    }

    // Drawing

    private static void Show(UIElement element, bool visible) =>
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>A saved call is shown in the window of its own. This one is for the call that goes on or has just ended.</summary>
    private bool Idle => setup || client.Past || client.Phase == Phase.Idle;

    /// <summary>Sound is being written, also when the window has lost touch with a core that is still alive.</summary>
    private bool Recording => client.Phase is Phase.Loading or Phase.Live && !(client.CoreLost && ended);

    private void DrawTray() => app.Guard(() =>
    {
        tray?.Draw();
        if (trayMenu is { IsVisible: true }) trayMenu.Draw(DescribeTray());
    });

    private void Draw()
    {
        DrawUpdateDots();
        DesktopFlight.ClearPrepared();
        DrawTray();
        sound.Follow();
        if (client.Busy && !client.Past) hadCall = true;
        if (finalizingCall) return;
        if (hadCall && client.Phase == Phase.Done && !client.Past)
        {
            hadCall = false;
            if (!closing)
            {
                finalizingCall = true;
                Dispatcher.BeginInvoke(new Action(CallSaved));
                return;
            }
        }
        var phase = Idle ? Phase.Idle : client.Phase;
        if (phase == Phase.Saving && bar) { SetBar(false); return; }
        if (phase == Phase.Saving && barSize != null && RayMotion.Current.Allows(RayRole.Morph)) return;
        var enteringSaving = phase == Phase.Saving && !savingShown;
        var rings = enteringSaving && RayMotion.Current.Allows(RayRole.Morph) && IsVisible
            ? CaptureSoundRings() : [];
        savingShown = phase == Phase.Saving;
        var idle = phase == Phase.Idle;
        var panelVisible = !bar && WindowState != WindowState.Minimized;
        Show(RecordDot, !idle);
        RecordDot.SetResourceReference(Shape.FillProperty, Recording ? "Record" : "Muted");
        ClockText.Text = idle ? "Звонок" : CallTime.Format(client.Elapsed.TotalSeconds);
        Show(StopButton, client.Busy);
        StopButton.IsEnabled = phase != Phase.Saving && !client.CoreLost;
        StopButton.Content = phase switch
        {
            Phase.Saving => "Сохраняем…",
            Phase.SaveFailed => "Повторить",
            _ => "Остановить",
        };
        Show(AgainButton, phase == Phase.Done && !client.CoreLost);

        var problems = ProblemList().ToList();
        var reportable = fault || client.CoreLost || client.Notices.Any(notice => notice.Level == "error");
        var warning = failure != "" || reportable;
        Problems.SetResourceReference(Border.BackgroundProperty, warning ? "WarningTint" : "Tint");
        ProblemText.SetResourceReference(TextBlock.ForegroundProperty, warning ? "Warning" : "Ink");
        ProblemText.Text = string.Join("\n", problems);
        Show(Problems, problems.Count > 0 && !bar);
        Show(TellButton, reportable);
        Show(UnmuteButton, client.Microphone is { LeftOff: true } && !client.CoreLost);
        Show(WriteButton, !bar);
        Show(FoldButton, !idle && phase != Phase.Saving);
        var micWarning = MicStrip.Draw(Recording, panelVisible, bar && WindowState != WindowState.Minimized, problems.Count > 0);
        var prepared = preparation is not { Ready: false };
        Show(Setup, idle && prepared && panelVisible);
        Show(PreparationScreen, idle && !prepared && panelVisible);
        Show(Conversation, !idle && panelVisible);
        Show(Foot, !bar);
        DrawDevices(MicBox, client.Microphones);
        DrawDevices(SystemBox, client.Outputs);
        AllowStart();

        DrawActivity(phase);
        DrawStages();
        OfferMinutes();
        MinutesStrip.Draw();
        DrawMeeting();
        if (phase == Phase.Saving)
        {
            ShowSavingRing(rings);
        }
        else
        {
            Feed.Visibility = Visibility.Visible;
            Show(StageList, true);
            DrawLoading(phase == Phase.Loading);
        }
        // The progress percent changes every tick: only the saving phase itself is news.
        Announce.Changed(LoadingText, phase == Phase.Saving ? "saving" : "", ref loadingTold); // a key, not the text with its percent
        Feed.Draw(Loading.Visibility == Visibility.Visible);
        var newer = support.Updates.State == UpdateState.Available;
        Show(VersionButton, idle);
        Show(AllRecordsButton, !idle || !prepared);
        Show(CallsPanel, client.Recordings != null);
        VersionButton.Content = newer ? "Есть обновление" : $"Версия {support.App.Version.Product}";
        VersionButton.SetResourceReference(ForegroundProperty, newer ? "AccentText" : "Muted");
        Show(UndoButton, !idle && client.CanUndo);
        Show(FolderButton, phase == Phase.Done && client.Folder != null);
        Show(CopyButton, !idle && client.Feed.Count > 0);
        Show(MinutesStrip, !idle && panelVisible);
        FileStrip.Draw(panelVisible);
        var status = Status(phase);
        StatusText.Text = status;
        // The live lag number changes every tick: same news until the phase itself changes.
        Announce.Changed(StatusText, phase == Phase.Live && client.Lag >= 3 ? "Текст отстаёт" : status, ref statusTold);
        DrawLast(phase, problems, micWarning);
    }

    /// <summary>Before a call: the previous choice, but the consent is asked for again.</summary>
    private void DrawMeeting()
    {
        var active = !closing && client.Busy && !client.Past;
        if (!active || meetingCall != client.Id)
        {
            meeting?.CloseForGood();
            meeting = null;
            meetingDismissed = false;
            meetingHidden = false;
            meetingCall = active ? client.Id : null;
        }
        var available = active && (meeting != null || client.Minutes is { On: true } || client.MinuteItems.Count > 0);
        MinutesStrip.ShowMeetingButton(available && meetingDismissed);
        if (!available || meetingDismissed || meetingHidden) return;
        if (meeting == null)
        {
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            meeting = new MeetingMinutesWindow(client, sound, Run, item =>
            {
                ShowFromTray();
                if (bar) SetBar(false);
                Feed.ShowWords(item);
            }, button => OpenSettings(button, SettingsSection.Minutes), () =>
            {
                meetingDismissed = true;
                MinutesStrip.ShowMeetingButton(true);
                DrawTray();
            }, () => bar || !IsVisible || WindowState != WindowState.Normal ? null : MinutesStrip.ShownButtonBounds());
            PlaceMeeting(force: true);
        }
        if (!meeting.IsVisible)
        {
            PlaceMeeting();
            var origin = meetingOrigin;
            meetingOrigin = null;
            meeting.Open(origin);
            DrawTray();
        }
        meeting.Draw();
    }

    private void PlaceMeeting(bool force = false)
    {
        if (meeting == null || (!force && (bar || !IsVisible || WindowState != WindowState.Normal))) return;
        Native.PlaceSettings(meeting, this, new Size(280, 300), preferLeft: true);
        meeting.FaceCall(meeting.Left < Left);
    }

    private void OfferMinutes()
    {
        Show(MinutesSetup, client.MinutesModels.Count > 0);
        if (ReferenceEquals(offered, client.MinutesModels)) return;
        var before = offered == null ? app.Options.Minutes : (MinutesBox.SelectedItem as Keeper)?.Model?.Id;
        offered = client.MinutesModels;
        var keepers = offered.Where(model => model.Ready).Select(model => new Keeper(model)).Prepend(new Keeper((MinutesModel?)null)).ToList();
        MinutesBox.ItemsSource = keepers;
        MinutesBox.SelectedIndex = Math.Max(0, keepers.FindIndex(keeper => keeper.Model?.Id == before));
        ConsentBox.IsChecked = false; // It was given for what the old list showed.
        DrawConsent();
        Show(ConnectButton, offered.Any(model => !model.Ready));
    }

    private void MinutesChosen(object sender, SelectionChangedEventArgs e)
    {
        ConsentBox.IsChecked = false;
        DrawConsent();
    }

    private void ConsentChanged(object sender, RoutedEventArgs e) => DrawConsent();

    private void DrawConsent()
    {
        var model = (MinutesBox.SelectedItem as Keeper)?.Model;
        Show(ConsentBox, model is { Cloud: true });
        ConsentText.Text = model == null ? "" : MinutesText.Consent(model);
        MinutesNote.Text = model switch
        {
            null => "",
            { Cloud: false } => MinutesText.Stays(model),
            _ when ConsentBox.IsChecked == true => "Звук остаётся на компьютере.",
            _ => "Без разрешения запись пойдёт без протокола.",
        };
        Show(MinutesNote, MinutesNote.Text != "");
    }

    private MinutesRequest? ChosenMinutes() => (MinutesBox.SelectedItem as Keeper)?.Model switch
    {
        { Cloud: true } cloud => ConsentBox.IsChecked == true ? MinutesRequest.For(cloud) : null,
        { } local => MinutesRequest.For(local),
        null => null,
    };

    private void OpenMinutesSettings(object sender, RoutedEventArgs e) => OpenSettings((Button)sender, SettingsSection.Minutes);

    private void DrawLoading(bool loading)
    {
        if (loading)
        {
            Loading.BeginAnimation(OpacityProperty, null);
            Show(Loading, true);
        }
        else if (client.Feed.Count > 0 || client.MicDraft != "" || client.SystemDraft != "")
        {
            Show(Loading, false); // The text matters more than the ending.
        }
        else if (Loading.Visibility == Visibility.Visible && !Loading.HasAnimatedProperties)
        {
            // The ring closes and gathers into the logo before the conversation takes its place.
            LoadingRing.Share = 1;
            LoadingText.Text = "100%";
            var motion = RayMotion.Current.Allows(RayRole.Morph);
            var leave = new DoubleAnimation(0, TimeSpan.FromMilliseconds(motion ? 350 : 0))
                { BeginTime = TimeSpan.FromMilliseconds(motion ? 1600 : 0) };
            leave.Completed += (_, _) => { if (client.Phase != Phase.Loading) Show(Loading, false); };
            Loading.BeginAnimation(OpacityProperty, leave);
        }
    }

    private void DrawActivity(Phase phase)
    {
        var showSound = client.Busy && phase != Phase.Saving && phase != Phase.SaveFailed && !client.CoreLost && WindowState != WindowState.Minimized;
        Show(Meters, showSound && !bar);
        Show(BarRings, showSound && bar);
        DrawSoundState();
        var size = CallsText.Size(client.WrittenBytes);
        SavedText.Text = client.CoreLost ? Recording ? "Запись идёт, но окно её не видит" : $"До остановки записано {size}" : phase switch
        {
            Phase.Saving => $"Сохраняем звук и текст, {size}",
            Phase.SaveFailed => "Не удалось сохранить запись",
            Phase.Done => $"В папке две дорожки звука и текст, {size}",
            _ => $"Пишем на диск: {size}",
        };
        Show(MemoryPanel, client.Memory != null && !client.CoreLost);
        if (client.Memory is not { } memory) return;
        var own = memory.Core + (client.LocalProcessing ? Environment.WorkingSet : 0);
        MemoryText.Text = $"Память {CallsText.Size(own)}";
        MemoryUsed.Width = 72.0 * memory.Used / memory.Total;
        MemoryOwn.Width = Math.Max(4, 72.0 * own / memory.Total);
        var low = memory.Total - memory.Used < 2L << 30;
        MemoryText.SetResourceReference(TextBlock.ForegroundProperty, low ? "Warning" : "Muted");
        MemoryPanel.ToolTip = $"Программа занимает {CallsText.Size(own)}.\nВсего занято {CallsText.Size(memory.Used)} из {CallsText.Size(memory.Total)}." +
                              (low ? "\nПамяти мало, распознавание может замедлиться." : "");
    }

    private void Meter(double mic, double system)
    {
        if (recordingTracks is { Mic: false } || MicOff || TrackMissing("mic")) mic = 0;
        if (recordingTracks is { System: false } || TrackMissing("system")) system = 0;
        var now = Stopwatch.GetTimestamp();
        if (SoundState.Audible(mic)) heardMic = now;
        if (SoundState.Audible(system)) heardSystem = now;
        DrawLost();
        MicRing.Push(mic);
        SystemRing.Push(system);
        SetupMicRing.Push(mic);
        SetupSystemRing.Push(system);
        BarMicRing.Push(mic);
        BarSystemRing.Push(system);
        LoadingRing.Push(Math.Max(mic, system));
        if (Meters.IsVisible || BarRings.IsVisible) DrawSoundState();
    }

    private bool MicOff => client.Microphone?.Muted == true;

    private bool TrackMissing(string track) => client.Notices.Any(notice => notice.Code == $"device_{track}" || notice.Code == $"source_{track}" || notice.Code == $"gap_live_{track}");

    private bool lostSeen;

    private void DrawLost()
    {
        var micLost = client.Busy && TrackMissing("mic");
        var systemLost = client.Busy && TrackMissing("system");
        MicRing.Lost = BarMicRing.Lost = micLost;
        SystemRing.Lost = BarSystemRing.Lost = systemLost;
        var any = micLost || systemLost;
        // Unfold the bar once per new problem, so the text with the reason is seen.
        if (any && !lostSeen && bar && client.Phase != Phase.Saving) SetBar(false);
        lostSeen = any;
    }

    private void DrawMicSwitch()
    {
        MicRing.Muted = BarMicRing.Muted = MicOff;
        var name = MicOff ? "Включить микрофон" : "Выключить микрофон для всех программ";
        foreach (var button in new[] { MicButton, BarMicButton })
        {
            button.IsEnabled = client.Microphone is { Present: true } && client.Phase is Phase.Loading or Phase.Live;
            button.ToolTip = name;
            AutomationProperties.SetName(button, name);
        }
    }

    private void SwitchMic(object sender, RoutedEventArgs e) => Run(() => client.MuteAsync(!MicOff));

    private void Unmute(object sender, RoutedEventArgs e) => Run(() => client.MuteAsync(false));

    private void DrawSoundState()
    {
        DrawMicSwitch();
        var quietMic = client.Notices.FirstOrDefault(notice => notice.Code == "quiet_mic");
        var mic = SoundState.Describe(recordingTracks?.Mic, MicOff, quietMic != null, Stopwatch.GetElapsedTime(heardMic),
            client.Microphone?.Doubt);
        var system = SoundState.Describe(recordingTracks?.System, false, false, Stopwatch.GetElapsedTime(heardSystem));
        MicState.Text = TrackMissing("mic") ? "Нет звука" : mic;
        SystemState.Text = TrackMissing("system") ? "Нет звука" : system;
        MicState.ToolTip = quietMic?.Message;
        if (!bar) return;
        var label = $"Я — {mic}. Собеседники — {system}.";
        BarRings.ToolTip = label;
        AutomationProperties.SetName(BarRings, label);
    }

    private void DrawStages()
    {
        if (ReferenceEquals(drawnStages, client.Stages)) return;
        drawnStages = client.Stages;
        StageList.Children.Clear();
        double done = 0, total = 0;
        foreach (var stage in client.Stages)
        {
            var steps = Math.Max(1, stage.Total);
            total += steps;
            done += stage.State is "ready" or "failed" ? steps : stage.Done;
            var title = stage.Id switch
            {
                "speech" => "Поиск речи",
                "text" => "Расшифровка",
                "speakers" => "Различение голосов",
                _ => stage.Id,
            };
            var state = stage.State switch
            {
                "loading" when stage.Total > 0 => $"{stage.Done} из {stage.Total}",
                "loading" => "загружаем",
                "ready" => "готово",
                "failed" => "не загрузилось",
                _ => "ждёт",
            };
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var detail = new TextBlock { Text = state };
            var color = stage.State switch { "failed" => "Warning", "loading" => "AccentText", _ => "Muted" };
            detail.SetResourceReference(TextBlock.ForegroundProperty, color);
            DockPanel.SetDock(detail, Dock.Right);
            var mark = new Ellipse { Width = 10, Height = 10, StrokeThickness = 2, Margin = new Thickness(0, 1, 10, 0) };
            mark.SetResourceReference(Shape.StrokeProperty, color);
            if (stage.State == "ready") mark.SetResourceReference(Shape.FillProperty, color);
            row.Children.Add(detail);
            row.Children.Add(mark);
            row.Children.Add(new TextBlock { Text = title });
            StageList.Children.Add(row);
        }
        var share = total > 0 ? done / total : 0;
        if (done > 0) share = Math.Max(share, LoadingRing.Share); // A stage may learn its size late. The ring must not go back.
        LoadingRing.Share = share;
        LoadingText.Text = $"{Math.Round(share * 100)}%";
        LoadingText.FontSize = 26;
        Show(LoadingHint, true);
    }

    private IEnumerable<string> ProblemList()
    {
        if (failure != "") yield return failure;
        if (fault)
            yield return Recording ? "В окне произошла ошибка. Запись продолжается."
                : "В окне произошла ошибка. Если что-то не отвечает, перезапустите программу.";
        if (client.CoreLost && !closing)
            yield return Recording ? "Окно потеряло связь с обработкой, но запись идёт. Закройте программу, чтобы сохранить звонок, и откройте снова."
                : "Обработка остановилась. Перезапустите программу.";
        if (app.OptionsLost)
            yield return "Не удалось прочитать настройки, взяты обычные. Если окна были спрятаны от демонстрации, сейчас их видно.";
        if (app.Privacy.Refused) yield return "Windows не дала спрятать окна: на демонстрации экрана их увидят.";
        if (client.Microphone is { LeftOff: true } && !client.CoreLost)
            yield return "Микрофон выключен для всех программ. Он включится сам, когда вы закроете «Стенограф».";
        foreach (var notice in client.Notices) yield return notice.Message;
    }

    private string Status(Phase phase)
    {
        var here = client.LocalProcessing;
        if (!client.Connected && !client.CoreLost) return "Запускаемся…";
        return phase switch
        {
            Phase.SaveFailed => "Ошибка сохранения",
            Phase.Done when client.SpeakersState == "failed" => "Сохранено, собеседники не различены",
            Phase.Done => here ? "Сохранено на диске" : "Сохранено на сервере",
            Phase.Saving when client.SpeakersState == "refining" => "Уточняем собеседников…",
            Phase.Live when client.SpeakersState == "failed" => "Собеседники не различаются, запись идёт",
            Phase.Live when client.Lag >= 3 => $"Текст отстаёт на {client.Lag:0} с",
            _ when here && client.Minutes is { On: true, Cloud: true } => "Звук остаётся на компьютере",
            _ => here ? "Всё считается на компьютере" : "Звук и текст обрабатываются на сервере",
        };
    }

    private void DrawLast(Phase phase, List<string> problems, string? micWarning)
    {
        LastText.Inlines.Clear();
        if (!bar) return;
        if (micWarning != null) LastText.Text = micWarning;
        else if (problems.Count > 0) LastText.Text = problems[0];
        else if (phase == Phase.Idle) LastText.Text = "Готов к записи";
        else if (client.Feed.Count == 0) LastText.Text = phase == Phase.Done ? "Речи не было" : "Слушаю…";
        else
        {
            var row = client.Feed[^1];
            LastText.Inlines.Add(new Run(row.Part.Label)
            {
                FontWeight = FontWeights.SemiBold,
                Foreground = row.Mine ? (Brush)FindResource("Ink") : SpeakerBrush.Find(row.Part.Speaker),
            });
            LastText.Inlines.Add(new Run("  " + MinutesText.Words(row)));
        }
    }

    private static string? Chosen(ComboBox box) => box.SelectedItem is Device { Id.Length: > 0 } device ? device.Id : null;

    private void AllowStart()
    {
        if (DeviceWarning == null) return;
        var mic = Chosen(MicBox) != null;
        var system = Chosen(SystemBox) != null;
        DeviceWarning.Text = (mic, system) switch
        {
            (false, false) => "Нет выбранных устройств звука. Подключите устройство и обновите список.",
            (false, true) => "Микрофон не выбран. Ваш голос не будет записан.",
            (true, false) => "Звук компьютера не выбран. Собеседники не будут записаны.",
            _ => "",
        };
        Show(DeviceWarning, DeviceWarning.Text != "");
        StartButton.Content = (mic, system) switch
        {
            (true, false) => "Записать только микрофон",
            (false, true) => "Записать только звук компьютера",
            _ => "Начать запись",
        };
        StartButton.IsEnabled = !starting && !closing && !client.Installing && client.Connected &&
            (mic || system);
    }

    private static void DrawDevices(ComboBox box, IReadOnlyList<Device> devices)
    {
        if (ReferenceEquals(box.Tag, devices)) return;
        var old = box.SelectedItem as Device;
        var items = devices.Append(new Device("", devices.Count > 0 ? "Не записывать" : "Нет доступных устройств")).ToList();
        var known = box.Tag is IReadOnlyList<Device> { Count: > 0 };
        box.Tag = devices;
        box.ItemsSource = items;
        var index = items.FindIndex(device => device.Id == old?.Id && device.Name == old?.Name);
        box.SelectedIndex = known ? index >= 0 ? index : items.Count - 1 : 0;
    }

    private async void Run(Func<Task> command)
    {
        try
        {
            await command();
            if (failure != "") Fail("");
        }
        catch (CoreException error) { Fail(error.Message); }
    }

    private void Fail(string message)
    {
        failure = message;
        failureTimer.Stop();
        if (message != "") failureTimer.Start();
        Draw();
    }

    /// <summary>Told by the program after an error in the window itself.</summary>
    internal void ShowFault()
    {
        fault = true;
        faultTimer.Stop();
        faultTimer.Start();
        Draw();
    }

    private void ForgetFault()
    {
        fault = false;
        faultTimer.Stop();
        Draw();
    }

    // The icon near the clock

    private TrayState DescribeTray() => TrayState.Describe(Idle ? Phase.Idle : client.Phase, client.CoreLost, Recording,
        StartButton.IsEnabled && Chosen(MicBox) != null && Chosen(SystemBox) != null && preparation is not { Ready: false },
        closing);

    private ShownWindows ShownNow => new(IsVisible && WindowState != WindowState.Minimized,
        minutes is { IsVisible: true, WindowState: not WindowState.Minimized },
        sound.Video is { IsVisible: true, WindowState: not WindowState.Minimized });

    private bool AnyWindowVisible => ShownNow.Any || meeting is { IsVisible: true };

    internal async void FromTaskbar(LaunchAction action)
    {
        if (action == LaunchAction.Show) { ShowFromTray(); return; }
        var from = await Native.TaskbarButtonOrCursor();
        await NavigateTray(action == LaunchAction.Prepare ? TrayAction.Prepare : TrayAction.Records, from, from);
        if (action == LaunchAction.Recent) await OpenRecent();
    }

    private async Task OpenRecent()
    {
        if (closing || client.Installing) return;
        if (client.Calls == null) await client.ListCallsAsync();
        if (client.Calls?.OrderByDescending(call => call.Started).FirstOrDefault() is not { } recent) return;
        var page = Minutes().CallsPage;
        page.Open(recent.Id); // No row ring flight: the window flight is the only motion.
    }

    private async void FromTray(TrayAction action, Rect? from, Rect? sign) => await NavigateTray(action, from, sign);

    private async Task NavigateTray(TrayAction action, Rect? from, Rect? sign)
    {
        if (closing || client.Installing) return;
        switch (action)
        {
            case TrayAction.Prepare:
                if (client.Busy) { ShowFromTray(); if (bar) SetBar(false); break; }
                var newCall = !IsVisible || WindowState == WindowState.Minimized;
                if (newCall) prepareSource = null;
                await DesktopFlight.Arrive(this, HeaderSign, newCall ? from : null, MenuIcon.Record, sign, () =>
                {
                    ShowFromTray();
                    PrepareAgain(this, new RoutedEventArgs());
                }, refreshPreview: !Idle || bar);
                break;
            case TrayAction.Records:
                var library = Minutes();
                var newLibrary = !library.IsVisible || library.WindowState == WindowState.Minimized;
                await DesktopFlight.Arrive(library, library.LibrarySign, newLibrary ? from : null, MenuIcon.Records, sign,
                    () => OpenMinutes(calls: true), refreshPreview: !library.ShowingCalls);
                break;
            case TrayAction.Start:
                ShowFromTray();
                Start(this, new RoutedEventArgs());
                break;
            case TrayAction.Stop: Stop(this, new RoutedEventArgs()); break;
            case TrayAction.Exit: ExitFromTray(); break;
            case TrayAction.Menu: ShowTrayMenu(); break;
        }
    }

    private void DrawUpdateDots()
    {
        var newer = support.Updates.State == UpdateState.Available;
        MenuIconView.UpdateDot(SettingsButton, NewDot, newer);
        minutes?.SetUpdateDot(newer);
        trayMenu?.SetUpdateDot(newer);
    }

    private void ShowTrayMenu()
    {
        if (trayMenu is null)
        {
            trayMenu = new TrayMenu();
            trayMenu.SetUpdateDot(support.Updates.State == UpdateState.Available);
            trayMenu.Preparing += (action, from, sign) => app.Guard(() => PrepareTray(action, from, sign));
            trayMenu.Chosen += (action, from, sign) => app.Guard(() => FromTray(action, from, sign));
            trayMenu.Settings += (from, sign) => app.Guard(() => OpenSettingsFromTray(from, sign));
        }
        if (trayMenu.IsVisible || trayMenu.JustHidden) { if (trayMenu.IsVisible) trayMenu.Close2(); return; }
        trayMenu.Show(DescribeTray(), tray?.Bounds() ?? demoTrayPlace);
    }

    private void PrepareTray(TrayAction action, Rect? from, Rect? sign)
    {
        if (closing || client.Installing || !RayMotion.Current.Allows(RayRole.Morph)) return;
        switch (action)
        {
            case TrayAction.Settings:
                DesktopFlight.Prepare(settings, settings.HeaderSign,
                    () => settings.Preview(minutes is { IsVisible: true, WindowState: not WindowState.Minimized } ? minutes : this), from, sign);
                break;
            case TrayAction.Records:
                var library = Minutes();
                DesktopFlight.Prepare(library, library.LibrarySign, library.Show, from, sign);
                break;
            case TrayAction.Prepare when !client.Busy:
                DesktopFlight.Prepare(this, HeaderSign, Show, from, sign);
                break;
        }
    }

    private async void OpenSettingsFromTray(Rect? from, Rect? sign)
    {
        if (closing || client.Installing) return;
        var wasVisible = settings.IsVisible;
        var owner = minutes is { IsVisible: true, WindowState: not WindowState.Minimized } ? (Window)minutes : this;
        var section = support.Updates.State == UpdateState.Available ? SettingsSection.Update : SettingsSection.Recording;
        await DesktopFlight.Arrive(settings, settings.HeaderSign, wasVisible ? null : from, MenuIcon.Settings, sign,
            () => settings.Open(owner, SettingsButton, section, false),
            refreshPreview: settings.Navigation.SelectedIndex != (int)section);
    }

    // Transition 2: the models are there, the download window flies into the tray and the records open.
    private async void ModelsArrived()
    {
        if (!firstRun || preparation is not { Ready: true, Busy: false } || client.Busy) return;
        firstRun = false;
        if (IsVisible && WindowState == WindowState.Normal && RayMotion.Current.Allows(RayRole.Morph))
            await DesktopFlight.Depart(this, HeaderSign, DesktopFlight.TrayBounds(tray?.Bounds() ?? demoTrayPlace));
        Hide();
        OpenMinutes(calls: true);
        DrawTray();
    }

    internal void ShowFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
        if (LiveCallUi.IsLive(client.Phase)) RecordFlash.Play(RecordDot);
    }

    // #103 transition 59: a second launch raises what is there, without animation.
    internal void RaiseFromSecondCopy()
    {
        if (closing) return;
        BringBack(WindowsHiding.Raise(ShownNow, hiddenWindows, client.Busy));
        DrawTray();
    }

    internal void RemoveTrayIcon() => tray?.Dispose();

    // Actions

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (MinutesStrip.MenuOpen) { MinutesStrip.CloseMenu(); e.Handled = true; return; }
            if (Feed.MenuOpen) { Feed.CloseMenu(); e.Handled = true; return; }
            if (Idle) { e.Handled = true; Close(); return; }
        }
        if (!MinutesStrip.MenuOpen && !Idle) Feed.Shortcut(e);
    }

    private void OpenCalls(object sender, RoutedEventArgs e)
    {
        if (client.Busy && !bar && client.Phase != Phase.Saving) SetBar(true);
        OpenMinutes(calls: true);
        if (!client.Busy) HideCall();
    }

    /// <summary>Files go to the window of recordings. During a call they only wait in the queue, and this window tells about them.</summary>
    private void Import(FileChoice choice)
    {
        if (closing) return;
        if (client.Busy)
            Run(async () =>
            {
                var outcome = await files.ImportAsync(choice);
                if (outcome is { Open: null, Strip: null, Notice: { } why }) Fail(why);
                else if (outcome.Strip != null) Minutes().ShowAdded(outcome.Strip);
            });
        else
        {
            OpenMinutes(calls: true);
            Minutes().Import(choice);
        }
    }

    private MinutesWindow Minutes() => minutes ??= CreateMinutes();

    private MinutesWindow CreateMinutes()
    {
        var window = new MinutesWindow(client, sound, files,
            button => OpenSettings(button, SettingsSection.Minutes), () => starting)
        {
            PrepareCall = () =>
            {
                ShowFromTray();
                prepareSource = () => minutes is { IsVisible: true } m ? DesktopFlight.ScreenBounds(m.NewCallButton) : null;
                if (client.Busy) { if (bar) SetBar(false); }
                else PrepareAgain(this, new RoutedEventArgs());
            },
            RecordsShown = () => { if (client.Busy && !bar && client.Phase != Phase.Saving) SetBar(true); },
            VisibilityChanged = DrawTray,
            TrayTarget = () => DesktopFlight.TrayBounds(tray?.Bounds() ?? demoTrayPlace),
            SettingsOpening = button => OpenSettings(button, support.Updates.State == UpdateState.Available
                ? SettingsSection.Update : SettingsSection.Recording),
        };
        window.SetUpdateDot(support.Updates.State == UpdateState.Available);
        return window;
    }

    private void ShowSavingRing(IReadOnlyList<(Rect Bounds, ImageSource Image)> rings)
    {
        Loading.BeginAnimation(OpacityProperty, null);
        LoadingRing.Share = 1;
        LoadingText.Text = "Сохраняем звонок";
        LoadingText.FontSize = 18; // Words, not a number: they must fit inside the ring.
        Show(LoadingHint, false); // It is about the start of a call.
        Show(Loading, true);
        Show(StageList, false);
        // The loading panel has no background: the conversation must not show through the ring (#132).
        Feed.Visibility = Visibility.Hidden;
        if (rings.Count == 0) return;
        UpdateLayout();
        gathering = DesktopFlight.Gather(rings, LoadingRing);
    }

    private List<(Rect Bounds, ImageSource Image)> CaptureSoundRings()
    {
        var rings = new List<(Rect, ImageSource)>();
        foreach (var ring in new[] { MicRing, SystemRing })
            if (DesktopFlight.ScreenBounds(ring) is { } bounds && DesktopFlight.CaptureElement(ring) is { } image)
                rings.Add((bounds, image));
        return rings;
    }

    private async void CallSaved()
    {
        try
        {
            if (closing || client.Busy || client.Past) return;
            while (barSize != null && RayMotion.Current.Allows(RayRole.Morph) && !closing)
                await Task.Delay(16);
            if (closing || client.Busy || client.Past) return;
            if (!savingShown && IsVisible && RayMotion.Current.Allows(RayRole.Morph))
            {
                var rings = CaptureSoundRings();
                Show(Meters, false);
                ShowSavingRing(rings);
            }
            await gathering;
            if (closing || client.Busy || client.Past) return;
            await Minutes().CallSaved(this, LoadingRing, meeting, HideCall);
        }
        catch (CoreException error) { Fail(error.Message); }
        finally
        {
            if (!closing) meeting?.CloseForGood();
            meeting = null;
            savingShown = false;
            finalizingCall = false;
            if (!closing && !client.Busy)
            {
                HideCall();
                setup = true;
                Draw();
            }
        }
    }

    private void OpenMinutes(bool calls)
    {
        if (closing) return;
        Minutes().Open(calls);
    }

    private void Start(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (starting || closing || client.Installing) return;
        var rings = Setup.IsVisible && RayMotion.Current.Allows(RayRole.Morph)
            ? new[] { SetupMicRing, SetupSystemRing }.Select(ring =>
                (Center: ring.TranslatePoint(new Point(ring.ActualWidth / 2, ring.ActualHeight / 2), Card),
                    Width: ring.ActualWidth)).ToArray() : null;
        starting = true;
        sound.Stop(); // Or the recording would begin with it.
        minutes?.StopDetachedSound();
        AllowStart();
        var (mic, system) = (Chosen(MicBox), Chosen(SystemBox));
        var previousTracks = recordingTracks;
        var started = false;
        recordingTracks = (mic != null, system != null);
        heardMic = heardSystem = Stopwatch.GetTimestamp();
        foreach (var ring in new[] { MicRing, SystemRing, BarMicRing, BarSystemRing }) ring.Clear();
        try
        {
            var keeper = (MinutesBox.SelectedItem as Keeper)?.Model?.Id;
            started = await client.StartAsync(mic, system, ChosenMinutes());
            if (started)
            {
                setup = false;
                if (minutes is { IsVisible: true }) minutes.WindowState = WindowState.Minimized;
                Feed.Reset(fromStart: false);
                ConsentBox.IsChecked = false; // It was given for this call only.
                DrawConsent();
                if (keeper != app.Options.Minutes) app.SaveOptions(app.Options with { Minutes = keeper });
            }
        }
        finally
        {
            starting = false;
            minutes?.StopDetachedSound();
            settings.UpdateWorkChanged();
            if (!started) recordingTracks = previousTracks;
            Draw();
            if (started && rings != null && RayMotion.Current.Allows(RayRole.Morph))
            {
                UpdateLayout();
                GrowRing(MicRing, rings[0]);
                GrowRing(SystemRing, rings[1]);
            }
            minutes?.RefreshArchive();
        }
    });

    private void GrowRing(SoundRing ring, (Point Center, double Width) from)
    {
        if (!ring.IsVisible || ring.ActualWidth <= 0) return;
        var center = ring.TranslatePoint(new Point(ring.ActualWidth / 2, ring.ActualHeight / 2), Card);
        var scale = new ScaleTransform(1, 1);
        var move = new TranslateTransform();
        ring.RenderTransformOrigin = new Point(.5, .5);
        ring.RenderTransform = new TransformGroup { Children = { scale, move } };
        var duration = TimeSpan.FromMilliseconds(240);
        var size = from.Width / ring.ActualWidth;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(size, 1, duration));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(size, 1, duration));
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from.Center.X - center.X, 0, duration));
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(from.Center.Y - center.Y, 0, duration));
    }

    private void Stop(object sender, RoutedEventArgs e)
    {
        ShowFromTray();
        if (bar) SetBar(false);
        Run(client.Phase == Phase.SaveFailed ? client.RetrySaveAsync : client.StopAsync);
    }

    private void Undo(object sender, RoutedEventArgs e) => Run(client.UndoAsync);

    private void RefreshDevices(object sender, RoutedEventArgs e) => Run(client.RefreshDevicesAsync);

    private void DeviceChosen(object sender, SelectionChangedEventArgs e) => AllowStart();

    private void PrepareAgain(object sender, RoutedEventArgs e)
    {
        setup = true;
        if (bar) SetBar(false);
        Draw();
        Run(client.RefreshDevicesAsync);
    }

    private void OpenFeedback(object sender, RoutedEventArgs e) => OpenSettings((Button)sender, SettingsSection.Feedback);

    private void OpenSettings(object sender, RoutedEventArgs e) => OpenSettings((Button)sender,
        support.Updates.State == UpdateState.Available ? SettingsSection.Update : SettingsSection.Recording);

    private void OpenUpdates(object sender, RoutedEventArgs e) => OpenSettings((Button)sender, SettingsSection.Update);

    private async void OpenSettings(Button from, SettingsSection section, string? message = null)
    {
        if (closing) return;
        ClosePopups();
        var wasVisible = settings.IsVisible;
        var start = DesktopFlight.ScreenBounds(from);
        var icon = DesktopFlight.MenuSign(from);
        icon?.Hover?.Reset();
        var sign = icon == null ? null : DesktopFlight.ScreenBounds(icon);
        await DesktopFlight.Arrive(settings, settings.HeaderSign, wasVisible ? null : start,
            icon?.Icon ?? (section == SettingsSection.Feedback ? MenuIcon.Write : MenuIcon.Settings), sign,
            () => settings.Open(Window.GetWindow(from) ?? this, from, section, from == TellButton || message != null, message));
    }

    private void ClosePopups()
    {
        Feed.CloseMenu();
        MinutesStrip.CloseMenu();
    }

    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(client.Folder))
            Process.Start(new ProcessStartInfo(client.Folder) { UseShellExecute = true })?.Dispose();
        else
            Fail("Папка записи не найдена.");
    }

    private void CopyAll(object sender, RoutedEventArgs e) => MinutesWindow.Copy(MinutesText.Copy(client.Feed), CopyButton, "Скопировать");

    // Window

    private void DragWindow(object sender, MouseButtonEventArgs e)
    {
        FinishBarMotion();
        if (e.ClickCount == 2 && !Idle && client.Phase != Phase.Saving) SetBar(!bar);
        else
        {
            DragMove();
            SavePlace();
        }
    }

    private void PlaceInCorner()
    {
        var area = SystemParameters.WorkArea;
        if (!bar) Height = Math.Min(Height, area.Height - 40);
        (Left, Top) = (area.Right - Width - 12, area.Top + 20);
    }

    private void SavePlace()
    {
        FinishBarMotion();
        // A minimized window reports a place outside every screen.
        var place = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (place.IsEmpty || !double.IsFinite(place.Left) || !double.IsFinite(place.Top)) return;
        var size = bar ? panel : place.Size;
        var position = bar ? panelPosition : place.Location;
        app.SaveOptions(app.Options with { Left = position.X, Top = position.Y, Width = size.Width, Height = size.Height, Bar = false });
    }

    private void ToggleHidden()
    {
        if (AnyWindowVisible)
        {
            // #103 transition 66: every window at once, no animation.
            hiddenWindows = ShownNow;
            meetingHidden = meeting is { IsVisible: true };
            if (meetingHidden) meeting?.Hide();
            if (IsVisible) Native.HideQuietly(this);
            if (minutes is { IsVisible: true }) Native.HideQuietly(minutes);
            if (sound.Video is { IsVisible: true } video) Native.HideQuietly(video);
        }
        else BringBack(WindowsHiding.Return(hiddenWindows, client.Busy)); // #103 transition 67
        DrawTray();
    }

    private void BringBack(ShownWindows back)
    {
        if (back.Video) sound.Video?.Open();
        if (back.Call) ShowFromTray();
        if (back.Records)
        {
            // A minimized window is still visible to WPF: it keeps its page.
            if (minutes is { IsVisible: true }) minutes.Restore();
            else OpenMinutes(calls: true);
        }
        meetingHidden = false;
        DrawMeeting();
        hiddenWindows = default;
    }

    private void ToggleBar(object sender, RoutedEventArgs e) => SetBar(!bar);

    private void SetBar(bool value)
    {
        if (bar == value) return;
        FinishBarMotion();
        var from = new Rect(Left, Top, Width, Height);
        var stripPosition = value ? Native.StripPosition(this, BarWidth) : null;
        ClosePopups();
        if (value)
        {
            panel = new Size(Width, Height);
            panelPosition = new Point(Left, Top);
            panelPixels = WindowState == WindowState.Normal ? Native.WindowLocation(this) : null;
        }
        bar = value;
        (MinWidth, MinHeight, MaxHeight) = (0, 0, double.PositiveInfinity);
        (Width, Height) = bar ? (BarWidth, BarHeight) : (panel.Width, panel.Height);
        barSize = (Width, Height);
        var position = bar ? stripPosition : panelPixels;
        var sameMonitor = true;
        if (position is { } pixels && WindowState == WindowState.Normal)
            sameMonitor = Native.MoveTo(this, pixels);
        else if (bar)
        {
            var area = SystemParameters.WorkArea;
            (Left, Top) = (area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top);
        }
        else (Left, Top) = (panelPosition.X, panelPosition.Y);
        Card.CornerRadius = Shadow.CornerRadius = new CornerRadius(bar ? 26 : 14);
        FoldIcon.RenderTransform = new RotateTransform(bar ? 180 : 0);
        var label = bar ? "Развернуть" : "Свернуть в полосу";
        FoldButton.ToolTip = label;
        AutomationProperties.SetName(FoldButton, label);
        Draw();
        Feed.Resized(still: bar);
        if (sameMonitor && IsVisible && WindowState == WindowState.Normal && RayMotion.Current.Allows(RayRole.Morph))
        {
            var duration = TimeSpan.FromMilliseconds(240);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var height = new DoubleAnimation(from.Height, Height, duration) { EasingFunction = ease };
            height.Completed += (_, _) =>
            {
                FinishBarMotion();
                if (client.Phase == Phase.Saving) Draw();
            };
            BeginAnimation(WidthProperty, new DoubleAnimation(from.Width, Width, duration) { EasingFunction = ease });
            BeginAnimation(LeftProperty, new DoubleAnimation(from.Left, Left, duration) { EasingFunction = ease });
            BeginAnimation(TopProperty, new DoubleAnimation(from.Top, Top, duration) { EasingFunction = ease });
            BeginAnimation(HeightProperty, height);
        }
        else FinishBarMotion();
    }

    private void FinishBarMotion()
    {
        foreach (var property in new[] { WidthProperty, HeightProperty, LeftProperty, TopProperty })
            BeginAnimation(property, null);
        var current = (Width, Height);
        var size = BarMotionSize.Choose(barSize, current);
        if (size != current) (Width, Height) = size;
        barSize = null;
        (MinWidth, MinHeight, MaxHeight) = bar ? (480, BarHeight, BarHeight) : (404, 380, double.PositiveInfinity);
        PlaceMeeting();
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private Func<Rect?>? prepareSource;
    private bool flyingBack;

    // #123 transition 46: closing the preparation shrinks into the button it came from, or the tray.
    private async Task CloseCall()
    {
        if (flyingBack) return;
        flyingBack = true;
        try
        {
            if (IsVisible && WindowState == WindowState.Normal)
            {
                if (bar) SetBar(false);
                SavePlace();
                var to = FlightTargetRect.Choose(prepareSource?.Invoke(), DesktopFlight.TrayBounds(tray?.Bounds() ?? demoTrayPlace));
                await DesktopFlight.Depart(this, HeaderSign, to);
            }
        }
        finally
        {
            flyingBack = false;
            HideCall();
        }
    }

    private void HideCall()
    {
        if (bar) SetBar(false);
        SavePlace();
        Hide();
        DrawTray();
    }

    private async Task RestartAfterUpdate()
    {
        try
        {
            var target = DesktopFlight.TrayBounds(tray?.Bounds() ?? demoTrayPlace);
            if (settings.IsVisible) await DesktopFlight.Depart(settings, settings.HeaderSign, target);
            else if (minutes is { IsVisible: true }) await DesktopFlight.Depart(minutes, minutes.LibrarySign, target);
            else if (IsVisible) await DesktopFlight.Depart(this, HeaderSign, target);
        }
        finally { ExitProgram(); }
    }

    private void ExitProgram()
    {
        exitRequested = true;
        Close();
    }

    /// <summary>The installer asks: saves the call and exits without questions.</summary>
    internal void ExitForInstaller()
    {
        exitConfirmed = true;
        ExitProgram();
    }

    // #103 transitions 64 and 65: unfinished work asks first; "No" leaves the program working near the clock.
    private void ExitFromTray()
    {
        var pending = ExitPlan.Pending(client.Phase, client.FileJob is { Active: true }, client.Minutes?.State);
        if (pending.Count == 0) { ExitProgram(); return; }
        Native.Notice(app.Options.HideFromCapture, ExitPlan.Question(pending), "Выйти из Стенографа?",
            yes: () => Dispatcher.BeginInvoke(() => app.Guard(() =>
            {
                exitConfirmed = true;
                ExitProgram();
            })));
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closed) return;
        // Closing the channel makes the core save the call. The window shows this until the core exits.
        e.Cancel = true;
        if (closing) return;
        if (!exitRequested)
        {
            if (client.Busy) { if (!bar && client.Phase != Phase.Saving) SetBar(true); }
            else _ = Dispatcher.BeginInvoke(() => app.Guard(() => _ = CloseCall()));
            return;
        }
        if (client.Phase == Phase.SaveFailed && !exitConfirmed && MessageBox.Show(this,
                "Запись ещё не сохранена. При закрытии часть звука или текста может потеряться. Закрыть окно?",
                "Ошибка сохранения", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        closing = true;
        // None of this may get in the way of saving the call.
        app.Guard(sound.Stop);
        app.Guard(settings.CloseWithOwner);
        app.Guard(() => trayMenu?.Close());
        app.Guard(DesktopFlight.ClearPrepared); // A hidden prepared layer would keep the program alive.
        app.Guard(() => minutes?.CloseForGood());
        app.Guard(() => meeting?.CloseForGood());
        app.Guard(SavePlace);
        app.Guard(() => preparation?.Stop()); // It continues from the same place next time.
        app.Guard(Draw);
        await channel.DisposeAsync();
        try { await listening; } // The last outcome is written there.
        catch (Exception error) when (!FaultGuard.Fatal(error)) { app.Report(error); }
        closed = true;
        RemoveTrayIcon();
        _ = Dispatcher.BeginInvoke(Close); // A dead core gets here while the window is still inside this event.
    }
}
