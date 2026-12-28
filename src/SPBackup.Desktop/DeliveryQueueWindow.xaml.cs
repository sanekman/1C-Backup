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
        var pending = history.Where(run => run.CanRetryDelivery || run.CleanupPending).ToArray();
        var rows = new List<Row>();
        foreach (var run in pending)
        {
            var job = jobs.FirstOrDefault(j => j.Id == run.JobId);
            var reason = run.Configuration is { } config && config.Revision != revision
                ? DesktopLanguage.Text("UiRevisionChanged") : run.DeliveryBlockReason(job, work);
            var due = run.NextDeliveryUtc ?? run.NextCleanupUtc;
            var next = reason ?? (!running ? DesktopLanguage.Text("UiQueueStopped") :
                due <= DateTimeOffset.UtcNow ? DesktopLanguage.Text("UiQueueIdle") :
                due?.ToLocalTime().ToString("dd.MM HH:mm:ss") ?? "—");
            if (run.CleanupPending)
            {
                rows.Add(new(run, DesktopLanguage.Text("UiPendingCleanup"), next,
                    DesktopLanguage.Text("UiCleanupHint") + Environment.NewLine + run.WorkDirectory));
                continue;
            }
            if (run.Destinations is not { } destinations) continue;
            foreach (var target in destinations.Where(t => t.Record is null))
            {
                var error = target.RetryError ?? (destinations.Count == 1 ? run.Error : target.Error) ?? run.Error;
                var detail = target.Destination + Environment.NewLine + error;
                if (target.LastRetryUtc is { } last) detail += (" " + string.Format(DesktopLanguage.Text("UiLastAttempt"), last.ToLocalTime()));
                rows.Add(new(run, StorageDelivery.WithoutRetention(target.Destination), next, detail));
            }
        }
        var cleanupCount = pending.Count(run => run.CleanupPending);
        Summary.Text = rows.Count == 0 ? DesktopLanguage.Text("UiQueueEmpty")
            : string.Format(DesktopLanguage.Text("UiQueueSummary"), pending.Length, rows.Count - cleanupCount,
                cleanupCount, BackupDiskSpace.Format(pending.Sum(run => run.TemporaryBytes ?? 0)));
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
        catch (Exception error) { Status.Text = (DesktopLanguage.Text("UiCouldNotOpenTheQueue") + " ") + error.Message; }
    }
}
