using System.IO;
using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private static string ReadinessTime(DateTimeOffset? started, DateTimeOffset? finished)
    {
        if (started is null || finished is null) return DesktopLanguage.Text("UiAgentDidNotReportCheckTime");
        return (DesktopLanguage.Text("UiStart") + " ") + started.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss")
            + (" " + DesktopLanguage.Text("UiFinished3") + " ") + finished.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss")
            + (" " + DesktopLanguage.Text("UiDuration") + " ") + Math.Max(0, (finished.Value - started.Value).TotalSeconds).ToString("0.0") + (" " + DesktopLanguage.Text("UiS"));
    }

    private bool BackgroundAcceptsStorageChecks => backgroundBusy && !backgroundStarting
        && LocalStorageCheckQueue.IsAvailable(backgroundState, DateTimeOffset.UtcNow);
    internal bool SmokeBackgroundStorageReady => BackgroundAcceptsStorageChecks;

    private void StorageCheckResults_Expanded(object sender, RoutedEventArgs e)
    {
        UpdateJobActionsLayout();
        // Keep primary buttons fixed and reveal the bounded report below them.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (StorageCheckResults.IsExpanded)
            {
                StorageCheckResults.UpdateLayout();
                StorageCheckResults.BringIntoView();
            }
        }));
    }

    private void JobsView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateEditorSpacing();
        if (StorageCheckDetails is not null) StorageCheckDetails.MaxHeight = ActualHeight < 650 ? 60 : 130;
        UpdateJobActionsLayout();
    }

    private void JobDetailsExpansion_Changed(object sender, RoutedEventArgs e)
    {
        UpdateJobActionsLayout();
        if (e.OriginalSource is System.Windows.Controls.Expander { IsExpanded: false })
            JobActionsScroll?.ScrollToTop();
    }

    private void JobActions_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateJobActionsLayout();

    private void UpdateJobActionsLayout()
    {
        if (JobActionsContainer is null || JobActions is null || JobsView is null) return;
        var viewHeight = JobsView.ActualHeight;
        // Keep the toolbar, search, headings and at least two rows above the details.
        var deliveryVisible = StorageOverview.Visibility == Visibility.Visible;
        var available = Math.Max(deliveryVisible ? 118 : 64, viewHeight - JobActions.ActualHeight - 184);
        JobActionsContainer.MaxHeight = Math.Min(available, Math.Max(deliveryVisible ? 118 : 112, viewHeight * 0.52));
        RecentEvents.Height = Math.Clamp(JobActionsContainer.MaxHeight - 38, 42, 118);
    }

    private async void CheckStorage_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckStorageButton.IsEnabled || Jobs.SelectedItem is not BackupJob job) return;
        ShowConsolePane(PropertiesTab);
        var throughAgent = BackgroundAcceptsStorageChecks;
        using var lease = throughAgent ? null : AcquireEngineOrReport();
        if (!throughAgent && lease is null) return;
        using var cancellation = new CancellationTokenSource();
        copyVerification = cancellation;
        checkingStorages = true;
        BeginReadinessReport(job, ReadinessKind.Storages, throughAgent);
        StorageCheckResults.Visibility = Visibility.Visible;
        StorageCheckResults.IsExpanded = false;
        StorageCheckResults.Header = (DesktopLanguage.Text("UiCheckingStorage") + " ") + job.Name;
        StorageCheckDetails.Text = throughAgent ? DesktopLanguage.Text("UiTheRunningAgentWillCheckTheTemporary")
            : DesktopLanguage.Text("UiTheDesktopAppChecksTheTemporaryFolder");
        Status.Text = (DesktopLanguage.Text("UiCheckingStorage") + " ") + job.Name;
        UpdateRunControls();
        try
        {
            StorageCheckReport report;
            if (throughAgent)
            {
                var queue = new LocalStorageCheckQueue(DesktopPaths.DataDirectory);
                var request = await queue.EnqueueAsync(backgroundState!.SessionId, job, cancellation.Token);
                report = await queue.WaitAsync(request, cancellation.Token);
            }
            else
            {
                var checker = new StorageReadinessChecker(backupStorage, Path.Combine(DesktopPaths.DataDirectory, "work"));
                report = await Task.Run(() => checker.CheckAsync(job, cancellation.Token));
            }
            if (!report.Cancelled && report.Destinations.Count == job.StorageJobs.Count && report.ExecutionIdentity is not null)
                lastStorageAccessChecks[job.Id] = (LocalStorageCheckRequest.Fingerprint(job), throughAgent, report);
            var passed = report.Destinations.Count(result => result.Succeeded);
            var all = report.TemporaryError is null && report.Destinations.Count == job.StorageJobs.Count
                && passed == job.StorageJobs.Count && !report.Cancelled;
            readinessOutcome = report.Cancelled ? ReadinessOutcome.Cancelled : all ? ReadinessOutcome.Success : ReadinessOutcome.Failed;
            StorageCheckResults.Header = report.Cancelled ? (DesktopLanguage.Text("UiCheckCanceled") + " ") + job.Name
                : all ? DesktopLanguage.Text("UiAllStorageAccessible") + (throughAgent ? DesktopLanguage.Text("UiAgent") : DesktopLanguage.Text("UiApp")) + "): " + job.Name
                    : string.Format(DesktopLanguage.Text("UiStorageVerifiedOf"), passed, job.StorageJobs.Count, job.Name);
            var details = new List<string> { (DesktopLanguage.Text("UiJob2") + " ") + job.Name,
                (throughAgent ? DesktopLanguage.Text("UiCheckedByRunningAgent") : DesktopLanguage.Text("UiCheckedInDesktopApp"))
                    + (" " + DesktopLanguage.Text("UiUser2") + " ") + (report.ExecutionIdentity?.Account ?? DesktopLanguage.Text("UiUnknown2")) };
            details.Add(ReadinessTime(report.StartedUtc, report.FinishedUtc));
            if (report.Cancelled) details.Add(DesktopLanguage.Text("UiCheckCanceledOnlyLocationsListedAsSuccessful"));
            if (!throughAgent) details.Add(DesktopLanguage.Text("UiWindowsServicePermissionsMayDifferStartThe"));
            if (report.TemporaryError is not null)
                details.Add((DesktopLanguage.Text("UiTemporaryFolderError") + " ") + report.TemporaryDirectory + "\n" + report.TemporaryError);
            details.AddRange(report.Destinations.Where(result => !result.Succeeded)
                .Select(result => result.Destination + ("\n" + DesktopLanguage.Text("UiStage") + " ") + result.FailureStageDescription
                    + ("\n" + DesktopLanguage.Text("UiError2") + " ") + result.Error
                    + (result.CleanupFailed ? ("\n" + DesktopLanguage.Text("UiCheckTheSpecifiedTestFileAutomaticCleanup")) : "")));
            if (report.TemporaryError is null)
                details.Add((DesktopLanguage.Text("UiTemporaryFolder") + " ") + report.TemporaryDirectory + ("\n" + DesktopLanguage.Text("UiTemporaryFileWriteAndReadVerifiedFree") + " ") + report.TemporaryAvailableSpaceDescription);
            details.AddRange(report.Destinations.Where(result => result.Succeeded)
                .Select(result => result.Destination + ("\n" + DesktopLanguage.Text("UiWriteReadAndDeleteVerifiedFreeSpace") + " ") + result.AvailableSpaceDescription));
            if (report.Destinations.Count == 0) details.Add(DesktopLanguage.Text("UiStorageUnchecked"));
            details.Add(DesktopLanguage.Text("UiAccessCheckOnlyFreeSpaceMayChange"));
            StorageCheckDetails.Text = string.Join("\n\n", details);
            StorageCheckResults.IsExpanded = !all;
            Status.Text = StorageCheckResults.Header.ToString();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            readinessOutcome = ReadinessOutcome.Cancelled;
            StorageCheckResults.IsExpanded = true;
            StorageCheckResults.Header = Status.Text = (throughAgent ? (DesktopLanguage.Text("UiStoppedWaitingForVerification") + " ") : (DesktopLanguage.Text("UiCheckCanceled") + " ")) + job.Name;
            StorageCheckDetails.Text = ReadinessFailureDetails(job, throughAgent ? DesktopLanguage.Text("UiStoppedWaitingTheAgentMayStillBe")
                : DesktopLanguage.Text("UiCheckCanceledSomeOperationsMayHaveCompleted"));
        }
        catch (Exception ex)
        { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex);
            StorageCheckResults.Header = Status.Text = (DesktopLanguage.Text("UiCheckIncomplete") + " ") + job.Name;
            readinessOutcome = ReadinessOutcome.Failed;
            StorageCheckDetails.Text = ReadinessFailureDetails(job, ex.Message);
            StorageCheckResults.IsExpanded = true;
        }
        finally
        {
            checkingStorages = false; copyVerification = null;
            StorageCheckResults.Visibility = Jobs.SelectedItem is BackupJob selected && selected.Id == job.Id
                ? Visibility.Visible : Visibility.Collapsed;
            UpdateRunControls();
        }
    }
}
