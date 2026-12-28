namespace SPBackup.Core;

/// <summary>Serializes runs and records failures before returning them to the desktop or service.</summary>
public sealed class LocalBackupRunner(IBackupExecutor executor, BackupCompletion completion,
    BackupRunHistory history, string workRoot, Func<BackupJob, WebDavClient>? webDavClientFactory = null, DiagnosticLog? diagnosticLog = null, Action<BackupProgressSnapshot>? progress = null,
    Func<IBackupExecutor, IBackupExecutor>? fileAccessWrapper = null, TimeProvider? timeProvider = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    internal bool TrackDelivery { get; init; } = OperatingSystem.IsWindows();

    internal AutomaticRedelivery? CreateRedelivery(IBackupJobSource source)
    {
        if (!TrackDelivery) return null;
        var passwords = completion.Passwords;
        if (passwords is null && OperatingSystem.IsWindows()) passwords = new WindowsArchivePasswordStore();
        if (passwords is null) return null;
        var retry = new BackupRedelivery(completion.Storage, completion.Catalog, history, passwords);
        return new AutomaticRedelivery(source, history, retry, workRoot);
    }

    internal async Task<T?> TryWhenIdleAsync<T>(Func<Task<T>> prepare, CancellationToken token) where T : class?
    {
        if (!await gate.WaitAsync(0, token)) return null;
        try { return await prepare(); }
        finally { gate.Release(); }
    }

    public async Task<BackupRun> RunAsync(BackupJob job, CancellationToken cancellationToken = default)
    {
        var errors = job.Validate();
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" ", errors));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var id = Guid.NewGuid();
            using var progressScope = BackupProgressContext.Begin(job, id, progress);
            var log = diagnosticLog ?? DiagnosticLog.Current;
            using var diagnosticScope = DiagnosticLog.Use(log, job.Id, id, job.Kind);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            log.Write(DiagnosticEvent.RunStarted, values: new(Count: job.StorageJobs.Count));
            var work = Path.Combine(Path.GetFullPath(job.TemporaryDirectory ?? workRoot), id.ToString("N"));
            var warnings = new List<string>();
            using var issues = BackupRunIssueContext.Begin();
            var issueStage = "WorkDirectory";
            using var warningScope = BackupWarningContext.Begin(warnings.Add);
            var run = new BackupRun(id, job.Id, job.Name, (timeProvider ?? TimeProvider.System).GetUtcNow(), null, BackupRunStatus.Running, work)
            { Warnings = warnings, Configuration = job.ExecutionConfiguration, ScheduledForUtc = job.ScheduledForUtc };
            // A corrupt or unwritable history prevents starting an untracked operation.
            try { await history.SaveAsync(run, cancellationToken); }
            catch (Exception ex) { log.Write(DiagnosticEvent.RunFailed, DiagnosticLevel.Error, ex); throw; }
            try
            {
                if (!ManagedJobBindings.Ready(job))
                    throw new InvalidOperationException(AgentText.Get("Не задан защищённый доступ серверного задания. В Windows-программе выберите задание и нажмите «Доступ…». После изменения источника или хранилищ задайте доступ заново."));
                Directory.CreateDirectory(work);
                FileBackupPaths.RejectReparse(work);
                await BackupDiskSpace.CheckWorkAsync(work, job, completion.Catalog, warnings, cancellationToken);
                log.Write(DiagnosticEvent.SourcePreparationStarted);
                BackupProgressContext.Report(BackupStage.PreparingStorage);
                issueStage = "Storage";
                await completion.PrepareAsync(job, cancellationToken);
                log.Write(DiagnosticEvent.SourcePreparationCompleted);
                var fileSnapshots = new FileBackupSnapshotStore(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(workRoot))!, "file-snapshots"));
                IBackupExecutor selectedExecutor = job.Kind switch
                {
                    DatabaseKind.FilesAndFolders => fileAccessWrapper?.Invoke(new FileFolderBackupExecutor(completion.Catalog, fileSnapshots, completion.Passwords, timeProvider: timeProvider, recoveryStorage: completion.Storage))
                        ?? new FileFolderBackupExecutor(completion.Catalog, fileSnapshots, completion.Passwords, timeProvider: timeProvider, recoveryStorage: completion.Storage),
                    DatabaseKind.WebDav => new WebDavBackupExecutor(completion.Catalog, fileSnapshots, completion.Passwords, webDavClientFactory, timeProvider, completion.Storage),
                    _ => executor
                };
                log.Write(DiagnosticEvent.BackupCreationStarted);
                BackupProgressContext.Report(BackupStage.ConnectingSource);
                BackupProgressContext.Report(BackupStage.CreatingBackup);
                issueStage = "Source";
                var dump = await selectedExecutor.CreateAsync(job, work, cancellationToken);
                log.Write(DiagnosticEvent.BackupCreationCompleted, values: new(Bytes: new FileInfo(dump).Length));
                FileBackupManifest? fileManifest = null;
                if (job.IsFileSnapshot)
                    fileManifest = await FileBackupZip.ReadManifestAsync(dump,
                        await ArchivePasswords.ResolveAsync(job.ArchivePasswordKey, completion.Passwords, cancellationToken), cancellationToken);
                log.Write(DiagnosticEvent.BackupDeliveryStarted);
                if (fileManifest?.SkippedPaths is { Count: > 0 } skipped)
                {
                    log.Write(DiagnosticEvent.SourceItemsSkipped, DiagnosticLevel.Warning, values: new(Count: skipped.Count));
                    BackupRunIssueContext.Report("SourceIncomplete", "Source");
                    warnings.Add(AgentText.Get("Копия неполная: не удалось прочитать файлов / папок: ") + skipped.Count + ".");
                    if (fileManifest.ParentSnapshotId is not null)
                        warnings.Add(AgentText.Get("Для пропущенных файлов сохранены последние доступные версии из предыдущих архивов, если они были скопированы ранее. Полные и инкрементные копии продолжаются по заданному плану."));
                    warnings.AddRange(skipped.Take(100).Select(path => AgentText.Get("Не удалось скопировать (недоступен, занят, изменился или ошибка чтения): ") + path));
                    if (skipped.Count > 100) warnings.Add(AgentText.Get("Полный список пропусков: onec-backup-manifest.json внутри архива."));
                }
                issueStage = "Storage";
                run = run with { PendingCleanup = PendingWorkCleanup.Capture(job, work, dump) };
                BackupDeliveryJournal.Prepare(work, id);
                var completedUtc = (timeProvider ?? TimeProvider.System).GetUtcNow();
                async Task<PendingDelivery> TrackAsync(PreparedBackup prepared)
                {
                    var pending = await PendingDelivery.CaptureAsync(job, prepared, completedUtc, cancellationToken);
                    var tracked = run with
                    {
                        PendingDelivery = pending,
                        Destinations = job.StorageJobs.Select(t => new DestinationResult(
                            BackupDeliveryJournal.Describe(t), null, AgentText.Get("Доставка не подтверждена."))
                            { RetryIdentity = BackupRedelivery.Identity(t) }).ToArray()
                    };
                    await history.SaveAsync(tracked, cancellationToken);
                    run = tracked;
                    return pending;
                }
                if (!TrackDelivery) await history.SaveAsync(run, cancellationToken);
                if (job.AdditionalDestinations?.Count > 0)
                {
                    var completed = await completion.CompleteManyAsync(job, dump, Path.Combine(work, "archive"),
                        completedUtc, cancellationToken, id, TrackDelivery ? TrackAsync : null, TrackDelivery ? history : null);
                    var copies = completed.Destinations.Where(result => result.Record is not null).ToArray();
                    var failures = completed.Destinations.Where(result => result.Error is not null).ToArray();
                    warnings.AddRange(completed.Destinations.SelectMany(result => (result.Warnings ?? [])
                        .Select(warning => result.Destination + ": " + warning)));
                    run = run with
                    {
                        Status = completed.Cancelled ? BackupRunStatus.Cancelled : failures.Length == 0 ? BackupRunStatus.Succeeded
                            : copies.Length == 0 ? BackupRunStatus.Failed : BackupRunStatus.PartiallySucceeded,
                        Backup = copies.FirstOrDefault()?.Record?.Backup, Destinations = completed.Destinations,
                        Error = completed.Cancelled ? AgentText.Get("Операция отменена. Доставленные копии сохранены; рабочие файлы оставлены.")
                            : failures.Length == 0 ? null : string.Join("\n", failures.Select(result => result.Destination + ": " + result.Error))
                    };
                }
                else
                {
                    var completed = await completion.CompleteAsync(job, dump, Path.Combine(work, "archive"),
                        completedUtc, cancellationToken, id, TrackDelivery ? TrackAsync : null, TrackDelivery ? history : null);
                    warnings.AddRange(completed.Retention.Failures.Select(f => AgentText.Get("Очистка: ") + f.Error.Message));
                    warnings.AddRange(completed.Retention.Warnings);
                    run = run with { Status = BackupRunStatus.Succeeded, Backup = completed.Record.Backup, Destinations = null };
                }
                if (run.Status == BackupRunStatus.Succeeded) run = run with { PendingDelivery = null };
                if (fileManifest is not null && run.Backup is not null)
                {
                    try { await fileSnapshots.SaveAsync(job.Id, fileManifest, CancellationToken.None); }
                    catch (Exception ex) { log.Write(DiagnosticEvent.SnapshotCacheFailed, DiagnosticLevel.Warning, ex); BackupRunIssueContext.Report("SnapshotIndexNotSaved", "SnapshotIndex"); warnings.Add(AgentText.Get("Индекс инкрементной копии не сохранён. При следующем запуске программа попробует восстановить его по проверенным архивам в хранилищах задания: ") + ex.Message); }
                }
                if (run.Status == BackupRunStatus.Succeeded && !cancellationToken.IsCancellationRequested
                    && run.PendingCleanup.TryRemove(run, job, workRoot, log, warnings))
                    run = run with { PendingCleanup = null };
                run = run with { Warnings = warnings };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { log.Write(DiagnosticEvent.RunCancelled); BackupRunIssueContext.Report("Cancelled", "Backup"); run = run with { Status = BackupRunStatus.Cancelled, Error = AgentText.Get("Операция отменена. Рабочие файлы сохранены.") }; }
            catch (Exception ex)
            { log.Write(DiagnosticEvent.RunFailed, DiagnosticLevel.Error, ex); BackupRunIssueContext.Report(ex, issueStage, "Error", issueStage == "Storage" && job.AdditionalDestinations?.Count is not > 0 ? 0 : null); run = run with { Status = BackupRunStatus.Failed, Error = ex.Message }; }
            run = run with
            {
                FinishedUtc = (timeProvider ?? TimeProvider.System).GetUtcNow(),
                DurationMilliseconds = clock.ElapsedMilliseconds,
                Issues = issues.Snapshot()
            };
            if (run.Status != BackupRunStatus.Succeeded && Directory.Exists(work))
                log.Write(DiagnosticEvent.WorkRetained, outcome: run.Status,
                    values: new(Count: run.Destinations?.Count(d => d.Record is null)));
            // Cancellation must not discard the terminal report.
            try { await history.SaveAsync(run, CancellationToken.None); }
            catch (Exception ex) { log.Write(DiagnosticEvent.RunFailed, DiagnosticLevel.Error, ex); throw; }
            log.Write(DiagnosticEvent.RunFinished, run.Status is BackupRunStatus.Failed or BackupRunStatus.PartiallySucceeded ? DiagnosticLevel.Error : run.Warnings?.Count > 0 ? DiagnosticLevel.Warning : DiagnosticLevel.Info,
                outcome: run.Status, values: new(Count: run.Warnings?.Count ?? 0, Bytes: run.Backup?.Length, Milliseconds: run.DurationMilliseconds));
            BackupProgressContext.Report(run.Status switch { BackupRunStatus.Succeeded => BackupStage.Completed, BackupRunStatus.Cancelled => BackupStage.Cancelled, BackupRunStatus.PartiallySucceeded => BackupStage.PartiallySucceeded, _ => BackupStage.Failed });
            if (run.Status == BackupRunStatus.Succeeded)
            {
                try { BackupDeliveryJournal.Remove(work, id, job.StorageJobs.Count); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { log.Write(DiagnosticEvent.WorkCleanupFailed, DiagnosticLevel.Warning, ex); }
            }
            return run;
        }
        finally { gate.Release(); }
    }
}
