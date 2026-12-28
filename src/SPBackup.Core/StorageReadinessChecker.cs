using System.Security.Cryptography;

namespace SPBackup.Core;

public enum StorageCheckStage { Connecting, Writing, Reading, Deleting }

public sealed record StorageCheckResult(string Destination, bool Succeeded, string? Error)
{
    public StorageCheckStage? FailedStage { get; init; }
    public bool CleanupFailed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string FailureStageDescription => FailedStage switch
    {
        StorageCheckStage.Connecting => AgentText.Get("Подготовка и подключение к хранилищу"),
        StorageCheckStage.Writing => AgentText.Get("Запись тестового файла"),
        StorageCheckStage.Reading => AgentText.Get("Чтение и проверка тестового файла"),
        StorageCheckStage.Deleting => AgentText.Get("Удаление тестового файла"),
        _ => AgentText.Get("Этап не определён")
    };
    public long? AvailableBytes { get; init; }
    public string AvailableSpaceDescription => AvailableBytes is { } bytes ? BackupDiskSpace.Format(bytes) : AgentText.Get("Не удалось определить");
}
public sealed record StorageCheckReport(string TemporaryDirectory, string? TemporaryError,
    IReadOnlyList<StorageCheckResult> Destinations, bool Cancelled)
{
    public StorageCheckIdentity? ExecutionIdentity { get; init; }
    public DateTimeOffset? StartedUtc { get; init; }
    public DateTimeOffset? FinishedUtc { get; init; }
    public long? TemporaryAvailableBytes { get; init; }
    public string TemporaryAvailableSpaceDescription => TemporaryAvailableBytes is { } bytes ? BackupDiskSpace.Format(bytes) : AgentText.Get("Не удалось определить");
}

/// <summary>Checks write, read and deletion using only uniquely named disposable files, never a backup catalog.</summary>
public sealed class StorageReadinessChecker(IBackupStorage storage, string defaultWorkRoot)
{
    public async Task<StorageCheckReport> CheckAsync(BackupJob job, CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow;
        var errors = job.Validate();
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" ", errors));
        cancellationToken.ThrowIfCancellationRequested();
        var identity = StorageCheckIdentity.Current();
        var root = Path.GetFullPath(job.TemporaryDirectory ?? defaultWorkRoot);
        var work = Path.Combine(root, "storage-check-" + Guid.NewGuid().ToString("N"));
        var probe = Path.Combine(work, "onec-storage-check-" + Guid.NewGuid().ToString("N") + ".probe");
        var results = new List<StorageCheckResult>();
        string? temporaryError = null;
        var cancelled = false;
        var ownsWork = false;
        try
        {
            if (File.Exists(root)) throw new IOException(AgentText.Get("Вместо временной папки указан файл. Выберите другую папку."));
            if (Directory.Exists(work)) throw new IOException(AgentText.Get("Тестовая рабочая папка уже существует."));
            Directory.CreateDirectory(work);
            ownsWork = true;
            var bytes = RandomNumberGenerator.GetBytes(4096);
            await using (var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                await file.WriteAsync(bytes, cancellationToken);
                await file.FlushAsync(cancellationToken);
                file.Flush(flushToDisk: true);
            }
            if (!(await File.ReadAllBytesAsync(probe, cancellationToken)).AsSpan().SequenceEqual(bytes))
                throw new IOException(AgentText.Get("Не пройдена проверка чтения временного файла."));

            foreach (var target in job.StorageJobs)
            {
                var label = new BackupDestination { StorageKind = target.StorageKind,
                    DestinationDirectory = target.DestinationDirectory, Ftp = target.Ftp, NetworkShare = target.NetworkShare, GoogleDrive = target.GoogleDrive, RemoteGateway = target.RemoteGateway, KeepLast = target.KeepLast }.Description;
                if (cancellationToken.IsCancellationRequested)
                { cancelled = true; results.Add(new(label, false, AgentText.Get("Проверка отменена."))); continue; }
                StoredBackup? stored = null;
                string? error = null;
                var stage = StorageCheckStage.Connecting;
                StorageCheckStage? failedStage = null;
                var cleanupFailed = false;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    await storage.PrepareAsync(target, timeout.Token);
                    stage = StorageCheckStage.Writing;
                    stored = await storage.StoreAsync(probe, target, timeout.Token);
                    stage = StorageCheckStage.Reading;
                    await storage.VerifyAsync(stored, target, timeout.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                { cancelled = true; failedStage = stage; error = AgentText.Get("Проверка отменена."); }
                catch (OperationCanceledException) { failedStage = stage; error = AgentText.Get("Превышено время проверки хранилища (30 секунд)."); }
                catch (Exception ex)
                {
                    failedStage = stage;
                    error = ex is IOException && (target.StorageKind is StorageKind.LocalDirectory or StorageKind.NetworkShare) && File.Exists(target.DestinationDirectory)
                        ? AgentText.Get("Вместо папки хранилища указан файл. Выберите другую папку.") : ex.Message;
                }
                finally
                {
                    if (stored is not null)
                    {
                        // Cancellation cannot abandon a delivered probe; cleanup has its own bounded token.
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        try { await storage.DeleteAsync(stored, target, cleanup.Token); }
                        catch (Exception ex)
                        {
                            cleanupFailed = true;
                            failedStage ??= StorageCheckStage.Deleting;
                            error = (error is null ? "" : error + " ")
                                + AgentText.Get("Не удалось удалить тестовый файл: ") + stored.Location + ". " + ex.Message;
                        }
                    }
                }
                results.Add(new(label, error is null, error) {
                    FailedStage = failedStage, CleanupFailed = cleanupFailed,
                    AvailableBytes = error is null && !cancellationToken.IsCancellationRequested
                        && target.StorageKind is StorageKind.LocalDirectory or StorageKind.NetworkShare
                        ? BackupDiskSpace.AvailableBytes(target.DestinationDirectory) : null });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { cancelled = true; temporaryError = AgentText.Get("Проверка временной папки отменена."); }
        catch (Exception ex) { temporaryError = ex.Message; }
        finally
        {
            if (ownsWork)
            {
                try { Directory.Delete(work, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { temporaryError = (temporaryError is null ? "" : temporaryError + " ") + AgentText.Get("Не удалось удалить тестовую рабочую папку: ") + work + ". " + ex.Message; }
            }
        }
        return new(root, temporaryError, results, cancelled || cancellationToken.IsCancellationRequested)
        { ExecutionIdentity = identity, StartedUtc = started, FinishedUtc = DateTimeOffset.UtcNow, TemporaryAvailableBytes = temporaryError is null && !cancelled && !cancellationToken.IsCancellationRequested
            ? BackupDiskSpace.AvailableBytes(root) : null };
    }
}
