using System.Globalization;
using System.Windows;
using System.Windows.Data;
using SPBackup.Core;

namespace SPBackup.Desktop;

public sealed record JobRunOverview(IReadOnlyDictionary<Guid, BackupRun>? Runs, bool IsLoading = false)
{
    public static JobRunOverview Loading { get; } = new(null, true);
    public static JobRunOverview Unavailable { get; } = new(null, false);
    internal IReadOnlyDictionary<Guid, BackupRun> Delivered { get; init; } = new Dictionary<Guid, BackupRun>();

    public static JobRunOverview From(IEnumerable<BackupRun> runs, IEnumerable<BackupJob>? jobs = null)
    {
        var sources = jobs?.Where(job => !job.IsFileSnapshot)
            .ToDictionary(job => job.Id, BackupRecord.IdentifyDatabase);
        bool Matches(BackupRun run) => sources is null || !sources.TryGetValue(run.JobId, out var identity)
            || run.Destinations?.Any(target => target.Record?.DatabaseIdentity == identity) == true;
        var latest = new Dictionary<Guid, BackupRun>();
        var delivered = new Dictionary<Guid, BackupRun>();
        static bool Later(BackupRun a, BackupRun b) => a.StartedUtc > b.StartedUtc ||
            (a.StartedUtc == b.StartedUtc && a.RunId.CompareTo(b.RunId) > 0);
        foreach (var run in runs)
        {
            if (!latest.TryGetValue(run.JobId, out var last) || Later(run, last)) latest[run.JobId] = run;
            if (run.FinishedUtc is null || !Matches(run) ||
                (run.Destinations is { } targets ? !targets.Any(t => t.Record is not null) : run.Backup is null)) continue;
            if (!delivered.TryGetValue(run.JobId, out var prior) || run.FinishedUtc > prior.FinishedUtc ||
                (run.FinishedUtc == prior.FinishedUtc && Later(run, prior))) delivered[run.JobId] = run;
        }
        return new(latest) { Delivered = delivered };
    }

    internal static string DeliveryTime(BackupRun run)
    {
        if (!RunDiagnosis.Recovered(run)) return "";
        var confirmed = run.Destinations!.Max(d => d.RedeliveredUtc);
        return $"Копия от {run.StartedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss} подтверждена во всех хранилищах после повтора {confirmed?.ToLocalTime():dd.MM.yyyy HH:mm:ss}.";
    }

    internal static string Timing(BackupRun run)
    {
        var lines = new List<string>();
        if (run.ScheduledForUtc is { } scheduled)
            lines.Add($"План · {scheduled.ToLocalTime():dd.MM.yyyy HH:mm:ss}  Фактическое начало · {run.StartedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss}");
        if (RunDiagnosis.Recovered(run)) lines.Add(DeliveryTime(run));
        return string.Join("\n", lines);
    }

    internal static string DestinationDetails(DestinationResult target) => target.Destination + " — "
        + (target.Record is { } saved ? "Сохранено · " + saved.Backup.Location
            : "Доставка не подтверждена" + (string.IsNullOrWhiteSpace(target.Error) ? "" : " · " + target.Error))
        + (target.RetryError is { } retryError ? $" · Ошибка повтора {target.LastRetryUtc?.ToLocalTime():dd.MM HH:mm}: {retryError}" : "")
        + (target.RedeliveredUtc is { } retried ? $" · Повторная доставка {retried.ToLocalTime():dd.MM.yyyy HH:mm:ss}" : "")
        + (target.Warnings is { Count: > 0 } warnings ? " · " + string.Join(" · ", warnings) : "");
}

public sealed record JobRunBadge(string Label, StatusTone Tone, string Help);

public sealed class JobRunOverviewConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (parameter is "copy")
        {
            if (values.Length != 2 || values[0] is not BackupJob copyJob || values[1] is not JobRunOverview copyOverview)
                return new JobRunBadge("—", StatusTone.Neutral, "");
            if (copyOverview.IsLoading || copyOverview.Runs is null)
                return new JobRunBadge(copyOverview.IsLoading ? "Загрузка…" : "Нет данных", StatusTone.Neutral, "История ещё недоступна.");
            if (!copyOverview.Delivered.TryGetValue(copyJob.Id, out var delivered))
                return new JobRunBadge("—", StatusTone.Neutral, "В истории нет подтверждённой доставки для текущего источника. Прежние копии доступны в разделе «Резервные копии».");
            var locations = delivered.Destinations is { } targets
                ? targets.Where(target => target.Record is not null).Select(target => target.Record!.Backup.Location)
                : new[] { delivered.Backup!.Location };
            var date = delivered.FinishedUtc!.Value.ToLocalTime();
            return new JobRunBadge(date.ToString("dd.MM HH:mm", culture), StatusTone.Neutral,
                "Последний завершённый запуск с подтверждённой доставкой · " + date.ToString("dd.MM.yyyy HH:mm", culture)
                + "\n" + string.Join("\n", locations) + "\nНаличие файла сейчас можно проверить в разделе «Резервные копии».");
        }
        if (values.Length == 2 && values[0] is ExternalBackupTask task)
            return new JobRunBadge(task.ResultDescription, task.Poll?.Error is not null || task.Latest?.Observation.Outcome == ExternalBackupOutcome.Failed
                ? StatusTone.Error : task.FreshnessWarning ? StatusTone.Warning : task.Latest is null ? StatusTone.Neutral : StatusTone.Success, task.ResultDetails);
        var identity = values.Length == 2 && values[0] is BackupJob job ? job.Id : values.FirstOrDefault();
        if (values.Length != 2 || identity is not Guid id || values[1] is not JobRunOverview overview || overview.IsLoading)
            return new JobRunBadge("Загрузка…", StatusTone.Neutral, "Загружается история запусков.");
        if (overview.Runs is null)
            return new JobRunBadge("Нет данных", StatusTone.Warning, "Не удалось прочитать историю. Обновите её в разделе «История запусков»; прежний результат не подтверждён.");
        if (!overview.Runs.TryGetValue(id, out var run))
            return new JobRunBadge("Не запускалось", StatusTone.Neutral, "Для этого задания нет записей в истории. Создайте пробную копию, чтобы проверить настройки.");
        if (RunDiagnosis.Recovered(run))
            return new JobRunBadge("Доставлено повторно", run.HasWarnings || run.Backup?.FileSnapshot?.IsIncomplete == true
                ? StatusTone.Warning : StatusTone.Success, RunDiagnosis.Explain(run));
        var warnings = run.Status == BackupRunStatus.Succeeded && run.HasWarnings;
        var label = run.Status == BackupRunStatus.PartiallySucceeded && run.Destinations is { } destinations
            ? $"Частично · {destinations.Count(target => target.Record is not null)} из {destinations.Count}"
            : warnings ? "Предупреждения" : run.StatusDescription;
        var tone = RunResultToneConverter.Tone(run);
        var help = label + "\nНачало: " + run.StartedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", culture);
        if (run.FinishedUtc is { } finished) help += "\nЗавершение: " + finished.ToLocalTime().ToString("dd.MM.yyyy HH:mm", culture);
        if (run.Destinations is { Count: > 0 } deliveries)
            help += "\n" + string.Join("\n", deliveries.Select(JobRunOverview.DestinationDetails));
        if (RunDiagnosis.Explain(run) is { Length: > 0 } advice) help += "\n" + advice;
        if (!string.IsNullOrWhiteSpace(run.Details)) help += "\n" + run.Details;
        help += "\nВыберите задание и нажмите «Подробнее», чтобы открыть последний запуск. Проверка запуска не заменяет пробное восстановление базы.";
        return new JobRunBadge(label, tone, help);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class RunResultToneConverter : IValueConverter
{
    internal static StatusTone Tone(BackupRun run) => run.Status switch
    {
        BackupRunStatus.Succeeded => run.HasWarnings ? StatusTone.Warning : StatusTone.Success,
        BackupRunStatus.Failed => StatusTone.Error,
        BackupRunStatus.Running => StatusTone.Active,
        _ => StatusTone.Warning
    };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is BackupRun run ? Tone(run) : StatusTone.Neutral;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class JobNextRunConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.FirstOrDefault() is ExternalBackupTask task)
            return task.Enabled ? task.ScheduleDescription : "Выключен";
        if (values.Length != 2 || values[0] is not BackupJob job || values[1] is not DateTimeOffset now) return "—";
        if (job.ScheduleKind == ScheduleKind.Manual) return "Вручную";
        if (!job.Enabled) return "Выключен";
        if (job.ScheduleKind == ScheduleKind.SystemStartup) return "При запуске";
        try { return BackupSchedule.NextRun(job, now)?.ToLocalTime().ToString("dd.MM HH:mm", culture) ?? "—"; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return "Проверьте план"; }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public partial class MainWindow
{
    public static readonly DependencyProperty JobScheduleTimeProperty = DependencyProperty.Register(
        nameof(JobScheduleTime), typeof(DateTimeOffset), typeof(MainWindow), new PropertyMetadata(default(DateTimeOffset)));

    public DateTimeOffset JobScheduleTime
    {
        get => (DateTimeOffset)GetValue(JobScheduleTimeProperty);
        private set => SetValue(JobScheduleTimeProperty, value);
    }

    private void UpdateJobScheduleTime()
    {
        var now = DateTimeOffset.UtcNow;
        var minute = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute));
        if (JobScheduleTime != minute) JobScheduleTime = minute;
    }

    public static readonly DependencyProperty LatestJobRunsProperty = DependencyProperty.Register(
        nameof(LatestJobRuns), typeof(JobRunOverview), typeof(MainWindow), new PropertyMetadata(JobRunOverview.Loading));
    public JobRunOverview LatestJobRuns
    {
        get => (JobRunOverview)GetValue(LatestJobRunsProperty);
        set => SetValue(LatestJobRunsProperty, value);
    }
}
