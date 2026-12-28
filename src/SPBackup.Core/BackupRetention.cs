namespace SPBackup.Core;

public sealed record RetentionFailure(Guid BackupId, Exception Error);
public sealed record RetentionResult(IReadOnlyList<Guid> Deleted, IReadOnlyList<RetentionFailure> Failures)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed class BackupRetention(BackupCatalog catalog, IBackupStorage storage)
{
    internal BackupRunHistory? History { get; init; }

    public Task<RetentionResult> ApplyAsync(BackupJob job, BackupRecord newest,
        CancellationToken cancellationToken = default, int? destinationIndex = null) =>
        ApplyCoreAsync(job, newest, null, cancellationToken, destinationIndex, null);

    internal async Task<HashSet<Guid>> VerifyDeliveryAsync(BackupJob job, BackupRecord newest, CancellationToken token)
    {
        var records = await catalog.ReadAsync(token);
        ValidateNewest(job, newest, records);
        var verified = new HashSet<Guid>();
        await VerifyChainAsync(job, newest, records, verified, token);
        return verified;
    }

    internal Task<RetentionResult> ApplyVerifiedAsync(BackupJob job, BackupRecord newest, HashSet<Guid> verified,
        CancellationToken token, int destinationIndex) =>
        ApplyCoreAsync(job, newest, verified, token, destinationIndex, null);

    /// <summary>Returns the additional point retained because the current file snapshot is empty.</summary>
    public async Task<BackupRecord?> PreviewEmptySourceCleanupAsync(BackupJob job, BackupRecord emptyPoint, CancellationToken token = default)
    {
        var target = BackupCopyVerifier.GetStorageJob(emptyPoint, job);
        var records = await catalog.ReadAsync(token);
        return EmptySourceProtection(target, emptyPoint, records);
    }

    /// <summary>Applies ordinary retention in this destination after confirmation of the exact protected point.</summary>
    public Task<RetentionResult> ConfirmEmptySourceCleanupAsync(BackupJob job, BackupRecord emptyPoint,
        BackupRecord confirmedPoint, CancellationToken token = default) =>
        ApplyCoreAsync(BackupCopyVerifier.GetStorageJob(emptyPoint, job), emptyPoint, null, token, null, confirmedPoint);

    private static BackupRecord? EmptySourceProtection(BackupJob target, BackupRecord emptyPoint,
        IReadOnlyList<BackupRecord> records)
    {
        ValidateNewest(target, emptyPoint, records);
        if (emptyPoint.Backup.FileCount != 0 || emptyPoint.Backup.FileSnapshot is not { IsIncomplete: false } snapshot) return null;
        var jobRecords = records.Where(record => record.JobId == target.Id);
        var ordered = BackupPointOrder.NewestFirst(jobRecords.Where(record => record.StorageIdentity == emptyPoint.StorageIdentity), jobRecords).ToArray();
        if (ordered.FirstOrDefault() != emptyPoint || (target.Kind == DatabaseKind.FilesAndFolders
            && snapshot.SourceIdentity != FileBackupManifest.IdentifySource(target.Source, snapshot.SourceIsFile)))
            throw new InvalidDataException(AgentText.Get("Выберите последний пустой снимок текущего источника и хранилища."));
        var sameSource = ordered.Where(record => record.Backup.FileSnapshot?.SourceIdentity == snapshot.SourceIdentity);
        var previous = sameSource.Skip(1).Where(record => record.Backup.FileSnapshot is { IsIncomplete: false }).ToArray();
        var protectedPoint = previous.FirstOrDefault(record => record.Backup.FileCount != 0);
        if (protectedPoint is null || previous.Take(target.KeepLast - 1).Contains(protectedPoint)) return null;
        // A point required by any retained archive will remain even with confirmation.
        var retained = previous.Take(target.KeepLast - 1).Append(emptyPoint)
            .Concat(sameSource.Where(record => record.Backup.FileSnapshot?.IsIncomplete == true));
        return retained.Any(point => FileBackupChains.Resolve(point, sameSource).Contains(protectedPoint)) ? null : protectedPoint;
    }

    private async Task<RetentionResult> ApplyCoreAsync(BackupJob job, BackupRecord newest, HashSet<Guid>? verified,
        CancellationToken cancellationToken, int? destinationIndex, BackupRecord? confirmedPoint)
    {
        BackupProgressContext.Report(BackupStage.Retention);
        if (job.KeepLast < 1) throw new ArgumentException(AgentText.Get("Нужно сохранять хотя бы одну копию."), nameof(job));
        DiagnosticLog.Current.Write(DiagnosticEvent.RetentionStarted, jobId: job.Id, storageKind: job.StorageKind, values: new(Count: job.KeepLast));
        var identity = StorageAddress.Identity(job);
        var records = await catalog.ReadAsync(cancellationToken);
        ValidateNewest(job, newest, records);
        if (confirmedPoint is not null && EmptySourceProtection(job, newest, records) != confirmedPoint)
            throw new InvalidDataException(AgentText.Get("Защищённая точка изменилась. Откройте подтверждение очистки заново."));
        verified ??= [];
        await VerifyChainAsync(job, newest, records, verified, cancellationToken);
        // A partial source must never trigger deletion of earlier recoverable data.
        if (newest.Backup.FileSnapshot?.IsIncomplete == true)
        {
            BackupRunIssueContext.Report("RetentionSkippedIncomplete", "Retention", destinationIndex: destinationIndex);
            return new([], []) { Warnings = [AgentText.Get("Очистка пропущена: новая копия неполная. Прежние копии сохранены.")] };
        }
        var owned = records.Where(r => r.JobId == job.Id && r.StorageIdentity == identity).ToArray();
        var sourceIdentity = newest.Backup.FileSnapshot?.SourceIdentity;
        bool CountsTowardsLimit(BackupRecord record) => sourceIdentity is not null
            ? record.Backup.FileSnapshot?.SourceIdentity == sourceIdentity
            // Legacy database records have no source identity. Within this job and storage
            // they count towards retention, while a known different source stays protected.
            : newest.DatabaseIdentity is not null && record.Backup.FileSnapshot is null
                && (record.DatabaseIdentity is null || newest.DatabaseIdentity == record.DatabaseIdentity);
        var quotaRecords = owned.Where(CountsTowardsLimit);
        var preceding = BackupPointOrder.NewestFirst(quotaRecords.Where(record =>
                record.Id != newest.Id && record.Backup.FileSnapshot?.IsIncomplete != true),
                records.Where(record => record.JobId == job.Id)).ToArray();
        if (newest.Backup.FileSnapshot is not null &&
            preceding.Any(p => p.FileSequence is not null && (newest.FileSequence is null || p.FileSequence > newest.FileSequence)))
            return new([], []) { Warnings = [AgentText.Get("Очистка пропущена: в хранилище уже есть более новый снимок.")] };
        // Late receipts must not displace a more recent complete database backup.
        if (newest.Backup.FileSnapshot is null && preceding.Any(point => point.CompletedUtc > newest.CompletedUtc))
            return new([], []) { Warnings = [AgentText.Get("Очистка пропущена: в хранилище уже есть более новая копия базы.")] };
        var keep = preceding.Take(job.KeepLast - 1).Select(record => record.Id).Append(newest.Id).ToHashSet();
        // Old receipts carry no sequence. If registration and creation times disagree
        // across the cutoff, protect uncertain points until newer snapshots fill the quota.
        if (newest.FileSequence is not null)
        {
            var legacyBoundary = preceding.Where(r => r.FileSequence is null && keep.Contains(r.Id))
                .Min(r => (DateTimeOffset?)r.CompletedUtc);
            if (legacyBoundary is not null && preceding.Any(r => r.FileSequence is null &&
                !keep.Contains(r.Id) && r.CompletedUtc >= legacyBoundary))
                return new([], []) { Warnings = [AgentText.Get("Очистка отложена. Порядок создания прежних снимков неоднозначен.")] };
        }
        // An older catalog may not know the file count. Protect its latest candidate too.
        var previousWithFiles = confirmedPoint is null && newest.Backup.FileCount == 0
            ? preceding.FirstOrDefault(record => record.Backup.FileCount != 0) : null;
        if (previousWithFiles is not null) keep.Add(previousWithFiles.Id);
        var previousSources = owned.Where(record => !CountsTowardsLimit(record) && record.Id != newest.Id).ToArray();
        keep.UnionWith(previousSources.Select(record => record.Id));
        // Partial archives do not consume the successful-copy quota; removal is explicit.
        foreach (var partial in owned.Where(r => r.Backup.FileSnapshot?.IsIncomplete == true)) keep.Add(partial.Id);
        var deleted = new List<Guid>();
        var failures = new List<RetentionFailure>();
        // Keep the complete ancestry of every retained snapshot before deleting anything.
        foreach (var record in owned.Where(record => keep.Contains(record.Id) && record.Backup.FileSnapshot is not null).ToArray())
            foreach (var ancestor in FileBackupChains.Resolve(record, owned)) keep.Add(ancestor.Id);
        var partialCount = owned.Count(record => record.Backup.FileSnapshot?.IsIncomplete == true);
        var warnings = new List<string>();
        if (previousWithFiles is not null)
            warnings.Add(AgentText.Get("В новом снимке 0 файлов. Предыдущая точка сохранена."));
        if (previousSources.Length > 0)
            warnings.Add(AgentText.Format("Копии прежнего или неизвестного источника сохранены: {0}.", previousSources.Length));
        if (keep.Count - partialCount > job.KeepLast && owned.Any(record => record.Backup.FileSnapshot is not null))
        {
            BackupRunIssueContext.Report("RetentionChainPreserved", "Retention", destinationIndex: destinationIndex);
            warnings.Add(AgentText.Format("Для восстановления сохранено архивов: {0}, лимит копий: {1}. Программа удалит старые архивы автоматически, когда они больше не понадобятся сохраняемым копиям.", keep.Count - partialCount, job.KeepLast));
        }
        if (partialCount > 0)
        {
            BackupRunIssueContext.Report("RetentionIncompletePreserved", "Retention", destinationIndex: destinationIndex);
            warnings.Add(AgentText.Format("Неполные копии сохранены вне лимита: {0}. При необходимости удалите их вручную.", partialCount));
        }
        if (owned.Any(record => !keep.Contains(record.Id)))
        {
            foreach (var point in quotaRecords.Where(record => keep.Contains(record.Id) && record.Backup.FileSnapshot is not null))
            {
                try { await VerifyChainAsync(job, point, owned, verified, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    BackupRunIssueContext.Report(error, "Retention", destinationIndex: destinationIndex);
                    return new([], [new(point.Id, error)]) { Warnings = warnings };
                }
            }
        }
        HashSet<Guid>? pendingReceipts = null;
        foreach (var record in owned.Where(r => !keep.Contains(r.Id)).OrderByDescending(r => r.Backup.FileSnapshot?.Depth ?? 0).ThenBy(r => r.CompletedUtc))
        {
            if (keep.Contains(record.Id)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (History is not null)
                    pendingReceipts ??= (await History.ReadAsync(cancellationToken))
                        .Where(r => r.JobId == job.Id && r.PendingCleanup is not null)
                        .SelectMany(r => r.Destinations ?? []).Select(d => d.Record).OfType<BackupRecord>()
                        .Select(r => r.Id).ToHashSet();
                // DeleteAsync can treat an already missing object as success. Such a
                // disappearance must never authorize deletion of a pending work file.
                var tracked = pendingReceipts?.Contains(record.Id) == true;
                if (tracked) await storage.VerifyAsync(record.Backup, job, cancellationToken);
                await storage.DeleteAsync(record.Backup, job, cancellationToken);
                await catalog.RemoveAsync(record.Id, CancellationToken.None);
                deleted.Add(record.Id);
                if (tracked) await History!.RecordRotationAsync(record);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                DiagnosticLog.Current.Write(DiagnosticEvent.RetentionFailed, DiagnosticLevel.Warning, ex, jobId: job.Id, storageKind: job.StorageKind);
                BackupRunIssueContext.Report(ex, "Retention", destinationIndex: destinationIndex);
                failures.Add(new RetentionFailure(record.Id, ex));
                if (record.Backup.FileSnapshot is not null)
                    foreach (var ancestor in FileBackupChains.Resolve(record, owned)) keep.Add(ancestor.Id);
            }
        }
        DiagnosticLog.Current.Write(DiagnosticEvent.RetentionCompleted, jobId: job.Id, storageKind: job.StorageKind, values: new(Count: deleted.Count, Code: failures.Count));
        return new RetentionResult(deleted, failures) { Warnings = warnings };
    }
    private static void ValidateNewest(BackupJob job, BackupRecord newest, IReadOnlyList<BackupRecord> records)
    {
        if (newest.JobId != job.Id || newest.StorageIdentity != StorageAddress.Identity(job) || !records.Contains(newest))
            throw new InvalidDataException(AgentText.Get("Очистка разрешена только после регистрации новой успешной копии этого задания."));
    }

    private async Task VerifyChainAsync(BackupJob job, BackupRecord point, IReadOnlyList<BackupRecord> records,
        HashSet<Guid> verified, CancellationToken token)
    {
        var chain = point.Backup.FileSnapshot is null ? [point] : FileBackupChains.Resolve(point, records);
        foreach (var archive in chain)
        {
            if (verified.Contains(archive.Id)) continue;
            try { await storage.VerifyAsync(archive.Backup, job, token); }
            catch (Exception error) when (point.Backup.FileSnapshot is not null && error is not OperationCanceledException)
            {
                throw new IOException(AgentText.Format("Не прошёл проверку архив цепочки в {0}: {1}. {2}", job.DestinationDirectory, archive.Backup.Location, error.Message), error);
            }
            verified.Add(archive.Id);
        }
    }

}

public sealed record CompletedBackup(BackupRecord Record, RetentionResult Retention);
public sealed record DestinationResult(string Destination, BackupRecord? Record, string? Error,
    IReadOnlyList<string>? Warnings = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RetryIdentity { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RedeliveredUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastRetryUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RetryError { get; init; }
}
public sealed record MultipleBackupCompletion(IReadOnlyList<DestinationResult> Destinations, bool Cancelled);

/// <summary>One coordinator per service: deliver, register success, then apply retention.</summary>
public sealed class BackupCompletion(IBackupStorage storage, BackupCatalog catalog, IArchivePasswordStore? passwords = null)
{
    internal BackupCatalog Catalog => catalog;
    internal IBackupStorage Storage => storage;
    internal IArchivePasswordStore? Passwords => passwords;
    private readonly SemaphoreSlim gate = new(1, 1);
    public async Task PrepareAsync(BackupJob job, CancellationToken cancellationToken = default)
    {
        // Refuse before creating a plaintext dump when the password is unavailable.
        await ArchivePasswords.ResolveAsync(job.ArchivePasswordKey, passwords, cancellationToken);
        // A missing FTP login must not prevent delivery to other independent destinations.
        if (job.AdditionalDestinations?.Count is not > 0) await storage.PrepareAsync(job, cancellationToken);
    }

    public Task<CompletedBackup> CompleteAsync(BackupJob job, string completedBackupPath, string stagingDirectory,
        DateTimeOffset completedUtc, CancellationToken cancellationToken = default, Guid? runId = null) =>
        CompleteAsync(job, completedBackupPath, stagingDirectory, completedUtc, cancellationToken, runId, null);

    internal async Task<CompletedBackup> CompleteAsync(BackupJob job, string completedBackupPath, string stagingDirectory,
        DateTimeOffset completedUtc, CancellationToken cancellationToken, Guid? runId,
        Func<PreparedBackup, Task<PendingDelivery>>? track, BackupRunHistory? history = null)
    {
        if (job.AdditionalDestinations?.Count > 0)
            throw new InvalidOperationException(AgentText.Get("Для нескольких хранилищ используйте CompleteManyAsync."));
        await gate.WaitAsync(cancellationToken);
        try
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.DestinationDeliveryStarted, jobId: job.Id, storageKind: job.StorageKind, destinationIndex: 1);
            using var prepared = await new BackupDelivery(storage, passwords).PrepareFileAsync(job, completedBackupPath, stagingDirectory, cancellationToken, runId);
            if (prepared.FileSnapshot is not null)
                prepared.FileSequence = await catalog.ReserveFileSequenceAsync(cancellationToken);
            var pending = track is null ? null : await track(prepared);
            prepared.Retain = pending is not null;
            await BackupDeliveryJournal.WriteAsync(stagingDirectory, runId, job, 0, null, Path.GetFileName(prepared.Path));
            var stored = (await storage.StoreAsync(prepared.Path,
                DeliveryOperation.Bind(job, pending is null ? null : runId, 0, stagingDirectory), cancellationToken)) with
            { ArchivePasswordKey = job.ArchivePasswordKey, FileSnapshot = prepared.FileSnapshot, RestoredBytes = prepared.RestoredBytes, FileCount = prepared.FileCount };
            if (pending?.Contains(stored) == false)
                throw new InvalidDataException(AgentText.Get("Доставленная копия отличается от подготовленной."));
            DiagnosticLog.Current.Write(DiagnosticEvent.DestinationStored, jobId: job.Id, storageKind: job.StorageKind, destinationIndex: 1, values: new(Bytes: stored.Length));
            var receipt = BackupCatalog.CreateRecord(job, stored, completedUtc) with { FileSequence = prepared.FileSequence };
            await BackupDeliveryJournal.WriteAsync(stagingDirectory, runId, job, 0, receipt);
            var record = await catalog.RegisterAsync(job, receipt, CancellationToken.None);
            DiagnosticLog.Current.Write(DiagnosticEvent.DestinationRegistered, jobId: job.Id, storageKind: job.StorageKind, destinationIndex: 1);
            var retentionService = new BackupRetention(catalog, storage) { History = history };
            var verified = await retentionService.VerifyDeliveryAsync(job, record, cancellationToken);
            prepared.Retain = false;
            try
            {
                var retention = await retentionService.ApplyVerifiedAsync(job, record, verified, cancellationToken, 0);
                return new CompletedBackup(record, retention);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                DiagnosticLog.Current.Write(DiagnosticEvent.RetentionFailed, DiagnosticLevel.Warning, error, jobId: job.Id, storageKind: job.StorageKind);
                BackupRunIssueContext.Report(error, "Retention", destinationIndex: 0);
                return new CompletedBackup(record, new([], [new(record.Id, error)]));
            }
        }
        finally { gate.Release(); }
    }

    public Task<MultipleBackupCompletion> CompleteManyAsync(BackupJob job, string completedBackupPath,
        string stagingDirectory, DateTimeOffset completedUtc, CancellationToken cancellationToken = default, Guid? runId = null) =>
        CompleteManyAsync(job, completedBackupPath, stagingDirectory, completedUtc, cancellationToken, runId, null);

    internal async Task<MultipleBackupCompletion> CompleteManyAsync(BackupJob job, string completedBackupPath,
        string stagingDirectory, DateTimeOffset completedUtc, CancellationToken cancellationToken, Guid? runId,
        Func<PreparedBackup, Task<PendingDelivery>>? track, BackupRunHistory? history = null)
    {
        var errors = job.Validate();
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" ", errors));
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var prepared = await new BackupDelivery(storage, passwords).PrepareFileAsync(job,
                completedBackupPath, stagingDirectory, cancellationToken, runId);
            if (prepared.FileSnapshot is not null)
                prepared.FileSequence = await catalog.ReserveFileSequenceAsync(cancellationToken);
            var pending = track is null ? null : await track(prepared);
            prepared.Retain = pending is not null;
            // Keep the prepared archive alive until every active delivery has finished cleanup.
            BackupProgressContext.Report(BackupStage.CopyingToStorage);
            using var deliveries = new SemaphoreSlim(3, 3);
            var tasks = job.StorageJobs.Select((target, index) => DeliverToAsync(target, index + 1)).ToArray();
            var outcomes = await Task.WhenAll(tasks);
            var results = outcomes.Select(outcome => outcome.Result).ToArray();
            if (results.All(r => r.Record is not null && r.Error is null)) prepared.Retain = false;
            return new MultipleBackupCompletion(results, outcomes.Any(outcome => outcome.Cancelled));

            async Task<(DestinationResult Result, bool Cancelled)> DeliverToAsync(BackupJob target, int index)
            {
                var destination = BackupDeliveryJournal.Describe(target);
                using var progressDestination = BackupProgressContext.Destination(index);
                BackupProgressContext.Report(BackupStage.Waiting);
                BackupRecord? record = null;
                var acquired = false;
                var deliveryVerified = false;
                try
                {
                    await deliveries.WaitAsync(cancellationToken);
                    acquired = true;
                    cancellationToken.ThrowIfCancellationRequested();
                    DiagnosticLog.Current.Write(DiagnosticEvent.DestinationDeliveryStarted, jobId: job.Id, storageKind: target.StorageKind, destinationIndex: index);
                    BackupProgressContext.Report(BackupStage.ConnectingStorage);
                    await storage.PrepareAsync(target, cancellationToken);
                    var repaired = await new FileBackupChainRepair(storage, catalog, passwords).EnsureAsync(job, target, prepared.FileSnapshot,
                        Path.GetDirectoryName(Path.GetFullPath(stagingDirectory))!, cancellationToken);
                    await BackupDeliveryJournal.WriteAsync(stagingDirectory, runId, target, index - 1, null, Path.GetFileName(prepared.Path));
                    var stored = (await storage.StoreAsync(prepared.Path,
                        DeliveryOperation.Bind(target, pending is null ? null : runId, index - 1, stagingDirectory), cancellationToken))
                        with { ArchivePasswordKey = job.ArchivePasswordKey, FileSnapshot = prepared.FileSnapshot, RestoredBytes = prepared.RestoredBytes, FileCount = prepared.FileCount };
                    if (pending?.Contains(stored) == false)
                        throw new InvalidDataException(AgentText.Get("Доставленная копия отличается от подготовленной."));
                    // A delivered file must enter the ledger even if cancellation was requested meanwhile.
                    DiagnosticLog.Current.Write(DiagnosticEvent.DestinationStored, jobId: job.Id, storageKind: target.StorageKind, destinationIndex: index, values: new(Bytes: stored.Length));
                    var receipt = BackupCatalog.CreateRecord(target, stored, completedUtc) with { FileSequence = prepared.FileSequence };
                    await BackupDeliveryJournal.WriteAsync(stagingDirectory, runId, target, index - 1, receipt);
                    record = await catalog.RegisterAsync(target, receipt, CancellationToken.None);
                    DiagnosticLog.Current.Write(DiagnosticEvent.DestinationRegistered, jobId: job.Id, storageKind: target.StorageKind, destinationIndex: index);
                    var retentionService = new BackupRetention(catalog, storage) { History = history };
                    var verified = await retentionService.VerifyDeliveryAsync(target, record, cancellationToken);
                    deliveryVerified = true;
                    var retention = await retentionService.ApplyVerifiedAsync(target, record, verified, cancellationToken, index - 1);
                    BackupProgressContext.Report(BackupStage.Completed);
                    return (new DestinationResult(destination, record, null,
                        retention.Failures.Select(f => AgentText.Get("Очистка: ") + f.Error.Message).Concat(retention.Warnings)
                            .Concat(repaired > 0 ? new[] { AgentText.Get("Доставлены пропущенные предшествующие архивы цепочки: ") + repaired + AgentText.Get(". План полных копий сохранён.") } : []).ToArray()), false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    BackupRunIssueContext.Report("Cancelled", record is null ? "Storage" : "Retention", destinationIndex: index - 1);
                    BackupProgressContext.Report(BackupStage.Cancelled);
                    return (new DestinationResult(destination, record, record is null ? AgentText.Get("Доставка отменена или не начата.") : null,
                        record is null ? null : [AgentText.Get("Копия сохранена; очистка отменена.")]), true);
                }
                catch (Exception ex)
                {
                    BackupRunIssueContext.Report(ex, deliveryVerified ? "Retention" : "Storage",
                        deliveryVerified ? "Warning" : "Error", index - 1);
                    DiagnosticLog.Current.Write(DiagnosticEvent.DestinationFailed, DiagnosticLevel.Error, ex, jobId: job.Id, storageKind: target.StorageKind, destinationIndex: index);
                    BackupProgressContext.Report(BackupStage.Failed);
                    var error = ex is IOException && (target.StorageKind is StorageKind.LocalDirectory or StorageKind.NetworkShare) && File.Exists(target.DestinationDirectory)
                        ? AgentText.Get("Вместо папки копий указан файл. Выберите другую папку в настройках хранилища.") : ex.Message;
                    return (deliveryVerified
                        ? new DestinationResult(destination, record, null, [AgentText.Get("Копия сохранена, очистка: ") + ex.Message])
                        : new DestinationResult(destination, null, error) { RetryIdentity = BackupRedelivery.Identity(target) }, false);
                }
                finally { if (acquired) deliveries.Release(); }
            }
        }
        finally { gate.Release(); }
    }
}
