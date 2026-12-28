namespace SPBackup.Core;

// Persist ownership before publishing any receipts. Never discover old dumps by name or age.
internal sealed record PendingWorkCleanup(WorkFile[] Files, WorkFile? SqlSource)
{
    public Guid[]? RotatedReceipts { get; init; }
    public DateTimeOffset? LastAttemptUtc { get; init; }

    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static PendingWorkCleanup Capture(BackupJob job, string work, string dump)
    {
        var source = Path.GetFullPath(dump);
        var files = Directory.GetFiles(work).Where(path => string.Equals(path, source, Comparison)
            || (job.Kind, Path.GetFileName(path)) is (DatabaseKind.SqlServer, "sql-source.json")
                or (DatabaseKind.PostgreSql, "pg_dump.log" or "pg_restore.log")
                or (DatabaseKind.OneCFile, "platform.log"))
            .Select(WorkFile.Capture).ToArray();
        var sqlSource = job.Kind == DatabaseKind.SqlServer && job.SqlServer is { } sql
            && IsSqlSource(source, sql) ? WorkFile.Capture(source) : null;
        return new(files, sqlSource);
    }

    internal static bool IsSqlSource(string source, SqlServerBackupSettings sql) =>
        string.Equals(Path.GetDirectoryName(source),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(sql.AgentReadDirectory)), Comparison)
        && Path.GetExtension(source).Equals(".bak", StringComparison.OrdinalIgnoreCase);

    internal bool TryRemove(BackupRun run, BackupJob job, string workRoot, DiagnosticLog log, List<string>? warnings = null)
    {
        try
        {
            var work = Path.Combine(Path.GetFullPath(job.TemporaryDirectory ?? workRoot), run.RunId.ToString("N"));
            if (job.Id != run.JobId || !string.Equals(work, run.WorkDirectory, Comparison))
                throw new InvalidDataException(AgentText.Get("Изменилась рабочая папка задания."));
            var stored = run.Destinations?.Select(d => d.Record?.Backup).ToArray() ?? [run.Backup];
            if (stored.Length != job.StorageJobs.Count || stored.Any(b => b is null))
                throw new InvalidDataException(AgentText.Get("Доставка подтверждена не во все хранилища."));

            bool Registered(string path) => stored.Any(b => Path.IsPathFullyQualified(b!.Location)
                && string.Equals(Path.GetFullPath(b.Location), path, Comparison));

            if (SqlSource is not null && !Registered(SqlSource.Path))
            {
                if (job.Kind != DatabaseKind.SqlServer || job.SqlServer is null || !IsSqlSource(SqlSource.Path, job.SqlServer))
                    throw new InvalidDataException(AgentText.Get("Изменился каталог выгрузки MS SQL."));
                SqlSource.RemoveIfUnchanged();
            }
            if (Directory.Exists(work))
            {
                FileBackupPaths.RejectReparse(work);
                foreach (var file in Files)
                {
                    if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(file.Path)), work, Comparison)
                        || Registered(file.Path))
                        throw new InvalidDataException(AgentText.Get("Файл не принадлежит рабочей папке запуска."));
                    file.RemoveIfUnchanged();
                }
                var archive = Path.Combine(work, "archive");
                if (Directory.Exists(archive))
                {
                    FileBackupPaths.RejectReparse(archive);
                    Directory.Delete(archive);
                }
                Directory.Delete(work);
            }
            log.Write(DiagnosticEvent.WorkCleanupCompleted, jobId: job.Id, runId: run.RunId);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            log.Write(DiagnosticEvent.WorkCleanupFailed, DiagnosticLevel.Warning, error, job.Id, run.RunId);
            BackupRunIssueContext.Report("WorkCleanupFailed", "WorkDirectory");
            warnings?.Add(AgentText.Get("Не удалось удалить рабочие файлы: ") + error.Message);
            return false;
        }
    }

    private static async Task RemoveStagedArchiveAsync(BackupRun run, BackupJob job, string workRoot,
        StoredBackup backup, CancellationToken token)
    {
        var id = run.RunId.ToString("N");
        var work = Path.Combine(Path.GetFullPath(job.TemporaryDirectory ?? workRoot), id);
        var archive = Path.Combine(work, "archive");
        var stage = Path.Combine(archive, id);
        if (!string.Equals(work, run.WorkDirectory, Comparison) || !Directory.Exists(stage)) return;
        FileBackupPaths.RejectReparse(work);
        FileBackupPaths.RejectReparse(archive);
        FileBackupPaths.RejectReparse(stage);
        var files = Directory.GetFiles(stage);
        if (files.Length == 1 && Path.GetExtension(files[0]).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            FileBackupPaths.RejectReparse(files[0]);
            if (run.Destinations?.Any(d => string.Equals(d.Record?.Backup.Location, files[0], Comparison)) == true
                || string.Equals(run.Backup?.Location, files[0], Comparison))
                throw new InvalidDataException(AgentText.Get("Архив зарегистрирован в рабочей папке."));
            var staged = WorkFile.Capture(files[0]);
            await StorageAddress.VerifyFileAsync(files[0], backup, token);
            staged.RemoveIfUnchanged();
        }
        Directory.Delete(stage);
    }

    internal async Task<bool> RetryAsync(BackupRun run, BackupJob job, string workRoot, BackupCatalog catalog,
        IBackupStorage storage, CancellationToken token)
    {
        try
        {
            if (run.Configuration != job.ExecutionConfiguration || run.JobId != job.Id) return false;
            if (run.PendingDelivery is { } artifact && !artifact.Matches(run, job, workRoot)) return false;
            var results = run.Destinations;
            if (results is null && run.Backup is not null && job.StorageJobs.Count == 1)
            {
                var matching = (await catalog.ReadAsync(token)).FirstOrDefault(r => r.JobId == job.Id && r.Backup == run.Backup);
                if (matching is null) return false;
                results = [new DestinationResult(job.DestinationDirectory, matching, null)];
            }
            if (results is not { Count: > 0 } || results.Count != job.StorageJobs.Count || results.Any(d => d.Record is null))
                return false;
            var verifier = new BackupPointVerifier(storage, catalog);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var verified = false;
            for (var i = 0; i < results.Count; i++)
            {
                var record = results[i].Record!;
                if (record.JobId != job.Id || record.StorageIdentity != StorageAddress.Identity(job.StorageJobs[i])) return false;
                if (run.PendingDelivery?.Contains(record.Backup) == false) return false;
                if (RotatedReceipts?.Contains(record.Id) == true) continue;
                await verifier.VerifyAsync(record, job, timeout.Token);
                verified = true;
            }
            if (!verified) return false;
            await RemoveStagedArchiveAsync(run, job, workRoot, results[0].Record!.Backup, timeout.Token);
            if (!TryRemove(run, job, workRoot, DiagnosticLog.Current)) return false;
            BackupDeliveryJournal.Remove(run.WorkDirectory, run.RunId, results.Count);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.WorkCleanupFailed, DiagnosticLevel.Warning, error, job.Id, run.RunId);
            return false;
        }
    }
}

internal sealed record WorkFile(string Path, long Length, DateTime LastWriteUtc)
{
    internal static WorkFile Capture(string path)
    {
        var info = new FileInfo(path);
        return new(info.FullName, info.Length, info.LastWriteTimeUtc);
    }

    internal void RemoveIfUnchanged()
    {
        try { FileBackupPaths.RejectReparse(Path); }
        catch (FileNotFoundException) { return; }
        if (Capture(Path) != this) throw new IOException(AgentText.Get("Временный файл изменён после создания копии."));
        File.Delete(Path);
    }
}
