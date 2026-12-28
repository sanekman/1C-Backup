using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private static string ServiceStartFailureText => DesktopLanguage.Text("UiServiceStartFailed");
    private bool automationHasWarning;
    private bool automationReadFailed;
    private AutomationService automationService;
    private bool automationAutostart;
    private bool automationAutostartUnknown;
    private DateTimeOffset automationPlanAt;
    private BackupJob[] automationPlanJobs = [];
    private AutomaticBackupPlan? automationPlan;

    private void AutomationWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateAutomationLayout();
        UpdateDeliveryProgressHeight();
    }

    private void UpdateAutomationLayout()
    {
        if (NextAutomaticRun is null || BackgroundStatus is null) return;
        if (CopyRail is not null) CopyRail.Visibility = ActualWidth >= 1024 ? Visibility.Visible : Visibility.Collapsed;
        var jobsPage = JobsView?.Visibility == Visibility.Visible;
        var backgroundPage = AgentView?.Visibility == Visibility.Visible
            && BackgroundSettingsSection?.Visibility == Visibility.Visible;
        var showActions = jobsPage || backgroundPage;
        AutomationActions.Visibility = showActions ? Visibility.Visible : Visibility.Collapsed;
        AutomationHeading.Visibility = jobsPage && ActualHeight >= 650 ? Visibility.Visible : Visibility.Collapsed;
        var compact = !showActions || ActualHeight < 650 && editorOpen;
        NextAutomaticRun.Visibility = compact && !automationHasWarning ? Visibility.Collapsed : Visibility.Visible;
        BackgroundStatus.TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap;
        BackgroundStatus.TextTrimming = compact ? TextTrimming.CharacterEllipsis : TextTrimming.None;
    }

    private void UpdateAutomationOverview()
    {
        if (NextAutomaticRun is null) return;
        UpdateAutomationLayout();
        if (!ready) { ShowAutomationNotice(DesktopLanguage.Text("UiCheckingStatus"), ""); return; }
        if (!configurationReady) { ShowAutomationNotice(DesktopLanguage.Text("UiReviewSettingsConnections"), DesktopLanguage.Text("UiJobExecutionUnconfirmed")); return; }
        var observation = new AutomationObservation(DateTimeOffset.UtcNow, backgroundBusy, backgroundState,
            schedulingTask is not null, schedulerStopping || trayStopping, backgroundStarting, automationService, automationReadFailed, activeRun is not null);
        if (agentSettings?.Mode == AgentMode.Managed)
        {
            var live = backgroundBusy && BackgroundExecutionMatchesMode
                && backgroundState is { Phase: LocalAgentPhase.Running, RunsSchedules: true }
                && DateTimeOffset.UtcNow - backgroundState.UpdatedUtc < TimeSpan.FromSeconds(10);
            var revision = managedRevision is null ? DesktopLanguage.Text("UiWaitingForInitialServerConfiguration")
                : jobs.Count == 0 ? string.Format(DesktopLanguage.Text("UiRevisionNoJobsAssignedYet"), managedRevision)
                : string.Format(DesktopLanguage.Text("UiRevisionJobsEditSettingsOnTheServer"), managedRevision, jobs.Count);
            if (BackupAutomationReadiness.DetermineExecution(observation) == AutomationExecution.ServiceStartFailed)
            {
                ShowAutomationNotice(ServiceStartFailureText, revision);
                BackgroundStatus.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
                return;
            }
            var message = automationReadFailed ? DesktopLanguage.Text("UiCannotCheckAgentJobExecutionUnconfirmed")
                : backgroundStarting || automationService == AutomationService.Starting ? DesktopLanguage.Text("UiAgentConnectingToServer")
                : backgroundBusy && !BackgroundExecutionMatchesMode ? DesktopLanguage.Text("UiAgentRunningInAnotherModeStopAnd")
                : backgroundState?.Phase == LocalAgentPhase.Faulted ? DesktopLanguage.Text("UiAgentStoppedWithAnErrorCheckHistory")
                : live ? automationService == AutomationService.Running
                    ? DesktopLanguage.Text("UiTheServiceRunsServerJobsAfterThe")
                    : DesktopLanguage.Text("UiTheBackgroundAgentRunsServerJobsAfter")
                : DesktopLanguage.Text("UiServerModeConfiguredEnableAutomaticBackupsIn");
            ShowAutomationNotice(message, revision, live ? backgroundState?.Warning : null);
            return;
        }
        if (automationPlan is null || observation.Now < automationPlanAt || observation.Now - automationPlanAt >= TimeSpan.FromSeconds(2)
            || jobs.Count != automationPlanJobs.Length || !jobs.Select((job, index) => ReferenceEquals(job, automationPlanJobs[index])).All(same => same))
        {
            automationPlan = BackupAutomationReadiness.Evaluate(jobs, observation).Plan;
            automationPlanJobs = jobs.ToArray(); automationPlanAt = observation.Now;
        }
        ApplyAutomationOverview(new(BackupAutomationReadiness.DetermineExecution(observation), automationPlan), observation,
            automationAutostart, automationAutostartUnknown);
    }

    private string ObservationAutomationNote()
    {
        var enabled = observationTasks.Count(task => task.Enabled);
        return enabled == 0 ? "" : string.Format(DesktopLanguage.Text("UiActiveMonitorsPollingRequiresARunningAgent"), enabled);
    }

    private void ShowAutomationNotice(string message, string detail, string? warning = null)
    {
        automationHasWarning = !string.IsNullOrWhiteSpace(warning);
        BackgroundStatus.Text = message;
        NextAutomaticRun.Text = automationHasWarning ? (DesktopLanguage.Text("UiAgentMessage") + " ") + warning : detail;
        UpdateAutomationLayout();
        BackgroundStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        NextAutomaticRun.SetResourceReference(TextBlock.ForegroundProperty, automationHasWarning ? "WarningBrush" : "MutedBrush");
        var observations = ObservationAutomationNote();
        if (observations.Length > 0) NextAutomaticRun.Text += (detail.Length > 0 ? " · " : "") + observations;
        BackgroundStatus.ToolTip = NextAutomaticRun.ToolTip = message + "\n" + detail
            + (automationHasWarning ? ("\n" + DesktopLanguage.Text("UiAgentMessage") + " ") + warning : "") + "\n" + observations;
    }

    internal void RenderAutomationOverview(IReadOnlyList<BackupJob> source, AutomationObservation observation, bool autostart, bool autostartUnknown = false)
    {
        ApplyAutomationOverview(BackupAutomationReadiness.Evaluate(source, observation), observation, autostart, autostartUnknown);
    }

    private void ApplyAutomationOverview(BackupAutomationReadiness state, AutomationObservation observation, bool autostart, bool autostartUnknown)
    {
        var count = state.Plan.TimedJobs + state.Plan.StartupJobs;
        var stoppedService = state.Execution == AutomationExecution.Off && observation.Service == AutomationService.Stopped;
        var label = state.Execution switch {
            AutomationExecution.Service when count > 0 =>
                (string)FindResource("UiServiceScheduled"),
            AutomationExecution.Service => (string)FindResource("UiServiceRunning"),
            AutomationExecution.Background => autostartUnknown ? DesktopLanguage.Text("UiTheAgentKeepsRunningAfterTheWindow3")
                : autostart ? DesktopLanguage.Text("UiTheAgentKeepsRunningAfterTheWindow")
                : DesktopLanguage.Text("UiTheAgentKeepsRunningAfterTheWindow2"),
            AutomationExecution.Window => TrayVisible
                ? DesktopLanguage.Text("UiSchedulingWorksWhileSpBackupRunsClosing")
                : DesktopLanguage.Text("UiSchedulingWorksWhileSpBackupRuns"),
            AutomationExecution.Starting => DesktopLanguage.Text("UiEnablingAutomaticBackups"),
            AutomationExecution.Stopping => DesktopLanguage.Text("UiStoppingBackup"),
            AutomationExecution.OneRun => DesktopLanguage.Text("UiOneTimeBackupRunningSchedulingDisabled"),
            AutomationExecution.Busy => DesktopLanguage.Text("UiProfileBusySchedulingUnconfirmed"),
            AutomationExecution.ServiceStartFailed => (string)FindResource("UiServiceStartFailed"),
            AutomationExecution.ServiceNotReady => DesktopLanguage.Text("UiServiceRunningWaitingForTheAgentTo"),
            AutomationExecution.Faulted => DesktopLanguage.Text("UiAgentStoppedWithAnErrorCheckHistory"),
            AutomationExecution.Unavailable => DesktopLanguage.Text("UiCannotCheckAgentSchedulingUnconfirmed"),
            _ when stoppedService => (string)FindResource("UiServiceStopped"),
            _ when observation.Service == AutomationService.OtherProfile => DesktopLanguage.Text("UiServiceConfiguredForAnotherProfileCheckBackground"),
            _ when observation.Service == AutomationService.Unavailable => DesktopLanguage.Text("UiCannotCheckServiceOpenBackgroundSettings"),
            _ => (string)FindResource("UiScheduleDisabled")
        };
        if (state.ScheduleRunning && count == 0) label += " " + (string)FindResource("UiScheduleEmpty");
        BackgroundStatus.Text = label;
        BackgroundStatus.SetResourceReference(TextBlock.ForegroundProperty,
            state.Execution == AutomationExecution.ServiceStartFailed ? "ErrorBrush"
                : stoppedService ? "WarningBrush"
                : state.ScheduleRunning && count > 0 && state.Plan.InvalidJobs == 0 ? "SuccessBrush" : "TextBrush");
        var next = state.Plan.NextRunUtc is { } time
            ? string.Format(DesktopLanguage.Text("UiScheduled2"), time.ToLocalTime(), state.Plan.NextJobName)
            : state.Plan.StartupJobs > 0 ? string.Format(DesktopLanguage.Text("UiJobsAtSystemStartup"), state.Plan.StartupJobs)
            : state.Plan.DisabledJobs > 0 ? string.Format(DesktopLanguage.Text("UiJobsWithSchedulingDisabled"), state.Plan.DisabledJobs)
            : DesktopLanguage.Text("UiYouCanRunJobsManually");
        if (state.Plan.InvalidJobs > 0) next = string.Format(DesktopLanguage.Text("UiReviewSchedulesJobsWithErrors"), state.Plan.InvalidJobs);
        if (state.Execution == AutomationExecution.ServiceStartFailed)
            next = DesktopLanguage.Text("UiRestartTheServiceInBackgroundSettings");
        var detail = label + "\n" + next;
        if (state.Plan.StartupJobs > 0 && state.Plan.NextRunUtc is not null)
            detail += ("\n" + string.Format(DesktopLanguage.Text("UiAdditionalStartupJobs"), state.Plan.StartupJobs));
        if (state.Execution == AutomationExecution.Service) detail += ("\n" + DesktopLanguage.Text("UiTheServiceRunsBeforeWindowsSignIn"));
        if (state.Execution == AutomationExecution.Background)
            detail += autostartUnknown ? ("\n" + DesktopLanguage.Text("UiCouldNotCheckStartupAtWindowsSign"))
                : autostart ? ("\n" + DesktopLanguage.Text("UiAfterRestartTheAgentStartsWhenThis"))
                : ("\n" + DesktopLanguage.Text("UiRestartTheAgentAfterRebootEnableStartup"));
        if (state.Execution == AutomationExecution.Window) detail += ("\n" + DesktopLanguage.Text("UiExitingStopsSchedulingMinimizingToTheTray"));
        detail += ("\n" + DesktopLanguage.Text("UiLocalTimeThePcMustBeOn"));
        var warning = observation.Agent?.Warning ?? observation.Agent?.Error ?? observation.Agent?.MonitoringError;
        if (state.Execution is not (AutomationExecution.Background or AutomationExecution.Service or AutomationExecution.Faulted or AutomationExecution.OneRun)) warning = null;
        NextAutomaticRun.Text = next;
        automationHasWarning = !string.IsNullOrWhiteSpace(warning);
        NextAutomaticRun.SetResourceReference(TextBlock.ForegroundProperty, automationHasWarning ? "WarningBrush" : "MutedBrush");
        if (automationHasWarning)
        {
            detail += ("\n" + DesktopLanguage.Text("UiLatestAgentMessage") + " ") + warning;
            NextAutomaticRun.Text = (DesktopLanguage.Text("UiAgentMessage") + " ") + warning;
            if (state.ScheduleRunning && state.Execution != AutomationExecution.Service)
                BackgroundStatus.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        }
        var observations = ObservationAutomationNote();
        if (observations.Length > 0)
        {
            NextAutomaticRun.Text += " · " + observations;
            detail += "\n" + observations;
        }
        BackgroundStatus.ToolTip = detail;
        NextAutomaticRun.ToolTip = detail;
        UpdateAutomationLayout();
    }
}
