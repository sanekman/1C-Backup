using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SPBackup.Core;

namespace SPBackup.Desktop;

internal static partial class DesktopSmoke
{
    // Run after a real partial delivery in the isolated --smoke-ui profile.
    private static async Task VerifyConsoleAsync(MainWindow window, Action<string> click, Action<string> screenshot)
    {
        T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        if (Environment.GetEnvironmentVariable("SPBACKUP_EXPECTED_DPI") is { } expectedDpi)
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            if (!int.TryParse(expectedDpi, out var expected) ||
                Math.Abs(dpi.PixelsPerInchX - expected) > 0.5 ||
                Math.Abs(dpi.PixelsPerInchY - expected) > 0.5)
                throw new InvalidOperationException($"Фактический DPI окна {dpi.PixelsPerInchX}×{dpi.PixelsPerInchY}, ожидался {expectedDpi}.");
        }
        var theme = Find<ComboBox>("ThemePicker");
        var original = (window.Width, window.Height, theme.SelectedValue);
        var jobs = Find<DataGrid>("Jobs");
        var job = (BackupJob)jobs.SelectedItem;
        var storage = Find<ScrollViewer>("StorageOverview");
        var deliveries = Find<ItemsControl>("StorageDeliveries");
        var title = Find<TextBlock>("StorageResult");
        var capacity = Find<TextBlock>("CapacityText");
        var details = Find<TextBox>("DeliveryDetails");
        async Task Layout() => await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);

        static bool HasColor(TextBlock label, string key) => label.Foreground is SolidColorBrush brush
            && brush.Color == ((SolidColorBrush)label.FindResource(key)).Color;

        try
        {
            foreach (var (width, height) in new[] { (900, 580), (1100, 740) })
            {
                window.Width = width;
                window.Height = height;
                await Layout();
                // Windows limits the maximum tracking width on small hosted runner desktops.
                if (window.ActualWidth < (width == 900 ? 899 : 1024) || window.ActualHeight < height - 1)
                    throw new InvalidOperationException($"Стенд не позволяет проверить размер {width}×{height}.");
                click("StorageTab");
                foreach (var mode in new[] { "Light", "Dark" })
                {
                    var prefix = $"console-1g-{window.ActualWidth:0}x{window.ActualHeight:0}-{mode.ToLowerInvariant()}";
                    theme.SelectedValue = mode;
                    await Layout();
                    await WaitUntil(() => capacity.IsVisible && capacity.Text.Contains("№3") &&
                        capacity.Text.Contains("Оценка для этого задания"), prefix + ": нет итоговой оценки места.");
                    await Layout();
                    screenshot(prefix + "-delivery");
                    if (DesktopTheme.Preference.ToString() != mode || jobs.SelectedItem is not BackupJob selected
                        || selected.Id != job.Id || !storage.IsVisible || !title.Text.Contains("2 из 3")
                        || !HasColor(title, "WarningBrush") || deliveries.Items.Count != 3)
                        throw new InvalidOperationException(prefix + ": потерян выбор задания или общий итог доставки.");
                    var errors = 0;
                    for (var index = 0; index < deliveries.Items.Count; index++)
                    {
                        var delivery = (StorageDelivery)deliveries.Items[index];
                        var row = (ContentPresenter)deliveries.ItemContainerGenerator.ContainerFromIndex(index);
                        var destination = (TextBlock)deliveries.ItemTemplate.FindName("DeliveryDestination", row);
                        if (delivery.Destination.Contains("second-copies") && !destination.Text.StartsWith("second-copies · ", StringComparison.Ordinal))
                            throw new InvalidOperationException(prefix + ": в начале строки не показана конечная папка.");
                        var label = (TextBlock)deliveries.ItemTemplate.FindName("DeliveryState", row);
                        var location = row.TranslatePoint(new Point(), storage);
                        if (delivery.Tone == StatusTone.Error) errors++;
                        if (!label.IsVisible || label.ActualHeight < 10 || location.Y < -1
                            || location.Y + row.ActualHeight > storage.ViewportHeight + 1
                            || !HasColor(label, delivery.Tone switch
                            {
                                StatusTone.Error => "ErrorBrush", StatusTone.Warning => "WarningBrush", _ => "SuccessBrush"
                            }))
                            throw new InvalidOperationException($"{prefix}: проверьте строку хранилища {index + 1} и цвет результата.");
                    }
                    if (errors != 1) throw new InvalidOperationException(prefix + ": сбой одного хранилища показан неверно.");
                    capacity.BringIntoView();
                    await Layout();
                    screenshot(prefix + "-capacity");
                    storage.ScrollToTop();
                    await Layout();
                    click("DeliveryDetailsButton");
                    await Layout();
                    if (!details.IsVisible || !details.IsReadOnly || details.TextWrapping != TextWrapping.Wrap ||
                        deliveries.IsVisible || deliveries.Items.Cast<StorageDelivery>().Any(item =>
                            !details.Text.Contains(item.Destination) || !details.Text.Contains(item.Detail)))
                        throw new InvalidOperationException(prefix + ": недоступны полные сведения о доставке.");
                    screenshot(prefix + "-delivery-details");
                    if (!details.IsKeyboardFocusWithin || details.CaretIndex != 0)
                        throw new InvalidOperationException(prefix + ": нет фокуса в начале полных сведений.");
                    if (width == 900)
                        details.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Escape)
                            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    else
                        click("DeliveryDetailsButton");
                    await Layout();
                    if (!deliveries.IsVisible || details.IsVisible || !Find<Button>("DeliveryDetailsButton").IsKeyboardFocused)
                        throw new InvalidOperationException(prefix + ": не удалось вернуться к списку хранилищ.");
                    click("LogTab");
                    await Layout();
                    screenshot(prefix + "-jobs");
                    if (Find<DataGrid>("RecentEvents").Items.Count == 0 || jobs.ActualHeight < 60)
                        throw new InvalidOperationException(prefix + ": журнал пуст или скрыта строка задания.");
                    click("HistoryNavigation");
                    await Layout();
                    screenshot(prefix + "-history");
                    click("CopiesNavigation");
                    await WaitUntil(() => window.SmokeReady, "Каталог не загрузился при смене темы.");
                    await Layout();
                    screenshot(prefix + "-copies");
                    if (Find<Border>("CopyRail").IsVisible != (width == 1100)
                        || !Find<ComboBox>("CopyJobFilter").IsVisible || Find<DataGrid>("Copies").Items.Count != 4)
                        throw new InvalidOperationException(prefix + ": список копий или выбор задания недоступны.");
                    click("AgentNavigation");
                    click("GeneralSettingsButton");
                    await Layout();
                    screenshot(prefix + "-settings");
                    click("JobsNavigation");
                    click("StorageTab");
                    await Layout();
                }
            }
        }
        finally
        {
            (window.Width, window.Height, theme.SelectedValue) = original;
            if (Find<Button>("PropertiesTab").IsVisible) click("PropertiesTab");
            await Layout();
        }
    }
}
