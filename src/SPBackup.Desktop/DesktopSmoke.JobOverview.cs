using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SPBackup.Core;

namespace SPBackup.Desktop;

internal static partial class DesktopSmoke
{
    private static void VerifyResultColors(MainWindow window, Action<string> screenshot)
    {
        var now = DateTimeOffset.UtcNow;
        var baseline = new BackupRun(Guid.NewGuid(), Guid.NewGuid(), "Тест статусов", now, now,
            BackupRunStatus.Succeeded, "fixture");
        var variants = new (BackupRun Run, string Brush)[]
        {
            (baseline, "SuccessBrush"),
            (baseline with { RunId = Guid.NewGuid(), Warnings = ["Тестовое предупреждение"] }, "WarningBrush"),
            (baseline with { RunId = Guid.NewGuid(), Status = BackupRunStatus.Failed }, "ErrorBrush"),
            (baseline with { RunId = Guid.NewGuid(), Warnings = [OneCFileArchiveExecutor.OpenDatabaseWarning] }, "SuccessBrush")
        };
        var previousTheme = DesktopTheme.Preference;
        void Click(string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            foreach (var (navigation, gridName) in new[] { ("JobsNavigation", "RecentEvents"), ("HistoryNavigation", "RunHistory") })
            {
                Click(navigation);
                if (gridName == "RecentEvents") Click("LogTab");
                var grid = (DataGrid)window.FindName(gridName);
                var savedItems = grid.ItemsSource;
                try
                {
                    grid.ItemsSource = gridName == "RecentEvents"
                        ? (System.Collections.IEnumerable)variants.Select(variant => new MainWindow.ConsoleEvent(variant.Run)).ToArray()
                        : variants.Select(variant => variant.Run).ToArray();
                    var column = grid.Columns.Single(column => Equals(column.Header, "Результат"));
                    foreach (var theme in new[] { DesktopThemePreference.Light, DesktopThemePreference.Dark })
                    {
                        DesktopTheme.Select(theme);
                        for (var index = 0; index < variants.Length; index++)
                        {
                            var item = grid.Items[index];
                            grid.ScrollIntoView(item, column);
                            window.UpdateLayout();
                            if (column.GetCellContent(item) is not TextBlock result
                                || result.Text != variants[index].Run.StatusDescription
                                || !Equals(result.Foreground, window.FindResource(variants[index].Brush)))
                                throw new InvalidOperationException("Неверный цвет результата в " + gridName + ": " + variants[index].Run.StatusDescription);
                        }
                        grid.ScrollIntoView(grid.Items[0], column);
                        screenshot($"result-colors-{gridName}-{theme}");
                    }
                }
                finally { grid.ItemsSource = savedItems; }
            }
        }
        finally { DesktopTheme.Select(previousTheme); Click("JobsNavigation"); }
    }

    private static async Task VerifyJobOverviewAsync(MainWindow window, Action<string> screenshot)
    {
        var grid = (DataGrid)window.FindName("Jobs");
        var savedItems = grid.ItemsSource;
        var savedSelection = grid.SelectedItem;
        var savedOverview = window.LatestJobRuns;
        var savedSearch = ((TextBox)window.FindName("JobSearch")).Text;
        ((Button)window.FindName("JobsNavigation")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            ((TextBox)window.FindName("JobSearch")).Text = "";
            var jobs = Enumerable.Range(0, 8).Select(index => new BackupJob { Id = Guid.NewGuid(),
                Name = "Одинаковое название", Source = "fixture", DestinationDirectory = "D:\\Fixture" }).ToArray();
            var now = DateTimeOffset.UtcNow;
            BackupRun Run(int index, BackupRunStatus status) => new(Guid.NewGuid(), jobs[index].Id, "Историческое название",
                now.AddMinutes(-index), status == BackupRunStatus.Running ? null : now, status, "fixture",
                Error: status == BackupRunStatus.Failed ? "Ошибка только первой базы" : null);
            var local = new StoredBackup(@"D:\Fixture\latest.zip", 42, "fixture");
            var partial = Run(1, BackupRunStatus.PartiallySucceeded) with
            {
                Destinations = [new(@"D:\Fixture", new BackupRecord(Guid.NewGuid(), jobs[1].Id, "local", now, local), null),
                    new(@"\\NAS\Backup", null, "NAS недоступен")]
            };
            var runs = new[] { Run(0, BackupRunStatus.Failed), partial,
                Run(2, BackupRunStatus.Succeeded) with { Warnings = ["Не удалена старая копия"] },
                Run(4, BackupRunStatus.Running), Run(5, BackupRunStatus.Cancelled), Run(6, BackupRunStatus.Interrupted),
                Run(7, BackupRunStatus.Succeeded), Run(0, BackupRunStatus.Succeeded) with { StartedUtc = now.AddDays(-1),
                    FinishedUtc = now.AddDays(-1), Backup = local with { Location = @"D:\Fixture\older.zip" } } };
            var overview = JobRunOverview.From(runs.Reverse()); // Input ordering must not decide the latest run.
            grid.ItemsSource = jobs;
            grid.SelectedItem = jobs[1];
            window.LatestJobRuns = overview;
            window.UpdateLayout();
            void Click(string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click("ProblemJobs");
            if (grid.Items.Count != 5 || grid.Items.Contains(jobs[7]))
                throw new InvalidOperationException("Быстрый фильтр не отделил проблемные запуски.");
            Click("AllJobs");
            grid.SelectedItem = jobs[1];
            Click("StorageTab");
            var storage = (ScrollViewer)window.FindName("StorageOverview");
            var deliveries = (ItemsControl)window.FindName("StorageDeliveries");
            if (!storage.IsVisible || !deliveries.Items.OfType<StorageDelivery>()
                .Any(item => item.Detail.Contains("NAS") && item.Tone == StatusTone.Error)) throw new InvalidOperationException("Не видна частичная доставка.");
            Click("FoldPane");
            if (storage.IsVisible) throw new InvalidOperationException("Панель не свернулась.");
            Click("LogTab");
            if (!((DataGrid)window.FindName("RecentEvents")).IsVisible) throw new InvalidOperationException("Журнал не открылся.");
            var column = grid.Columns.Single(column => Equals(column.Header, "Последний запуск"));
            JobRunBadge Cell(int index, DataGridColumn? target = null)
            {
                target ??= column;
                grid.ScrollIntoView(jobs[index], target);
                window.UpdateLayout();
                var element = target.GetCellContent(jobs[index]);
                var content = element is null ? null : FindDescendant<ContentControl>(element);
                return content?.Content as JobRunBadge ?? throw new InvalidOperationException("Последний запуск не привязался к строке задания.");
            }
            var labels = new[] { "Ошибка", "Частично · 1 из 2", "Предупреждения", "Не запускалось", "Выполняется", "Отменено", "Прервано", "Успешно" };
            for (var index = 0; index < jobs.Length; index++)
            {
                var cell = Cell(index);
                if (cell.Label != labels[index]) throw new InvalidOperationException("Результаты одинаково названных заданий перепутаны: " + cell.Label);
                if (index != 3 && !cell.Help.Contains("Начало: ")) throw new InvalidOperationException("Результат не показывает время в подсказке.");
                if ((cell.Tone == StatusTone.Success) != (index == 7)) throw new InvalidOperationException("Ошибка или предупреждение показаны зелёным успехом.");
            }
            if (!Cell(0).Help.Contains("Ошибка только первой базы") || !Cell(2).Help.Contains("Не удалена старая копия"))
                throw new InvalidOperationException("Подсказка потеряла ошибку или предупреждение.");
            var copyColumn = grid.Columns.Single(column => Equals(column.Header, "Последняя копия"));
            if (!Cell(0, copyColumn).Help.Contains("older.zip") || !Cell(1, copyColumn).Help.Contains(local.Location)
                || !Cell(1).Help.Contains("NAS недоступен") || Cell(3, copyColumn).Label != "—")
                throw new InvalidOperationException("Последняя доставка потеряна после ошибки или неверно показана для частичного результата.");
            window.LatestJobRuns = JobRunOverview.Unavailable;
            if (Cell(7).Label != "Нет данных" || !ReferenceEquals(grid.SelectedItem, jobs[1]))
                throw new InvalidOperationException("Ошибка чтения оставила ложный успех или сбросила выбор.");
            window.LatestJobRuns = JobRunOverview.Loading;
            if (Cell(0).Label != "Загрузка…") throw new InvalidOperationException("Загрузка выдана за отсутствие запусков.");
            window.LatestJobRuns = JobRunOverview.From([]);
            if (Cell(0).Label != "Не запускалось") throw new InvalidOperationException("Пустая история оставила прежний результат.");
            window.LatestJobRuns = overview;
            grid.ScrollIntoView(jobs[0]);
            window.UpdateLayout();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, System.Windows.Threading.DispatcherPriority.ContextIdle);
            window.LatestJobRuns = overview;
            window.UpdateLayout();
            screenshot("jobs-latest-results-compact");
            var scroll = FindDescendant<ScrollViewer>(grid);
            if (scroll is null || scroll.ExtentWidth > scroll.ViewportWidth + 1)
                throw new InvalidOperationException($"Таблица заданий требует горизонтальной прокрутки: extent={scroll?.ExtentWidth}, viewport={scroll?.ViewportWidth}, visibility={scroll?.ComputedHorizontalScrollBarVisibility}.");
            if (!ReferenceEquals(grid.SelectedItem, jobs[1])) throw new InvalidOperationException("Обновление результатов сбросило выбор задания.");
            screenshot("jobs-latest-results-compact");
        }
        finally
        {
            grid.ItemsSource = savedItems;
            window.LatestJobRuns = savedOverview;
            ((TextBox)window.FindName("JobSearch")).Text = savedSearch;
            grid.SelectedItem = savedSelection;
            window.UpdateLayout();
        }
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } descendant) return descendant;
        }
        return null;
    }
}
