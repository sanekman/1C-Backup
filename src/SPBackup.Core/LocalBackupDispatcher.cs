namespace SPBackup.Core;

/// <summary>Shares one execution gate between manual runs and a restartable local schedule loop.</summary>
public sealed class LocalBackupDispatcher
{
    private readonly IBackupJobSource store;
    private readonly Func<BackupJob, CancellationToken, Task> execute;
    private readonly BackupScheduler scheduler;
    private readonly SemaphoreSlim executionGate = new(1, 1);
    private int scheduling;

    public LocalBackupDispatcher(JobStore store, Func<BackupJob, CancellationToken, Task> execute)
        : this(store, store.StartupSchedulePath, execute) { }

    public LocalBackupDispatcher(IBackupJobSource store, string startupSchedulePath, Func<BackupJob, CancellationToken, Task> execute)
    {
        this.store = store;
        this.execute = execute;
        scheduler = new(new StartupBackupSchedule(startupSchedulePath),
            new CalendarScheduleState(CalendarScheduleState.PathBesideStartupMarker(startupSchedulePath)))
            { ExecutionGate = executionGate, CurrentJobs = store };
    }

    public static bool Supports(BackupJob job) => Enum.IsDefined(job.Kind) &&
        Enum.IsDefined(job.StorageKind);

    public static async Task<IReadOnlyDictionary<Guid, MissedScheduledRun>> ReadMissedRunsAsync(
        string profileDirectory, IEnumerable<BackupJob> jobs, CancellationToken token = default) =>
        (await ReadMissedDetailsAsync(profileDirectory, jobs, token)).ToDictionary(pair => pair.Key, pair => pair.Value.Run);

    public static async Task<IReadOnlyDictionary<Guid, MissedRunDetails>> ReadMissedDetailsAsync(
        string profileDirectory, IEnumerable<BackupJob> jobs, CancellationToken token = default)
    {
        var cursors = await new CalendarScheduleState(Path.Combine(profileDirectory, "calendar-schedule.json")).ReadAsync(token);
        var result = new Dictionary<Guid, MissedRunDetails>();
        foreach (var job in jobs.Where(CalendarScheduleState.Tracks))
        {
            if (cursors.GetValueOrDefault(job.Id) is { LastMissed: { } missed } cursor
                && cursor.Schedule == CalendarScheduleState.Identity(job, BackupSchedule.ResolveTimeZone(job.TimeZoneId)))
                result[job.Id] = new(missed, cursor.LastMissedReason);
        }
        return result;
    }

    /// <summary>Resolve a manual command from the same source as the schedule, then retain its snapshot.</summary>
    public async Task ExecuteByIdAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var jobs = await store.LoadAsync(cancellationToken);
        var job = jobs.SingleOrDefault(job => job.Id == jobId)
            ?? throw new InvalidDataException(AgentText.Get("Задание не найдено в текущей конфигурации исполнителя."));
        await ExecuteAsync(job, cancellationToken);
    }

    public async Task ExecuteAsync(BackupJob job, CancellationToken cancellationToken = default)
    {
        if (!Supports(job)) throw new NotSupportedException(AgentText.Get("Неизвестный тип базы или хранилища."));
        await executionGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await execute(job, cancellationToken);
        }
        finally { executionGate.Release(); }
    }

    internal async Task<BackupRun?> ExecuteCommandAsync(Func<CancellationToken, Task<BackupJob?>> prepare,
        Func<BackupRun?> result, CancellationToken token)
    {
        await executionGate.WaitAsync(token);
        try
        {
            var job = await prepare(token);
            if (job is null) return null;
            if (!Supports(job)) throw new NotSupportedException(AgentText.Get("Неизвестный тип задания."));
            await execute(job, token);
            return result();
        }
        finally { executionGate.Release(); }
    }

    public async Task<IReadOnlyList<BackupJob>> LoadScheduledJobsAsync(CancellationToken cancellationToken = default)
    {
        var jobs = await store.LoadAsync(cancellationToken);
        var unsupported = jobs.Where(j => j.Enabled && j.ScheduleKind != ScheduleKind.Manual && !Supports(j)).ToArray();
        if (unsupported.Length != 0)
            throw new NotSupportedException(AgentText.Get("Планировщик не может исполнять эти задания: ") +
                string.Join(", ", unsupported.Select(j => j.Name)) + AgentText.Get(". Отключите их или выберите запуск только вручную."));
        return jobs;
    }

    public async Task RunScheduleAsync(Func<IReadOnlyList<ScheduledExecution>, Task> report,
        CancellationToken cancellationToken = default, TimeSpan? pollInterval = null, TimeProvider? timeProvider = null,
        Func<Exception?, Task>? reportWarning = null, LocalBackupRunner? redeliveryRunner = null,
        Action<Exception?>? deliveryWarning = null)
    {
        if (Interlocked.CompareExchange(ref scheduling, 1, 0) != 0)
            throw new InvalidOperationException(AgentText.Get("Планировщик уже запущен."));
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var retries = redeliveryRunner?.CreateRedelivery(store) is { } queue
                ? RetryLoopAsync(redeliveryRunner, queue, timeProvider ?? TimeProvider.System, deliveryWarning, lifetime.Token)
                : Task.CompletedTask;
            try
            {
                // Retain this scheduler across stop/start so an already consumed slot is not replayed.
                await scheduler.RunAsync(LoadScheduledJobsAsync, execute, report,
                    pollInterval, timeProvider, cancellationToken, reportWarning);
            }
            finally
            {
                lifetime.Cancel();
                try { await retries; }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            }
        }
        finally { Interlocked.Exchange(ref scheduling, 0); }
    }

    private async Task RetryLoopAsync(LocalBackupRunner runner, AutomaticRedelivery queue, TimeProvider clock,
        Action<Exception?>? warning, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(token))
        {
            if (!await executionGate.WaitAsync(0, token)) continue;
            try
            {
                await runner.TryWhenIdleAsync(() => queue.TryNextAsync(clock.GetUtcNow(), token), token);
                warning?.Invoke(null);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                if (warning is null) DiagnosticLog.Current.Write(DiagnosticEvent.AgentWarning, DiagnosticLevel.Warning, error);
                else warning(error);
            }
            finally { executionGate.Release(); }
        }
    }
}
