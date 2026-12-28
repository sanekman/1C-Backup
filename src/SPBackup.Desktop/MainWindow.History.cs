using System.Globalization;
using System.Windows;
using System.Windows.Data;
using SPBackup.Core;

namespace SPBackup.Desktop;

public sealed class RunDeliveryConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is BackupRun run
        ? run.Destinations switch
        {
            { Count: 1 } targets => targets[0].Destination,
            { Count: > 1 } targets => string.Format(DesktopLanguage.Text("UiSavedToOf"), targets.Count(target => target.Record is not null), targets.Count),
            _ => run.Backup?.Location ?? run.Error ?? "—"
        } : "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public partial class MainWindow
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<BackupRun, string> runGuidance = new();
    private string GuidanceFor(BackupRun run) => runGuidance.GetValue(run, static item => RunDiagnosis.Explain(item));

    private void UpdateRunGuidance()
    {
        if (OpenHistoryJobButton is null || RunNextStep is null) return;
        var run = RunHistory.SelectedItem as BackupRun;
        var available = run is not null && jobs.Any(job => job.Id == run.JobId);
        OpenHistoryCopyButton.Visibility = run?.Backup is not null || run?.Destinations?.Any(item => item.Record is not null) == true
            ? Visibility.Visible : Visibility.Collapsed;
        OpenHistoryCopyButton.IsEnabled = ready && !editorOpen && !persisting && !copiesRefreshing;
        OpenHistoryJobButton.IsEnabled = ready && !editorOpen && !persisting && available;
        OpenHistoryJobButton.ToolTip = run is null ? DesktopLanguage.Text("UiSelectARunInTheTable")
            : !available ? DesktopLanguage.Text("UiJobUnavailableRunHistoryRetained")
            : editorOpen || persisting ? DesktopLanguage.Text("UiSaveOrCancelJobChangesFirst")
            : DesktopLanguage.Text("UiOpenTheCurrentJobForThisRun");
        RunNextStep.Visibility = run is null ? Visibility.Collapsed : Visibility.Visible;
        RunNextStep.Text = run?.Status switch
        {
            BackupRunStatus.Failed => DesktopLanguage.Text("UiRunFailedReviewTheReasonBelowAnd"),
            BackupRunStatus.PartiallySucceeded => DesktopLanguage.Text("UiBackupSavedToSomeLocationsCheckDelivery"),
            BackupRunStatus.Cancelled => DesktopLanguage.Text("UiRunCanceledDeliveredBackupsRetainedTheWorking"),
            BackupRunStatus.Interrupted => DesktopLanguage.Text("UiRunCompletionWasNotRecordedCheckStorage"),
            BackupRunStatus.Succeeded when run.HasWarnings => DesktopLanguage.Text("UiBackupCreatedWithWarningsCheckBelowFor"),
            BackupRunStatus.Succeeded => DesktopLanguage.Text("UiRunSuccessfulVerifyTheFileUnderBackups"),
            BackupRunStatus.Running => DesktopLanguage.Text("UiNoResultYetClickRefreshOrWait"),
            _ => ""
        };
        if (run?.CanRetryDelivery == true)
            RunNextStep.Text = DesktopLanguage.Text("UiCheckStorageAccessRetryDeliverySendsThe");
        if (run is not null && RunDiagnosis.Recovered(run)) RunNextStep.Text = RunDiagnosis.Explain(run);
        if (run is not null && !available) RunNextStep.Text += (" " + DesktopLanguage.Text("UiJobUnavailableHistoryRetained"));
    }

    private void OpenHistoryJob_Click(object sender, RoutedEventArgs e)
    {
        if (!ready || editorOpen || persisting || !OpenHistoryJobButton.IsEnabled || RunHistory.SelectedItem is not BackupRun run) return;
        var job = jobs.FirstOrDefault(job => job.Id == run.JobId);
        if (job is null) { UpdateRunGuidance(); return; }
        ResetJobSearch();
        ShowPage("jobs");
        Jobs.SelectedItem = job;
        Jobs.ScrollIntoView(job);
        Status.Text = string.Format(DesktopLanguage.Text("UiOpenedCurrentJob"), job.Name);
    }

    private async void OpenHistoryCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!OpenHistoryCopyButton.IsEnabled || RunHistory.SelectedItem is not BackupRun run) return;
        if (!await RefreshCopiesAsync()) return;
        if (RunHistory.SelectedItem is not BackupRun current || current.RunId != run.RunId || !HistoryView.IsVisible) return;

        var ids = run.Destinations?.Where(item => item.Record is not null).Select(item => item.Record!.Id).ToHashSet();
        var copy = copyRows.FirstOrDefault(row => row.Record.JobId == run.JobId
            && (ids is { Count: > 0 } ? ids.Contains(row.Record.Id)
                : run.Backup is { } backup && row.Record.Backup.Location == backup.Location
                    && row.Record.Backup.Length == backup.Length && row.Record.Backup.Sha256 == backup.Sha256));
        if (copy is null)
        {
            Status.Text = DesktopLanguage.Text("UiThisBackupIsNoLongerInThe");
            return;
        }

        ShowPage("copies");
        SelectCopiesForJob(run.JobId);
        Copies.SelectedItem = copy;
        Copies.ScrollIntoView(copy);
        Copies.Focus();
    }

    private void HistoryView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (RunDetails is not null) RunDetails.Height = ActualHeight < 650 ? 60 : 120;
    }
}
