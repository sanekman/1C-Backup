using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

public sealed class AgentReliabilityTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
    public void Dispose() => Directory.Delete(root, true);

    private BackupJob Job => new()
    {
        Name = "SQL", Kind = DatabaseKind.SqlServer, Source = "A", DestinationDirectory = Folder("dest"), KeepLast = 1
    };

    private async Task<BackupRecord> Deliver(BackupJob job, string name)
    {
        var path = Path.Combine(Folder("stage"), name + ".bak");
        await File.WriteAllTextAsync(path, name);
        return (await new BackupCompletion(new FileBackupStorage(), Catalog)
            .CompleteAsync(job, path, Folder("stage"), DateTimeOffset.UtcNow)).Record;
    }

    private BackupCatalog Catalog => new(Path.Combine(root, "catalog.json"));

    [Fact]
    public async Task ChangedDatabaseHasNoCurrentCopyAndOwnQuota()
    {
        var a = Job;
        var old = await Deliver(a, "a");
        var b = a with { Source = "B" };
        var checker = new LatestBackupAudit(new FileBackupStorage(), Catalog);
        Assert.Equal(BackupAuditStatus.Missing, (await checker.CheckAsync(b)).Destinations.Single().Status);
        var first = await Deliver(b, "b1");
        var last = await Deliver(b, "b2");
        Assert.True(File.Exists(old.Backup.Location));
        Assert.False(File.Exists(first.Backup.Location));
        Assert.Equal(last.Id, (await checker.CheckAsync(b)).Destinations.Single().Record?.Id);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LegacyDatabaseUsesTheRetentionQuotaButIsNotTheCurrentPoint(int keepLast)
    {
        var job = Job with { KeepLast = keepLast };
        var original = await Deliver(job, "legacy");
        await Catalog.RemoveAsync(original.Id);
        var legacy = original with { DatabaseIdentity = null };
        await Catalog.RegisterAsync(job, legacy, default);
        Assert.Empty(LatestBackupAudit.CurrentPoints(job, await Catalog.ReadAsync()));
        var fresh = await Deliver(job, "current");
        Assert.Equal(keepLast == 2, File.Exists(legacy.Backup.Location));
        var records = await Catalog.ReadAsync();
        Assert.Equal(keepLast, records.Count);
        Assert.Equal(fresh.Id, Assert.Single(LatestBackupAudit.CurrentPoints(job, records)).Id);
    }

    [Fact]
    public void DatabaseIdentityFollowsTheServerAndPortButNotTheJobName()
    {
        var sql = Job with { SqlServer = new() { Server = "one" } };
        var pg = sql with { Kind = DatabaseKind.PostgreSql, SqlServer = null, PostgreSql = new() { Host = "one" } };
        var identities = new[]
        {
            sql, sql with { SqlServer = new() { Server = "two" } }, pg,
            pg with { PostgreSql = new() { Host = "two" } }, pg with { PostgreSql = new() { Host = "one", Port = 5433 } }
        }.Select(BackupRecord.IdentifyDatabase).ToArray();
        Assert.Equal(5, identities.Distinct().Count());
        Assert.Equal(identities[0], BackupRecord.IdentifyDatabase(sql with { Name = "renamed" }));
    }

    [Fact]
    public async Task SkippedDirectoryMarksSelectedChild()
    {
        var job = Job with { Kind = DatabaseKind.FilesAndFolders, Source = Folder("source"), FileBackupMode = FileBackupMode.Incremental };
        var folder = Folder("source/sub");
        var denied = false;
        var executor = new FileFolderBackupExecutor(Catalog, new(Folder("index")), enumerateSource: path =>
            denied && path == folder ? throw new UnauthorizedAccessException() : Directory.EnumerateFileSystemEntries(path));
        async Task<BackupRecord> Capture(string work)
        {
            var archive = await executor.CreateAsync(job, Folder(work), default);
            return (await new BackupCompletion(new FileBackupStorage(), Catalog)
                .CompleteAsync(job, archive, Folder("stage"), DateTimeOffset.UtcNow)).Record;
        }
        File.WriteAllText(Path.Combine(folder, "book.txt"), "v1");
        File.WriteAllText(Path.Combine(Folder("source/sub2"), "book.txt"), "other");
        await Capture("first");
        denied = true;
        var partial = await Capture("second");
        var restorer = new FileBackupRestorer(new FileBackupStorage(), Catalog, Folder("work"));
        var items = await restorer.ReadContentsAsync(partial, job);
        Assert.True(items.Single(x => x.Path == "sub/book.txt").FromEarlierSnapshot);
        Assert.False(items.Single(x => x.Path == "sub2/book.txt").FromEarlierSnapshot);
        var result = await restorer.RestoreAsync(partial, job, Folder("out"), selectedPaths: ["sub/book.txt"]);
        Assert.Contains("sub", result.SkippedPaths!);
        var inspection = await restorer.InspectAsync(partial, job, verifyChain: true);
        Assert.Contains("sub", inspection.SkippedPaths);
        Assert.Equal(2L, inspection.Items.Single(i => i.Path == "sub/book.txt").Length);
    }

    [Fact]
    public async Task InterruptedRunRetriesReceiptWhenStorageReturns()
    {
        var job = Job;
        var record = await Deliver(job, "saved");
        await Catalog.RemoveAsync(record.Id);
        var history = new BackupRunHistory(Path.Combine(root, "runs.json"));
        var id = Guid.NewGuid();
        var work = Folder(id.ToString("N"));
        await history.SaveAsync(new(id, job.Id, job.Name, DateTimeOffset.UtcNow, null, BackupRunStatus.Running, work));
        BackupDeliveryJournal.Prepare(work, id);
        await BackupDeliveryJournal.WriteAsync(Path.Combine(work, "stage"), id, job, 0, record);
        var path = record.Backup.Location;
        File.Move(path, path + ".offline");
        Task Recover() => history.RecoverInterruptedDeliveriesAsync([job], root, Catalog, new FileBackupStorage());
        await Recover();
        var interrupted = (await history.ReadAsync()).Single();
        Assert.Equal(BackupRunStatus.Interrupted, interrupted.Status);
        File.Move(path + ".offline", path);
        await Recover();
        await Recover();
        Assert.Equal(record.Id, (await Catalog.ReadAsync()).Single().Id);
        Assert.Equal(interrupted.FinishedUtc, (await history.ReadAsync()).Single().FinishedUtc);
    }
}
