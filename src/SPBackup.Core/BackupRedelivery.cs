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

    public async Task<string> RetryAsync(Guid runId, BackupJob job, string workRoot, CancellationToken token)
    {
        var run = (await history.ReadAsync(token)).SingleOrDefault(r => r.RunId == runId);
        if (run is not { Status: BackupRunStatus.PartiallySucceeded, Destinations: { } deliveries }
            || run.Configuration != job.ExecutionConfiguration
            || run.Configuration != null && (job.ManagedSecrets is not ({ WebDav: true } or { RemoteFolders: true }) || run.Configuration.JobScope != ManagedJobBindings.Scope(job))
            || !ManagedJobBindings.Ready(job) || run.JobId != job.Id || job.Validate().Count != 0)
            throw new InvalidOperationException("Для повтора нужно действующее задание той же ревизии с частичной доставкой.");
        var targets = job.StorageJobs;
        if (targets.Count != deliveries.Count)
            throw new InvalidOperationException("Список хранилищ изменился. Создайте новую копию.");
        var records = await catalog.ReadAsync(token);
        var current = LatestBackupAudit.CurrentPoints(job, records).ToDictionary(r => r.Id);
        using var dav = job.Kind == DatabaseKind.WebDav ? await WebDavClient.OpenAsync(job, token) : null;
        var sources = deliveries.Select(d => d.Record).OfType<BackupRecord>()
            .Where(r => current.TryGetValue(r.Id, out var saved) && saved == r &&
                (dav is null || r.Backup.FileSnapshot?.SourceIdentity == dav.SourceIdentity) &&
                r.Backup.ArchivePasswordKey == job.ArchivePasswordKey).ToArray();
        if (sources.Length == 0)
            throw new InvalidOperationException("В каталоге нет исходной копии этого запуска с текущими настройками.");
        var results = deliveries.ToArray();
        var pending = Enumerable.Range(0, results.Length).Where(i => results[i].Record is null).ToArray();
        if (pending.Length == 0) return "Все назначения уже подтверждены.";
        foreach (var i in pending)
            if (!Matches(results[i], targets[i]))
                throw new InvalidOperationException($"Назначение №{i+1} или источник изменились либо не подтверждены. Создайте новую копию.");

        var work = Path.Combine(Path.GetFullPath(workRoot), "retry-" + Guid.NewGuid().ToString("N"));
        PrivateBackupDirectory.Create(work);
        try
        {
            var (source, path) = await ExportAsync(sources, job, work, token);
            var snapshot = source.Backup.FileSnapshot;
            var errors = new List<string>();
            foreach (var i in pending)
            {
                token.ThrowIfCancellationRequested();
                var target = targets[i];
                BackupRecord receipt;
                try
                {
                    var identity = StorageAddress.Identity(target);
                    var existing = records.FirstOrDefault(r => r.JobId == job.Id && r.StorageIdentity == identity &&
                        (snapshot is null ? r.CompletedUtc == source.CompletedUtc :
                            r.Backup.FileSnapshot?.SnapshotId == snapshot.SnapshotId) &&
                        r.Backup.Length == source.Backup.Length && r.Backup.Sha256 == source.Backup.Sha256 &&
                        r.Backup.ArchivePasswordKey == source.Backup.ArchivePasswordKey);
                    await storage.PrepareAsync(target, token);
                    await new FileBackupChainRepair(storage, catalog, passwords)
                        .EnsureAsync(job, target, snapshot, workRoot, token, repairMissingFiles: true);
                    if (existing is not null && await VerifyExistingAsync(storage, existing, target, token))
                        receipt = existing;
                    else
                    {
                        var stored = await storage.StoreAsync(path, target, token);
                        if (stored.Length != source.Backup.Length || !string.Equals(stored.Sha256, source.Backup.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Размер или SHA-256 доставленной копии не совпадает.");
                        var replacement = BackupCatalog.CreateRecord(target, stored with { FileSnapshot = snapshot,
                            FileCount = source.Backup.FileCount, ArchivePasswordKey = source.Backup.ArchivePasswordKey },
                            source.CompletedUtc);
                        receipt = await catalog.RegisterAsync(target, replacement, CancellationToken.None, existing);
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
            if (errors.Count == 0 && run.PendingCleanup is { } cleanup)
            {
                if (await cleanup.RetryAsync(run with { Destinations = results }, job, workRoot, catalog, storage, token))
                    await history.ClearCleanupAsync(runId);
                else
                    errors.Add("Рабочие файлы сохранены. Проверьте доступ к копиям и временной папке.");
            }
            return $"Повторная доставка: подтверждено {pending.Count(i => results[i].Record is not null)} из {pending.Length}. " + string.Join(" · ", errors);
        }
        finally { Directory.Delete(work, recursive: true); }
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

    private async Task<(BackupRecord, string)> ExportAsync(BackupRecord[] sources, BackupJob job, string work, CancellationToken token)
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
                    throw new InvalidDataException("Недопустимое имя архива.");
                var path = Path.Combine(work, "retry-" + Guid.NewGuid().ToString("N")[..10] + "-" + name);
                await new BackupCopyExporter(storage).ExportAsync(source, job, path, token);
                var password = await ArchivePasswords.ResolveAsync(backup.ArchivePasswordKey, passwords, token);
                if (backup.FileSnapshot is { } snapshot && (await FileBackupZip.ReadManifestAsync(path, password, token)).GetSnapshot() != snapshot)
                    throw new InvalidDataException("Индекс архива не совпадает с каталогом.");
                return (source, path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { last = ex; }
        }
        throw new IOException("Не удалось прочитать проверенную копию этого запуска. " + last?.Message, last);
    }
}
