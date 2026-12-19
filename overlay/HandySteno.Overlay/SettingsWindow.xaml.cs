using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AppSupport;
using HandySteno.Client;

namespace HandySteno.Overlay;

internal enum SettingsSection { Recording, Speakers, Minutes, Appearance, Update, Feedback }

public partial class SettingsWindow : Window
{
    private readonly App app = (App)Application.Current;
    private readonly CallSupport support;
    private readonly List<(Palette Palette, Ellipse First, Ellipse Second)> swatches = [];
    private readonly Size minimum;
    private Button? openedFrom;
    private bool ending, captureUnsaved, leaving;
    private readonly RayHover headerMorph;

    // Flight callers always take the resting sign, including departure on restart.
    internal FrameworkElement HeaderSign
    {
        get { ResetHeaderSign(); return HeaderSignView; }
    }

    internal double HeaderSignMorph => HeaderSignView.Morph;

    internal Func<Rect?>? TrayTarget { get; set; }

    internal SettingsWindow(CallClient client, Preparation? preparation, CallSupport support)
    {
        this.support = support;
        InitializeComponent();
        headerMorph = new RayHover(HeaderSignView);
        IsVisibleChanged += (_, _) => { if (!IsVisible) ResetHeaderSign(); };
        minimum = new Size(MinWidth, MinHeight);
        SettingsScreen.Use(client, preparation);
        SettingsScreen.MicCheckStarted += () =>
        {
            MicCheckStarted?.Invoke();
            Dismiss(); // The check goes on in the window of the call.
        };
        MinutesScreen.Use(client);
        UpdateScreen.Use(support);
        FeedbackScreen.Use(support);
        FeedbackScreen.Sent += FlashSign;
        var version = support.App.Version;
        VersionText.Text = version.Released ? $"Версия {UpdatePage.Title(version)}" : $"Версия {version.Product}, собрана вручную";
        UpdateScreen.Changed += DrawUpdate;
        DrawUpdate();

        foreach (var palette in Palettes.Choices)
        {
            var first = new Ellipse { Width = 14, Height = 14, Margin = new Thickness(0, 0, 3, 0) };
            var second = new Ellipse { Width = 14, Height = 14, Margin = new Thickness(0, 0, 10, 0) };
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(first);
            content.Children.Add(second);
            content.Children.Add(new TextBlock { Text = palette.Name });
            var button = new RadioButton
            {
                Style = (Style)FindResource("PaletteChoice"),
                GroupName = "Palettes",
                Content = content,
                IsChecked = palette == app.Palette,
            };
            AutomationProperties.SetName(button, palette.Name);
            button.Checked += (_, _) => app.ChoosePalette(palette);
            PaletteChoices.Children.Add(button);
            swatches.Add((palette, first, second));
        }
        DrawSwatches();
        app.ThemeChanged += DrawSwatches;
        CaptureBox.IsChecked = app.Options.HideFromCapture;
        app.Privacy.Changed += DrawCapture;
        DrawCapture();
        RayMotion.Current.Changed += DrawAnimation;
        DrawAnimation();
    }

    internal event Action? UpdateChanged, MicCheckStarted;

    internal Task CheckUpdatesAsync() => UpdateScreen.CheckAsync();
    internal void UpdateWorkChanged() => UpdateScreen.WorkChanged();
    internal void ConnectUpdate(UpdateInstall installer, Func<bool> busy, Func<bool> freeze, Action unfreeze, Func<Task> close) =>
        UpdateScreen.Connect(installer, busy, freeze, unfreeze, close);

    internal void Preview(Window owner)
    {
        Show();
        Native.PlaceSettings(this, owner, minimum);
    }

    internal void Open(Window owner, Button from, SettingsSection section, bool problem, string? message = null)
    {
        if (Owner != owner) Owner = owner;
        openedFrom = from;
        CaptureBox.IsChecked = app.Options.HideFromCapture;
        if (problem) FeedbackScreen.Problem(message);
        if (Navigation.SelectedIndex == (int)section && section == SettingsSection.Update) UpdateScreen.Begin();
        Navigation.SelectedIndex = (int)section;
        if (!IsVisible)
        {
            Show();
            Native.PlaceSettings(this, owner, minimum);
        }
        Activate();
        if (section == SettingsSection.Feedback && FeedbackScreen.FocusCurrent()) return;
        (Navigation.SelectedItem as ListBoxItem)?.Focus();
    }

    internal void CloseWithOwner()
    {
        ending = true;
        ResetHeaderSign();
        UpdateScreen.Stop();
        app.ThemeChanged -= DrawSwatches;
        app.Privacy.Changed -= DrawCapture;
        RayMotion.Current.Changed -= DrawAnimation;
        Close();
    }

    private void SelectSection(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != Navigation || Navigation.SelectedIndex < 0) return;
        var section = (SettingsSection)Navigation.SelectedIndex;
        SettingsScreen.ShowSpeakers(section == SettingsSection.Speakers);
        SettingsScreen.Visibility = section is SettingsSection.Recording or SettingsSection.Speakers ? Visibility.Visible : Visibility.Collapsed;
        MinutesScreen.Visibility = section == SettingsSection.Minutes ? Visibility.Visible : Visibility.Collapsed;
        AppearanceScreen.Visibility = section == SettingsSection.Appearance ? Visibility.Visible : Visibility.Collapsed;
        UpdateScreen.Visibility = section == SettingsSection.Update ? Visibility.Visible : Visibility.Collapsed;
        FeedbackScreen.Visibility = section == SettingsSection.Feedback ? Visibility.Visible : Visibility.Collapsed;
        if (section == SettingsSection.Update) UpdateScreen.Begin();
    }

    private void DrawUpdate()
    {
        var newer = support.Updates.State == UpdateState.Available;
        NewDot.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(UpdateItem, newer ? "Обновление, есть новая версия" : "Обновление");
        UpdateChanged?.Invoke();
    }

    private void SwitchCapture(object sender, RoutedEventArgs e)
    {
        app.HideFromCapture(CaptureBox.IsChecked == true);
        captureUnsaved = app.OptionsUnsaved;
        DrawCapture();
    }

    private void SwitchAnimation(object sender, RoutedEventArgs e) => app.ChooseAnimation(AnimationBox.IsChecked == true);

    private void DrawAnimation()
    {
        if (!RayMotion.Current.Allows(RayRole.Morph)) ResetHeaderSign();
        AnimationBox.IsChecked = RayMotion.Current.User;
        const string still = "Без анимации знаки из лучей сразу показывают итог: ход работы, говорящие и значки остаются.";
        // The setting itself needs no explanation, the other reasons do.
        AnimationText.Text = RayMotion.Current is { User: true, Reason: { } reason } ? $"{reason} {still}" : still;
    }

    private void DrawCapture()
    {
        CaptureProblem.Text = app.Privacy.Refused
            ? "Windows не дала спрятать окна: на демонстрации их увидят. Нужна Windows 10 версии 2004 или новее."
            : captureUnsaved ? "Сейчас выбор действует, но сохранить его не удалось. После перезапуска программы проверьте его ещё раз." : "";
        CaptureProblem.Visibility = CaptureProblem.Text != "" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DrawSwatches()
    {
        foreach (var (palette, first, second) in swatches)
        {
            var colors = palette.In(app.Dark);
            first.Fill = App.Brush(colors.Accent);
            second.Fill = App.Brush(colors.Others);
        }
    }

    private void HeaderSignEntered(object sender, MouseEventArgs e)
    {
        if (IsVisible && !leaving && !DesktopFlight.Flying && HeaderSignView.RenderTransform is not TranslateTransform)
            ToggleHeaderSign();
    }

    private void HeaderSignLeft(object sender, MouseEventArgs e) => headerMorph.Leave();

    internal void ToggleHeaderSign() => headerMorph.Toggle();

    internal void ResetHeaderSign() => headerMorph.Reset();

    // #123 transition 35: the sign flies up for a moment and comes back.
    private void FlashSign()
    {
        ResetHeaderSign();
        if (!RayMotion.Current.Allows(RayRole.Morph) || !IsVisible) return;
        var move = new TranslateTransform();
        HeaderSignView.RenderTransform = move;
        var up = new DoubleAnimationUsingKeyFrames();
        up.KeyFrames.Add(new EasingDoubleKeyFrame(-16, TimeSpan.FromMilliseconds(220), new CubicEase { EasingMode = EasingMode.EaseOut }));
        up.KeyFrames.Add(new EasingDoubleKeyFrame(0, TimeSpan.FromMilliseconds(500), new CubicEase { EasingMode = EasingMode.EaseIn }));
        up.Completed += (_, _) => HeaderSignView.RenderTransform = null;
        move.BeginAnimation(TranslateTransform.YProperty, up);
    }

    private void DragWindow(object sender, MouseButtonEventArgs e) => DragMove();

    private void CloseWindow(object sender, RoutedEventArgs e) => Dismiss();

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Dismiss();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (ending) return;
        e.Cancel = true;
        Dispatcher.BeginInvoke(Dismiss, DispatcherPriority.Input);
    }

    // #123 transition 68: the window shrinks back into the gear it came from, or the tray.
    private async void Dismiss()
    {
        if (ending || leaving) return;
        leaving = true;
        try
        {
            if (IsVisible)
            {
                var button = openedFrom is { } b ? DesktopFlight.ScreenBounds(b) : null;
                await DesktopFlight.Depart(this, HeaderSign, FlightTargetRect.Choose(button, TrayTarget?.Invoke()));
            }
        }
        catch (Exception error) when (error is InvalidOperationException) { }
        finally { leaving = false; }
        Hide();
        if (Owner is not { WindowState: WindowState.Normal } owner) return;
        owner.Activate();
        if (openedFrom is { IsVisible: true, IsEnabled: true }) openedFrom.Focus();
        else owner.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }
}
