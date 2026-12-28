namespace SPBackup.Core;

// Assigned only to the final upload, never inherited by chain repair or persisted job settings.
internal sealed record DeliveryOperation(Guid RunId, int Index, string Work, bool Retry)
{
    // A retry may read from a randomly named export of another mirror.
    internal string? OriginalFtpName { get; init; }
    internal Guid ObjectId => new(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.ASCII.GetBytes(FormattableString.Invariant($"{RunId:N}/{Index}"))).AsSpan(0, 16));

    internal static BackupJob Bind(BackupJob target, Guid? id, int index, string staging, bool retry = false, string? originalFtpName = null) =>
        id is { } runId && target.StorageKind is (StorageKind.Ftp or StorageKind.GoogleDrive or StorageKind.RemoteGateway or StorageKind.WebDav)
            ? target with { Delivery = new(runId, index, Path.GetDirectoryName(Path.GetFullPath(staging))!, retry)
                { OriginalFtpName = originalFtpName } }
            : target;
}

/// <summary>Persists an exact receipt before catalog registration so recovery can repeat registration safely.</summary>
internal static class BackupDeliveryJournal
{
    private sealed record Entry(Guid RunId, Guid JobId, int DestinationIndex, string StorageIdentity, BackupRecord? Record, string? ArchiveName);

    private static string DirectoryFor(string workDirectory, Guid runId) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(workDirectory))!, ".delivery-" + runId.ToString("N"));

    private static AgentJsonFile<Entry> FileFor(string directory, int index) =>
        new(Path.Combine(directory, index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json"));

    internal static string Describe(BackupJob target) => new BackupDestination
    {
        StorageKind = target.StorageKind, DestinationDirectory = target.DestinationDirectory,
        Ftp = target.Ftp, GoogleDrive = target.GoogleDrive, KeepLast = target.KeepLast
    }.Description;

    internal static async Task<BackupRecord?> ReadReceiptAsync(BackupRun run, BackupJob target,
        int index, CancellationToken token) => (await ReadEntryAsync(run, target, index, token))?.Record;

    private static async Task<Entry?> ReadEntryAsync(BackupRun run, BackupJob target,
        int index, CancellationToken token)
    {
        var directory = DirectoryFor(run.WorkDirectory, run.RunId);
        if (!Directory.Exists(directory)) return null;
        FileBackupPaths.RejectReparse(directory);
        var entry = await FileFor(directory, index).ReadBoundedAsync(64 * 1024, token);
        if (entry is null) return null;
        if (entry.RunId != run.RunId || entry.JobId != target.Id || entry.DestinationIndex != index
            || entry.StorageIdentity != StorageAddress.Identity(target) ||
            entry.Record is { } record && (record.StorageIdentity != entry.StorageIdentity ||
                record.JobId != target.Id || record.Id == Guid.Empty))
            throw new InvalidDataException(AgentText.Get("Квитанция доставки не соответствует запуску и хранилищу."));
        if (entry.Record is { } receipt && run.PendingDelivery is { } ready &&
            (receipt.CompletedUtc != ready.CompletedUtc || receipt.FileSequence != ready.FileSequence || !ready.Contains(receipt.Backup)))
            throw new InvalidDataException(AgentText.Get("Квитанция относится к другой копии."));
        return entry;
    }

    internal static void Prepare(string workDirectory, Guid runId)
    {
        // Like the work directory, receipts inherit access for the profile owner
        // and the configured executor. They contain catalog metadata only.
        Directory.CreateDirectory(DirectoryFor(workDirectory, runId));
    }

    internal static Task WriteAsync(string stagingDirectory, Guid? runId, BackupJob target, int index, BackupRecord? receipt, string? archiveName = null)
    {
        if (runId is not { } id) return Task.CompletedTask;
        var directory = DirectoryFor(Path.GetDirectoryName(Path.GetFullPath(stagingDirectory))!, id);
        FileBackupPaths.RejectReparse(directory);
        return FileFor(directory, index).WriteAsync(new(id, target.Id, index, StorageAddress.Identity(target), receipt, archiveName), CancellationToken.None);
    }

    internal sealed record FtpRename(Guid Operation, Guid JobId, string Storage, StoredBackup Backup, Guid TemporaryId);
    private static string FtpName(int index) => FormattableString.Invariant($"ftp-{index}.json");

    internal static AgentJsonFile<FtpRename> FtpFile(DeliveryOperation operation)
    {
        var directory = DirectoryFor(operation.Work, operation.RunId);
        FileBackupPaths.RejectReparse(directory);
        return new(Path.Combine(directory, FtpName(operation.Index)));
    }

    internal static AgentJsonFile<DriveReservation> DriveFile(DeliveryOperation operation)
    {
        var directory = DirectoryFor(operation.Work, operation.RunId);
        FileBackupPaths.RejectReparse(directory);
        return new(Path.Combine(directory, DriveName(operation.Index)));
    }

    internal sealed record DriveReservation(Guid Operation, string Folder, string Id);
    private static string DriveName(int index) => FormattableString.Invariant($"drive-{index}.json");

    internal static void Remove(string workDirectory, Guid runId, int destinationCount)
    {
        var path = DirectoryFor(workDirectory, runId);
        if (!Directory.Exists(path)) return;
        FileBackupPaths.RejectReparse(path);
        for (var index = 0; index < destinationCount; index++)
        {
            File.Delete(Path.Combine(path, index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json"));
            File.Delete(Path.Combine(path, DriveName(index)));
            File.Delete(Path.Combine(path, FtpName(index)));
        }
        Directory.Delete(path);
    }

    internal static async Task<IReadOnlyList<DestinationResult>> ReconcileAsync(BackupRun run, BackupJob job, string workRoot,
        BackupCatalog catalog, IBackupStorage storage, CancellationToken token)
    {
        var expectedWorkDirectory = Path.GetFullPath(Path.Combine(job.TemporaryDirectory ?? workRoot, run.RunId.ToString("N")));
        if (run.PendingDelivery is { } pending && !pending.Matches(run, job, workRoot)) return [];
        if (!string.Equals(expectedWorkDirectory, run.WorkDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return [];
        var directory = DirectoryFor(run.WorkDirectory, run.RunId);
        if (!Directory.Exists(directory)) return [];

        var results = new List<DestinationResult>();
        var targets = job.StorageJobs;
        var prior = run.Status == BackupRunStatus.Interrupted ? run.Destinations : null;
        if (prior is not null && prior.Count != targets.Count) return [];
        for (var index = 0; index < targets.Count; index++)
        {
            var target = targets[index];
            var description = Describe(target);
            if (prior is not null)
            {
                if (prior[index].Destination != description) return [];
                if (prior[index].Record is not null) { results.Add(prior[index]); continue; }
            }
            BackupRecord? record = null;
            try
            {
                var entry = await ReadEntryAsync(run, target, index, token);
                if (entry?.Record is null)
                {
                    var candidate = entry?.ArchiveName is { Length: > 0 } name ? AgentText.Format(" Ожидался архив {0}.", name) : "";
                    results.Add(new(description, null, AgentText.Get("Запись архива не подтверждена.") + candidate + AgentText.Get(" Проверьте файлы в назначении.")));
                    continue;
                }
                record = entry.Record;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var verifier = new BackupCopyVerifier(storage);
                var records = await catalog.ReadAsync(timeout.Token);
                var chain = record.Backup.FileSnapshot is null ? [record] : FileBackupChains.Resolve(record, records);
                foreach (var archive in chain)
                    await verifier.VerifyAsync(archive, target, timeout.Token);
                await catalog.RegisterAsync(target, record, CancellationToken.None);
                results.Add(new(description, record, null));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or NotSupportedException
                or System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException or OperationCanceledException)
            {
                var location = record is null ? "" : AgentText.Format(" Архив по квитанции: {0}.", record.Backup.Location);
                var detail = error is OperationCanceledException ? AgentText.Get("Истекло время проверки.") : error.Message;
                results.Add(new(description, null, AgentText.Get("Доставка после прерывания не подтверждена.") + location + " " + detail));
            }
        }

        if (run.PendingDelivery is not null && run.Destinations?.Count == results.Count)
            for (var i = 0; i < results.Count; i++)
                if (results[i].Record is null)
                    results[i] = run.Destinations[i] with { Error = results[i].Error };
        return results;
    }
}
