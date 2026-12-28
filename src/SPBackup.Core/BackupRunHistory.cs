namespace SPBackup.Core;

public enum BackupRunStatus { Running, Succeeded, Failed, Cancelled, Interrupted, PartiallySucceeded }

public sealed record BackupRun(Guid RunId, Guid JobId, string JobName, DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc, BackupRunStatus Status, string WorkDirectory,
    StoredBackup? Backup = null, string? Error = null, IReadOnlyList<string>? Warnings = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ScheduledForUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? DurationMilliseconds { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal PendingWorkCleanup? PendingCleanup { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal PendingDelivery? PendingDelivery { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? NextDeliveryUtc => PendingDelivery is null || !CanRetryDelivery ? null :
        Destinations!.Max(d => d.LastRetryUtc)?.AddMinutes(5) ?? FinishedUtc?.AddMinutes(1);

    [System.Text.Json.Serialization.JsonIgnore]
    public long? TemporaryBytes
    {
        get
        {
            if (PendingCleanup is not { } cleanup) return null;
            var files = cleanup.Files.ToDictionary(f => f.Path, f => f.Length, StringComparer.OrdinalIgnoreCase);
            if (cleanup.SqlSource is { } sql) files[sql.Path] = sql.Length;
            if (PendingDelivery is { } ready) files[ready.Artifact.Location] = ready.Artifact.Length;
            return files.Values.Sum();
        }
    }

    public string? DeliveryBlockReason(BackupJob? job, string workRoot)
    {
        if (job is null) return AgentText.Get("Задание недоступно");
        if (Configuration != job.ExecutionConfiguration && (Configuration is null || job.ExecutionConfiguration is not null))
            return AgentText.Get("Ревизия изменилась");
        if (!ManagedJobBindings.Ready(job)) return AgentText.Get("Требуется доступ");
        if (PendingDelivery is null && !CleanupPending) return AgentText.Get("Только вручную");
        if (PendingDelivery?.Matches(this, job, workRoot) == false) return AgentText.Get("Настройки изменились");
        return job.Enabled ? null : AgentText.Get("Задание выключено");
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool CleanupPending => PendingCleanup is not null && Backup is not null &&
        Status is (BackupRunStatus.Succeeded or BackupRunStatus.PartiallySucceeded or BackupRunStatus.Failed or BackupRunStatus.Interrupted)
        && (Destinations is null || Destinations.All(d => d.Record is not null));

    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? NextCleanupUtc => CleanupPending
        ? (PendingCleanup!.LastAttemptUtc ?? FinishedUtc)?.AddMinutes(5) : null;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRetryDelivery => (Status == BackupRunStatus.PartiallySucceeded ||
        PendingDelivery is not null && Status is BackupRunStatus.Failed or BackupRunStatus.Interrupted)
        && Destinations is { Count: > 0 } targets && targets.Any(t => t.Record is null)
        && (PendingDelivery is not null || targets.Any(t => t.Record is not null));
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BackupConfigurationStamp? Configuration { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Monitoring.MonitoredIssue>? Issues { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DestinationResult>? Destinations { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OpenDatabaseNote => Status == BackupRunStatus.Succeeded && Error == null
        && Backup?.FileSnapshot?.IsIncomplete != true
        && (Warnings is [OneCFileArchiveExecutor.OpenDatabaseWarning]
            || Warnings is null or { Count: 0 } && Comment != null)
        && Issues?.Any(issue => issue.Code != "OneCOpenDatabase" && issue.Severity is "Error" or "Warning") != true;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasWarnings => Warnings?.Count > 0 && !OpenDatabaseNote;
    [System.Text.Json.Serialization.JsonIgnore]
    public string StatusDescription => Status switch
    {
        BackupRunStatus.Running => AgentText.Get("Выполняется"), BackupRunStatus.Succeeded => HasWarnings ? AgentText.Get("С предупреждениями") : AgentText.Get("Успешно"),
        BackupRunStatus.Cancelled => AgentText.Get("Отменено"), BackupRunStatus.Interrupted => AgentText.Get("Прервано"),
        BackupRunStatus.PartiallySucceeded => AgentText.Get("Частично"), _ => AgentText.Get("Ошибка")
    };
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Comment => Issues?.Any(issue => issue is { Code: "OneCOpenDatabase", Severity: "Info" }) == true
        ? AgentText.Get(OneCFileArchiveExecutor.OpenDatabaseComment) : null;
    [System.Text.Json.Serialization.JsonIgnore]
    public string Details => Error ?? (Warnings?.Count > 0 ? string.Join(" ", Warnings) : Comment ?? Backup?.Location ?? "");
}

/// <summary>One history instance and one executor host per local data directory.</summary>
public sealed class BackupRunHistory(string path)
{
    private readonly AgentJsonFile<List<BackupRun>> file = new(path);
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<IReadOnlyList<BackupRun>> ReadAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try { return await ReadCoreAsync(cancellationToken); }
        finally { gate.Release(); }
    }

    internal async Task<IReadOnlyList<BackupRun>?> ReadRecentForDiagnosticsAsync(int count, long maximumBytes, CancellationToken token)
    {
        await using var stream = await AtomicProfileFile.OpenReadAsync(path, token);
        if (stream is null) return [];
        AgentJsonFile<List<BackupRun>>.ValidateReadPath(path, stream);
        if (stream.Length > maximumBytes) return null;
        var recent = new PriorityQueue<BackupRun, (DateTimeOffset Time, int Order)>();
        var ids = new HashSet<Guid>();
        await foreach (var run in System.Text.Json.JsonSerializer.DeserializeAsyncEnumerable<BackupRun>(stream,
            AgentJsonFile<List<BackupRun>>.Options, token))
        {
            if (!ValidRun(run) || !ids.Add(run!.RunId)) throw new InvalidDataException(AgentText.Get("История содержит некорректные или повторяющиеся запуски."));
            var priority = (run.StartedUtc, -ids.Count);
            if (recent.Count < count) recent.Enqueue(run, priority);
            else recent.EnqueueDequeue(run, priority);
        }
        return recent.UnorderedItems.OrderByDescending(item => item.Priority).Select(item => item.Element).ToArray();
    }

    public async Task SaveAsync(BackupRun run, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var runs = await ReadCoreAsync(cancellationToken);
            runs.RemoveAll(r => r.RunId == run.RunId);
            runs.Add(run);
            Validate(runs);
            await file.WriteAsync(runs, cancellationToken);
            if (run.FinishedUtc.HasValue) await BackupNotificationQueue.CaptureAsync(path, [run], cancellationToken);
        }
        finally { gate.Release(); }
    }

    // Amend only the delivery receipt. Saving a completed run again would enqueue old notifications.
    internal async Task RecordRedeliveryAsync(Guid runId, BackupConfigurationStamp? configuration, int index, DestinationResult previous, DestinationResult result)
    {
        await gate.WaitAsync();
        try
        {
            var runs = await ReadCoreAsync(CancellationToken.None);
            var position = runs.FindIndex(item => item.RunId == runId);
            if (position < 0 || runs[position].Destinations is not { } deliveries || index >= deliveries.Count
                || deliveries[index].Record is not null || deliveries[index].Destination != previous.Destination
                || deliveries[index].RetryIdentity != previous.RetryIdentity || runs[position].Configuration != configuration)
                throw new InvalidOperationException(AgentText.Get("Запуск изменился. Обновите историю перед повтором."));
            var amended = deliveries.ToArray();
            amended[index] = result;
            runs[position] = runs[position] with { Destinations = amended, Backup = runs[position].Backup ?? result.Record?.Backup };
            await file.WriteAsync(runs, CancellationToken.None);
        }
        finally { gate.Release(); }
    }

    // Record only confirmed deletions against the exact outstanding receipt.
    internal async Task RecordRotationAsync(BackupRecord removed)
    {
        await gate.WaitAsync();
        try
        {
            var runs = await ReadCoreAsync(CancellationToken.None);
            var changed = false;
            for (var i = 0; i < runs.Count; i++)
            {
                var run = runs[i];
                if (run.JobId != removed.JobId || run.PendingCleanup is not { } cleanup ||
                    run.Destinations?.Any(d => d.Record == removed) != true) continue;
                runs[i] = run with { PendingCleanup = cleanup with
                    { RotatedReceipts = [.. cleanup.RotatedReceipts ?? [], removed.Id] } };
                changed = true;
            }
            if (changed) await file.WriteAsync(runs, CancellationToken.None);
        }
        finally { gate.Release(); }
    }

    internal async Task FinishCleanupAttemptAsync(Guid runId, bool success, DateTimeOffset now)
    {
        await gate.WaitAsync();
        try
        {
            var runs = await ReadCoreAsync(CancellationToken.None);
            var index = runs.FindIndex(run => run.RunId == runId);
            if (index < 0 || runs[index].PendingCleanup is not { } cleanup) return;
            runs[index] = success ? runs[index] with { PendingCleanup = null, PendingDelivery = null }
                : runs[index] with { PendingCleanup = cleanup with { LastAttemptUtc = now } };
            await file.WriteAsync(runs, CancellationToken.None);
        }
        finally { gate.Release(); }
    }

    public Task RecoverInterruptedAsync(CancellationToken cancellationToken = default) =>
        RecoverInterruptedCoreAsync(null, cancellationToken);

    public Task RecoverInterruptedDeliveriesAsync(IEnumerable<BackupJob> jobs, string workRoot, BackupCatalog catalog,
        IBackupStorage storage, CancellationToken cancellationToken = default)
    {
        var configured = jobs.ToDictionary(job => job.Id);
        return RecoverWithJobsAsync((run, _) => Task.FromResult(configured.GetValueOrDefault(run.JobId)),
            workRoot, catalog, storage, cancellationToken);
    }

    internal Task RecoverInterruptedDeliveriesAsync(IBackupJobSource source, string workRoot, BackupCatalog catalog,
        IBackupStorage storage, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<Guid, BackupJob>? configured = null;
        return RecoverWithJobsAsync(async (run, token) =>
        {
            if (configured is null)
            {
                try { configured = (await source.LoadAsync(token)).ToDictionary(job => job.Id); }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    DiagnosticLog.Current.Write(DiagnosticEvent.AgentWarning, DiagnosticLevel.Warning, error);
                    configured = new Dictionary<Guid, BackupJob>();
                }
            }
            return configured.GetValueOrDefault(run.JobId);
        }, workRoot, catalog, storage, cancellationToken);
    }

    private Task RecoverWithJobsAsync(Func<BackupRun, CancellationToken, Task<BackupJob?>> findJob,
        string workRoot, BackupCatalog catalog, IBackupStorage storage, CancellationToken cancellationToken) =>
        RecoverInterruptedCoreAsync(async (run, token) =>
        {
            var job = await findJob(run, token);
            return job is not null && job.ExecutionConfiguration == run.Configuration
                ? await BackupDeliveryJournal.ReconcileAsync(run, job, workRoot, catalog, storage, token) : [];
        }, cancellationToken, async (run, token) =>
        {
            var job = await findJob(run, token);
            return job is not null && await run.PendingCleanup!.RetryAsync(run, job, workRoot, catalog, storage, token);
        });

    private async Task RecoverInterruptedCoreAsync(Func<BackupRun, CancellationToken, Task<IReadOnlyList<DestinationResult>>>? reconcile,
        CancellationToken cancellationToken, Func<BackupRun, CancellationToken, Task<bool>>? cleanup = null)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var runs = await ReadCoreAsync(cancellationToken);
            var changed = false;
            var interrupted = new List<BackupRun>();
            for (var index = 0; index < runs.Count; index++)
            {
                var run = runs[index];
                // Only retry missing receipts, never re-register already recovered (possibly rotated) points.
                if (run.Status == BackupRunStatus.Interrupted && reconcile is not null
                    && run.Destinations is { Count: > 0 } prior && prior.Any(d => d.Record is null))
                {
                    var retry = await reconcile(run, cancellationToken);
                    if (retry.Count == prior.Count && retry.Where((d, i) => prior[i].Record is null && d.Record is not null).Any())
                    {
                        runs[index] = run with
                        {
                            Destinations = retry,
                            Backup = run.Backup ?? retry.First(d => d.Record is not null).Record!.Backup
                        };
                        changed = true;
                    }
                    continue;
                }
                if (run.Status != BackupRunStatus.Running) continue;
                changed = true;
                DiagnosticLog.Current.Write(DiagnosticEvent.RunInterrupted, DiagnosticLevel.Warning, jobId: run.JobId, runId: run.RunId);
                var recovered = reconcile is null ? [] : await reconcile(run, cancellationToken);
                var finished = DateTimeOffset.UtcNow;
                runs[index] = run with
                {
                    Status = BackupRunStatus.Interrupted,
                    FinishedUtc = finished < run.StartedUtc ? run.StartedUtc : finished,
                    Issues = [new("Interrupted", "Error", "Backup")],
                    Error = AgentText.Get("Предыдущее исполнение не завершилось. Проверьте рабочий каталог и результаты по хранилищам."),
                    Destinations = recovered.Count == 0 ? run.Destinations : recovered,
                    Backup = recovered.FirstOrDefault(item => item.Record is not null)?.Record?.Backup ?? run.Backup
                };
                interrupted.Add(runs[index]);
            }
            if (changed) await file.WriteAsync(runs, cancellationToken);
            if (interrupted.Count > 0) await BackupNotificationQueue.CaptureAsync(path, interrupted, cancellationToken);
            // Preserve receipts until the recovered history has been committed.
            if (cleanup is not null)
            {
                var cleaned = false;
                for (var index = 0; index < runs.Count; index++)
                {
                    var run = runs[index];
                    if (run.PendingCleanup is null || run.Status is not (BackupRunStatus.Interrupted or BackupRunStatus.PartiallySucceeded or BackupRunStatus.Succeeded or BackupRunStatus.Failed)
                        || run.Destinations?.Any(d => d.Record is null) == true) continue;
                    if (!await cleanup(run, cancellationToken)) continue;
                    runs[index] = run with { PendingCleanup = null, PendingDelivery = null };
                    cleaned = true;
                }
                if (cleaned) await file.WriteAsync(runs, cancellationToken);
            }
        }
        finally { gate.Release(); }
    }

    private async Task<List<BackupRun>> ReadCoreAsync(CancellationToken cancellationToken)
    {
        var runs = await file.ReadAsync(cancellationToken) ?? [];
        Validate(runs);
        return runs;
    }

    private static bool ValidRun(BackupRun? run) => run is not null && run.RunId != Guid.Empty && run.JobId != Guid.Empty
        && run.Configuration is not { Valid: false } && Enum.IsDefined(run.Status) && !string.IsNullOrWhiteSpace(run.WorkDirectory)
        && (run.Status == BackupRunStatus.Running) == (run.FinishedUtc is null);

    private static void Validate(List<BackupRun> runs)
    {
        if (runs.Any(run => !ValidRun(run)) || runs.Select(run => run.RunId).Distinct().Count() != runs.Count)
            throw new InvalidDataException(AgentText.Get("История содержит некорректные или повторяющиеся запуски."));
    }
}
