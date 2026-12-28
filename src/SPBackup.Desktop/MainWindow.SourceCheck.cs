using System.IO;
using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private bool checkingSource;
    private bool BackgroundAcceptsSourceChecks => backgroundBusy && !backgroundStarting && BackgroundExecutionMatchesMode
        && LocalSourceCheckQueue.IsAvailable(backgroundState, DateTimeOffset.UtcNow);
    internal bool SmokeBackgroundSourceReady => BackgroundAcceptsSourceChecks;
    private async void CheckSource_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckSourceButton.IsEnabled || Jobs.SelectedItem is not BackupJob job) return;
        ShowConsolePane(PropertiesTab);
        var throughAgent = BackgroundAcceptsSourceChecks;
        using var lease = throughAgent ? null : AcquireEngineOrReport();
        if (!throughAgent && lease is null) return;
        using var cancellation = new CancellationTokenSource();
        copyVerification = cancellation;
        checkingSource = checkingStorages = true;
        BeginReadinessReport(job, ReadinessKind.Source, throughAgent);
        StorageCheckResults.Visibility = Visibility.Visible;
        StorageCheckResults.IsExpanded = false;
        StorageCheckResults.Header = (DesktopLanguage.Text("UiCheckingSource") + " ") + job.Name;
        StorageCheckDetails.Text = throughAgent
            ? DesktopLanguage.Text("UiSendingRequestToTheRunningAgentThe")
            : DesktopLanguage.Text("UiCheckingAsTheDesktopUserWithoutCreating");
        Status.Text = StorageCheckResults.Header.ToString();
        UpdateRunControls();
        try
        {
            SourceCheckReport report;
            if (throughAgent)
            {
                var queue = new LocalSourceCheckQueue(DesktopPaths.DataDirectory);
                var request = await queue.EnqueueAsync(backgroundState!.SessionId, job, cancellation.Token);
                report = await queue.WaitAsync(request, cancellation.Token);
            }
            else
            {
                var checker = new SourceReadinessChecker(new BackupProcessRunner(), Path.Combine(DesktopPaths.DataDirectory, "work"));
                report = await Task.Run(() => checker.CheckAsync(job, cancellation.Token));
            }
            readinessOutcome = report.Cancelled ? ReadinessOutcome.Cancelled : report.Succeeded ? ReadinessOutcome.Success : ReadinessOutcome.Failed;
            var verifiedSource = report.Succeeded && job.Kind == DatabaseKind.OneCFile && job.OneCMethod == OneCBackupMethod.PlatformDump
                ? DesktopLanguage.Text("UiFolderAndDtExportSettingsVerified") : DesktopLanguage.Text("UiSourceAccessible");
            StorageCheckResults.Header = (report.Cancelled ? DesktopLanguage.Text("UiSourceCheckCanceled")
                : report.Succeeded ? verifiedSource : DesktopLanguage.Text("UiSourceCheckFailed")) + ": " + job.Name;
            StorageCheckDetails.Text = (DesktopLanguage.Text("UiJob2") + " ") + job.Name + ("\n" + DesktopLanguage.Text("UiSource2") + " ") + job.Source
                + (throughAgent ? ("\n" + DesktopLanguage.Text("UiCheckedByAgentAccount") + " ") : ("\n" + DesktopLanguage.Text("UiCheckedInTheDesktopAppBy") + " ")) + (report.ExecutionIdentity?.Account ?? DesktopLanguage.Text("UiUnknown2"))
                + "\n" + ReadinessTime(report.StartedUtc, report.FinishedUtc)
                + "\n\n" + report.Details
                + (throughAgent ? ("\n\n" + DesktopLanguage.Text("UiAccessVerifiedForThisAgentAccountAt"))
                    : ("\n\n" + DesktopLanguage.Text("UiWindowsServiceAccessUnconfirmedRunTheFirst")))
                + ("\n\n" + DesktopLanguage.Text("UiResultAsOf") + " ") + DateTimeOffset.Now.ToString("dd.MM.yyyy HH:mm:ss") + DesktopLanguage.Text("UiBackupsHistoryAndRetentionRulesRemainUnchanged");
            StorageCheckResults.IsExpanded = !report.Succeeded;
            Status.Text = StorageCheckResults.Header.ToString();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            readinessOutcome = ReadinessOutcome.Cancelled;
            StorageCheckResults.IsExpanded = true;
            StorageCheckResults.Header = Status.Text = (DesktopLanguage.Text("UiSourceCheckCanceled2") + " ") + job.Name;
            StorageCheckDetails.Text = ReadinessFailureDetails(job, DesktopLanguage.Text("UiCheckCanceledOnlyPartOfTheSource"));
        }
        catch (Exception ex)
        { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex);
            StorageCheckResults.Header = Status.Text = (DesktopLanguage.Text("UiSourceCheckIncomplete") + " ") + job.Name;
            readinessOutcome = ReadinessOutcome.Failed;
            StorageCheckDetails.Text = ReadinessFailureDetails(job, ex.Message);
            StorageCheckResults.IsExpanded = true;
        }
        finally
        {
            checkingSource = checkingStorages = false; copyVerification = null;
            StorageCheckResults.Visibility = Jobs.SelectedItem is BackupJob selected && selected.Id == job.Id
                ? Visibility.Visible : Visibility.Collapsed;
            UpdateRunControls();
        }
    }
}
