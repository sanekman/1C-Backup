using System.Text.Json;

namespace SPBackup.Core;

public sealed record BackupRecord(Guid Id, Guid JobId, string StorageIdentity, DateTimeOffset CompletedUtc, StoredBackup Backup)
{
    // Allocated before delivery. All mirrors, retries and repairs retain the same ordinal.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? FileSequence { get; init; }

    // Absent in pre-migration catalogs. Never infer an old database from today's job.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DatabaseIdentity { get; init; }

    public static string? IdentifyDatabase(BackupJob job)
    {
        if (job.IsFileSnapshot) return null;
        var source = job.Kind == DatabaseKind.OneCFile && OperatingSystem.IsWindows()
            ? job.Source.ToUpperInvariant() : job.Source;
        var endpoint = job.Kind switch
        {
            DatabaseKind.SqlServer => job.SqlServer?.Server ?? "",
            DatabaseKind.PostgreSql => job.PostgreSql?.Host ?? "localhost",
            _ => ""
        };
        var port = job.Kind == DatabaseKind.PostgreSql ? job.PostgreSql?.Port ?? 5432 : 0;
        var key = JsonSerializer.SerializeToUtf8Bytes(new { job.Kind, endpoint, port, source });
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key));
    }
}

/// <summary>Persistent ownership ledger. Use one instance in the service process.</summary>
public sealed class BackupCatalog(string path)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private sealed record Sequence(long Last);

    internal async Task<long> ReserveFileSequenceAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var counter = new AgentJsonFile<Sequence>(path + ".sequence");
            var saved = await counter.ReadBoundedAsync(1024, token);
            // A restored catalog can be newer than the local counter.
            var floor = (await ReadCoreAsync(token)).Max(r => r.FileSequence) ?? 0;
            var next = checked(Math.Max(saved?.Last ?? 0, floor) + 1);
            await counter.WriteAsync(new(next), token);
            return next;
        }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<BackupRecord>> ReadAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try { return await ReadCoreAsync(cancellationToken); }
        finally { gate.Release(); }
    }

    public Task<BackupRecord> RegisterAsync(BackupJob job, StoredBackup backup, DateTimeOffset completedUtc,
        CancellationToken cancellationToken = default) =>
        RegisterAsync(job, CreateRecord(job, backup, completedUtc), cancellationToken);

    internal static BackupRecord CreateRecord(BackupJob job, StoredBackup backup, DateTimeOffset completedUtc) =>
        new(Guid.NewGuid(), job.Id, StorageAddress.Identity(job), completedUtc.ToUniversalTime(), backup)
        { DatabaseIdentity = BackupRecord.IdentifyDatabase(job) };

    internal async Task<BackupRecord> RegisterAsync(BackupJob job, BackupRecord record, CancellationToken cancellationToken,
        BackupRecord? replaceMissing = null)
    {
        if (job.Validate().Count != 0 || record.JobId != job.Id || record.StorageIdentity != StorageAddress.Identity(job))
            throw new ArgumentException(AgentText.Get("Некорректное задание или принадлежность копии."), nameof(job));
        StorageAddress.ValidateLocation(job, record.Backup);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var records = await ReadCoreAsync(cancellationToken);
            var comparison = OperatingSystem.IsWindows() && (job.StorageKind is StorageKind.LocalDirectory or StorageKind.NetworkShare)
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (records.Contains(record)) return record;
            if (records.Any(r => string.Equals(r.Backup.Location, record.Backup.Location, comparison)))
                throw new InvalidDataException(AgentText.Get("Копия с этим расположением уже зарегистрирована."));
            // Publish the new location and retire the missing one in a single catalog write.
            if (replaceMissing is not null && (replaceMissing.JobId != record.JobId
                || replaceMissing.StorageIdentity != record.StorageIdentity
                || replaceMissing.Backup.FileSnapshot != record.Backup.FileSnapshot
                || replaceMissing.Backup.Length != record.Backup.Length
                || !string.Equals(replaceMissing.Backup.Sha256, record.Backup.Sha256, StringComparison.OrdinalIgnoreCase)
                || !records.Remove(replaceMissing)))
                throw new InvalidDataException(AgentText.Get("Запись о пропавшей копии изменилась. Обновите каталог."));
            records.Add(record);
            await SaveCoreAsync(records, cancellationToken);
            return record;
        }
        finally { gate.Release(); }
    }

    public async Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var records = await ReadCoreAsync(cancellationToken);
            records.RemoveAll(r => r.Id == id);
            await SaveCoreAsync(records, cancellationToken);
        }
        finally { gate.Release(); }
    }

    private async Task<List<BackupRecord>> ReadCoreAsync(CancellationToken cancellationToken)
    {
        await using var stream = await AtomicProfileFile.OpenReadAsync(path, cancellationToken);
        if (stream is null) return [];
        var records = await JsonSerializer.DeserializeAsync<List<BackupRecord>>(stream, Options, cancellationToken)
            ?? throw new InvalidDataException(AgentText.Get("Журнал копий содержит null."));
        Validate(records);
        return records;
    }

    private static void Validate(IReadOnlyList<BackupRecord> records)
    {
        if (records.Any(r => r is null || r.Id == Guid.Empty || r.JobId == Guid.Empty ||
            string.IsNullOrWhiteSpace(r.StorageIdentity) || r.Backup is null ||
            string.IsNullOrWhiteSpace(r.Backup.Location) || r.Backup.Length < 0 || r.Backup.FileCount is < 0 || r.Backup.Sha256 is null ||
            (r.Backup.ArchivePasswordKey is not null && (string.IsNullOrWhiteSpace(r.Backup.ArchivePasswordKey)
                || r.Backup.ArchivePasswordKey.Length > 512 || r.Backup.ArchivePasswordKey.Any(char.IsControl))) ||
            (r.Backup.OriginalFileName is { } name && (string.IsNullOrWhiteSpace(name) || name.Length > 255
                || name is "." or ".." || name.Any(char.IsControl) || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)) ||
            r.Backup.Sha256.Length != 64 || r.Backup.Sha256.Any(c => !Uri.IsHexDigit(c))) ||
            records.Select(r => r.Id).Distinct().Count() != records.Count ||
            records.Select(r => r.Backup.Location).Distinct().Count() != records.Count)
            throw new InvalidDataException(AgentText.Get("Журнал копий содержит некорректные или повторяющиеся записи."));
        foreach (var record in records) record.Backup.FileSnapshot?.Validate();
        var numbered = records.Where(r => r.FileSequence.HasValue).ToArray();
        if (numbered.Any(r => r.FileSequence <= 0 || r.Backup.FileSnapshot is null)
            || numbered.GroupBy(r => (r.JobId, r.FileSequence)).Any(g => g.Select(r => r.Backup.FileSnapshot!.SnapshotId).Distinct().Skip(1).Any()))
            throw new InvalidDataException(AgentText.Get("Нарушен порядок создания файловых снимков."));
        if (records.Where(record => record.Backup.FileSnapshot is not null)
            .GroupBy(record => (record.JobId, record.StorageIdentity, record.Backup.FileSnapshot!.SnapshotId)).Any(group => group.Count() > 1))
            throw new InvalidDataException(AgentText.Get("Журнал содержит повторяющиеся файловые снимки в одном хранилище."));
    }

    private async Task SaveCoreAsync(List<BackupRecord> records, CancellationToken cancellationToken)
    {
        Validate(records);
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, records, Options, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            AtomicProfileFile.Publish(temporary, fullPath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
