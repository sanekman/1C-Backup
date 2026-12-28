using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private enum ReadinessKind { Source, Storages, Copies }
    private enum ReadinessOutcome { Success, Warning, Failed, Cancelled }
    private ReadinessKind? readinessKind;
    private ReadinessOutcome? readinessOutcome;
    private DateTimeOffset readinessStartedUtc;
    private StorageCheckIdentity? readinessWindowIdentity;
    private bool readinessViaAgent;
    private string? readinessJobFingerprint;
    private bool readinessReportStale;

    private void BeginReadinessReport(BackupJob job, ReadinessKind kind, bool viaAgent = false)
    {
        readinessKind = kind; readinessOutcome = null;
        readinessStartedUtc = DateTimeOffset.UtcNow;
        readinessWindowIdentity = null;
        try { readinessWindowIdentity = StorageCheckIdentity.Current(); }
        catch (Exception error) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Warning, error); }
        readinessViaAgent = viaAgent;
        StorageCheckDetails.Clear();
        storageCheckJobId = job.Id;
        readinessJobFingerprint = LocalStorageCheckRequest.Fingerprint(job);
        readinessReportStale = false;
        ReadinessReportActionStatus.Text = "";
    }

    private void UpdateReadinessReportVisibility()
    {
        if (StorageCheckResults is null || CopyReadinessReportButton is null) return;
        var hasResult = !checkingStorages && !jobFileTransfer && !editorOpen
            && Jobs.SelectedItem is BackupJob current && current.Id == storageCheckJobId && StorageCheckDetails.Text.Length > 0;
        CopyReadinessReportButton.IsEnabled = SaveReadinessReportButton.IsEnabled = ClearReadinessReportButton.IsEnabled = hasResult;
        RetryReadinessReportButton.IsEnabled = hasResult && (readinessKind switch
        { ReadinessKind.Source => CheckSourceButton.IsEnabled, ReadinessKind.Storages => CheckStorageButton.IsEnabled,
            ReadinessKind.Copies => CheckLatestCopiesButton.IsEnabled, _ => false });
        RetryReadinessReportButton.ToolTip = readinessKind switch
        { ReadinessKind.Source => CheckSourceButton.ToolTip, ReadinessKind.Storages => CheckStorageButton.ToolTip,
            ReadinessKind.Copies => CheckLatestCopiesButton.ToolTip, _ => DesktopLanguage.Text("UiRunACheckFirst") };
        EditReadinessJobButton.IsEnabled = hasResult && EditJobButton.IsEnabled;
        if (checkingStorages)
        {
            ReadinessReportState.Text = DesktopLanguage.Text("UiCheckInProgressFinalReportPending");
            return;
        }
        var selected = Jobs.SelectedItem as BackupJob;
        StorageCheckResults.Visibility = selected?.Id == storageCheckJobId && selected is not null
            ? Visibility.Visible : Visibility.Collapsed;
        ReadinessReportState.Text = readinessReportStale ? DesktopLanguage.Text("UiSettingsChangedRepeatTheCheck")
            : (readinessOutcome switch { ReadinessOutcome.Success => DesktopLanguage.Text("UiCheckPassed"),
                ReadinessOutcome.Warning => DesktopLanguage.Text("UiCheckCompletedWithWarnings"), ReadinessOutcome.Failed => DesktopLanguage.Text("UiCheckFailed"),
                ReadinessOutcome.Cancelled => DesktopLanguage.Text("UiCheckCanceledFullScopeUnconfirmed"), _ => DesktopLanguage.Text("UiNoCheckResult") })
                + (" " + DesktopLanguage.Text("UiResultAppliesAtTheTimeChecked"));
        if (selected is null || selected.Id != storageCheckJobId || readinessJobFingerprint is null || readinessReportStale) return;
        if (LocalStorageCheckRequest.Fingerprint(selected) == readinessJobFingerprint) return;
        readinessReportStale = true;
        ReadinessReportState.Text = DesktopLanguage.Text("UiSettingsChangedRepeatTheCheck");
        StorageCheckResults.Header = (DesktopLanguage.Text("UiResultForPreviousSettings") + " ") + selected.Name;
        StorageCheckDetails.Text = (DesktopLanguage.Text("UiJobSettingsChangedAfterVerificationCheckAgain") + "\n\n") + StorageCheckDetails.Text;
        StorageCheckResults.IsExpanded = true;
    }

    private string ReadinessFailureDetails(BackupJob job, string message) => (DesktopLanguage.Text("UiJob2") + " ") + job.Name
        + "\n" + (readinessViaAgent ? (DesktopLanguage.Text("UiRequestSentToAgentNoFinalReport") + " ") : (DesktopLanguage.Text("UiCheckedInDesktopApp") + " "))
        + (DesktopLanguage.Text("UiDesktopUser") + " ") + (readinessWindowIdentity?.Account ?? DesktopLanguage.Text("UiUnknown2"))
        + "\n" + ReadinessTime(readinessStartedUtc, DateTimeOffset.UtcNow) + "\n\n" + message
        + ("\n\n" + DesktopLanguage.Text("UiReviewJobSettingsAndRetryForUnclear"));

    private void RetryReadinessReport_Click(object sender, RoutedEventArgs e)
    {
        if (!RetryReadinessReportButton.IsEnabled) return;
        switch (readinessKind)
        {
            case ReadinessKind.Source: CheckSource_Click(sender, e); break;
            case ReadinessKind.Storages: CheckStorage_Click(sender, e); break;
            case ReadinessKind.Copies: CheckLatestCopies_Click(sender, e); break;
        }
    }

    private void EditReadinessJob_Click(object sender, RoutedEventArgs e)
    { if (EditReadinessJobButton.IsEnabled) EditJob_Click(sender, e); }

    private string? ReadinessUnavailableReason(bool idle)
    {
        if (!ready) return DesktopLanguage.Text("UiWaitForAgentSettingsToLoad");
        if (editorOpen) return DesktopLanguage.Text("UiSaveOrCloseTheWizardThenSelect");
        if (Jobs.SelectedItem is ExternalBackupTask) return DesktopLanguage.Text("UiExternalBackupMonitoringUseCheckNowOr");
        if (Jobs.SelectedItem is not BackupJob) return DesktopLanguage.Text("UiSelectABackupJobInTheTable");
        if (!idle) return checkingStorages ? DesktopLanguage.Text("UiWaitForTheCurrentCheckOrCancel")
            : DesktopLanguage.Text("UiWaitForTheCurrentAgentOperation");
        return null;
    }
}
