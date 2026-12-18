using System.Windows;
using System.Windows.Controls;

namespace SPBackup.Desktop;

internal static partial class DesktopSmoke
{
    private static async Task CheckJobActionLayoutAsync(MainWindow window, Action<string, FrameworkElement> screenshot)
    {
        var originalWidth = window.Width;
        var originalHeight = window.Height;
        ((Button)window.FindName("PropertiesTab")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var panel = (WrapPanel)window.FindName("JobActions");
        var summary = (TextBlock)window.FindName("SelectedJobSummary");
        var previousTheme = DesktopTheme.Preference;
        try
        {
            window.Width = 900;
            window.Height = 580;
            foreach (var theme in new[] { DesktopThemePreference.Light, DesktopThemePreference.Dark })
            {
                DesktopTheme.Select(theme);
                foreach (var name in new[] { "CheckMenu", "MoreJobMenu" })
                {
                    var menu = (MenuItem)window.FindName(name);
                    menu.IsSubmenuOpen = true;
                    try
                    {
                        await window.Dispatcher.InvokeAsync(window.UpdateLayout,
                            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        var surface = (Border)menu.Template.FindName("DropdownSurface", menu);
                        if (!surface.IsVisible || !Equals(surface.Background, window.FindResource("SurfaceBrush")))
                            throw new InvalidOperationException("Фон меню не соответствует теме: " + name);
                        foreach (var item in menu.Items.OfType<MenuItem>())
                        {
                            var expected = !item.IsEnabled ? "MutedBrush" : item.IsHighlighted ? "SelectionTextBrush" : "TextBrush";
                            if (!item.IsVisible || !Equals(item.Foreground, window.FindResource(expected)))
                                throw new InvalidOperationException("Команда меню не читается: " + item.Name);
                        }
                        screenshot($"job-actions-{name}-{theme}", surface);
                    }
                    finally { menu.IsSubmenuOpen = false; }
                }
            }
            DesktopTheme.Select(previousTheme);
            foreach (var width in new[] { 900d, 1100d, 1400d })
            {
                window.Width = width;
                window.Height = 580;
                await window.Dispatcher.InvokeAsync(window.UpdateLayout,
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var checks = (MenuItem)window.FindName("CheckMenu");
                if (!checks.IsVisible || checks.Items.Count != 3)
                    throw new InvalidOperationException("Меню проверки недоступно или неполно.");
                checks.IsSubmenuOpen = true;
                try
                {
                    await window.Dispatcher.InvokeAsync(window.UpdateLayout,
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    foreach (var name in new[] { "CheckSourceButton", "CheckStorageButton", "CheckLatestCopiesButton" })
                    {
                        var command = (MenuItem)window.FindName(name);
                        if (!checks.Items.Contains(command) || !command.IsVisible || command.ActualHeight < 12)
                            throw new InvalidOperationException("Команда скрыта в меню проверки: " + name);
                    }
                }
                finally { checks.IsSubmenuOpen = false; }
                var buttons = panel.Children.OfType<Button>().Where(button => button.IsVisible).ToArray();
                if (buttons.Length == 0 || !summary.IsVisible)
                    throw new InvalidOperationException("Панель заданий или свойства не отображаются.");
                var bounds = buttons.Select(button => button.TransformToAncestor(panel)
                    .TransformBounds(new Rect(0, 0, button.ActualWidth, button.ActualHeight))).ToArray();
                for (var i = 0; i < bounds.Length; i++)
                {
                    var current = bounds[i];
                    if (current.Width <= 0 || current.Height <= 0 || current.Left < -1
                        || current.Right > panel.ActualWidth + 1 || current.Bottom > panel.ActualHeight + 1)
                        throw new InvalidOperationException("Кнопка выходит за границы панели: " + buttons[i].Name);
                    for (var j = i + 1; j < bounds.Length; j++)
                    {
                        var other = bounds[j];
                        var horizontalGap = Math.Max(current.Left, other.Left) - Math.Min(current.Right, other.Right);
                        var verticalGap = Math.Max(current.Top, other.Top) - Math.Min(current.Bottom, other.Bottom);
                        if (horizontalGap < 5 && verticalGap < 5)
                            throw new InvalidOperationException("Кнопки перекрываются или не имеют отступа: "
                                + buttons[i].Name + ", " + buttons[j].Name);
                    }
                }
                var panelBottom = panel.TranslatePoint(new Point(0, panel.ActualHeight), window).Y;
                if (summary.TranslatePoint(new Point(), window).Y < panelBottom)
                    throw new InvalidOperationException("Подсказка перекрывает панель действий.");
            }
        }
        finally
        {
            DesktopTheme.Select(previousTheme);
            window.Width = originalWidth;
            window.Height = originalHeight;
            window.UpdateLayout();
        }
    }
}
