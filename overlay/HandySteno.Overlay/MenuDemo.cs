using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HandySteno.Overlay;

public partial class OverlayWindow
{
    private System.Drawing.Rectangle? demoTrayPlace;

    internal async void MenuShots(string folder)
    {
        Directory.CreateDirectory(folder);
        try
        {
            for (var i = 0; i < 100 && !client.Connected; i++) await Task.Delay(50);
            if (!client.Connected) throw new InvalidOperationException("Демо не подключилось.");
            var trayFound = DesktopFlight.TrayBounds(tray?.Bounds()) != null;
            if (!trayFound && DesktopFlight.ScreenBounds(Minutes()) is { } library)
                demoTrayPlace = new System.Drawing.Rectangle((int)library.Right - 24, (int)library.Bottom, 24, 24);
            Minutes().Hide();
            ShowTrayMenu();
            await WaitFor(() => trayMenu?.Ready == true, "Меню не открылось.");
            var menu = trayMenu!;
            var animated = RayMotion.Current.Allows(RayRole.Morph);
            var theme = app.Dark ? "dark" : "light";
            DemoSnapshot.Save(menu, Path.Combine(folder, $"tray-menu-{theme}.png"));
            menu.Close2();
            // It slides back toward the taskbar for a moment, then hides.
            if (animated && !menu.IsVisible) throw new InvalidOperationException("Меню закрылось без анимации.");
            await WaitFor(() => !menu.IsVisible, "Меню не закрылось.");
            await WaitFor(() => !DesktopFlight.Flying, "Полёт меню не закончился.");
            await Task.Delay(350);
            ShowTrayMenu();
            await WaitFor(() => menu.Ready, "Меню не открылось снова.");
            if (IsVisible || DesktopFlight.Flying) throw new InvalidOperationException("Подготовка показала окно звонка раньше полёта.");
            menu.RecordButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (animated && !DesktopFlight.Flying) throw new InvalidOperationException("Значок записи не полетел.");
            await WaitFor(() => IsVisible && Opacity == 1 && !DesktopFlight.Flying, "Окно подготовки не открылось.");
            DemoSnapshot.Save(this, Path.Combine(folder, $"call-prepare-{theme}.png"));
            HideCall();
            await Task.Delay(350);
            ShowTrayMenu();
            await WaitFor(() => menu.Ready, "Меню списка не открылось.");
            menu.RecordsButton.Focus();
            if (Minutes().IsVisible || DesktopFlight.Flying) throw new InvalidOperationException("Подготовка показала список раньше полёта.");
            menu.RecordsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (animated && !DesktopFlight.Flying) throw new InvalidOperationException("Значок списка не полетел.");
            await WaitFor(() => Minutes().IsVisible && Minutes().Opacity == 1 && !DesktopFlight.Flying, "Список не открылся.");
            DemoSnapshot.Save(Minutes(), Path.Combine(folder, $"list-menu-{theme}.png"));
            var gear = Minutes().SettingsIcon;
            if (Minutes().NewDot.Visibility != Visibility.Visible)
                throw new InvalidOperationException("На шестерёнке списка нет точки обновления.");
            var hoverUser = RayMotion.Current.User;
            var hoverWindows = RayMotion.Current.Windows;
            RayMotion.Current.User = RayMotion.Current.Windows = true;
            try
            {
                gear.Hover!.SetHovered(true);
                await WaitFor(() => gear.Morph == 1, "Шестерёнка списка не превратилась в ромашку.");
                DemoSnapshot.Save(Minutes(), Path.Combine(folder, $"records-gear-hover-{theme}.png"));
                await WaitFor(() => gear.Live.Strength == 1 && gear.Live.Phase > .25, "Ромашка списка не ожила.");
                DemoSnapshot.Save(Minutes(), Path.Combine(folder, $"records-gear-live-{theme}.png"));
            }
            finally
            {
                gear.Hover!.Reset();
                RayMotion.Current.User = hoverUser;
                RayMotion.Current.Windows = hoverWindows;
            }
            Minutes().Hide();
            await Task.Delay(350);
            var animations = RayMotion.Current.Windows;
            RayMotion.Current.Windows = false;
            try
            {
                ShowTrayMenu();
                menu.RecordsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!Minutes().IsVisible || Minutes().Opacity != 1) throw new InvalidOperationException("Список не открылся сразу.");
            }
            finally { RayMotion.Current.Windows = animations; }
            await Task.Delay(400);
            ShowTrayMenu();
            await WaitFor(() => menu.Ready, "Меню настроек не открылось.");
            menu.SettingsButton.Focus();
            if (settings.IsVisible || DesktopFlight.Flying) throw new InvalidOperationException("Подготовка показала настройки раньше полёта.");
            menu.SettingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (animated && !DesktopFlight.Flying) throw new InvalidOperationException("Значок настроек не полетел.");
            await WaitFor(() => settings.IsVisible && settings.Opacity == 1 && !DesktopFlight.Flying, "Настройки не открылись.");
            settings.Navigation.SelectedIndex = (int)SettingsSection.Update;
            settings.UpdateLayout();
            DemoSnapshot.Save(settings, Path.Combine(folder, $"update-ready-{theme}.png"));
            var userAnimation = RayMotion.Current.User;
            RayMotion.Current.User = true;
            RayMotion.Current.Windows = true;
            try
            {
                settings.ResetHeaderSign();
                settings.ToggleHeaderSign();
                await WaitFor(() => settings.HeaderSignMorph == 0, "Ромашка не превратилась в шестерёнку.");
                DemoSnapshot.Save(settings, Path.Combine(folder, $"settings-gear-{theme}.png"));
                settings.ToggleHeaderSign();
                await WaitFor(() => settings.HeaderSignMorph == 1, "Шестерёнка не превратилась в ромашку.");
            }
            finally
            {
                RayMotion.Current.User = userAnimation;
                RayMotion.Current.Windows = animations;
            }
            // Every flight closes its layer: a hidden layer left open would keep the program alive.
            if (DesktopFlight.Layers > 0) throw new InvalidOperationException($"Слоёв полёта не закрыто: {DesktopFlight.Layers}.");
            settings.UpdateScreen.DownloadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (settings.IsVisible || animated && !DesktopFlight.Flying)
                throw new InvalidOperationException("Настройки не улетели при перезапуске.");
            File.WriteAllText(Path.Combine(folder, "menu.txt"),
                $"Меню, подготовка, список, настройки и перезапуск: да. Прямоугольник трея: {(trayFound ? "Windows" : "демо")}. Анимация Windows: {animated}.");
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(folder, "menu.txt"), error.Message);
            Environment.ExitCode = 1;
            ExitProgram();
        }
    }

    private static async Task WaitFor(Func<bool> ready, string message)
    {
        for (var i = 0; i < 100; i++)
        {
            if (ready()) return;
            await Task.Delay(50);
        }
        throw new InvalidOperationException(message);
    }
}

internal static class DemoSnapshot
{
    internal static void Save(Window window, string path)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var scale = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap((int)(content.ActualWidth * scale.DpiScaleX),
            (int)(content.ActualHeight * scale.DpiScaleY), scale.PixelsPerInchX, scale.PixelsPerInchY, PixelFormats.Pbgra32);
        var back = new DrawingVisual();
        using (var context = back.RenderOpen())
            context.DrawRectangle(window.Background, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        bitmap.Render(back);
        bitmap.Render(content);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        png.Save(file);
    }
}
