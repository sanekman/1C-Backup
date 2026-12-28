using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    internal bool SmokeBackgroundManualReady => BackgroundAcceptsManualRuns;
    private readonly LocalManualRunQueue manualQueue = new(DesktopPaths.DataDirectory);
    private readonly Dictionary<Guid, CancellationTokenSource> localManualRuns = [];
    private readonly Dictionary<Guid, LocalManualRunHandle> backgroundManualRuns = [];
    private Guid? restoredManualSession;
    private bool submittingManualRun;

    internal Func<Guid, Task<IReadOnlyList<LocalManualRunHandle>>>? ManualQueueRecoveryOverride { get; set; }

    private bool BackgroundManualSessionLive => backgroundBusy && !backgroundStarting
        && BackgroundExecutionMatchesMode
        && backgroundState is { Phase: LocalAgentPhase.Running, CanRunManually: true }
        && DateTimeOffset.UtcNow - backgroundState.UpdatedUtc < TimeSpan.FromSeconds(10);

    private bool BackgroundAcceptsManualRuns => BackgroundManualSessionLive && restoredManualSession == backgroundState?.SessionId;

    private void UpdateManualRunControl()
    {
        UpdateManualQueueOverview();
        RunButton.Content = Jobs.SelectedItem is ExternalBackupTask ? DesktopLanguage.Text("UiCheckNow") : DesktopLanguage.Text("UiBackUpNow");
        if (Jobs.SelectedItem is ExternalBackupTask)
        {
            RunButton.IsEnabled = ready && !changingAgentConfiguration && !editorOpen && !serviceManaging && !installingUpdate
                && !trayStopping && !persisting && !jobFileTransfer && !schedulerStopping && copyVerification is null
                && activeRun is null && !manualPending && !backgroundStarting && !backgroundBusy && schedulingTask is null;
            RunButton.ToolTip = backgroundBusy || schedulingTask is not null
                ? DesktopLanguage.Text("UiTheBackgroundAgentAlreadyMonitorsThisSource")
                : DesktopLanguage.Text("UiReadExternalBackupHistoryForThisDatabase");
            return;
        }
        var selected = Jobs.SelectedItem as BackupJob;
        var queued = selected is not null && (localManualRuns.ContainsKey(selected.Id)
            || backgroundManualRuns.Values.Any(r => r.JobId == selected.Id && r.SessionId == backgroundState?.SessionId));
        RunButton.IsEnabled = ready && configurationReady && (canSave || BackgroundAcceptsManualRuns) && !changingAgentConfiguration && !editorOpen && !serviceManaging && !installingUpdate
            && !trayStopping && !persisting && !jobFileTransfer && !schedulerStopping && copyVerification is null
            && !submittingManualRun && !backgroundStarting && (!backgroundBusy || BackgroundAcceptsManualRuns)
            && selected is not null && !queued;
        RunButton.ToolTip = !ready ? DesktopLanguage.Text("UiWaitForAgentSettingsToLoad")
            : editorOpen ? DesktopLanguage.Text("UiSaveOrCloseTheWizardThenSelect")
            : selected is null ? DesktopLanguage.Text("UiSelectABackupJobInTheTable")
            : !configurationReady ? DesktopLanguage.Text("UiCheckAgentSettingsUnderSettingsConnections")
            : queued ? DesktopLanguage.Text("UiManualRunAlreadyAcceptedYouCanQueue")
            : BackgroundManualSessionLive && !BackgroundAcceptsManualRuns ? DesktopLanguage.Text("UiCheckingTheManualQueueWaitBeforeStarting")
            : copyVerification is not null ? DesktopLanguage.Text("UiWaitForTheCheckOrCancelIt")
            : backgroundStarting ? DesktopLanguage.Text("UiWaitForTheBackgroundAgentToStart")
            : serviceManaging || installingUpdate || changingAgentConfiguration || trayStopping || persisting || jobFileTransfer || schedulerStopping
                ? DesktopLanguage.Text("UiWaitForTheCurrentAgentOperationTo")
            : submittingManualRun ? DesktopLanguage.Text("UiSendingManualRequestToAgentWaitFor")
            : backgroundBusy && !BackgroundAcceptsManualRuns ? DesktopLanguage.Text("UiWaitForAgentReadinessUpdateAndRestart")
            : agentSettings?.Mode == AgentMode.Managed && !BackgroundAcceptsManualRuns ? DesktopLanguage.Text("UiClickEnableAutomaticallyToRunServerJobs")
            : DesktopLanguage.Text("UiRunTheSavedJobManuallyIfBusy");
    }

    private async Task RunManualAsync(BackupJob job)
    {
        if (agentSettings?.Mode == AgentMode.Managed && (!configurationReady || !BackgroundAcceptsManualRuns))
        { Status.Text = DesktopLanguage.Text("UiEnableAutomaticBackupsFirstServerJobsRun"); return; }
        if (backgroundBusy)
        {
            if (!BackgroundAcceptsManualRuns) return;
            submittingManualRun = true;
            UpdateRunControls();
            try
            {
                var request = await manualQueue.EnqueueAsync(backgroundState!.SessionId, job.Id);
                backgroundManualRuns[request.RequestId] = new(request.RequestId,request.SessionId,request.JobId);
                Status.Text = (DesktopLanguage.Text("UiManualRequestSentToAgent") + " ") + job.Name + DesktopLanguage.Text("UiTheJobWillWaitIfABackup");
            }
            catch (Exception error) { ReportManualRunError(error); }
            finally { submittingManualRun = false; UpdateRunControls(); }
            return;
        }
        using var cancellation = new CancellationTokenSource();
        localManualRuns.Add(job.Id, cancellation);
        manualPending = true;
        UpdateRunControls();
        if (activeRun is not null) Status.Text = (DesktopLanguage.Text("UiManualRunQueued") + " ") + job.Name;
        try { await dispatcher.ExecuteAsync(job, cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { ReportManualRunError(error); }
        finally { localManualRuns.Remove(job.Id); manualPending = localManualRuns.Count != 0; UpdateRunControls(); }
    }

    private void ReportManualRunError(Exception error)
    {
        DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, error);
        Status.Text = (DesktopLanguage.Text("UiCouldNotStartJob") + " ") + error.Message;
    }

    private async Task RefreshManualRequestsAsync()
    {
        Guid? recoveredSession = null;
        if(BackgroundManualSessionLive && backgroundState is { } state && restoredManualSession!=state.SessionId)
        {
            foreach(var request in await (ManualQueueRecoveryOverride?.Invoke(state.SessionId) ?? manualQueue.OutstandingAsync(state.SessionId))) backgroundManualRuns[request.RequestId]=request;
            recoveredSession = state.SessionId;
        }
        foreach (var request in await manualQueue.PendingAsync())
            if (request.SessionId == backgroundState?.SessionId) backgroundManualRuns.TryAdd(request.RequestId, new(request.RequestId,request.SessionId,request.JobId));
        foreach (var request in backgroundManualRuns.Values.ToArray())
        {
            LocalManualRunReceipt? receipt;
            try
            {
                receipt = await manualQueue.ReadReceiptAsync(request.RequestId);
                if (receipt is not null && (receipt.SessionId != request.SessionId || receipt.JobId != request.JobId))
                    throw new System.IO.InvalidDataException(DesktopLanguage.Text("UiConfirmationBelongsToAnotherJobOrAgent"));
            }
            catch(Exception error) when(error is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.IO.InvalidDataException)
            {
                manualReceiptWarnings.Add(request.RequestId);
                // Keep this job guarded against a duplicate click, but still refresh all other requests.
                Status.Text=DesktopLanguage.Text("UiCouldNotReadAcknowledgmentCheckHistoryBefore");
                if(backgroundState?.SessionId!=request.SessionId || !backgroundBusy
                    || backgroundState.Phase is LocalAgentPhase.Stopped or LocalAgentPhase.Faulted) backgroundManualRuns.Remove(request.RequestId);
                continue;
            }
            manualReceiptWarnings.Remove(request.RequestId);
            if (receipt?.Phase == LocalManualRunPhase.Accepted) acceptedManualRequests.Add(request.RequestId);
            if (receipt is { Phase: not LocalManualRunPhase.Accepted })
            {
                backgroundManualRuns.Remove(request.RequestId);
                Status.Text = receipt.Phase == LocalManualRunPhase.Finished
                    ? DesktopLanguage.Text("UiManualRunFinishedSeeHistoryForResults") : receipt.Error;
                await RefreshHistoryAsync();
                await RefreshCopiesAsync();
            }
            else if (backgroundState?.SessionId != request.SessionId || !backgroundBusy
                || backgroundState.Phase is LocalAgentPhase.Stopped or LocalAgentPhase.Faulted)
            {
                backgroundManualRuns.Remove(request.RequestId);
                Status.Text = DesktopLanguage.Text("UiAgentSessionEndedCheckHistoryBeforeRetrying");
            }
        }
        manualReceiptWarnings.IntersectWith(backgroundManualRuns.Keys);
        acceptedManualRequests.IntersectWith(backgroundManualRuns.Keys);
        if (recoveredSession is { } session) restoredManualSession = session;
        UpdateManualRunControl();
    }

    private void CancelQueuedManualRuns()
    {
        foreach (var cancellation in localManualRuns.Values.ToArray()) cancellation.Cancel();
    }
}
