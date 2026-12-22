using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class DeliveryQueueWindow : Window
{
    private sealed record Row(BackupRun Run, string Destination, string Next, string Detail)
    {
        public string Job => Run.JobName;
        public string Started => Run.StartedUtc.ToLocalTime().ToString("dd.MM HH:mm:ss");
        public string Size => Run.TemporaryBytes is long size ? BackupDiskSpace.Format(size) : "—";
    }

    internal DeliveryQueueWindow(IEnumerable<BackupRun> history, IEnumerable<BackupJob> jobs, string work,
        bool running, long? revision)
    {
        InitializeComponent();
        var pending = history.Where(run => run.CanRetryDelivery).ToArray();
        var rows = new List<Row>();
        foreach (var run in pending)
        {
            var job = jobs.FirstOrDefault(j => j.Id == run.JobId);
            var reason = run.Configuration is { } config && config.Revision != revision
                ? "Ревизия изменилась" : run.DeliveryBlockReason(job, work);
            var next = reason ?? (!running ? "Планировщик выключен" :
                run.NextDeliveryUtc <= DateTimeOffset.UtcNow ? "При освобождении агента" :
                run.NextDeliveryUtc?.ToLocalTime().ToString("dd.MM HH:mm:ss") ?? "—");
            if (run.Destinations is not { } destinations) continue;
            foreach (var target in destinations.Where(t => t.Record is null))
            {
                var error = target.RetryError ?? (destinations.Count == 1 ? run.Error : target.Error) ?? run.Error;
                var detail = target.Destination + Environment.NewLine + error;
                if (target.LastRetryUtc is { } last) detail += $" · Последняя попытка {last.ToLocalTime():dd.MM HH:mm:ss}";
                rows.Add(new(run, StorageDelivery.WithoutRetention(target.Destination), next, detail));
            }
        }
        Summary.Text = rows.Count == 0 ? "Все доставки подтверждены или нет готовых копий для повтора."
            : $"Запусков: {pending.Length} · Ожидают доставки: {rows.Count} · Временные файлы по данным запусков: "
                + BackupDiskSpace.Format(pending.Sum(run => run.TemporaryBytes ?? 0))
                + "\nОбщий размер учитывает каждый запуск один раз. Время повтора указано для свободного агента.";
        Pending.ItemsSource = rows;
        if (rows.Count > 0) Pending.SelectedIndex = 0;
    }

    internal Guid? SelectedRun => (Pending.SelectedItem as Row)?.Run.RunId;
    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRun is not null) DialogResult = true;
    }
}

public partial class MainWindow
{
    private bool CanSendDelivery => BackgroundManualSessionLive && backgroundState?.CanRetryDelivery == true;

    private async void DeliveryQueue_Click(object sender, RoutedEventArgs e)
    {
        if (!ready || historyRefreshing) return;
        try
        {
            await RefreshHistoryAsync();
            var queue = new DeliveryQueueWindow(historyRuns, jobs, EffectiveWorkDirectory,
                CanSendDelivery || schedulingTask is not null, managedRevision) { Owner = this };
            if (queue.ShowDialog() != true) return;
            HistorySearch.Clear();
            HistoryPeriod.SelectedIndex = HistoryStatusFilter.SelectedIndex = 0;
            RunHistory.SelectedItem = historyRuns.FirstOrDefault(run => run.RunId == queue.SelectedRun);
            if (RunHistory.SelectedItem is { } item)
            {
                RunHistory.ScrollIntoView(item);
                if (RetryDeliveryButton.IsEnabled) RetryDeliveryButton.Focus();
            }
        }
        catch (Exception error) { Status.Text = "Не удалось открыть очередь. " + error.Message; }
    }
}
