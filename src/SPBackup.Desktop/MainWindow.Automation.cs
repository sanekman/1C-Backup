using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private const string ServiceStartFailureText = "Не удалось запустить службу. Выполните резервное копирование вручную.";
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
        if (!ready) { ShowAutomationNotice("Проверка состояния…", ""); return; }
        if (!configurationReady) { ShowAutomationNotice("Настройки требуют внимания. Откройте «Настройки → Подключения».", "Работа заданий пока не подтверждена."); return; }
        var observation = new AutomationObservation(DateTimeOffset.UtcNow, backgroundBusy, backgroundState,
            schedulingTask is not null, schedulerStopping || trayStopping, backgroundStarting, automationService, automationReadFailed, activeRun is not null);
        if (agentSettings?.Mode == AgentMode.Managed)
        {
            var live = backgroundBusy && BackgroundExecutionMatchesMode
                && backgroundState is { Phase: LocalAgentPhase.Running, RunsSchedules: true }
                && DateTimeOffset.UtcNow - backgroundState.UpdatedUtc < TimeSpan.FromSeconds(10);
            var revision = managedRevision is null ? "Ожидается первая конфигурация с сервера."
                : jobs.Count == 0 ? $"Ревизия {managedRevision}: сервер ещё не назначил заданий."
                : $"Ревизия {managedRevision} · заданий: {jobs.Count}. Настройки меняются в панели сервера.";
            if (BackupAutomationReadiness.DetermineExecution(observation) == AutomationExecution.ServiceStartFailed)
            {
                ShowAutomationNotice(ServiceStartFailureText, revision);
                BackgroundStatus.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
                return;
            }
            var message = automationReadFailed ? "Не удалось проверить агент. Работа заданий пока не подтверждена."
                : backgroundStarting || automationService == AutomationService.Starting ? "Агент подключается к серверу…"
                : backgroundBusy && !BackgroundExecutionMatchesMode ? "Работает агент с другим режимом. Остановите и включите его снова."
                : backgroundState?.Phase == LocalAgentPhase.Faulted ? "Агент остановлен с ошибкой. Откройте историю и включите его снова."
                : live ? automationService == AutomationService.Running
                    ? "Служба выполняет задания с сервера после закрытия окна."
                    : "Фоновый агент выполняет задания с сервера после закрытия окна."
                : "Серверный режим настроен. Включите автоматическое копирование в «Фоновой работе».";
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
        return enabled == 0 ? "" : $"Наблюдений включено: {enabled}. Для опроса нужен работающий агент или служба.";
    }

    private void ShowAutomationNotice(string message, string detail, string? warning = null)
    {
        automationHasWarning = !string.IsNullOrWhiteSpace(warning);
        BackgroundStatus.Text = message;
        NextAutomaticRun.Text = automationHasWarning ? "Сообщение агента: " + warning : detail;
        UpdateAutomationLayout();
        BackgroundStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        NextAutomaticRun.SetResourceReference(TextBlock.ForegroundProperty, automationHasWarning ? "WarningBrush" : "MutedBrush");
        var observations = ObservationAutomationNote();
        if (observations.Length > 0) NextAutomaticRun.Text += (detail.Length > 0 ? " · " : "") + observations;
        BackgroundStatus.ToolTip = NextAutomaticRun.ToolTip = message + "\n" + detail
            + (automationHasWarning ? "\nСообщение агента: " + warning : "") + "\n" + observations;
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
                "Служба запущена. Резервные копии создаются по расписанию в автоматическом режиме.",
            AutomationExecution.Service => "Служба запущена.",
            AutomationExecution.Background => autostartUnknown ? "Фоновый агент работает после закрытия окна. Автозапуск проверить не удалось."
                : autostart ? "Фоновый агент работает после закрытия окна. Автозапуск при входе включён."
                : "Фоновый агент работает после закрытия окна. Автозапуск этой копии выключен.",
            AutomationExecution.Window => TrayVisible
                ? "Расписание работает, пока запущена программа. Закрытие окна сворачивает её в трей."
                : "Расписание работает, пока запущена программа.",
            AutomationExecution.Starting => "Автоматическое копирование включается…",
            AutomationExecution.Stopping => "Копирование останавливается…",
            AutomationExecution.OneRun => "Идёт разовая копия. Расписание не включено.",
            AutomationExecution.Busy => "Профиль занят. Работа расписания пока не подтверждена.",
            AutomationExecution.ServiceStartFailed => ServiceStartFailureText,
            AutomationExecution.ServiceNotReady => "Служба запущена, но агент ещё не подтвердил готовность.",
            AutomationExecution.Faulted => "Агент остановлен с ошибкой. Откройте историю и включите его снова.",
            AutomationExecution.Unavailable => "Не удалось проверить агент. Работа расписания не подтверждена.",
            _ when stoppedService => "Служба остановлена. Выполните резервное копирование вручную.",
            _ when observation.Service == AutomationService.OtherProfile => "Служба настроена для другого профиля. Проверьте «Фоновая работа».",
            _ when observation.Service == AutomationService.Unavailable => "Не удалось проверить службу. Откройте «Фоновая работа».",
            _ => "Расписание выключено. Управление в разделе «Фоновая работа»."
        };
        if (state.ScheduleRunning && count == 0) label += " Заданий по расписанию нет.";
        BackgroundStatus.Text = label;
        BackgroundStatus.SetResourceReference(TextBlock.ForegroundProperty,
            state.Execution == AutomationExecution.ServiceStartFailed ? "ErrorBrush"
                : stoppedService ? "WarningBrush"
                : state.ScheduleRunning && count > 0 && state.Plan.InvalidJobs == 0 ? "SuccessBrush" : "TextBrush");
        var next = state.Plan.NextRunUtc is { } time
            ? $"По расписанию: {time.ToLocalTime():dd.MM HH:mm} — {state.Plan.NextJobName}"
            : state.Plan.StartupJobs > 0 ? $"При запуске системы: {state.Plan.StartupJobs} заданий."
            : state.Plan.DisabledJobs > 0 ? $"Расписания заданий выключены: {state.Plan.DisabledJobs}."
            : "Задания можно запускать вручную.";
        if (state.Plan.InvalidJobs > 0) next = $"Проверьте расписание: {state.Plan.InvalidJobs} заданий с ошибкой.";
        if (state.Execution == AutomationExecution.ServiceStartFailed)
            next = "Повторный запуск службы доступен в разделе «Фоновая работа».";
        var detail = label + "\n" + next;
        if (state.Plan.StartupJobs > 0 && state.Plan.NextRunUtc is not null)
            detail += $"\nПри запуске системы: ещё {state.Plan.StartupJobs} заданий.";
        if (state.Execution == AutomationExecution.Service) detail += "\nСлужба работает до входа в Windows и после закрытия программы.";
        if (state.Execution == AutomationExecution.Background)
            detail += autostartUnknown ? "\nНе удалось проверить автозапуск при входе в Windows."
                : autostart ? "\nПосле перезагрузки агент запустится при входе этого пользователя. До входа нужна служба Windows."
                : "\nПосле перезагрузки агент нужно включить снова. Для запуска при входе настройте автозапуск; до входа — службу Windows.";
        if (state.Execution == AutomationExecution.Window) detail += "\nПри полном выходе расписание остановится. Сворачивание в трей его не выключает.";
        detail += "\nВремя местное. Компьютер должен быть включён и не спать. Это план запуска, а не проверка доступа к источникам и хранилищам.";
        var warning = observation.Agent?.Warning ?? observation.Agent?.Error ?? observation.Agent?.MonitoringError;
        if (state.Execution is not (AutomationExecution.Background or AutomationExecution.Service or AutomationExecution.Faulted or AutomationExecution.OneRun)) warning = null;
        NextAutomaticRun.Text = next;
        automationHasWarning = !string.IsNullOrWhiteSpace(warning);
        NextAutomaticRun.SetResourceReference(TextBlock.ForegroundProperty, automationHasWarning ? "WarningBrush" : "MutedBrush");
        if (automationHasWarning)
        {
            detail += "\nПоследнее сообщение агента: " + warning;
            NextAutomaticRun.Text = "Сообщение агента: " + warning;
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
