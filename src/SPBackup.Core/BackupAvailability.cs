namespace SPBackup.Core;

public sealed record StorageCapacity(long? FreeBytes, long? EstimatedBytes, int Samples)
{
    public long? CopiesRemaining => EstimatedBytes is > 0 ? FreeBytes / EstimatedBytes : null;
}

public static class BackupAvailability
{
    // A successful integrity check is evidence about bytes, not a guarantee that a DB will start.
    public static async Task<BackupRecord?> LatestVerifiedAsync(BackupJob job, IReadOnlyList<BackupRecord> records,
        IReadOnlyDictionary<Guid, BackupVerificationEntry> checks, CancellationToken token)
    {
        if (records.Count == 0) return null;
        using var dav = job.Kind == DatabaseKind.WebDav ? await WebDavClient.OpenAsync(job, token) : null;
        foreach (var point in LatestBackupAudit.CurrentPoints(job, records))
        {
            token.ThrowIfCancellationRequested();
            if (point.Backup.FileSnapshot?.IsIncomplete == true ||
                dav is not null && point.Backup.FileSnapshot?.SourceIdentity != dav.SourceIdentity ||
                !checks.TryGetValue(point.Id, out var check) || !check.Matches(point) ||
                check.Outcome != BackupVerificationOutcome.Verified) continue;
            try
            {
                if (point.Backup.FileSnapshot is not null &&
                    FileBackupChains.Resolve(point, records).Any(item => checks.TryGetValue(item.Id, out var other)
                        && other.Matches(item) && other.CheckedUtc >= check.CheckedUtc
                        && other.Outcome == BackupVerificationOutcome.Failed)) continue;
                return point;
            }
            catch (InvalidDataException) { /* A broken chain must not hide an older complete point. */ }
        }
        return null;
    }

    public static async Task<StorageCapacity> CapacityAsync(RoutedBackupStorage storage, BackupJob target,
        IReadOnlyList<BackupRecord> records, CancellationToken token)
    {
        if (target.StorageKind is not (StorageKind.LocalDirectory or StorageKind.NetworkShare))
            return new(null, null, 0);
        var free = await storage.AvailableBytesAsync(target, token);
        var key = StorageAddress.Identity(target);
        var sizes = records.Where(r => r.JobId == target.Id && r.StorageIdentity == key
                && r.Backup.Length > 0 && r.Backup.FileSnapshot?.IsIncomplete != true)
            .OrderByDescending(r => r.CompletedUtc).Take(10).Select(r => r.Backup.Length).ToArray();
        return new(free, sizes.Length == 0 ? null : (long)decimal.Ceiling(sizes.Average(n => (decimal)n)), sizes.Length);
    }
}
