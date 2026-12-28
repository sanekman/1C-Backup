using System.Security.Cryptography;
using System.Text.Json;

namespace SPBackup.Core;

/// <summary>Runs under the local engine lease. Never invokes the database executor or rotates old copies.</summary>
public sealed class BackupRedelivery(IBackupStorage storage, BackupCatalog catalog, BackupRunHistory history,
    IArchivePasswordStore passwords)
{
    internal static string Identity(BackupJob target)
    {
        try
        {
            return ComputeIdentity(target);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or NotSupportedException or JsonException)
        {
            // Keep the original delivery error. A null identity is reserved for legacy entries.
            return string.Empty;
        }
    }

    private static string ComputeIdentity(BackupJob target) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { target.Id, target.Kind, target.Source, target.WebDav,
            Database = BackupRecord.IdentifyDatabase(target), Storage = StorageAddress.Identity(target),
            target.ArchivePasswordKey, target.OneCMethod, target.ArchiveCopies })));

    private static bool Matches(DestinationResult result, BackupJob target)
    {
        if (result.RetryIdentity is { } identity) return identity.Length != 0 && identity == Identity(target);
        // Older history only has the displayed address. Cloud labels cannot identify a folder.
        if (target.Kind == DatabaseKind.WebDav ||
            target.StorageKind is not (StorageKind.LocalDirectory or StorageKind.NetworkShare or StorageKind.Ftp)) return false;
        return result.Destination == new BackupDestination { StorageKind = target.StorageKind,
            DestinationDirectory = target.DestinationDirectory, Ftp = target.Ftp, KeepLast = target.KeepLast }.Description;
    }

    internal async Task<bool> RetryCleanupAsync(BackupRun run, BackupJob job, string workRoot,
        DateTimeOffset now, CancellationToken token)
    {
        if (!run.CleanupPending) return false;
        var success = await run.PendingCleanup!.RetryAsync(run, job, workRoot, catalog, storage, token);
        await history.FinishCleanupAttemptAsync(run.RunId, success, now);
        return success;
    }

    public async Task<string> RetryAsync(Guid runId, BackupJob job, string workRoot, CancellationToken token)
    {
        var run = (await history.ReadAsync(token)).SingleOrDefault(r => r.RunId == runId);
        if (run is not { Destinations: { } deliveries } || run.JobId != job.Id ||
            run.Configuration != job.ExecutionConfiguration ||
            run.Configuration != null && run.Configuration.JobScope != ManagedJobBindings.Scope(job) ||
            !ManagedJobBindings.Ready(job) || job.Validate().Count != 0)
            throw new InvalidOperationException(AgentText.Get("Для повтора нужно действующее задание той же ревизии."));
        var targets = job.StorageJobs;
        if (targets.Count != deliveries.Count || run.PendingDelivery is { } ready && !ready.Matches(run, job, workRoot))
            throw new InvalidOperationException(AgentText.Get("Источник или хранилища изменились. Создайте новую копию."));
        var results = deliveries.ToArray();
        var pending = Enumerable.Range(0, results.Length).Where(i => results[i].Record is null).ToArray();
        if (pending.Length == 0) return AgentText.Get("Все назначения уже подтверждены.");
        if (!run.CanRetryDelivery)
            throw new InvalidOperationException(AgentText.Get("Нет готовой копии для повторной доставки."));
        foreach (var i in pending)
            if (!Matches(results[i], targets[i]))
                throw new InvalidOperationException(AgentText.Format("Назначение №{0} или источник изменились либо не подтверждены. Создайте новую копию.", i+1));

        var records = await catalog.ReadAsync(token);
        var current = LatestBackupAudit.CurrentPoints(job, records).ToDictionary(r => r.Id);
        using var dav = job.Kind == DatabaseKind.WebDav ? await WebDavClient.OpenAsync(job, token) : null;
        var sources = deliveries.Select(d => d.Record).OfType<BackupRecord>()
            .Where(r => current.TryGetValue(r.Id, out var saved) && saved == r &&
                (dav is null || r.Backup.FileSnapshot?.SourceIdentity == dav.SourceIdentity) &&
                r.Backup.ArchivePasswordKey == job.ArchivePasswordKey).ToArray();
        var staged = run.PendingDelivery;
        var backup = staged?.Artifact ?? sources.FirstOrDefault()?.Backup
            ?? throw new InvalidOperationException(AgentText.Get("В каталоге нет исходной копии этого запуска с текущими настройками."));
        var completedUtc = staged?.CompletedUtc ?? sources[0].CompletedUtc;
        var snapshot = backup.FileSnapshot;
        if (dav is not null && snapshot?.SourceIdentity != dav.SourceIdentity)
            throw new InvalidOperationException(AgentText.Get("Источник WebDAV изменился."));

        bool SamePoint(BackupRecord record) => record.JobId == job.Id &&
            (snapshot is null ? record.CompletedUtc == completedUtc : record.Backup.FileSnapshot == snapshot) &&
            record.Backup.Length == backup.Length &&
            string.Equals(record.Backup.Sha256, backup.Sha256, StringComparison.OrdinalIgnoreCase) &&
            record.Backup.ArchivePasswordKey == backup.ArchivePasswordKey;

        var work = Path.Combine(Path.GetFullPath(workRoot), "retry-" + Guid.NewGuid().ToString("N"));
        FileStream? lease = null;
        Task<string>? sourcePath = null;
        async Task<string> OpenSourceAsync()
        {
            var matching = sources.Where(SamePoint).ToArray();
            if (staged is not null)
            {
                try
                {
                    lease = await staged.OpenVerifiedAsync(run, job, token);
                    return backup.Location;
                }
                catch (Exception error) when (matching.Length > 0 &&
                    error is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
            PrivateBackupDirectory.Create(work);
            return await ExportAsync(matching, job, work, token);
        }

        try
        {
            var errors = new List<string>();
            foreach (var i in pending)
            {
                token.ThrowIfCancellationRequested();
                var target = targets[i];
                BackupRecord receipt;
                try
                {
                    var identity = StorageAddress.Identity(target);
                    var existing = records.FirstOrDefault(r => r.StorageIdentity == identity && SamePoint(r));
                    await storage.PrepareAsync(target, token);
                    await new FileBackupChainRepair(storage, catalog, passwords)
                        .EnsureAsync(job, target, snapshot, workRoot, token, repairMissingFiles: true);
                    if (existing is not null && await VerifyExistingAsync(storage, existing, target, token))
                        receipt = existing;
                    else
                    {
                        var saved = staged is null ? null :
                            await BackupDeliveryJournal.ReadReceiptAsync(run, target, i, token);
                        if (saved is not null && saved != existing && await VerifyExistingAsync(storage, saved, target, token))
                            receipt = await catalog.RegisterAsync(target, saved, CancellationToken.None, existing);
                        else
                        {
                            var path = await (sourcePath ??= OpenSourceAsync());
                            if (staged is not null) BackupDeliveryJournal.Prepare(run.WorkDirectory, runId);
                            var upload = DeliveryOperation.Bind(target, staged is null ? null : runId, i,
                                Path.Combine(run.WorkDirectory, "archive"), retry: true,
                                originalFtpName: Path.GetFileName(staged?.Artifact.Location));
                            var stored = await storage.StoreAsync(path, upload, token);
                            if (stored.Length != backup.Length || !string.Equals(stored.Sha256, backup.Sha256, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException(AgentText.Get("Размер или SHA-256 доставленной копии не совпадает."));
                            var replacement = BackupCatalog.CreateRecord(target, stored with { FileSnapshot = snapshot,
                                RestoredBytes = backup.RestoredBytes, FileCount = backup.FileCount, ArchivePasswordKey = backup.ArchivePasswordKey }, completedUtc)
                                with { FileSequence = staged?.FileSequence ?? sources.FirstOrDefault(SamePoint)?.FileSequence };
                            if (staged is not null)
                                await BackupDeliveryJournal.WriteAsync(Path.Combine(run.WorkDirectory, "archive"), runId, target, i, replacement);
                            receipt = await catalog.RegisterAsync(target, replacement, CancellationToken.None, existing);
                        }
                    }
                    await new BackupPointVerifier(storage, catalog).VerifyAsync(receipt, job, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var message = ex.Message.Length > 1024 ? ex.Message[..1024] : ex.Message;
                    await history.RecordRedeliveryAsync(runId, run.Configuration, i, deliveries[i], deliveries[i] with
                        { LastRetryUtc = DateTimeOffset.UtcNow, RetryError = message });
                    errors.Add($"№{i+1}: {message}");
                    continue;
                }
                var now = DateTimeOffset.UtcNow;
                results[i] = results[i] with { Record = receipt, RedeliveredUtc = now, LastRetryUtc = now, RetryError = null, Error = null };
                // Preserve original status, errors, time and run ID. Commit each verified destination before moving on.
                await history.RecordRedeliveryAsync(runId, run.Configuration, i, deliveries[i], results[i]);
            }
            lease?.Dispose();
            if (errors.Count == 0 && run.PendingCleanup is not null &&
                !await RetryCleanupAsync(run with { Destinations = results, Backup = run.Backup ?? results[0].Record!.Backup },
                    job, workRoot, DateTimeOffset.UtcNow, token))
                errors.Add(AgentText.Get("Рабочие файлы сохранены. Проверьте доступ к копиям и временной папке."));
            return AgentText.Format("Повторная доставка: подтверждено {0} из {1}. ", pending.Count(i => results[i].Record is not null), pending.Length) + string.Join(" · ", errors);
        }
        finally
        {
            lease?.Dispose();
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
    }

    internal static async Task<bool> VerifyExistingAsync(IBackupStorage storage, BackupRecord record,
        BackupJob target, CancellationToken token)
    {
        BackupCopyVerifier.ValidateRecord(record, target);
        try
        {
            await storage.VerifyAsync(record.Backup, target, token);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Access, network and integrity errors must not invalidate a catalog entry.
            return false;
        }
    }

    private async Task<string> ExportAsync(BackupRecord[] sources, BackupJob job, string work, CancellationToken token)
    {
        Exception? last = null;
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var backup = source.Backup;
                var name = backup.OriginalFileName ?? Path.GetFileName(backup.Location);
                if (Path.GetFileName(name) != name || string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException(AgentText.Get("Недопустимое имя архива."));
                var path = Path.Combine(work, "retry-" + Guid.NewGuid().ToString("N")[..10] + "-" + name);
                await new BackupCopyExporter(storage).ExportAsync(source, job, path, token);
                var password = await ArchivePasswords.ResolveAsync(backup.ArchivePasswordKey, passwords, token);
                if (backup.FileSnapshot is { } snapshot && (await FileBackupZip.ReadManifestAsync(path, password, token)).GetSnapshot() != snapshot)
                    throw new InvalidDataException(AgentText.Get("Индекс архива не совпадает с каталогом."));
                return path;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { last = ex; }
        }
        throw new IOException(AgentText.Get("Не удалось прочитать проверенную копию этого запуска. ") + last?.Message, last);
    }
}
