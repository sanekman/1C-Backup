using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

public sealed class DeliveryRecoveryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "spbackup-delivery-recovery-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task InterruptedDeliveryIsRecoveredAtMostOnceAfterCheckingStoredBytes(bool registered, bool damaged, bool hasReceipt)
    {
        Directory.CreateDirectory(root);
        var workRoot = Path.Combine(root, "work");
        var catalog = new BackupCatalog(Path.Combine(root, "copies.json"));
        var history = new BackupRunHistory(Path.Combine(root, "runs.json"));
        var storage = new FileBackupStorage();
        var job = new BackupJob { Id = Guid.NewGuid(), Name = "Recovery",
            Source = "test", DestinationDirectory = Path.Combine(root, "destination") };
        var runId = Guid.NewGuid();
        var work = Path.Combine(workRoot, runId.ToString("N"));
        var staging = Path.Combine(work, "archive");
        var now = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(work);
        var dump = Path.Combine(work, "known.dt");
        await File.WriteAllTextAsync(dump, "known archive");
        await history.SaveAsync(new(runId, job.Id, job.Name, now, null, BackupRunStatus.Running, work)
            { PendingCleanup = PendingWorkCleanup.Capture(job, work, dump) });
        BackupDeliveryJournal.Prepare(work, runId);
        await BackupDeliveryJournal.WriteAsync(staging, runId, job, 0, null, "known.dt");
        var source = Path.Combine(root, "known.dt");
        await File.WriteAllTextAsync(source, "known archive");
        var stage = Path.Combine(staging, runId.ToString("N"));
        Directory.CreateDirectory(stage);
        File.Copy(source, Path.Combine(stage, "staged.zip"));
        var backup = await storage.StoreAsync(source, job);
        var record = BackupCatalog.CreateRecord(job, backup, now);
        if (hasReceipt) await BackupDeliveryJournal.WriteAsync(staging, runId, job, 0, record);
        if (registered) await catalog.RegisterAsync(job, record, default);
        if (damaged) await File.AppendAllTextAsync(backup.Location, " damaged");
        var unrelated = Path.Combine(job.DestinationDirectory, "unknown.dt");
        await File.WriteAllTextAsync(unrelated, "unrelated");

        await history.RecoverInterruptedDeliveriesAsync([job], workRoot, catalog, storage);
        await history.RecoverInterruptedDeliveriesAsync([job], workRoot, catalog, storage);

        var result = Assert.Single(await history.ReadAsync());
        Assert.Equal(BackupRunStatus.Interrupted, result.Status);
        var destination = Assert.Single(result.Destinations!);
        var entries = await catalog.ReadAsync();
        if (damaged || !hasReceipt)
        {
            Assert.Empty(entries);
            Assert.Null(destination.Record);
            Assert.Contains(damaged ? backup.Location : "known.dt", destination.Error);
        }
        else
        {
            Assert.Equal(record, Assert.Single(entries));
            Assert.Equal(record, destination.Record);
        }
        Assert.Equal(damaged || !hasReceipt, Directory.Exists(work));
        Assert.Equal(damaged || !hasReceipt, Directory.Exists(Path.Combine(workRoot, ".delivery-" + runId.ToString("N"))));
        Assert.True(File.Exists(backup.Location));
        Assert.Equal("unrelated", await File.ReadAllTextAsync(unrelated));
    }

    [Fact]
    public async Task CleanupPreservesUnrelatedFilesEvenInsideTheRunDirectory()
    {
        var id = Guid.NewGuid();
        var job = new BackupJob { Name = "Recovery", Source = "fixture", DestinationDirectory = Path.Combine(root, "copies") };
        var work = Path.Combine(root, id.ToString("N"));
        Directory.CreateDirectory(work);
        var dump = Path.Combine(work, "database.dt");
        var other = Path.Combine(work, "other.dt");
        await File.WriteAllTextAsync(dump, "data");
        await File.WriteAllTextAsync(other, "keep");
        var cleanup = PendingWorkCleanup.Capture(job, work, dump);
        var backup = await new FileBackupStorage().StoreAsync(dump, job);
        var now = DateTimeOffset.UtcNow;
        var run = new BackupRun(id, job.Id, job.Name, now, now, BackupRunStatus.Succeeded, work, backup);
        var warnings = new List<string>();
        Assert.False(cleanup.TryRemove(run, job, root, DiagnosticLog.Current, warnings));
        Assert.Single(warnings);
        Assert.False(File.Exists(dump));
        Assert.Equal("keep", await File.ReadAllTextAsync(other));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
