using System.Security.Cryptography;
using System.Text.Json;

namespace SPBackup.Core;

// Only a ready artifact is eligible. Never reconstruct a dump or pick a file by age/name pattern.
internal sealed record PendingDelivery(string Scope, DateTimeOffset CompletedUtc, StoredBackup Artifact)
{
    public long? FileSequence { get; init; }

    internal static string JobScope(BackupJob job) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            job.Id, job.Kind, job.Source, job.WebDav, job.SqlServer, job.PostgreSql, job.OneCMethod,
            job.ArchiveCopies, job.ArchivePasswordKey, job.TemporaryDirectory,
            Targets = job.StorageJobs.Select(t => new
            {
                t.StorageKind, t.DestinationDirectory, t.NetworkShare, t.Ftp, t.WebDavStorageKey,
                t.GoogleDrive, t.RemoteGateway
            })
        })));

    internal static async Task<PendingDelivery> CaptureAsync(BackupJob job, PreparedBackup prepared,
        DateTimeOffset completedUtc, CancellationToken token)
    {
        await using var input = File.OpenRead(prepared.Path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
        return new(JobScope(job), completedUtc, new StoredBackup(Path.GetFullPath(prepared.Path), input.Length, hash)
        {
            ArchivePasswordKey = job.ArchivePasswordKey, FileSnapshot = prepared.FileSnapshot,
            RestoredBytes = prepared.RestoredBytes, FileCount = prepared.FileCount
        }) { FileSequence = prepared.FileSequence };
    }

    internal bool Contains(StoredBackup stored) => stored.Length == Artifact.Length &&
        string.Equals(stored.Sha256, Artifact.Sha256, StringComparison.OrdinalIgnoreCase) &&
        stored.FileSnapshot == Artifact.FileSnapshot && stored.ArchivePasswordKey == Artifact.ArchivePasswordKey;

    internal bool Matches(BackupRun run, BackupJob job, string workRoot)
    {
        var expected = Path.Combine(Path.GetFullPath(job.TemporaryDirectory ?? workRoot), run.RunId.ToString("N"));
        return Scope == JobScope(job) && Artifact.ArchivePasswordKey == job.ArchivePasswordKey
            && string.Equals(expected, run.WorkDirectory, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    // The read lease excludes writers and deletion on Windows until StoreAsync has finished.
    internal async Task<FileStream> OpenVerifiedAsync(BackupRun run, BackupJob job, CancellationToken token)
    {
        var path = Path.GetFullPath(Artifact.Location);
        var directory = Path.GetDirectoryName(path);
        var work = run.WorkDirectory;
        if (job.ShouldArchiveCopy)
        {
            var archive = Path.Combine(work, "archive");
            if (directory != Path.Combine(archive, run.RunId.ToString("N")) ||
                !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(AgentText.Get("Архив не принадлежит запуску."));
            FileBackupPaths.RejectReparse(work);
            FileBackupPaths.RejectReparse(archive);
            FileBackupPaths.RejectReparse(directory);
        }
        else if (directory == work && run.PendingCleanup?.Files.Any(f => f.Path == path) == true)
            FileBackupPaths.RejectReparse(work);
        else if (job.Kind != DatabaseKind.SqlServer || job.SqlServer is null ||
            run.PendingCleanup?.SqlSource?.Path != path || !PendingWorkCleanup.IsSqlSource(path, job.SqlServer))
            throw new InvalidDataException(AgentText.Get("Файл не принадлежит запуску."));

        FileBackupPaths.RejectReparse(path);
        var lease = File.OpenRead(path);
        try
        {
            if (lease.Length != Artifact.Length || !string.Equals(Artifact.Sha256,
                Convert.ToHexString(await SHA256.HashDataAsync(lease, token)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(AgentText.Get("Готовая копия изменилась. Размер или SHA-256 не совпадает."));
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
}
