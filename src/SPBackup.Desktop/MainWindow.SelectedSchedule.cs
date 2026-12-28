using System.IO;
using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private DateTimeOffset selectedScheduleAt;
    private BackupJob? selectedScheduleJob;
    private AgentMode? selectedScheduleMode;
    private JobSchedulePreview? selectedSchedulePreview;
    private Dictionary<Guid, (BackupJob Job, MissedRunDetails Missed)> missedSchedules = [];
    private DateTimeOffset missedSchedulesReadAt;
    private string? missedSchedulesProfile;
    private bool missedSchedulesReadFailed;

    private int? ReadCatchUpWindow(ScheduleKind kind) =>
        kind is ScheduleKind.Daily or ScheduleKind.Weekly && CatchUpMissedRun.IsChecked == true
            ? int.TryParse(CatchUpMinutes.Text, out var minutes) ? minutes : 0
            : null;

    private async Task RefreshMissedSchedulesAsync()
    {
        var profile = agentSettings?.Mode == AgentMode.Managed
            ? new ManagedAgentProfile(DesktopPaths.DataDirectory, agentSettings).DirectoryPath : DesktopPaths.DataDirectory;
        var now = DateTimeOffset.UtcNow;
        if (missedSchedulesProfile == profile && now >= missedSchedulesReadAt && now - missedSchedulesReadAt < TimeSpan.FromSeconds(10))
            return;
        missedSchedulesProfile = profile;
        missedSchedulesReadAt = now;
        try
        {
            var jobs = Jobs.Items.OfType<BackupJob>().ToArray();
            var statuses = await LocalBackupDispatcher.ReadMissedDetailsAsync(profile, jobs);
            missedSchedules = jobs.Where(job => statuses.ContainsKey(job.Id))
                .ToDictionary(job => job.Id, job => (job, statuses[job.Id]));
            missedSchedulesReadFailed = false;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException
            or TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            missedSchedules = [];
            missedSchedulesReadFailed = true;
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Warning, error);
        }
    }

    private void SelectedSchedule_Expanded(object sender, RoutedEventArgs e)
    { UpdateJobActionsLayout(); UpdateSelectedSchedule(); }

    private void UpdateSelectedSchedule()
    {
        if (SelectedSchedulePanel is null) return;
        var job = Jobs.SelectedItem as BackupJob;
        SelectedSchedulePanel.Visibility = job is null ? Visibility.Collapsed : Visibility.Visible;
        if (job is null) return;
        SelectedSchedulePanel.Header = job.ScheduleKind == ScheduleKind.Manual ? DesktopLanguage.Text("UiHowToRunAManualJob")
            : job.Enabled ? DesktopLanguage.Text("UiSelectedJobSchedule") : DesktopLanguage.Text("UiJobScheduleDisabled");
        EditSelectedScheduleButton.IsEnabled = EditJobButton.IsEnabled;
        EditSelectedScheduleButton.ToolTip = EditJobButton.ToolTip;
        if (!SelectedSchedulePanel.IsExpanded) return;
        var now = DateTimeOffset.UtcNow;
        if (!ReferenceEquals(job, selectedScheduleJob) || agentSettings?.Mode != selectedScheduleMode
            || selectedSchedulePreview is null || now < selectedScheduleAt || now - selectedScheduleAt >= TimeSpan.FromSeconds(30)
            || selectedSchedulePreview.Runs.Count > 0 && selectedSchedulePreview.Runs[0] <= now)
        {
            selectedSchedulePreview = JobSchedulePreview.Create(job, now, agentSettings?.Mode != AgentMode.Managed);
            selectedScheduleJob = job; selectedScheduleMode = agentSettings?.Mode; selectedScheduleAt = now;
        }
        var preview = selectedSchedulePreview;
        var lines = new List<string> { (DesktopLanguage.Text("UiJob2") + " ") + job.Name, preview.Summary };
        if (preview.Error is { } error) lines.Add(error);
        if (job.Enabled && job.ScheduleKind is ScheduleKind.Daily or ScheduleKind.Weekly)
        {
            if (missedSchedules.TryGetValue(job.Id, out var state) && ReferenceEquals(state.Job, job))
            {
                var missed = state.Missed.Run;
                lines.Add((missed.CatchUpAttempted ? (DesktopLanguage.Text("UiLateRunScheduled") + " ") : (DesktopLanguage.Text("UiMissedRun") + " "))
                    + missed.ScheduledAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm zzz")
                    + (state.Missed.Reason is { } reason ? "\n" + reason : ""));
            }
            if (missedSchedulesReadFailed) lines.Add(DesktopLanguage.Text("UiMissedRunDetailsUnavailable"));
        }
        var scheduled = historyRuns.FirstOrDefault(r => r.JobId == job.Id && r.ScheduledForUtc.HasValue);
        if (scheduled is not null)
        {
            var details = new List<string> { JobRunOverview.Timing(scheduled), (DesktopLanguage.Text("UiRunResult2") + " ") + scheduled.StatusDescription };
            if (scheduled.Destinations is { Count: > 0 } destinations)
                details.AddRange(destinations.Select(JobRunOverview.DestinationDetails));
            else if (scheduled.Backup is { } copy) details.Add((DesktopLanguage.Text("UiBackup4") + " ") + copy.Location);
            if (scheduled.Error is { } errorText) details.Add((DesktopLanguage.Text("UiOriginalError") + " ") + errorText);
            lines.Add(string.Join("\n", details));
        }
        var recentRetry = historyRuns.FirstOrDefault(r => r.JobId == job.Id && RunDiagnosis.Recovered(r));
        if (recentRetry is not null && recentRetry != scheduled)
            lines.Add(JobRunOverview.DeliveryTime(recentRetry));
        if (preview.Runs.Count > 0)
        {
            lines.Add((DesktopLanguage.Text("UiLocalTime") + " ") + TimeZoneInfo.Local.DisplayName);
            lines.AddRange(preview.Runs.Select(time => time.ToLocalTime().ToString("dd.MM.yyyy HH:mm zzz")));
        }
        lines.Add(agentSettings?.Mode == AgentMode.Managed ? (DesktopLanguage.Text("UiServerDefinedTimeZone") + " ") + preview.TimeZoneId : DesktopLanguage.Text("UiScheduleUsesThisPcSWindowsTime"));
        var execution = CurrentScheduleExecution();
        lines.Add(backgroundBusy && !BackgroundExecutionMatchesMode ? DesktopLanguage.Text("UiAgentRunningInAnotherModeStopAnd2")
            : execution switch
            {
                AutomationExecution.Service => DesktopLanguage.Text("UiWindowsServiceRunsBeforeSignIn"),
                AutomationExecution.Background => DesktopLanguage.Text("UiBackgroundAgentAfterRebootSignInOr"),
                AutomationExecution.Window => DesktopLanguage.Text("UiDesktopAppExitingStopsScheduling"),
                AutomationExecution.Starting => DesktopLanguage.Text("UiStartingAgentPleaseWait"),
                AutomationExecution.Stopping => DesktopLanguage.Text("UiAgentStoppingRunsUnconfirmed"),
                AutomationExecution.OneRun => DesktopLanguage.Text("UiOneTimeBackupRunningScheduledOperationRemains"),
                AutomationExecution.Off => DesktopLanguage.Text("UiAutomaticBackupsDisabledClickEnableAutomaticallyTo"),
                _ => DesktopLanguage.Text("UiAutomaticOperationUnconfirmedCheckAgentStatusIn")
            });
        lines.Add(DesktopLanguage.Text("UiKeepTheComputerOnAndAwakeA"));
        SelectedScheduleDetails.Text = string.Join("\n\n", lines);
    }

    private AutomationExecution CurrentScheduleExecution()
    {
        if (backgroundBusy && !BackgroundExecutionMatchesMode) return AutomationExecution.Busy;
        return BackupAutomationReadiness.DetermineExecution(new(DateTimeOffset.UtcNow, backgroundBusy, backgroundState,
            schedulingTask is not null, schedulerStopping || trayStopping, backgroundStarting, automationService, automationReadFailed, activeRun is not null));
    }

    private void EditSelectedSchedule_Click(object sender, RoutedEventArgs e)
    { if (EditSelectedScheduleButton.IsEnabled) EditJob_Click(sender, e); }
}
