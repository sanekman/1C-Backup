using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SPBackup.Core;

namespace SPBackup.Desktop;

internal sealed record StorageDelivery(string Destination, string Result, string Detail, StatusTone Tone)
{
    internal static string WithoutRetention(string destination)
    {
        var inheritedRetention = (" " + DesktopLanguage.Text("UiSameAsPrimaryStorage"));
        var separator = destination.LastIndexOf((" " + DesktopLanguage.Text("UiBackups") + " "), StringComparison.Ordinal);
        if (destination.EndsWith(inheritedRetention, StringComparison.Ordinal))
            destination = destination[..^inheritedRetention.Length];
        else if (separator >= 0)
            destination = destination[..separator];
        return destination;
    }

    public string DestinationLabel
    {
        get
        {
            var description = WithoutRetention(Destination);
            var path = description.TrimEnd('/', '\\');
            var separator = path.LastIndexOfAny(['/', '\\']);
            return separator < 0 ? description : $"{path[(separator + 1)..]} · {description[..(separator + 1)]}";
        }
    }

    public static StorageDelivery From(DestinationResult target)
    {
        var (result, tone) = target.Record is null ? (DesktopLanguage.Text("UiUnconfirmed"), StatusTone.Error)
            : target.Warnings?.Count > 0 || target.Record.Backup.FileSnapshot?.IsIncomplete == true
                ? (DesktopLanguage.Text("UiWithWarnings"), StatusTone.Warning) : (DesktopLanguage.Text("UiDelivered"), StatusTone.Success);
        var detail = target.Record is null ? target.RetryError ?? target.Error ?? DesktopLanguage.Text("UiCheckTheRunLog")
            : target.Warnings?.Count > 0 ? string.Join(" · ", target.Warnings)
            : target.Record.Backup.FileSnapshot?.IsIncomplete == true ? BackupCopyRow.IncompleteWarning
            : target.Record.Backup.Location;
        if (target.RedeliveredUtc.HasValue && tone == StatusTone.Success) result = DesktopLanguage.Text("UiRedelivered");
        return new(target.Destination, result, detail, tone);
    }
}

public partial class MainWindow
{
    internal sealed record ConsoleEvent(BackupRun Run)
    {
        public string Time => Run.StartedUtc.ToLocalTime().ToString("dd.MM HH:mm:ss");
        public string Message => Run.OpenDatabaseNote ? DesktopLanguage.Text("UiBackupCreatedWhileTheDatabaseWasOpen") : FullMessage;
        public string FullMessage { get; } = RunDiagnosis.Explain(Run) is { Length: > 0 } advice ? advice
            : string.IsNullOrWhiteSpace(Run.Details) ? Run.StatusDescription : Run.Details;
    }

    private static bool NeedsAttention(BackupRun run) => run.HasWarnings ||
        run.Backup?.FileSnapshot?.IsIncomplete == true || !RunDiagnosis.Recovered(run) &&
        run.Status is BackupRunStatus.Failed or BackupRunStatus.PartiallySucceeded
            or BackupRunStatus.Interrupted or BackupRunStatus.Cancelled;

    private Button? jobFilter;
    private Button? consolePane;
    private bool folded;

    private bool MatchesConsoleFilter(object item, Button? filter)
    {
        if (filter == ProblemJobs)
            return item switch
            {
                ExternalBackupTask task => task.ResultCode is "PollFailed" or "BackupFailed" or "Overdue",
                BackupJob job => LatestJobRuns.Runs?.TryGetValue(job.Id, out var run) == true && NeedsAttention(run),
                _ => false
            };
        if (filter == ScheduledJobs)
            return item is BackupJob { Enabled: true, ScheduleKind: not ScheduleKind.Manual } or ExternalBackupTask { Enabled: true };
        return filter != ManualJobs || item is BackupJob { ScheduleKind: ScheduleKind.Manual };
    }

    private void UpdateFilterLabels()
    {
        int total = 0, problems = 0, scheduled = 0, manual = 0;
        if (Jobs.ItemsSource is { } items)
            foreach (var item in items)
            {
                total++;
                if (MatchesConsoleFilter(item, ProblemJobs)) problems++;
                if (MatchesConsoleFilter(item, ScheduledJobs)) scheduled++;
                if (MatchesConsoleFilter(item, ManualJobs)) manual++;
            }
        foreach (var (button, title) in new[] { (AllJobs, DesktopLanguage.Text("UiAll")), (ProblemJobs, DesktopLanguage.Text("UiIssues")),
                     (ScheduledJobs, DesktopLanguage.Text("UiScheduled")), (ManualJobs, DesktopLanguage.Text("UiManual")) })
        {
            button.Tag = button == (jobFilter ?? AllJobs) ? "Active" : null;
            var count = button == AllJobs ? total : button == ProblemJobs ? problems : button == ScheduledJobs ? scheduled : manual;
            button.Content = $"{title} ({count})";
        }
    }

    private void JobFilter_Click(object sender, RoutedEventArgs e)
    {
        jobFilter = (Button)sender;
        ApplyJobFilter();
    }

    private void ResetJobSearch()
    {
        jobFilter = null;
        if (JobSearch.Text.Length == 0) ApplyJobFilter();
        else JobSearch.Clear();
    }

    private void UpdateConsoleHistory(IEnumerable<BackupRun> runs)
    {
        RecentEvents.ItemsSource = runs.Take(100).Select(run => new ConsoleEvent(run)).ToArray();
        if (jobFilter == ProblemJobs) ApplyJobFilter();
        else UpdateFilterLabels();
        UpdateStorageOverview();
    }

    private void UpdateStorageOverview()
    {
        if (StorageOverview is null) return;
        StorageDeliveries.ItemsSource = null;
        DeliveryDetailsButton.Visibility = Visibility.Collapsed;
        DeliveryDetails.Clear();
        ShowDeliveryDetails(false);
        StorageResult.Text = "";
        StorageResult.Visibility = Visibility.Collapsed;
        if (Jobs.SelectedItem is not BackupJob job)
        {
            StorageSettings.Text = Jobs.SelectedItem is ExternalBackupTask
                ? DesktopLanguage.Text("UiAnotherSystemCreatesTheseBackups") : DesktopLanguage.Text("UiSelectAJob");
            return;
        }
        var lines = job.StorageJobs.Select((target, i) =>
        {
            var label = target.StorageKind switch
            {
                StorageKind.GoogleDrive => "Google Drive", StorageKind.RemoteGateway => DesktopLanguage.Text("UiWizardGatewayShort"),
                StorageKind.Ftp => target.Ftp?.UseTls == true ? "FTPS" : "FTP",
                StorageKind.NetworkShare => DesktopLanguage.Text("UiWizardNetworkShort"), _ => DesktopLanguage.Text("UiWizardDriveShort")
            };
            return $"{i + 1}. {label} · {target.GoogleDrive?.FolderName ?? target.DestinationDirectory}";
        });
        StorageSettings.Text = string.Join(Environment.NewLine, lines);
        if (LatestJobRuns.Runs?.TryGetValue(job.Id, out var run) == true && run.Destinations is { Count: > 0 } targets)
        {
            var count = targets.Count(target => target.Record is not null);
            var deliveryStatus = RunDiagnosis.Recovered(run) ? DesktopLanguage.Text("UiRedelivered") : run.StatusDescription;
            StorageResult.Text = string.Format(DesktopLanguage.Text("UiConfirmedOf"), run.StartedUtc.ToLocalTime(), deliveryStatus, count, targets.Count);
            StorageResult.Tag = run.Status == BackupRunStatus.Failed && !RunDiagnosis.Recovered(run) ? StatusTone.Error
                : NeedsAttention(run) || count != targets.Count ? StatusTone.Warning : StatusTone.Neutral;
            StorageResult.Visibility = Visibility.Visible;
            var deliveries = targets.Select(StorageDelivery.From).ToArray();
            StorageDeliveries.ItemsSource = deliveries;
            DeliveryDetailsButton.Visibility = Visibility.Visible;
            DeliveryDetails.Text = string.Join("\n\n", deliveries.Select((item, index) =>
                $"№{index + 1} · {item.Result}\n{item.Destination}\n{item.Detail}"));
            StorageSettings.Text = (DesktopLanguage.Text("UiCurrentSettings") + "\n") + StorageSettings.Text;
        }
    }

    private void DeliveryDetails_Click(object sender, RoutedEventArgs e) =>
        ToggleDeliveryDetails(DeliveryDetails.Visibility != Visibility.Visible);

    private void ToggleDeliveryDetails(bool expanded)
    {
        ShowDeliveryDetails(expanded);
        if (expanded)
        {
            DeliveryDetails.Select(0, 0);
            DeliveryDetails.Focus();
        }
        else DeliveryDetailsButton.Focus();
        StorageOverview.ScrollToTop();
    }

    private void ShowDeliveryDetails(bool expanded)
    {
        DeliveryDetails.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        StorageDeliveries.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        DeliveryDetailsButton.Content = expanded ? DesktopLanguage.Text("UiCompact") : DesktopLanguage.Text("UiFullPathsAndMessages");
    }

    private void ShowConsolePane(Button pane, bool collapse = false)
    {
        if (pane == StorageTab)
        {
            UpdateStorageOverview();
            StorageOverview.ScrollToTop();
        }
        consolePane = pane;
        folded = collapse;
        FoldPane.Content = folded ? DesktopLanguage.Text("UiExpand") : DesktopLanguage.Text("UiCollapse");
        foreach (var (tab, content) in new (Button, FrameworkElement)[] {
            (LogTab, RecentEvents), (PropertiesTab, JobActionsScroll), (StorageTab, StorageOverview) })
        {
            tab.Tag = tab == pane && !folded ? "Active" : null;
            content.Visibility = tab == pane && !folded ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateJobActionsLayout();
    }

    private void Pane_Click(object sender, RoutedEventArgs e) => ShowConsolePane((Button)sender);
    private void FoldPane_Click(object sender, RoutedEventArgs e) => ShowConsolePane(consolePane ?? LogTab, !folded);

    private void RecentEvents_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(RecentEvents, e.OriginalSource as DependencyObject)
            is not DataGridRow { Item: ConsoleEvent entry }) return;
        OpenConsoleEvent(entry);
    }

    private void RecentEvents_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None ||
            RecentEvents.SelectedItem is not ConsoleEvent entry) return;
        e.Handled = true;
        OpenConsoleEvent(entry);
    }

    private void OpenConsoleEvent(ConsoleEvent entry)
    {
        ShowPage("history");
        HistorySearch.Clear();
        HistoryStatusFilter.SelectedIndex = 0;
        HistoryPeriod.SelectedIndex = 0;
        RunHistory.SelectedItem = entry.Run;
        RunHistory.ScrollIntoView(entry.Run);
    }
}
