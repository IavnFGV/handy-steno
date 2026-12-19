using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HandySteno.Client;

namespace HandySteno.Overlay;

/// <summary>An ordinary window for reading: the minutes, the conversation beside them, and the calls recorded before.</summary>
public partial class MinutesWindow : Window
{
    private readonly App app = (App)Application.Current;
    private readonly CallClient client;
    private readonly Listening listening;
    private readonly Func<bool> starting;
    internal Action? PrepareCall { get; set; }
    internal Action? RecordsShown { get; set; }
    internal Action? VisibilityChanged { get; set; }
    internal Action<Button>? SettingsOpening { get; set; }
    internal Func<Rect?>? TrayTarget { get; set; }
    private readonly DispatcherTimer failureTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly DispatcherTimer hintTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly DispatcherTimer finishTimer = new() { Interval = TimeSpan.FromSeconds(.8) };
    private readonly DispatcherTimer liveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer savedTimer = new() { Interval = TimeSpan.FromSeconds(LiveCallUi.NoticeSeconds) };
    private readonly FileDesk files;
    private readonly RecordingWindows? separate;
    internal Action? BackToLibrary { get; set; }
    internal Func<Task>? CloseDetached { get; set; }
    /// <summary>A detached record: close its window back into the row, then delete the row.</summary>
    internal Func<Task>? DeleteDetached { get; set; }
    private string failure = "";
    private string? shown, liveCall, savedCall;
    private bool calls, talk = true, ending, focusHeading, leaving;
    // A recording that is still recognised: its text is read anyway, the page of progress was shown, it has just become ready.
    private string? reading, intakeShown, finishing;
    // The ring of a row that is being opened, where it flies from.
    private (string Call, Point Center, double Radius, RaySignState State)? flying;
    // Where the open record unrolled from, so it can roll back into its row (transition 19).
    private (string Call, Point Center, double Radius)? unrolledFrom;
    private string? hintTold, searchTold, recoveredTold, readOnlyTold;

    internal MinutesWindow(CallClient client, Listening listening, FileDesk files, Action<Button> connect, Func<bool> starting)
    {
        (this.client, this.listening, this.files) = (client, listening, files);
        this.starting = starting;
        InitializeComponent();
        Feed.Use(client, Run, listening);
        Feed.HasBar = true;
        Feed.SearchChanged += (index, count) =>
        {
            SearchCount.Text = SearchBox.Text.Length == 0 ? "" : count == 0 ? "Не найдено" : $"{index + 1} из {count}";
            Announce.Changed(SearchCount, SearchCount.Text, ref searchTold);
        };
        SizeChanged += (_, _) => DrawReadingLayout();
        MinutesList.Use(client, Run, listening);
        MinutesList.Chosen += ShowWords;
        Player.Use(listening, client);
        CallsPage.Use(client, Run, listening, files);
        CallsPage.Opened += ShowRecord;
        CallsPage.Opening += (call, sign, state) =>
        {
            var center = sign.TranslatePoint(new Point(sign.ActualWidth / 2, sign.ActualHeight / 2), Flight);
            flying = (call, center, RayUnroll.RowRadius(sign.ActualWidth), state);
        };
        CallsPage.Picked += paths => Import(new(paths, []));
        if (!client.Detached)
        {
            separate = new RecordingWindows(this, client, listening, starting);
            CallsPage.IsSeparate = separate.Contains;
            CallsPage.OpenSeparate = separate.Open;
            CallsPage.CloseSeparate = separate.Close;
        }
        Intake.Use(client, files, Run);
        Intake.Reading += () =>
        {
            reading = client.Id;
            focusHeading = true;
            Draw();
        };
        Flight.Moved += p => Player.Opacity = Flight.Flying ? RayUnroll.PlayerShown(p) : p;
        hintTimer.Tick += (_, _) => Say(null);
        finishTimer.Tick += (_, _) => app.Guard(Finished);
        liveTimer.Tick += (_, _) => app.Guard(DrawLive);
        savedTimer.Tick += (_, _) => HideSavedNotice();
        files.Changed += Draw;
        FileStrip.Use(client, files, Run, reads: true);
        FileStrip.Opening += call => CallsPage.Open(call);
        FilePicker.AcceptDrops(Frame, choice => Import(choice), Fail);
        Strip.Use(client, Run);
        Strip.Connect += connect;
        listening.Failed += message => { if (IsVisible) Fail(message); };
        failureTimer.Tick += (_, _) => Fail("");
        client.PropertyChanged += (_, _) => app.Guard(Draw);
        app.ThemeChanged += Draw;
        Closed += (_, _) => { app.ThemeChanged -= Draw; files.Changed -= Draw; failureTimer.Stop(); hintTimer.Stop(); finishTimer.Stop(); };
        IsVisibleChanged += (_, _) => { RefreshArchive(); VisibilityChanged?.Invoke(); };
        StateChanged += (_, _) =>
        {
            DrawSize();
            RefreshArchive();
            VisibilityChanged?.Invoke();
        };
        if (app.Options.MinutesWindow is { } place)
        {
            (Width, Height, talk) = (Math.Max(MinWidth, place.Width), Math.Max(MinHeight, place.Height), place.Talk);
            // The header must be within reach, also when a monitor has been taken away.
            if (Native.Reachable(new Rect(place.Left, place.Top, Width, 52))) (Left, Top) = (place.Left, place.Top);
            else WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (place.Maximized) WindowState = WindowState.Maximized;
        }
        else
        {
            var area = SystemParameters.WorkArea;
            (Width, Height) = (Math.Min(Width, area.Width - 40), Math.Min(Height, area.Height - 40));
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        DrawSize();
    }

    internal bool ShowingCalls => calls && sheetProject == null;

    internal void Open(bool calls)
    {
        ShowPage(calls);
        Restore();
    }

    internal bool RaiseDetached(string id) => separate?.Raise(id) == true;
    internal void StopDetachedSound() => separate?.StopSound();

    internal void RefreshDetachedPlayback()
    {
        listening.Follow();
        Player.Draw();
        Show(DetachedSign, !listening.Choice.Playable);
    }

    internal bool DetachedTrack => WindowState != WindowState.Minimized && Player.Seek.IsVisible && Track() != null;

    internal Rect? DetachedLanding()
    {
        if (!DetachedTrack) return DesktopFlight.ScreenBounds(DetachedSign);
        var center = Flight.PointToScreen(new Point(Flight.ActualWidth / 2, Flight.ActualHeight / 2));
        var dpi = VisualTreeHelper.GetDpi(Flight);
        return new Rect(center.X - 30 * dpi.DpiScaleX, center.Y - 30 * dpi.DpiScaleY, 60 * dpi.DpiScaleX, 60 * dpi.DpiScaleY);
    }

    internal async Task DetachedUnroll(bool reverse)
    {
        if (!DetachedTrack || !RayMotion.Current.Allows(RayRole.Morph)) return;
        Flight.Start(new Point(Flight.ActualWidth / 2, Flight.ActualHeight / 2), RayUnroll.RowRadius(60),
            Shelf.Speakers(client.Parts), Track, Loudness, reverse);
        await Flight.Completion;
        if (reverse && RayMotion.Current.Allows(RayRole.Morph)) Player.Opacity = 0;
    }

    internal void PrepareDetached()
    {
        ShowPage(false);
        Show();
        UpdateLayout();
    }

    internal void Restore()
    {
        Show();
        DrawSize();
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    internal async Task CallSaved(Window callWindow, VoiceRing ring, MeetingMinutesWindow? meeting, Action hideCall)
    {
        var saved = liveCall ?? client.Id;
        if (saved == null) return;
        if (LiveCallUi.DecideAfterSave(IsVisible, calls, client.Id, saved) == LiveCallUi.SavedCallChoice.Notice)
        {
            ShowSavedNotice(saved);
            await FadeSavedCall(callWindow);
            hideCall();
            return;
        }

        HideSavedNotice();
        if (RayMotion.Current.Allows(RayRole.Morph) && DesktopFlight.RingBounds(ring) is { } source)
        {
            var bounds = DesktopFlight.ScreenBounds(callWindow);
            var preview = DesktopFlight.Capture(callWindow, ring);
            Open(calls: true);
            try { await client.ListCallsAsync(); }
            catch (CoreException) { /* The record can still open without its row. */ }
            if (CallsPage.ReturnSign(saved) is { } sign && DesktopFlight.ScreenBounds(sign) is { } destination)
            {
                var state = new RaySignState { Speakers = Shelf.Speakers(client.Parts) };
                sign.Opacity = 0;
                try
                {
                    hideCall();
                    await DesktopFlight.Play(destination, bounds, source, preview, reverse: true, state: state, savedRing: true);
                }
                finally { sign.Opacity = 1; }
                var center = sign.TranslatePoint(new Point(sign.ActualWidth / 2, sign.ActualHeight / 2), Flight);
                flying = (saved, center, RayUnroll.RowRadius(sign.ActualWidth), state);
            }
        }
        hideCall();
        if (client.Id != saved)
        {
            listening.Stop();
            await client.OpenCallAsync(saved);
        }
        ShowRecord();
        Restore();
        UpdateLayout();
        if (meeting is { IsVisible: true } && RayMotion.Current.Allows(RayRole.Morph))
        {
            // Wide records have a protocol pane in place of its tab.
            var target = DesktopFlight.ScreenBounds(ProtocolTab) ?? DesktopFlight.ScreenBounds(MinutesList);
            if (target is { } pane && !ProtocolTab.IsVisible)
                target = new Rect(pane.X, pane.Y, Math.Min(pane.Width, 100), Math.Min(pane.Height, 40));
            var from = DesktopFlight.ScreenBounds(meeting);
            var image = DesktopFlight.CaptureElement((FrameworkElement)meeting.Content);
            meeting.Hide();
            await DesktopFlight.Play(target, from, preview: image, reverse: true, panelOnly: true);
        }
    }

    private static async Task FadeSavedCall(Window window)
    {
        if (!window.IsVisible || !RayMotion.Current.Allows(RayRole.Morph)) return;
        var opacity = window.Opacity;
        var watch = Stopwatch.StartNew();
        try
        {
            while (RayMotion.Current.Allows(RayRole.Morph))
            {
                var t = Math.Min(1, watch.Elapsed.TotalMilliseconds / 250);
                window.Opacity = opacity * CallFinaleMotion.Fade(t);
                if (t >= 1) break;
                await Task.Delay(16);
            }
            window.Hide();
        }
        finally { window.Opacity = opacity; }
    }

    private void ShowLiveCall(object sender, RoutedEventArgs e) => PrepareCall?.Invoke();

    private void DrawLive()
    {
        var visible = LiveCallUi.ShowsButton(client.Phase, calls);
        if (visible)
        {
            var text = LiveCallUi.RunningText(client.Elapsed);
            LiveCallText.Text = text;
            AutomationProperties.SetName(LiveCallButton, text);
            if (!liveTimer.IsEnabled) liveTimer.Start();
        }
        else
        {
            liveTimer.Stop();
        }
        Show(LiveCallButton, visible);
    }

    private void ShowSavedCall(string saved)
    {
        if (client.Id == saved)
        {
            Open(calls: false);
            return;
        }
        Run(async () =>
        {
            listening.Stop();
            await client.OpenCallAsync(saved);
            if (!IsVisible) Open(calls: false);
            ShowRecord();
        });
    }

    private void ShowSavedNotice(string saved)
    {
        // #94 transition 12/13/56
        savedCall = saved;
        SavedNotice.Margin = new Thickness(0, 0, 0, Player.IsVisible ? 78 : 18);
        SavedNotice.Visibility = Visibility.Visible;
        // LiveSetting alone is silent in WPF: the screen reader needs the event.
        (UIElementAutomationPeer.FromElement(SavedNotice) ?? UIElementAutomationPeer.CreatePeerForElement(SavedNotice))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        savedTimer.Stop();
        savedTimer.Start();
    }

    private void HideSavedNotice()
    {
        savedTimer.Stop();
        savedCall = null;
        SavedNotice.Visibility = Visibility.Collapsed;
    }

    private void OpenSavedCall(object sender, RoutedEventArgs e)
    {
        if (savedCall is not { } saved) return;
        HideSavedNotice();
        ShowSavedCall(saved);
    }

    private void NewCall(object sender, RoutedEventArgs e) => PrepareCall?.Invoke();
    private void PickFile(object sender, RoutedEventArgs e)
    {
        if (FilePicker.PickMany(this) is { Count: > 0 } paths) Import(new(paths, []));
    }
    internal void FocusFileButton() => OpenFileButton.Focus();
    internal void SetUpdateDot(bool newer) => MenuIconView.UpdateDot(SettingsButton, NewDot, newer);

    private void OpenSettings(object sender, RoutedEventArgs e) => SettingsOpening?.Invoke((Button)sender);

    internal void CloseForGood()
    {
        ending = true;
        CloseProtocolWindow();
        Flight.Stop();
        separate?.Dispose();
        listening.CloseVideo();
        if (!client.Detached) SavePlace();
        Close();
    }

    // Drawing

    private static void Show(UIElement element, bool visible) =>
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private void ShowPage(bool list)
    {
        if (list && sheetProject != null) CloseProjectOrder();
        calls = list || client.Phase == Phase.Idle;
        if (calls) CallsPage.Begin();
        Draw();
    }

    /// <summary>A recording has been opened: the keyboard goes to its name, not to a button that stops the work.</summary>
    private void ShowRecord()
    {
        focusHeading = true;
        ShowPage(false);
    }

    /// <summary>
    /// Files from the window of Windows or dragged in. One is opened at once and nothing is asked; several wait in the
    /// list with a line about them; a file opened before opens its earlier recording.
    /// </summary>
    /// <param name="show">The window may come forward. During a call the files only wait in the queue.</param>
    internal void Import(FileChoice choice, bool show = true) => Run(async () =>
    {
        var outcome = await files.ImportAsync(choice);
        if (outcome.Open is { } call)
        {
            if (outcome.Notice != null) Say(outcome.Notice);
            if (!show || client.Busy || separate?.Raise(call) == true) return;
            listening.Stop();
            await client.OpenCallAsync(call);
            if (!IsVisible) Open(calls: false);
            ShowRecord();
        }
        else if (outcome.Strip != null)
        {
            CallsPage.Fresh(files.LastImported, files.LastFolder);
            CallsPage.ShowAdded(outcome.Strip);
            if (show) ShowPage(true);
        }
        else if (outcome.Notice != null) Fail(outcome.Notice);
    });

    internal void ShowAdded(string text)
    {
        CallsPage.Fresh(files.LastImported, files.LastFolder);
        CallsPage.ShowAdded(text);
    }

    /// <summary>A calm word above the page: not a failure.</summary>
    private void Say(string? text)
    {
        HintText.Text = text ?? "";
        Hint.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        Announce.Changed(HintText, HintText.Text, ref hintTold);
        hintTimer.Stop();
        if (text != null) hintTimer.Start();
    }

    private string RecoveredTitle(RecoveredCall recovered) =>
        recovered.Title is { Length: > 0 } title ? title
        : client.Calls?.FirstOrDefault(call => call.Id == recovered.Id) is { } saved ? Shelf.Title(saved) : "Звонок";

    // #103 transitions 57, 58: plain line and buttons, no animation.
    private void OpenRecovered(object sender, RoutedEventArgs e)
    {
        if (client.Recovered.FirstOrDefault() is { } recovered) CallsPage.OpenFromRow(recovered.Id); // Transition 58: as a click on its row.
    }

    private void DismissRecovered(object sender, RoutedEventArgs e) => Run(client.DismissRecoveredAsync);

    private string RecordTitle() => client.Title is { Length: > 0 } title ? title
        : client.File != null ? System.IO.Path.GetFileNameWithoutExtension(client.File.Source?.Name) is { Length: > 0 } name ? name : "Запись из файла"
        : client.Started is { } started ? "Звонок, " + CallsText.Title(started, DateTime.Now).ToLower(CallsText.Russian) : "Звонок";

    private string RecordKind() => client.Marked ? "Звонок" : client.Kind switch
    {
        Kinds.Project => "Проект",
        Kinds.Video => "Видео",
        Kinds.Audio => "Звук",
        _ => client.File != null ? "Запись" : "Звонок",
    };

    /// <summary>The text of this file is not final yet.</summary>
    private bool Partial => !client.Project && client.Past && (client.ReadOnly || client.File is { State: not "done" });

    /// <summary>The file has become ready while its progress was shown: the ring gathers, then flies into the player.</summary>
    private void Finished()
    {
        finishTimer.Stop();
        if (finishing == null) return;
        var ring = Intake.Ring(Flight);
        if (finishing == client.Id && ring is { } from)
            flying = (finishing, from.Center, from.Radius, new RaySignState { Speakers = Shelf.Speakers(client.Parts) });
        finishing = intakeShown = null;
        Intake.Reset();
        Draw();
    }

    private Rect? Track() => Player.IsVisible && Player.Seek.ActualWidth > 0
        ? new Rect(Player.Seek.TranslatePoint(new Point(), Flight), Player.Seek.RenderSize) : null;

    /// <summary>Half the height of a ray along the line: loud places stand taller.</summary>
    private double Loudness(double u) => client.Loudness is { Count: > 0 } peaks
        ? 1.4 + 9.6 * Math.Clamp(peaks[Math.Clamp((int)(u * peaks.Count), 0, peaks.Count - 1)], 0, 1) : 4;

    private void Fly()
    {
        if (flying is not { } f || f.Call != client.Id || calls) return;
        var intake = Intake.IsVisible;
        flying = null;
        unrolledFrom = intake ? null : (f.Call, f.Center, f.Radius);
        Dispatcher.BeginInvoke(() =>
        {
            if (intake) Intake.FlyFrom(f.Center, f.Radius, Flight);
            else if (Player.IsVisible)
                Flight.Start(f.Center, f.Radius, client.Parts != null ? Shelf.Speakers(client.Parts) : f.State.Speakers ?? Shelf.Speakers(null),
                    Track, Loudness);
        }, DispatcherPriority.Loaded);
    }

    // The name of the recording

    private void StartRename(object sender, RoutedEventArgs e) => StartRename();

    private void StartRename()
    {
        if (!TitleButton.IsVisible) return;
        TitleEdit.Text = RecordTitle();
        TitleEdit.Visibility = Visibility.Visible;
        TitleButton.Visibility = Visibility.Collapsed;
        TitleEdit.Focus();
        TitleEdit.SelectAll();
    }

    private void TitleKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) EndRename(save: true);
        else if (e.Key == Key.Escape) EndRename(save: false);
        else return;
        e.Handled = true;
    }

    private void TitleLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (TitleEdit.IsVisible) EndRename(save: false);
    }

    private void EndRename(bool save)
    {
        var (name, id) = (TitleEdit.Text.Trim(), client.Id);
        TitleEdit.Visibility = Visibility.Collapsed;
        Draw();
        TitleButton.Focus();
        if (save && id != null && name != "" && name != RecordTitle()) Run(() => client.Project ? client.RenameProjectAsync(id, name) : client.RenameCallAsync(id, name));
    }

    private void Mark(object sender, RoutedEventArgs e)
    {
        if (client.Id is { } id) Run(() => client.MarkCallAsync(id, !client.Marked));
    }

    private void ShowProgress(object sender, RoutedEventArgs e) => ShowProgressPage();

    internal void ShowProgressPage()
    {
        reading = null;
        focusHeading = true;
        Draw();
    }

    internal void RefreshArchive() =>
        CallsPage.Refresh(calls && IsVisible && WindowState != WindowState.Minimized, starting());

    private void Draw()
    {
        if (client.Project) listening.Follow();
        var sameRecord = shown == client.Id;
        if (!sameRecord)
        {
            CloseProtocolWindow();
            shown = client.Id;
            listening.Follow();
            MinutesList.Reset();
            Feed.Reset(fromStart: client.Past);
            HideSearch();
            protocolPane = false;
            if (client.Id == null) calls = true;
            else if (client.Busy) calls = PrepareCall != null;
            reading = client.Detached ? client.Id : null;
            finishing = null;
            Intake.Reset();
            if (TitleEdit.IsVisible) TitleEdit.Visibility = Visibility.Collapsed;
        }
        var partial = !calls && Partial;
        if (!calls && intakeShown == client.Id && client.Id != null && !partial && finishing == null && reading != client.Id)
        {
            // It has just become ready under the eyes of the user.
            finishing = client.Id;
            Intake.Finish(Shelf.Speakers(client.Parts));
            if (RayMotion.Current.Allows(RayRole.Morph)) finishTimer.Start();
            else Dispatcher.BeginInvoke(Finished);
        }
        var intake = !calls && (partial && reading != client.Id || finishing != null && finishing == client.Id);
        if (!ProtocolWindowPlan.KeepOpen(sameRecord, !calls && !intake, client.Past)) CloseProtocolWindow();
        if (protocolWindow != null) protocolWindow.Title = ProtocolWindowTitle();
        if ((calls || intake) && SearchBar.Visibility == Visibility.Visible) HideSearch();
        intakeShown = intake ? client.Id : null;
        var present = client.Phase != Phase.Idle;
        Show(LibrarySign, !client.Detached);
        Show(DetachedSign, client.Detached && !listening.Choice.Playable);
        if (client.Detached) DetachedSign.State = new() { Speakers = Shelf.Speakers(client.Parts) };
        if (!client.Detached && LiveCallUi.IsLive(client.Phase) && client.Id is { } live) liveCall = live;
        Show(RecordDot, client.Phase is Phase.Loading or Phase.Live && !client.CoreLost);
        DrawLive();
        if (savedCall != null && client.Id == savedCall) HideSavedNotice();
        var named = !calls && client.Past && client.Id != null;
        // A saved call is a record like any other: its own title, not a generic word.
        var heading = calls ? "Записи" : client.Busy || client.Id == null ? "Протокол"
            : client.Title is { Length: > 0 } || client.File != null ? RecordTitle() : "Звонок";
        TitleText.Text = heading;
        Title = $"{heading} — Стенограф";
        Show(NewCallButton, calls && PrepareCall != null && !LiveCallUi.ShowsButton(client.Phase, calls));
        NewCallButton.Content = client.Busy ? "Показать звонок" : "Начать стенограмму";
        Show(OpenFileButton, calls && PrepareCall != null);
        Show(SettingsButton, calls && SettingsOpening != null);
        Show(CallsPage.OpenButton, PrepareCall == null);
        Show(TitleText, !named);
        var title = RecordTitle();
        TitleButtonText.Text = title;
        AutomationProperties.SetName(TitleButton, $"{title}. Переименовать");
        Show(TitleButton, named && !TitleEdit.IsVisible);
        if (!named && TitleEdit.IsVisible) TitleEdit.Visibility = Visibility.Collapsed;
        // A file still being recognised knows its whole length from the start.
        var length = Shelf.Length((int)(Partial && client.File?.DurationS is { } whole ? whole : client.Elapsed.TotalSeconds));
        WhenText.Text = client.Busy ? CallTime.Format(client.Elapsed.TotalSeconds)
            : named ? RecordKind() + (length == "" ? "" : ", " + length)
            : (client.Started is { } started ? CallsText.Title(started, DateTime.Now) + ", " : "") + CallsText.Length((int)client.Elapsed.TotalSeconds);
        Show(WhenText, !calls);
        MarkButton.Content = client.Marked ? "Это не звонок" : "Это звонок";
        MarkButton.ToolTip = client.Marked ? "Убрать из звонков" : "Показывать среди звонков";
        Show(MarkButton, named && client.File != null && client.Kind != Kinds.Call);
        CallsButton.Content = calls ? client.Project ? "Вернуться к проекту" : client.File == null && client.Busy ? "Вернуться к звонку" : "Вернуться к записи" : "Все записи";
        Show(CallsButton, client.Detached || (calls ? present && !(PrepareCall != null && client.Busy) : client.Recordings != null));
        TalkButton.Content = talk ? "Скрыть разговор" : "Показать разговор";
        Show(TalkButton, !calls && !intake && !client.Project);
        Show(CopyButton, !calls && !intake && client.MinuteItems.Count > 0);
        Show(MoreButton, !calls && !intake && RecordDelete.Offered(client.Past, client.Id, client.Project, client.Busy, client.File?.Active == true));
        CopyButton.Style = (Style)FindResource(client.Phase == Phase.Done ? "Primary" : typeof(Button));
        Show(CallPage, !calls && !intake);
        Show(CallsPage, calls);
        Show(Intake, intake);
        if (intake) Intake.Draw();
        Show(ReadOnlyNote, !calls && !intake && partial);
        Announce.Changed(ReadOnlyText, ReadOnlyNote.Visibility == Visibility.Visible ? ReadOnlyText.Text : "", ref readOnlyTold);
        var recovered = calls ? client.Recovered.FirstOrDefault() : null;
        Show(RecoveredNote, recovered != null);
        if (recovered != null)
            RecoveredText.Text = "Звонок восстановлен после сбоя: " + RecoveredTitle(recovered);
        Announce.Changed(RecoveredText, recovered != null ? RecoveredText.Text : "", ref recoveredTold);
        Show(Strip, !client.Detached && !calls && !intake && present && !client.Project);
        // While a call is recorded the player is not there at all: nothing may sound then.
        Show(Player, !calls && !intake && client.Phase == Phase.Done);
        Player.Draw();
        Show(ProjectButton, !client.Detached && !calls && OwnerProject != null);
        ProjectButton.Content = client.Project ? "Весь проект ▾" : "Запись проекта ▾";
        DrawReadingLayout();
        Show(UndoButton, client.CanUndo && !partial);
        Show(FolderButton, client.Phase == Phase.Done && client.Folder != null);
        Show(CopyTalkButton, client.Feed.Count > 0);
        Feed.Draw();
        MinutesList.Draw();
        Strip.Draw();
        FileStrip.Draw(!calls && !intake);
        if (calls) CallsPage.Draw();
        var problem = failure != "" ? failure
            : client.CoreLost && !ending ? "Обработка остановилась. Перезапустите программу."
            : string.Join("\n", client.Past ? client.Notices.Select(notice => notice.Message) : []);
        ProblemText.Text = problem;
        Show(Problems, problem != "");
        RefreshArchive();
        Fly();
        if (focusHeading && !calls && IsVisible)
        {
            focusHeading = false;
            Dispatcher.BeginInvoke(() =>
            {
                if (TitleButton.IsVisible) TitleButton.Focus();
            }, DispatcherPriority.Input);
        }
    }

    private void DrawSize()
    {
        var large = WindowState == WindowState.Maximized;
        // Windows puts the edge of a maximized window outside the screen.
        Frame.Margin = large ? Native.HiddenEdge(this) : default;
        SizeIcon.Data = Geometry.Parse(large ? "M0,3 H7 V10 H0 Z M3,3 V0 H10 V7 H7" : "M0,0 H10 V10 H0 Z");
        SizeButton.ToolTip = large ? "Вернуть размер" : "Развернуть";
        AutomationProperties.SetName(SizeButton, (string)SizeButton.ToolTip);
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

    // Actions

    private void ShowWords(MinuteItem item)
    {
        protocolPane = false;
        if (!talk) SetTalk(true);
        DrawReadingLayout();
        Feed.ShowWords(item);
        if (listening.Choice.Playable && client.FindRow(item.Utterance, item.Offset) is { } row) listening.Go(row.Part.Start);
    }

    private void SwitchPage(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (BackToLibrary != null) { BackToLibrary(); return; }
        await ToList();
    });

    private async Task ToList()
    {
        var back = client.Id;
        if (calls && back != null && separate?.Raise(back) == true) return;
        if (!calls && unrolledFrom is { } from && from.Call == back && Player.IsVisible && Track() != null
            && RayMotion.Current.Allows(RayRole.Morph) && !Flight.Flying)
        {
            // Transition 19: back the same way it came, into its row.
            Flight.Start(from.Center, from.Radius, Shelf.Speakers(client.Parts), Track, Loudness, reverse: true);
            await Flight.Completion;
            Player.Opacity = 1;
        }
        unrolledFrom = null;
        ShowPage(!calls);
        if (calls) RecordsShown?.Invoke();
        if (calls && back != null) _ = Dispatcher.BeginInvoke(() => CallsPage.FocusRow(back), DispatcherPriority.Input);
        else if (!calls) focusHeading = true;
    }

    private void MoreMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreButton };
        ThemeMenu(menu);
        var remove = new MenuItem { Header = "Удалить запись" };
        remove.Click += (_, _) => Run(DeleteRecord);
        menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    /// <summary>Transitions 74 and 25: the record goes back into its row, then the row plays the usual deletion with «Отменить».</summary>
    private async Task DeleteRecord()
    {
        if (DeleteDetached != null) { await DeleteDetached(); return; }
        if (calls || client.Id is not { } id) return;
        listening.Stop();
        await ToList();
        if (calls) await CallsPage.DeleteById(id);
    }

    /// <summary>The library deletes the row of a record that was open in its own window.</summary>
    internal Task DeleteRow(string id)
    {
        ShowPage(true);
        return CallsPage.DeleteById(id);
    }

    private void SwitchTalk(object sender, RoutedEventArgs e) => SetTalk(!talk);

    private void SetTalk(bool value)
    {
        talk = value;
        Feed.CloseMenu();
        Draw();
        if (!client.Detached) SavePlace();
    }

    private void Undo(object sender, RoutedEventArgs e) => Run(client.UndoAsync);

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (ProjectSheet.Visibility == Visibility.Visible) return;
        if (SearchShortcut(e)) { e.Handled = true; return; }
        if (SearchBox.IsKeyboardFocusWithin) return;
        if (client.Detached && e.Key == Key.Escape && !TitleEdit.IsKeyboardFocusWithin && !MinutesList.Editing && !Feed.MenuOpen) { Close(); e.Handled = true; return; }
        if (e.Key == Key.F2 && !calls && TitleButton.IsVisible && Keyboard.Modifiers == ModifierKeys.None && !TitleEdit.IsKeyboardFocusWithin)
        {
            StartRename();
            e.Handled = true;
            return;
        }
        if (Strip.MenuOpen || MinutesList.Editing || Feed.MenuOpen || CopyChoices.IsOpen || calls || client.Phase == Phase.Idle) return;
        if (Listen(e)) e.Handled = true;
        else Feed.Shortcut(e);
    }

    /// <summary>Space plays and pauses, arrows move by 5 seconds. Typing and the buttons of the header keep their keys.</summary>
    private bool Listen(KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || !Player.IsVisible || !listening.Choice.Playable) return false;
        if (Keyboard.FocusedElement is TextBoxBase or ComboBox or ComboBoxItem) return false;
        var focused = Keyboard.FocusedElement as DependencyObject;
        var ours = focused == null || focused == this || Within(focused, Feed) || Within(focused, MinutesList) || Within(focused, Player);
        switch (e.Key)
        {
            case Key.Space when ours:
                listening.Toggle();
                return true;
            case Key.Left or Key.Right when ours:
                listening.Nudge(e.Key == Key.Left ? -1 : 1);
                return true;
            default:
                return false;
        }
    }

    private static bool Within(DependencyObject element, DependencyObject parent)
    {
        for (var at = element; at != null; at = at is Visual ? VisualTreeHelper.GetParent(at) : LogicalTreeHelper.GetParent(at))
            if (at == parent) return true;
        return false;
    }

    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(client.Folder))
            Process.Start(new ProcessStartInfo(client.Folder) { UseShellExecute = true })?.Dispose();
        else Fail("Папка записи не найдена.");
    }

    private void CopyMinutes(object sender, RoutedEventArgs e) => Copy(MinutesText.Copy(client.MinuteItems), (Button)sender, "Скопировать протокол");

    private void OpenCopyMenu(object sender, RoutedEventArgs e)
    {
        CopyChoices.IsOpen = true;
        Dispatcher.BeginInvoke(() => CopyForAiButton.Focus(), DispatcherPriority.Input);
    }

    private void CopyMenuKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CopyChoices.IsOpen = false;
        CopyTalkButton.Focus();
    }

    private void CopyTalk(object sender, RoutedEventArgs e) => CopyFromMenu(MinutesText.Copy(client.Feed));

    private void CopyForAi(object sender, RoutedEventArgs e) => CopyFromMenu(
        MinutesText.ForAi(client.File == null ? client.Started : null, client.Elapsed.TotalSeconds, client.Speakers, client.MinuteItems, client.Feed));

    private void CopyFromMenu(string text)
    {
        CopyChoices.IsOpen = false;
        Copy(text, CopyTalkButton, "Скопировать");
    }

    internal static async void Copy(string text, Button button, string name)
    {
        try
        {
            Clipboard.SetText(text);
            button.Content = "Скопировано";
        }
        catch (ExternalException) { button.Content = "Не удалось"; }
        await Task.Delay(1500);
        button.Content = name;
    }

    // Window

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void SwitchSize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private void SavePlace()
    {
        var place = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (place.IsEmpty || !double.IsFinite(place.Left) || !double.IsFinite(place.Top)) return; // It was never shown.
        app.SaveOptions(app.Options with
        {
            MinutesWindow = new(place.Left, place.Top, place.Width, place.Height, WindowState == WindowState.Maximized, talk),
        });
    }

    /// <summary>Closing only hides the window: the recording and the minutes go on.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (ending) return;
        e.Cancel = true;
        if (CloseDetached != null) { _ = CloseDetached(); return; }
        if (leaving) return;
        listening.Stop();
        MinutesList.CloseEditor();
        Feed.CloseMenu();
        Strip.CloseMenu();
        CopyChoices.IsOpen = false;
        SavePlace();
        // The program stays near the clock; it exits only from the tray menu.
        Leave(Hide);
    }

    // #93 transition 38: the window flies to the tray before hiding.
    private void Leave(Action done)
    {
        if (leaving) return;
        CloseProtocolWindow();
        separate?.CloseProtocols();
        leaving = true;
        Dispatcher.BeginInvoke(() => app.Guard(() => _ = LeaveToTray(done)));
    }

    private async Task LeaveToTray(Action done)
    {
        try { await DesktopFlight.Depart(this, LibrarySign, TrayTarget?.Invoke()); }
        finally
        {
            try { done(); }
            finally { if (!ending) leaving = false; }
        }
    }
}
