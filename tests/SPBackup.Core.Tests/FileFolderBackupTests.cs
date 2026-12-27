using System.IO.Compression;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

public sealed partial class FileFolderBackupTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "onec-file-folders-" + Guid.NewGuid().ToString("N"));
    private readonly BackupCatalog catalog;
    private readonly BackupRunHistory history;
    private readonly FileBackupStorage storage = new();
    private readonly Guid jobId = Guid.NewGuid();
    private sealed class NoDatabase : IBackupExecutor
    { public Task<string> CreateAsync(BackupJob job, string work, CancellationToken token) => throw new InvalidOperationException("A file job must not call a database executor"); }
    private sealed class Passwords : IArchivePasswordStore
    { public Task<string> GetAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult("fixture архив AES password"); }
    public FileFolderBackupTests()
    {
        Directory.CreateDirectory(root); Directory.CreateDirectory(Source); Directory.CreateDirectory(RestoreParent);
        catalog = new(Path.Combine(root, "copies.json")); history = new(Path.Combine(root, "runs.json"));
    }
    private string Source => Path.Combine(root, "source");
    private string RestoreParent => Path.Combine(root, "restores");
    private BackupJob Job => new() { Id = jobId, Name = "files", Kind = DatabaseKind.FilesAndFolders, Source = Source,
        DestinationDirectory = Path.Combine(root, "copies"), TemporaryDirectory = Path.Combine(root, "hdd-work"),
        KeepLast = 1, ScheduleKind = ScheduleKind.Manual, Enabled = false, FileBackupMode = FileBackupMode.Incremental,
        FullBackupEvery = 3 };
    private LocalBackupRunner Runner(IArchivePasswordStore? passwords = null) => new(new NoDatabase(),
        new BackupCompletion(storage, catalog, passwords), history, Path.Combine(root, "default-work"));
    private FileBackupRestorer Restorer(IArchivePasswordStore? passwords = null) => new(storage, catalog, Path.Combine(root, "default-work"), passwords);
    private async Task<BackupRecord> Run(BackupJob? job = null, IArchivePasswordStore? passwords = null)
    {
        var run = await Runner(passwords).RunAsync(job ?? Job); Assert.True(run.Status == BackupRunStatus.Succeeded, run.Error);
        Assert.False(Directory.Exists(run.WorkDirectory));
        return (await catalog.ReadAsync()).Single(record => record.Backup == run.Backup);
    }

    [Fact]
    public async Task SelectedPathsRestoreFromRegisteredArchivesAcrossDestinations()
    {
        Directory.CreateDirectory(Path.Combine(Source, "empty"));
        await File.WriteAllTextAsync(Path.Combine(Source, "keep.txt"), "older");
        await File.WriteAllTextAsync(Path.Combine(Source, "other.txt"), "leave out");
        var job = Job with { AdditionalDestinations = [new() { DestinationDirectory = Path.Combine(root, "second"), KeepLast = 2 }] };
        var fullRun = await Runner().RunAsync(job);
        Assert.Equal(BackupRunStatus.Succeeded, fullRun.Status);
        await File.WriteAllTextAsync(Path.Combine(Source, "keep.txt"), "newest");
        var nextRun = await Runner().RunAsync(job);
        Assert.Equal(BackupRunStatus.Succeeded, nextRun.Status);
        var points = await catalog.ReadAsync();
        var full = points.Where(record => record.Backup.FileSnapshot!.IsFull).ToArray();
        var increment = points.Where(record => !record.Backup.FileSnapshot!.IsFull).Last();
        var missing = Assert.Single(full, record => record.StorageIdentity == increment.StorageIdentity);
        File.Delete(missing.Backup.Location);
        var firstDestination = Assert.Single(full, record => record.StorageIdentity != increment.StorageIdentity);
        Assert.Equal(2, FileBackupChains.ResolveAcrossStorages(increment, job, points, checkLocalAvailability: true)
            .Select(record => record.StorageIdentity).Distinct().Count());
        var restorer = Restorer();
        var contents = await restorer.ReadContentsAsync(increment, job, allowOtherDestinations: true);
        Assert.Contains(contents, item => item.Path == "keep.txt" && !item.IsDirectory);
        Assert.Contains(contents, item => item.Path == "empty" && item.IsDirectory);
        Assert.Contains(contents, item => item.Path == "other.txt");
        var result = await restorer.RestoreAsync(increment, job, RestoreParent, selectedPaths: ["keep.txt", "empty"], allowOtherDestinations: true);
        Assert.Equal(1, result.Files);
        Assert.Equal("newest", await File.ReadAllTextAsync(Path.Combine(result.Directory, "keep.txt")));
        Assert.True(Directory.Exists(Path.Combine(result.Directory, "empty")));
        Assert.False(File.Exists(Path.Combine(result.Directory, "other.txt")));
        Assert.Equal(firstDestination, Assert.Single(await catalog.ReadAsync(), record => record.Id == firstDestination.Id));
        await Assert.ThrowsAsync<InvalidDataException>(() => restorer.RestoreAsync(increment, job, RestoreParent,
            selectedPaths: ["missing.txt"], allowOtherDestinations: true));
        Assert.Equal(result.Directory, Assert.Single(Directory.GetDirectories(RestoreParent)));
        var conflicting = firstDestination with { Backup = firstDestination.Backup with { Sha256 = new string('0', 64) } };
        Assert.Throws<InvalidDataException>(() => FileBackupChains.ResolveAcrossStorages(increment, job,
            points.Select(record => record.Id == conflicting.Id ? conflicting : record)));
        File.Delete(increment.Backup.Location);
        var recoveredContents = await restorer.ReadContentsAsync(increment, job, allowOtherDestinations: true);
        Assert.Contains(recoveredContents, item => item.Path == "keep.txt");
        var recovered = await restorer.RestoreAsync(increment, job, RestoreParent, selectedPaths: ["other.txt"], allowOtherDestinations: true);
        Assert.Equal("leave out", await File.ReadAllTextAsync(Path.Combine(recovered.Directory, "other.txt")));
    }

    [Fact]
    public async Task PortableEncryptedKitRestoresWithoutOriginalCatalogAndRejectsMissingArchive()
    {
        var kitParent = Directory.CreateDirectory(Path.Combine(root, "transfer")).FullName;
        var content = Path.Combine(Source, "data.txt");
        await File.WriteAllTextAsync(content, "before");
        var job = Job with { ArchivePasswordKey = "private-fixture-key" };
        await Run(job, new Passwords());
        await File.WriteAllTextAsync(content, "after the full backup");
        var point = await Run(job, new Passwords());
        var kit = await new FileRecoveryKit(storage).ExportAsync(point, job, catalog, kitParent);
        var metadata = await File.ReadAllTextAsync(Path.Combine(kit, FileRecoveryKit.ManifestName));
        Assert.DoesNotContain(Source, metadata);
        Assert.DoesNotContain("private-fixture-key", metadata);
        Assert.DoesNotContain("fixture архив AES password", metadata);
        var summary = await FileRecoveryKit.InspectAsync(kit);
        Assert.True(summary.Encrypted);
        Assert.Equal(2, summary.Archives);
        var independentWork = Path.Combine(root, "clean-work");
        await Assert.ThrowsAsync<InvalidDataException>(() => FileRecoveryKit.RestoreAsync(kit, RestoreParent, independentWork, null));
        File.Delete(Path.Combine(root, "copies.json"));
        Directory.Delete(job.DestinationDirectory, recursive: true);
        var restored = await FileRecoveryKit.RestoreAsync(kit, RestoreParent, independentWork, "fixture архив AES password");
        Assert.Equal("after the full backup", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "data.txt")));
        Assert.Equal(summary.SnapshotId, restored.SnapshotId);
        Assert.Empty(Directory.GetFileSystemEntries(independentWork));
        File.Delete(Path.Combine(kit, summary.SnapshotId.ToString("N") + ".zip"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => FileRecoveryKit.InspectAsync(kit));
        Assert.Equal(restored.Directory, Assert.Single(Directory.GetDirectories(RestoreParent)));
    }

    [Fact]
    public async Task FormerFilesystemDestinationRestoresTheRegisteredPointReadOnly()
    {
        var file = Path.Combine(Source, "original.txt");
        await File.WriteAllTextAsync(file, "prior NAS version");
        var previous = Job;
        var point = await Run(previous);
        var current = previous with { DestinationDirectory = Path.Combine(root, "new-destination") };
        var historical = HistoricalFileCopy.CreateReadJob(point, current);
        Assert.NotNull(historical);
        Assert.Equal(previous.DestinationDirectory, historical.DestinationDirectory);
        Assert.Null(HistoricalFileCopy.CreateReadJob(point with
            { Backup = point.Backup with { Location = Path.Combine(root, "foreign", "fixture.zip") } }, current));
        Assert.Null(HistoricalFileCopy.CreateReadJob(point with { JobId = Guid.NewGuid() }, current));
        var before = await File.ReadAllBytesAsync(point.Backup.Location);
        var result = await Restorer().RestoreAsync(point, historical, RestoreParent);
        Assert.Equal("prior NAS version", await File.ReadAllTextAsync(Path.Combine(result.Directory, "original.txt")));
        Assert.Equal(before, await File.ReadAllBytesAsync(point.Backup.Location));
        Assert.False(Directory.Exists(current.DestinationDirectory));
    }

    [Fact]
    public async Task MonitoredVerificationUsesCurrentCatalogAndShowsOlderVerifiedDestination()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "file.txt"), "first");
        var job = Job with { AdditionalDestinations = [new() { DestinationDirectory = Path.Combine(root, "second"), KeepLast = 2 }] };
        var fullRun = await Runner().RunAsync(job);
        Assert.Equal(BackupRunStatus.Succeeded, fullRun.Status);
        var catalogPath = Path.Combine(root, "copies.json");
        var verification = new BackupVerificationState(Path.Combine(root, "verification-state.json"));
        var records = await catalog.ReadAsync();
        var checkedAt = DateTimeOffset.UtcNow;
        await verification.RememberAsync(records.Select(record => BackupVerificationEntry.Create(record,
            BackupVerificationOutcome.Verified, BackupVerificationOrigin.LatestCopies, checkedAt)), records);
        await File.WriteAllTextAsync(Path.Combine(Source, "file.txt"), "next, with changed length");
        var nextRun = await Runner().RunAsync(job);
        Assert.Equal(BackupRunStatus.Succeeded, nextRun.Status);
        records = await catalog.ReadAsync();
        var primary = records.Last(record => record.StorageIdentity == StorageAddress.Identity(job));
        await verification.RememberAsync([BackupVerificationEntry.Create(primary, BackupVerificationOutcome.Verified,
            BackupVerificationOrigin.LatestCopies, checkedAt.AddMinutes(1))], records);

        var checks = (await MonitoredFileCopyChecks.ReadAsync(root, catalogPath, [job], default))[job.Id];
        Assert.Equal(primary.Backup.FileSnapshot!.SnapshotId, checks[0].SnapshotId);
        Assert.False(checks[0].OlderThanLatest);
        Assert.True(checks[1].OlderThanLatest);
        Assert.Equal(checkedAt, checks[1].CheckedUtc);
        var changed = job with { Source = Path.Combine(root, "new-source") };
        Assert.Empty(await MonitoredFileCopyChecks.ReadAsync(root, catalogPath, [changed], default));
    }

    [Fact]
    public async Task FirstIncrementalIsFullAndSubsequentChangesDeletesAndEmptyFoldersRestoreExactly()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "stable.txt"), "unchanged");
        await File.WriteAllTextAsync(Path.Combine(Source, "remove.txt"), "removed after baseline");
        Directory.CreateDirectory(Path.Combine(Source, "empty")); Directory.CreateDirectory(Path.Combine(Source, "nested"));
        var changed = Path.Combine(Source, "nested", "данные.txt"); await File.WriteAllTextAsync(changed, "before");
        var full = await Run(); Assert.True(full.Backup.FileSnapshot!.IsFull);
        Assert.StartsWith("files_", Path.GetFileName(full.Backup.Location));
        Assert.EndsWith("_" + full.Backup.FileSnapshot.SnapshotId.ToString("N")[..12] + ".files-full.zip", full.Backup.Location);
        File.Delete(Path.Combine(Source, "remove.txt")); await File.WriteAllTextAsync(changed, "after");
        await File.WriteAllTextAsync(Path.Combine(Source, "new.txt"), "added");
        var increment = await Run(); Assert.Equal(full.Backup.FileSnapshot.SnapshotId, increment.Backup.FileSnapshot!.ParentSnapshotId);
        Assert.StartsWith("files_", Path.GetFileName(increment.Backup.Location));
        Assert.EndsWith("_" + increment.Backup.FileSnapshot.SnapshotId.ToString("N")[..12] + ".files-incremental.zip", increment.Backup.Location);
        using (var zip = ZipFile.OpenRead(increment.Backup.Location))
        {
            Assert.DoesNotContain(zip.Entries, entry => entry.FullName == "data/stable.txt");
            Assert.Contains(zip.Entries, entry => entry.FullName == "data/nested/данные.txt");
            Assert.Contains(zip.Entries, entry => entry.FullName == "data/new.txt");
        }
        Assert.Equal(2, (await catalog.ReadAsync()).Count); // N=1 must retain the full basis.
        Assert.Contains((await history.ReadAsync()).Last().Warnings!, warning => warning.Contains("Для восстановления сохранено архивов"));
        var beforeCatalog = JsonSerializer.Serialize(await catalog.ReadAsync()); var beforeRuns = JsonSerializer.Serialize(await history.ReadAsync());
        var unrelated = Path.Combine(RestoreParent, "customer.txt"); await File.WriteAllTextAsync(unrelated, "keep");
        var restored = await Restorer().RestoreAsync(increment, Job, RestoreParent);
        Assert.Equal(2, restored.Archives); Assert.Equal(3, restored.Files);
        Assert.Equal("unchanged", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "stable.txt")));
        Assert.Equal("after", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "nested", "данные.txt")));
        Assert.Equal("added", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "new.txt")));
        Assert.False(File.Exists(Path.Combine(restored.Directory, "remove.txt"))); Assert.True(Directory.Exists(Path.Combine(restored.Directory, "empty")));
        Assert.Equal("keep", await File.ReadAllTextAsync(unrelated));
        Assert.Equal(beforeCatalog, JsonSerializer.Serialize(await catalog.ReadAsync())); Assert.Equal(beforeRuns, JsonSerializer.Serialize(await history.ReadAsync()));
    }

    [Fact]
    public async Task SameLengthAndTimestampContentChangeIsIncludedAndNoChangeIncrementStillRestores()
    {
        var file = Path.Combine(Source, "a.txt"); await File.WriteAllTextAsync(file, "1111"); var time = File.GetLastWriteTimeUtc(file);
        await Run(); await File.WriteAllTextAsync(file, "2222"); File.SetLastWriteTimeUtc(file, time);
        var changed = await Run();
        using (var zip = ZipFile.OpenRead(changed.Backup.Location)) Assert.Contains(zip.Entries, entry => entry.FullName == "data/a.txt");
        var noChangesJob = Job with { FullBackupEvery = 7 };
        var noChanges = await Run(noChangesJob);
        using (var zip = ZipFile.OpenRead(noChanges.Backup.Location)) Assert.Single(zip.Entries);
        var restored = await Restorer().RestoreAsync(noChanges, noChangesJob, RestoreParent);
        Assert.Equal(3, restored.Archives); Assert.Equal("2222", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "a.txt")));
    }

    [Fact]
    public async Task PeriodicFullReleasesOldChainAfterVerifiedRegistration()
    {
        var file = Path.Combine(Source, "a.txt"); await File.WriteAllTextAsync(file, "1");
        await Run(); await File.WriteAllTextAsync(file, "2"); await Run();
        await File.WriteAllTextAsync(file, "3"); var third = await Run(); Assert.Equal(2, third.Backup.FileSnapshot!.Depth);
        var old = (await catalog.ReadAsync()).ToArray(); Assert.Equal(3, old.Length);
        await File.WriteAllTextAsync(file, "4"); var next = await Run(); Assert.True(next.Backup.FileSnapshot!.IsFull);
        Assert.Single(await catalog.ReadAsync()); Assert.All(old, record => Assert.False(File.Exists(record.Backup.Location)));
        Assert.Single(Directory.GetFiles(Job.DestinationDirectory, "*.zip"));
        Assert.Equal("4", await File.ReadAllTextAsync(Path.Combine((await Restorer().RestoreAsync(next, Job, RestoreParent)).Directory, "a.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleFileAndEmptyDirectoryProduceRestorableFullArchives(bool singleFile)
    {
        var job = Job with { FileBackupMode = FileBackupMode.Full };
        if (singleFile) { var file = Path.Combine(Source, "file.bin"); await File.WriteAllBytesAsync(file, [0, 1, 255]); job = job with { Source = file }; }
        var record = await Run(job); var restored = await Restorer().RestoreAsync(record, job, RestoreParent);
        Assert.Equal(singleFile ? 1 : 0, restored.Files); Assert.True(record.Backup.FileSnapshot!.IsFull);
        if (singleFile) Assert.Equal(new byte[] { 0, 1, 255 }, await File.ReadAllBytesAsync(Path.Combine(restored.Directory, "file.bin")));
        else Assert.Empty(Directory.GetFileSystemEntries(restored.Directory));
    }

    [Fact]
    public async Task EncryptedFullAndIncrementalRestoreWithStoredOrEnteredPassword()
    {
        var file = Path.Combine(Source, "secret.txt"); await File.WriteAllTextAsync(file, "first");
        var passwords = new Passwords(); var job = Job with { ArchivePasswordKey = "fixture-key" };
        await Run(job, passwords); await File.WriteAllTextAsync(file, "second"); var latest = await Run(job, passwords);
        using (var zip = new ICSharpCode.SharpZipLib.Zip.ZipFile(latest.Backup.Location))
            foreach (ICSharpCode.SharpZipLib.Zip.ZipEntry entry in zip) { Assert.True(entry.IsCrypted); Assert.Equal(256, entry.AESKeySize); }
        var restored = await Restorer(passwords).RestoreAsync(latest, job, RestoreParent);
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "secret.txt")));
        var entered = await Restorer().RestoreAsync(latest, job, RestoreParent, passwordOverride: "fixture архив AES password");
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(entered.Directory, "secret.txt")));
        await Assert.ThrowsAnyAsync<Exception>(() => Restorer().RestoreAsync(latest, job, RestoreParent, passwordOverride: "wrong"));
        Assert.Equal(2, Directory.GetDirectories(RestoreParent).Length);
        Assert.DoesNotContain(Directory.GetFileSystemEntries(RestoreParent), path => path.EndsWith(".partial"));
    }

    [Fact]
    public async Task NewDestinationBackfillsTheChainAndPasswordChangeStartsANewFullBasis()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "content"); await Run();
        var job = Job with { AdditionalDestinations = [new() { DestinationDirectory = Path.Combine(root, "extra"), KeepLast = 2 }] };
        var run = await Runner().RunAsync(job); Assert.True(run.Status == BackupRunStatus.Succeeded, run.Error);
        Assert.All(run.Destinations!, result => Assert.False(result.Record!.Backup.FileSnapshot!.IsFull));
        foreach (var destination in run.Destinations!)
            Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine((await Restorer().RestoreAsync(destination.Record!, job, RestoreParent)).Directory, "a.txt")));
        var protectedJob = job with { ArchivePasswordKey = "new-password-key" };
        var protectedRun = await Runner(new Passwords()).RunAsync(protectedJob); Assert.True(protectedRun.Status == BackupRunStatus.Succeeded, protectedRun.Error);
        Assert.All(protectedRun.Destinations!, result => Assert.True(result.Record!.Backup.FileSnapshot!.IsFull));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostOrCorruptIndexRecoversVerifiedChainAndKeepsIncrementalPlan(bool corrupt)
    {
        var file = Path.Combine(Source, "a.txt"); await File.WriteAllTextAsync(file, "original");
        var job = Job with { FullBackupEvery = 7 };
        var full = await Run(job); await File.WriteAllTextAsync(file, "second"); var increment = await Run(job);
        var state = Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json");
        if (corrupt) await File.WriteAllTextAsync(state, "broken JSON"); else File.Delete(state);
        await File.WriteAllTextAsync(file, "third"); var recovered = await Run(job);
        Assert.False(recovered.Backup.FileSnapshot!.IsFull);
        Assert.Equal(increment.Backup.FileSnapshot!.SnapshotId, recovered.Backup.FileSnapshot.ParentSnapshotId);
        Assert.Equal(full.Backup.FileSnapshot!.SnapshotId, recovered.Backup.FileSnapshot.FullSnapshotId);
        Assert.Equal(2, recovered.Backup.FileSnapshot.Depth);
        var restored = await Restorer().RestoreAsync(recovered, job, RestoreParent);
        Assert.Equal("third", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "a.txt")));
    }

    [Fact]
    public async Task MissingArchiveRefusesRestoreWithoutPublishing()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "content"); var full = await Run();
        var inc = await Run(); Assert.False(inc.Backup.FileSnapshot!.IsFull);
        File.Delete(full.Backup.Location);
        await Assert.ThrowsAnyAsync<Exception>(() => Restorer().RestoreAsync(inc, Job, RestoreParent));
        Assert.Empty(Directory.GetFileSystemEntries(RestoreParent));
    }

    [Fact]
    public async Task StaleIndexAfterRegisteredDeliveryUsesNewestArchiveNotOlderCachedBasis()
    {
        var file = Path.Combine(Source, "a.txt"); await File.WriteAllTextAsync(file, "first");
        var job = Job with { FullBackupEvery = 7 };
        var full = await Run(job);
        var state = Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json"); var old = await File.ReadAllBytesAsync(state);
        await File.WriteAllTextAsync(file, "second"); var increment = await Run(job);
        await File.WriteAllBytesAsync(state, old); // Crash after catalog registration, before cache publication.
        var next = await Run(job);
        Assert.False(next.Backup.FileSnapshot!.IsFull);
        Assert.Equal(increment.Backup.FileSnapshot!.SnapshotId, next.Backup.FileSnapshot.ParentSnapshotId);
        using (var zip = ZipFile.OpenRead(next.Backup.Location)) Assert.DoesNotContain(zip.Entries, entry => entry.FullName == "data/a.txt");
        var restored = await Restorer().RestoreAsync(next, job, RestoreParent);
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "a.txt")));
    }

    [Fact]
    public async Task MissingAncestorWithCachedIndexPreservesPreviousIndependentRestorePoint()
    {
        var job = Job with { FullBackupEvery = 2, KeepLast = 2 };
        var sourceFile = Path.Combine(Source, "a.txt");
        await File.WriteAllTextAsync(sourceFile, "original");
        var original = await Run(job);
        await File.WriteAllTextAsync(sourceFile, "first change");
        await Run(job);
        var nextBasis = await Run(job);
        File.Delete(nextBasis.Backup.Location);

        await File.WriteAllTextAsync(sourceFile, "second change");
        var result = await Runner().RunAsync(job);

        Assert.Equal(BackupRunStatus.Failed, result.Status);
        Assert.True(Directory.Exists(result.WorkDirectory));
        var restored = await Restorer().RestoreAsync(original, job, RestoreParent);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "a.txt")));
    }

    [Theory]
    [InlineData(FileBackupMode.Full)]
    [InlineData(FileBackupMode.Incremental)]
    public async Task EmptySourcePreservesPreviousFileThroughTheNextFullBackup(FileBackupMode mode)
    {
        var job = Job with { FileBackupMode = mode, FullBackupEvery = 2 };
        var file = Path.Combine(Source, "a.txt");
        await File.WriteAllTextAsync(file, "original");
        var original = await Run(job);
        File.Delete(file);
        await Run(job);
        var current = await Run(job);

        Assert.True(current.Backup.FileSnapshot!.IsFull);
        Assert.Equal(0, current.Backup.FileCount);
        Assert.Empty(Directory.GetFiles((await Restorer().RestoreAsync(current, job, RestoreParent)).Directory));
        var restored = await Restorer().RestoreAsync(original, job, RestoreParent);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "a.txt")));
    }

    [Fact]
    public async Task ConfirmedEmptyCleanupAffectsOnlyTheSelectedDestinationAndRejectsAStalePreview()
    {
        var second = Path.Combine(root, "mirror");
        var job = Job with { FileBackupMode = FileBackupMode.Full, AdditionalDestinations = [new() { DestinationDirectory = second }] };
        var path = Path.Combine(Source, "a.txt");
        await File.WriteAllTextAsync(path, "before");
        var previous = await Runner().RunAsync(job);
        File.Delete(path);
        var empty = await Runner().RunAsync(job);
        var retention = new BackupRetention(catalog, storage);

        var first = empty.Destinations![0].Record!;
        var confirmed = Assert.IsType<BackupRecord>(await retention.PreviewEmptySourceCleanupAsync(job, first));
        Assert.Equal(previous.Destinations![0].Record, confirmed);
        var next = await Runner().RunAsync(job);
        await Assert.ThrowsAsync<InvalidDataException>(() => retention.ConfirmEmptySourceCleanupAsync(job, first, confirmed));
        Assert.True(File.Exists(confirmed.Backup.Location));

        var result = await retention.ConfirmEmptySourceCleanupAsync(job, next.Destinations![0].Record!, confirmed);
        Assert.Empty(result.Failures);
        Assert.Equal(confirmed.Id, Assert.Single(result.Deleted));
        Assert.False(File.Exists(confirmed.Backup.Location));
        Assert.True(File.Exists(previous.Destinations[1].Record!.Backup.Location));
        Assert.Null(await retention.PreviewEmptySourceCleanupAsync(job, next.Destinations[0].Record!));
    }

    [Fact]
    public async Task EmptyIncrementCannotReleaseItsOwnNonEmptyBasis()
    {
        var job = Job with { FullBackupEvery = 2 };
        var path = Path.Combine(Source, "a.txt");
        await File.WriteAllTextAsync(path, "before");
        var basis = await Run(job);
        File.Delete(path);
        var empty = await Run(job);
        var retention = new BackupRetention(catalog, storage);

        Assert.Null(await retention.PreviewEmptySourceCleanupAsync(job, empty));
        await Assert.ThrowsAsync<InvalidDataException>(() => retention.ConfirmEmptySourceCleanupAsync(job, empty, basis));
        Assert.True(File.Exists(basis.Backup.Location));
    }

    [Fact]
    public async Task ChangedSourceHasNoCurrentAuditUntilCopiedAndKeepsPreviousPoint()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "original");
        var original = await Run();
        var replacement = Directory.CreateDirectory(Path.Combine(root, "new-source")).FullName;
        var job = Job with { Source = replacement };
        var audit = new LatestBackupAudit(storage, catalog);
        Assert.Equal(BackupAuditStatus.Missing, Assert.Single((await audit.CheckAsync(job)).Destinations).Status);

        var newPoint = await Run(job);

        Assert.Equal(newPoint, Assert.Single((await audit.CheckAsync(job)).Destinations).Record);
        var restored = await Restorer().RestoreAsync(original, job, RestoreParent);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "a.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryRejectsMissingOrChangedAncestorAndKeepsOldArchives(bool missing)
    {
        var job = Job with { FullBackupEvery = 7, KeepLast = 10 };
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "content");
        var full = await Run(job); var increment = await Run(job);
        if (missing) File.Delete(full.Backup.Location); else await File.AppendAllTextAsync(full.Backup.Location, "changed");
        File.Delete(Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json"));
        var next = await Runner().RunAsync(job);
        Assert.Equal(BackupRunStatus.Failed, next.Status); Assert.Null(next.Backup);
        Assert.Contains("автоматически она не создаётся", next.Error);
        Assert.True(File.Exists(increment.Backup.Location));
        Assert.Equal(!missing, File.Exists(full.Backup.Location));
    }

    [Fact]
    public async Task EncryptedRecoveryUsesSavedPasswordAndRestoresOldAndNewContent()
    {
        var job = Job with { FullBackupEvery = 7, ArchivePasswordKey = "fixture-key" };
        var passwords = new Passwords(); var file = Path.Combine(Source, "secret.txt");
        await File.WriteAllTextAsync(file, "before"); await Run(job, passwords);
        File.Delete(Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json"));
        await File.WriteAllTextAsync(file, "after"); var next = await Run(job, passwords);
        Assert.False(next.Backup.FileSnapshot!.IsFull);
        var restored = await Restorer(passwords).RestoreAsync(next, job, RestoreParent);
        Assert.Equal("after", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "secret.txt")));
    }

    [Fact]
    public async Task RecoveredChainStillMakesFullCopyAtPlannedArchiveCount()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "data");
        await Run(); await Run();
        File.Delete(Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json"));
        var third = await Run(); Assert.False(third.Backup.FileSnapshot!.IsFull);
        File.Delete(Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json"));
        Assert.True((await Run()).Backup.FileSnapshot!.IsFull);
    }

    [Fact]
    public async Task InvalidManifestInReadableJsonCacheAlsoRecoversFromTheArchive()
    {
        var job = Job with { FullBackupEvery = 7 }; await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "data");
        var first = await Run(job);
        var path = Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        json["SnapshotId"] = System.Text.Json.Nodes.JsonValue.Create(Guid.Empty);
        await File.WriteAllTextAsync(path, json.ToJsonString());
        var next = await Run(job); Assert.False(next.Backup.FileSnapshot!.IsFull);
        Assert.Equal(first.Backup.FileSnapshot!.SnapshotId, next.Backup.FileSnapshot.ParentSnapshotId);
    }

    [Fact]
    public async Task UnwritableCacheStillContinuesFromVerifiedArchivesOnEveryRun()
    {
        var job = Job with { FullBackupEvery = 7 }; await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "data");
        var full = await Run(job);
        var directory = Path.Combine(root, "file-snapshots");
        Directory.Delete(directory, true); await File.WriteAllTextAsync(directory, "fixture blocks cache directory");
        var first = await Runner().RunAsync(job); Assert.Equal(BackupRunStatus.Succeeded, first.Status);
        Assert.False(first.Backup!.FileSnapshot!.IsFull);
        Assert.Contains(first.Warnings!, text => text.Contains("попробует восстановить"));
        Assert.DoesNotContain(first.Warnings!, text => text.Contains("будет полной"));
        var second = await Runner().RunAsync(job); Assert.Equal(BackupRunStatus.Succeeded, second.Status);
        Assert.False(second.Backup!.FileSnapshot!.IsFull);
        Assert.Equal(first.Backup.FileSnapshot.SnapshotId, second.Backup.FileSnapshot.ParentSnapshotId);
        Assert.True(File.Exists(full.Backup.Location));
    }

    [Fact]
    public async Task RecoveryUsesHealthyMirrorAndRepairsALaggingDestination()
    {
        var job = Job with { FullBackupEvery = 7, KeepLast = 10,
            AdditionalDestinations = [new() { DestinationDirectory = Path.Combine(root, "extra"), KeepLast = 10 }] };
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "data");
        await Run(job);
        var state = Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json"); File.Delete(state);
        var inc = await Run(job); Assert.False(inc.Backup.FileSnapshot!.IsFull);
        var records = await catalog.ReadAsync();
        var secondTip = records.Single(record => record.Backup.FileSnapshot?.SnapshotId == inc.Backup.FileSnapshot.SnapshotId
            && record.Backup.Location.StartsWith(Path.Combine(root, "extra")));
        await catalog.RemoveAsync(secondTip.Id); File.Delete(state);
        var continued = await Run(job);
        Assert.False(continued.Backup.FileSnapshot!.IsFull);
        foreach (var delivered in (await catalog.ReadAsync()).Where(record => record.Backup.FileSnapshot?.SnapshotId == continued.Backup.FileSnapshot.SnapshotId))
            Assert.Equal("data", await File.ReadAllTextAsync(Path.Combine((await Restorer().RestoreAsync(delivered, job, RestoreParent)).Directory, "a.txt")));
    }

    [Fact]
    public async Task ArchiveOutsideConfiguredStorageCannotBecomeARecoveredBasis()
    {
        var job = Job with { FullBackupEvery = 7, KeepLast = 10 }; await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "data");
        var full = await Run(job); var outside = Path.Combine(root, "outside.zip"); File.Copy(full.Backup.Location, outside);
        var edited = full with { Backup = full.Backup with { Location = outside } };
        await File.WriteAllTextAsync(Path.Combine(root, "copies.json"), JsonSerializer.Serialize(new[] { edited }));
        File.Delete(Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json"));
        var next = await Runner().RunAsync(job);
        Assert.Equal(BackupRunStatus.Failed, next.Status); Assert.Null(next.Backup);
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task CancellingRecoveryDoesNotPublishAnIndexOrChangeTheCatalog()
    {
        var job = Job with { FullBackupEvery = 7 }; await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "data");
        await Run(job); var snapshots = new FileBackupSnapshotStore(Path.Combine(root, "file-snapshots"));
        File.Delete(Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json"));
        var before = await File.ReadAllBytesAsync(Path.Combine(root, "copies.json"));
        using var stop = new CancellationTokenSource();
        using var progress = BackupProgressContext.Begin(job, Guid.NewGuid(), state => {
            if (state.Progress.Stage == BackupStage.Verifying) stop.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileBackupBases.ReadAsync(job,
            FileBackupManifest.IdentifySource(Source, false), catalog, snapshots, stop.Token));
        Assert.Null(await snapshots.ReadAsync(job.Id));
        Assert.Equal(before, await File.ReadAllBytesAsync(Path.Combine(root, "copies.json")));
    }

    [Fact]
    public async Task RegistrationOrderSurvivesClockRollbackAndStaleCache()
    {
        var clock = new BackupTestClock("2026-10-25T10:00:00Z");
        var job = Job with { FullBackupEvery = 7 }; var file = Path.Combine(Source, "a.txt");
        await File.WriteAllTextAsync(file, "old");
        var runner = new LocalBackupRunner(new NoDatabase(), new BackupCompletion(storage, catalog), history,
            Path.Combine(root, "default-work"), timeProvider: clock);
        var first = await runner.RunAsync(job); Assert.Equal(BackupRunStatus.Succeeded, first.Status);
        var state = Path.Combine(root, "file-snapshots", Job.Id.ToString("N") + ".json"); var old = await File.ReadAllBytesAsync(state);
        clock.Set("2026-10-25T09:00:00Z"); await File.WriteAllTextAsync(file, "new");
        var second = await runner.RunAsync(job); Assert.False(second.Backup!.FileSnapshot!.IsFull);
        var audit = await new LatestBackupAudit(storage, catalog).CheckAsync(job);
        Assert.Equal(second.Backup, Assert.Single(audit.Destinations).Record!.Backup);
        await File.WriteAllBytesAsync(state, old); // Disk cache predates the archive registered with an earlier wall clock.
        var third = await runner.RunAsync(job); Assert.Equal(BackupRunStatus.Succeeded, third.Status);
        Assert.False(third.Backup!.FileSnapshot!.IsFull);
        Assert.Equal(second.Backup.FileSnapshot.SnapshotId, third.Backup.FileSnapshot.ParentSnapshotId);
    }

    [Fact]
    public async Task AmbiguousLegacyOrderDefersDeletionOnlyUntilNewPointsFillTheQuota()
    {
        var job = Job with { FileBackupMode = FileBackupMode.Full, KeepLast = 2 };
        await File.WriteAllTextAsync(Path.Combine(Source, "file.txt"), "content");
        var a = await Run(job);
        var b = await Run(job);
        // Earlier agent delivered A after B, before persistent snapshot ordinals existed.
        await File.WriteAllTextAsync(Path.Combine(root, "copies.json"), JsonSerializer.Serialize(new[]
        {
            b with { FileSequence = null }, a with { FileSequence = null }
        }));
        var c = await Runner().RunAsync(job);
        Assert.Equal(BackupRunStatus.Succeeded, c.Status);
        Assert.Contains(c.Warnings!, warning => warning.Contains("неоднозначен"));
        Assert.True(File.Exists(a.Backup.Location));
        Assert.True(File.Exists(b.Backup.Location));
        var d = await Run(job);
        Assert.Equal(new[] { c.Backup, d.Backup }, (await catalog.ReadAsync()).Select(r => r.Backup));
        Assert.False(File.Exists(a.Backup.Location));
        Assert.False(File.Exists(b.Backup.Location));
    }

    [Fact]
    public async Task FullCopiesKeepTheImmediatePredecessorWhenTheClockMovesBack()
    {
        var clock = new BackupTestClock("2026-10-25T10:00:00Z");
        var job = Job with { FileBackupMode = FileBackupMode.Full, KeepLast = 2 };
        var file = Path.Combine(Source, "a.txt");
        var runner = new LocalBackupRunner(new NoDatabase(), new BackupCompletion(storage, catalog), history,
            Path.Combine(root, "default-work"), timeProvider: clock);
        var cases = new[] { ("10:00", "A"), ("09:00", "B"), ("09:01", "C"), ("09:02", "D") };
        foreach (var (time, content) in cases)
        {
            clock.Set($"2026-10-25T{time}:00Z");
            await File.WriteAllTextAsync(file, content);
            Assert.Equal(BackupRunStatus.Succeeded, (await runner.RunAsync(job)).Status);
        }

        var restored = new List<string>();
        foreach (var record in await catalog.ReadAsync())
            restored.Add(await File.ReadAllTextAsync(Path.Combine((await Restorer().RestoreAsync(record, job, RestoreParent)).Directory, "a.txt")));
        Assert.Equal(new[] { "C", "D" }, restored.Order());
    }

    [Fact]
    public async Task SourceAccessFailureKeepsPreviousCopyAndContinuesIncrementalPlan()
    {
        var file = Path.Combine(Source, "a.txt"); await File.WriteAllTextAsync(file, "content"); var first = await Run();
        await using (var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await Runner().RunAsync(Job);
            // A per-source read failure is recoverable on every platform.
            Assert.Equal(BackupRunStatus.Succeeded, result.Status); Assert.NotEmpty(result.Warnings!);
            var records = await catalog.ReadAsync(); Assert.Equal(2, records.Count);
            Assert.Contains(records, record => record.Backup.Location == first.Backup.Location);
            Assert.True(records.Single(record => record.Backup.Location == result.Backup!.Location).Backup.FileSnapshot!.IsIncomplete);
            Assert.Contains(result.Issues!, i => i.Code == "SourceIncomplete");
            Assert.Contains(result.Issues!, i => i.Code == "RetentionSkippedIncomplete");
        }
        Assert.True(File.Exists(first.Backup.Location));
        Assert.False((await Run()).Backup.FileSnapshot!.IsFull);
    }

    [Fact]
    public async Task StorageOrTemporaryFolderInsideSourceIsRejectedWithoutRecursiveBackup()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "content");
        foreach (var job in new[] { Job with { DestinationDirectory = Path.Combine(Source, "copies") }, Job with { TemporaryDirectory = Path.Combine(Source, "work") } })
        { var failed = await Runner().RunAsync(job); Assert.Equal(BackupRunStatus.Failed, failed.Status); Assert.Contains("вне исходной папки", failed.Error); }
        Assert.Empty(await catalog.ReadAsync()); Assert.False(Directory.Exists(Path.Combine(Source, "copies")));
    }
    [Fact]
    public async Task IndependentStoreLimitsRetainDifferentNumbersOfWholeChains()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "content");
        var job = Job with { FullBackupEvery = 2, AdditionalDestinations = [new() { DestinationDirectory = Path.Combine(root, "extra"), KeepLast = 3 }] };
        for (var i = 0; i < 5; i++)
        { var run = await Runner().RunAsync(job); Assert.True(run.Status == BackupRunStatus.Succeeded, run.Error); }
        var records = await catalog.ReadAsync();
        var primary = records.Where(record => Path.GetDirectoryName(record.Backup.Location) == job.DestinationDirectory).ToArray();
        var secondary = records.Where(record => Path.GetDirectoryName(record.Backup.Location) != job.DestinationDirectory).ToArray();
        Assert.Single(primary); Assert.Equal(3, secondary.Length);
        foreach (var record in records) FileBackupChains.Resolve(record, records);
        var selected = secondary.OrderBy(record => record.CompletedUtc).First();
        Assert.Equal("content", await File.ReadAllTextAsync(Path.Combine((await Restorer().RestoreAsync(selected, job, RestoreParent)).Directory, "a.txt")));
    }

    private sealed class RefuseDelete(string refused) : IBackupStorage
    {
        private readonly FileBackupStorage inner = new();
        public Task<StoredBackup> StoreAsync(string path, BackupJob job, CancellationToken token = default) => inner.StoreAsync(path, job, token);
        public Task CopyToAsync(StoredBackup backup, BackupJob job, Stream output, CancellationToken token = default) => inner.CopyToAsync(backup, job, output, token);
        public Task VerifyAsync(StoredBackup backup, BackupJob job, CancellationToken token = default) => inner.VerifyAsync(backup, job, token);
        public Task DeleteAsync(StoredBackup backup, BackupJob job, CancellationToken token = default) => backup.Location == refused
            ? Task.FromException(new IOException("fixture delete denied")) : inner.DeleteAsync(backup, job, token);
    }

    [Fact]
    public async Task CatchingUpAMirrorPreservesOriginalFullTimeAndTheWeeklyFullDay()
    {
        var extra = Path.Combine(root, "weekly-extra");
        var clock = new BackupTestClock("2026-11-02T10:00:00Z");
        var job = Job with { FullBackupDayOfWeek = DayOfWeek.Friday, TimeZoneId = "UTC", KeepLast = 10,
            AdditionalDestinations = [new() { DestinationDirectory = extra, KeepLast = 10 }] };
        var routed = new FailOneTarget(extra);
        var runner = new LocalBackupRunner(new NoDatabase(), new BackupCompletion(routed, catalog), history,
            Path.Combine(root, "default-work"), timeProvider: clock);
        var file = Path.Combine(Source, "a.txt"); await File.WriteAllTextAsync(file, "before");
        var first = await runner.RunAsync(job); Assert.Equal(BackupRunStatus.Succeeded, first.Status);
        var rootId = first.Backup!.FileSnapshot!.FullSnapshotId;
        clock.Set("2026-11-03T10:00:00Z"); routed.Failing = true; await File.WriteAllTextAsync(file, "after");
        Assert.Equal(BackupRunStatus.PartiallySucceeded, (await runner.RunAsync(job)).Status);
        clock.Set("2026-11-04T10:00:00Z"); routed.Failing = false;
        var continued = await runner.RunAsync(job); Assert.Equal(BackupRunStatus.Succeeded, continued.Status);
        Assert.False(continued.Backup!.FileSnapshot!.IsFull); Assert.Equal(rootId, continued.Backup.FileSnapshot.FullSnapshotId);
        Assert.All((await catalog.ReadAsync()).Where(record => record.Backup.FileSnapshot?.SnapshotId == rootId),
            record => Assert.Equal(DateTimeOffset.Parse("2026-11-02T10:00:00Z"), record.CompletedUtc));
        foreach (var destination in continued.Destinations!)
            Assert.Equal("after", await File.ReadAllTextAsync(Path.Combine((await Restorer().RestoreAsync(destination.Record!, job, RestoreParent)).Directory, "a.txt")));
        clock.Set("2026-11-06T10:00:00Z");
        var planned = await runner.RunAsync(job); Assert.Equal(BackupRunStatus.Succeeded, planned.Status);
        Assert.True(planned.Backup!.FileSnapshot!.IsFull); Assert.NotEqual(rootId, planned.Backup.FileSnapshot.FullSnapshotId);
    }

    [Fact]
    public async Task MissingCatalogWithExistingSnapshotCacheCannotSilentlyStartANewFullCopy()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "data");
        var full = await Run(Job with { FullBackupEvery = 7 });
        var before = await File.ReadAllBytesAsync(full.Backup.Location);
        await catalog.RemoveAsync(full.Id);
        var run = await Runner().RunAsync(Job with { FullBackupEvery = 7 });
        Assert.Equal(BackupRunStatus.Failed, run.Status); Assert.Null(run.Backup);
        Assert.Equal(before, await File.ReadAllBytesAsync(full.Backup.Location));
        Assert.Single(Directory.GetFiles(Job.DestinationDirectory));
    }

    private sealed class FailOneTarget(string target) : IBackupStorage
    {
        private readonly FileBackupStorage inner = new();
        public bool Failing { get; set; }
        public Task<StoredBackup> StoreAsync(string path, BackupJob job, CancellationToken token = default) => Failing && job.DestinationDirectory == target
            ? Task.FromException<StoredBackup>(new IOException("fixture target unavailable")) : inner.StoreAsync(path, job, token);
        public Task CopyToAsync(StoredBackup backup, BackupJob job, Stream output, CancellationToken token = default) => inner.CopyToAsync(backup, job, output, token);
        public Task VerifyAsync(StoredBackup backup, BackupJob job, CancellationToken token = default) => inner.VerifyAsync(backup, job, token);
        public Task DeleteAsync(StoredBackup backup, BackupJob job, CancellationToken token = default) => inner.DeleteAsync(backup, job, token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedeliveryRepairsMissingRegisteredArchiveWithoutDuplicatingChain(bool missingBasis)
    {
        var extra = Path.Combine(root, "extra");
        var work = Path.Combine(root, "default-work");
        var job = Job with { AdditionalDestinations = [new() { DestinationDirectory = extra, KeepLast = 2 }] };
        var routed = new FailOneTarget(extra);
        var runner = new LocalBackupRunner(new NoDatabase(), new BackupCompletion(routed, catalog), history, work);
        var file = Path.Combine(Source, "a.txt");
        await File.WriteAllTextAsync(file, "before");
        Assert.Equal(BackupRunStatus.Succeeded, (await runner.RunAsync(job)).Status);
        routed.Failing = true;
        await File.WriteAllTextAsync(file, "after");
        var partial = await runner.RunAsync(job);
        Assert.Equal(BackupRunStatus.PartiallySucceeded, partial.Status);
        routed.Failing = false;
        var retry = new BackupRedelivery(routed, catalog, history, new Passwords());
        await retry.RetryAsync(partial.RunId, job, work, CancellationToken.None);

        // Simulate interruption after registering the archive but before updating history.
        await history.SaveAsync(partial);
        var missing = Assert.Single(await catalog.ReadAsync(), record =>
            Path.GetDirectoryName(record.Backup.Location) == extra && record.Backup.FileSnapshot!.IsFull == missingBasis);
        File.Delete(missing.Backup.Location);
        await retry.RetryAsync(partial.RunId, job, work, CancellationToken.None);
        var run = Assert.Single(await history.ReadAsync(), item => item.RunId == partial.RunId);
        var delivered = Assert.IsType<BackupRecord>(run.Destinations![1].Record);
        Assert.NotNull(run.Destinations[1].RedeliveredUtc);
        Assert.Equal(partial.Error, run.Error);
        var restored = await Restorer().RestoreAsync(delivered, job, RestoreParent);
        Assert.Equal("after", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "a.txt")));
        await retry.RetryAsync(partial.RunId, job, work, CancellationToken.None);
        Assert.Equal(2, Directory.GetFiles(extra).Length);
        var records = await catalog.ReadAsync();
        Assert.DoesNotContain(missing, records);
        Assert.Equal(2, records.Count(record => record.StorageIdentity == delivered.StorageIdentity));
    }

    [Fact]
    public async Task PartialIncrementDeliveryBackfillsAncestorsAndKeepsThePlannedChain()
    {
        var extra = Path.Combine(root, "extra"); var file = Path.Combine(Source, "a.txt"); await File.WriteAllTextAsync(file, "before");
        var job = Job with { FullBackupEvery = 7, AdditionalDestinations = [new() { DestinationDirectory = extra, KeepLast = 2 }] };
        var routed = new FailOneTarget(extra);
        var runner = new LocalBackupRunner(new NoDatabase(), new BackupCompletion(routed, catalog), history, Path.Combine(root, "default-work"));
        Assert.Equal(BackupRunStatus.Succeeded, (await runner.RunAsync(job)).Status);
        var extraBasis = (await catalog.ReadAsync()).Single(record => Path.GetDirectoryName(record.Backup.Location) == extra);
        routed.Failing = true; await File.WriteAllTextAsync(file, "after"); var partial = await runner.RunAsync(job);
        Assert.Equal(BackupRunStatus.PartiallySucceeded, partial.Status);
        Assert.Single(partial.Destinations!, result => result.Record is not null);
        Assert.False(partial.Backup!.FileSnapshot!.IsFull); Assert.True(File.Exists(extraBasis.Backup.Location));
        Assert.True(Directory.Exists(partial.WorkDirectory));
        routed.Failing = false;
        var audit = await new LatestBackupAudit(routed, catalog).CheckAsync(job);
        Assert.All(audit.Destinations, result => Assert.Equal(BackupAuditStatus.Verified, result.Status));
        Assert.False(audit.Destinations[0].OlderThanLatestPoint);
        Assert.True(audit.Destinations[1].OlderThanLatestPoint);
        var recovered = await runner.RunAsync(job); Assert.Equal(BackupRunStatus.Succeeded, recovered.Status);
        Assert.All(recovered.Destinations!, destination => Assert.False(destination.Record!.Backup.FileSnapshot!.IsFull));
        Assert.Equal(partial.Backup.FileSnapshot.FullSnapshotId, recovered.Backup!.FileSnapshot!.FullSnapshotId);
        Assert.Contains(recovered.Warnings!, warning => warning.Contains("Доставлены пропущенные"));
        foreach (var destination in recovered.Destinations!)
        {
            var restored = await Restorer().RestoreAsync(destination.Record!, job, RestoreParent);
            Assert.Equal(3, restored.Archives); Assert.Equal("after", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "a.txt")));
        }
    }

    [Fact]
    public async Task FailedDeletionOfIncrementKeepsItsFullBasis()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "content");
        var job = Job with { FullBackupEvery = 2, KeepLast = 10 };
        var full = await Run(job); var increment = await Run(job); var newest = await Run(job);
        var result = await new BackupRetention(catalog, new RefuseDelete(increment.Backup.Location)).ApplyAsync(job with { KeepLast = 1 }, newest);
        Assert.Single(result.Failures); Assert.Empty(result.Deleted);
        Assert.True(File.Exists(full.Backup.Location)); Assert.Equal(3, (await catalog.ReadAsync()).Count);
        Assert.Equal(2, (await Restorer().RestoreAsync(increment, job, RestoreParent)).Archives);
    }

    [Fact]
    public async Task MissingCatalogAncestorPreventsRestoreAndRetentionBeforeDeletion()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "content");
        var full = await Run(); var increment = await Run(); await catalog.RemoveAsync(full.Id);
        await Assert.ThrowsAsync<InvalidDataException>(() => Restorer().RestoreAsync(increment, Job, RestoreParent));
        await Assert.ThrowsAsync<InvalidDataException>(() => new BackupRetention(catalog, storage).ApplyAsync(Job, increment));
        Assert.True(File.Exists(full.Backup.Location)); Assert.True(File.Exists(increment.Backup.Location));
        Assert.Empty(Directory.GetFileSystemEntries(RestoreParent));
        var blocked = await Runner().RunAsync(Job);
        Assert.Equal(BackupRunStatus.Failed, blocked.Status); Assert.Null(blocked.Backup);
        var replacement = await Run(Job with { FileBackupMode = FileBackupMode.Full });
        Assert.True(replacement.Backup.FileSnapshot!.IsFull);
    }

    [Theory]
    [InlineData(false, "папке восстановления")]
    [InlineData(true, "временной папке")]
    public async Task RestoreWithInsufficientSpaceLeavesExistingFilesAndCatalogUntouched(bool workFull, string location)
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "backup contents");
        var record = await Run();
        var marker = Path.Combine(RestoreParent, "a.txt");
        await File.WriteAllTextAsync(marker, "existing contents");
        var before = JsonSerializer.Serialize(await catalog.ReadAsync());
        var restorer = new FileBackupRestorer(storage, catalog, Path.Combine(root, "default-work"))
        {
            AvailableBytes = path => path.StartsWith(RestoreParent, StringComparison.Ordinal)
                ? (workFull ? long.MaxValue : 0)
                : (workFull ? 0 : long.MaxValue)
        };
        var error = await Assert.ThrowsAsync<IOException>(() => restorer.RestoreAsync(record, Job, RestoreParent));
        Assert.Contains(location, error.Message);
        Assert.Equal(new[] { marker }, Directory.GetFileSystemEntries(RestoreParent));
        Assert.Equal("existing contents", await File.ReadAllTextAsync(marker));
        Assert.Equal(before, JsonSerializer.Serialize(await catalog.ReadAsync()));
        Assert.Empty(Directory.GetDirectories(Job.TemporaryDirectory!, "file-restore-*"));
    }

    [Fact]
    public async Task CancelledRestoreRemovesOnlyItsOwnStagingAndLeavesCatalogUnchanged()
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "content"); var record = await Run();
        var before = JsonSerializer.Serialize(await catalog.ReadAsync());
        var marker = Path.Combine(RestoreParent, "customer.txt"); await File.WriteAllTextAsync(marker, "keep");
        using var cancellation = new CancellationTokenSource();
        var restorer = new FileBackupRestorer(new CancelCopy(cancellation), catalog, Path.Combine(root, "default-work"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restorer.RestoreAsync(record, Job, RestoreParent, cancellation.Token));
        Assert.Equal(new[] { marker }, Directory.GetFileSystemEntries(RestoreParent));
        Assert.Equal(before, JsonSerializer.Serialize(await catalog.ReadAsync()));
        Assert.Empty(Directory.GetDirectories(Job.TemporaryDirectory!, "file-restore-*"));
    }

    private sealed class CancelCopy(CancellationTokenSource cancellation) : IBackupStorage
    {
        private readonly FileBackupStorage inner = new();
        public Task<StoredBackup> StoreAsync(string path, BackupJob job, CancellationToken token = default) => inner.StoreAsync(path, job, token);
        public async Task CopyToAsync(StoredBackup backup, BackupJob job, Stream output, CancellationToken token = default)
        { await inner.CopyToAsync(backup, job, output, token); cancellation.Cancel(); }
        public Task VerifyAsync(StoredBackup backup, BackupJob job, CancellationToken token = default) => inner.VerifyAsync(backup, job, token);
        public Task DeleteAsync(StoredBackup backup, BackupJob job, CancellationToken token = default) => inner.DeleteAsync(backup, job, token);
    }

    [Theory]
    [InlineData("../customer.txt")]
    [InlineData("NUL.txt")]
    [InlineData("COM¹.txt")]
    [InlineData("C:/customer.txt")]
    public async Task UnsafeManifestPathCannotWriteOutsideOwnedRestoreDirectory(string unsafePath)
    {
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "content"); var original = await Run();
        var marker = Path.Combine(RestoreParent, "customer.txt"); await File.WriteAllTextAsync(marker, "keep");
        using (var zip = ZipFile.Open(original.Backup.Location, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry(FileBackupManifest.ArchiveEntryName)!;
            System.Text.Json.Nodes.JsonNode manifest;
            using (var input = entry.Open()) manifest = System.Text.Json.Nodes.JsonNode.Parse(input)!;
            manifest["Files"]![0]!["Path"] = unsafePath; manifest["ChangedFiles"]![0] = unsafePath;
            entry.Delete();
            using var output = new StreamWriter(zip.CreateEntry(FileBackupManifest.ArchiveEntryName).Open()); output.Write(manifest.ToJsonString());
        }
        await catalog.RemoveAsync(original.Id);
        var bytes = await File.ReadAllBytesAsync(original.Backup.Location);
        var rewritten = await catalog.RegisterAsync(Job, original.Backup with { Length = bytes.Length,
            Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) }, DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<InvalidDataException>(() => Restorer().RestoreAsync(rewritten, Job, RestoreParent));
        Assert.Equal("keep", await File.ReadAllTextAsync(marker)); Assert.Equal(new[] { marker }, Directory.GetFileSystemEntries(RestoreParent));
    }

    private sealed class RestoreProgress(Action<FileRestoreProgress> observe) : IProgress<FileRestoreProgress>
    { public void Report(FileRestoreProgress value) => observe(value); }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncryptedRestoreKeepsPlaintextPrivateUntilPublishingOrCancellation(bool cancel)
    {
        Directory.CreateDirectory(Path.Combine(Source, "nested"));
        await File.WriteAllTextAsync(Path.Combine(Source, "nested", "secret.txt"), "private fixture data");
        var passwords = new Passwords(); var job = Job with { ArchivePasswordKey = "fixture-key" };
        var record = await Run(job, passwords);
        using var cancellation = new CancellationTokenSource();
        var inspected = false;
        var progress = new RestoreProgress(value =>
        {
            if (value.Phase == FileRestorePhase.VerifyingFiles)
            {
                var stage = Assert.Single(Directory.GetDirectories(RestoreParent, ".onec-restore-*.partial"));
                var work = Assert.Single(Directory.GetDirectories(job.TemporaryDirectory!, "file-restore-*"));
                AssertPrivateDirectory(stage); AssertPrivateDirectory(work);
                Assert.Equal("private fixture data", File.ReadAllText(Path.Combine(stage, "nested", "secret.txt")));
                inspected = true;
            }
            if (cancel && value.Phase == FileRestorePhase.Publishing) cancellation.Cancel();
        });
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Restorer(passwords)
                .RestoreAsync(record, job, RestoreParent, cancellation.Token, progress: progress));
            Assert.Empty(Directory.GetFileSystemEntries(RestoreParent));
        }
        else
        {
            var restored = await Restorer(passwords).RestoreAsync(record, job, RestoreParent, progress: progress);
            AssertPrivateDirectory(restored.Directory);
            Assert.Equal("private fixture data", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "nested", "secret.txt")));
        }
        Assert.True(inspected);
        Assert.Empty(Directory.GetDirectories(job.TemporaryDirectory!, "file-restore-*"));
    }

    private static void AssertPrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var allowed = new HashSet<string> { identity.User!.Value,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value };
            var acl = new DirectoryInfo(path).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            Assert.NotEmpty(rules);
            var ownerHasFullControl = false;
            foreach (var rule in rules)
            {
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                Assert.Contains(rule.IdentityReference.Value, allowed);
                ownerHasFullControl |= rule.IdentityReference.Value == identity.User.Value && rule.FileSystemRights.HasFlag(FileSystemRights.FullControl);
            }
            Assert.True(ownerHasFullControl);
        }
        else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task PointAndLatestAuditDetectMissingOrCorruptFullBasisEvenWhenIncrementIsIntact()
    {
        var file = Path.Combine(Source, "a.txt"); await File.WriteAllTextAsync(file, "before"); var full = await Run();
        await File.WriteAllTextAsync(file, "after"); var increment = await Run();
        var verifier = new BackupPointVerifier(storage, catalog);
        Assert.Equal(2, await verifier.VerifyAsync(increment, Job));
        var beforeCatalog = JsonSerializer.Serialize(await catalog.ReadAsync()); var beforeRuns = JsonSerializer.Serialize(await history.ReadAsync());
        var original = await File.ReadAllBytesAsync(full.Backup.Location);
        await File.WriteAllTextAsync(full.Backup.Location, "corrupt full basis");
        await new BackupCopyVerifier(storage).VerifyAsync(increment, Job); // The final ZIP alone is still intact.
        var corrupt = await Assert.ThrowsAsync<IOException>(() => verifier.VerifyAsync(increment, Job));
        Assert.Contains(full.Backup.Location, corrupt.Message);
        Assert.Equal(BackupAuditStatus.Failed, (await new LatestBackupAudit(storage, catalog).CheckAsync(Job)).Destinations.Single().Status);
        File.Delete(full.Backup.Location);
        await Assert.ThrowsAsync<IOException>(() => verifier.VerifyAsync(increment, Job));
        Assert.Equal(BackupAuditStatus.Failed, (await new LatestBackupAudit(storage, catalog).CheckAsync(Job)).Destinations.Single().Status);
        await File.WriteAllBytesAsync(full.Backup.Location, original);
        Assert.Equal(BackupAuditStatus.Verified, (await new LatestBackupAudit(storage, catalog).CheckAsync(Job)).Destinations.Single().Status);
        Assert.Equal(beforeCatalog, JsonSerializer.Serialize(await catalog.ReadAsync())); Assert.Equal(beforeRuns, JsonSerializer.Serialize(await history.ReadAsync()));
    }

    [Fact]
    public async Task RestoreReportsArchivesAndFinalVerificationAndCanCancelBeforePublishing()
    {
        var file = Path.Combine(Source, "a.txt"); await File.WriteAllTextAsync(file, "before"); await Run();
        await File.WriteAllTextAsync(file, "after"); var increment = await Run();
        var observed = new List<FileRestoreProgress>();
        var result = await Restorer().RestoreAsync(increment, Job, RestoreParent, progress: new RestoreProgress(observed.Add));
        Assert.Equal(2, result.Archives);
        Assert.Contains(observed, value => value.Phase == FileRestorePhase.TransferringArchive && value.ArchiveNumber == 1);
        Assert.Contains(observed, value => value.Phase == FileRestorePhase.VerifyingArchive && value.ArchiveNumber == 2 && value.Completed == value.Total);
        Assert.Contains(observed, value => value.Phase == FileRestorePhase.ApplyingSnapshot && value.ArchiveNumber == 2 && value.Completed == 1);
        Assert.Contains(observed, value => value.Phase == FileRestorePhase.VerifyingFiles && value.Completed == value.Total);
        Assert.Equal(FileRestorePhase.Completed, observed.Last().Phase);
        Assert.All(observed, value => { Assert.InRange(value.ArchiveNumber, 1, 2); Assert.Equal(2, value.Archives); Assert.InRange(value.Completed, 0, value.Total); });
        using var cancellation = new CancellationTokenSource(); var cancelled = new List<FileRestoreProgress>();
        var before = JsonSerializer.Serialize(await catalog.ReadAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Restorer().RestoreAsync(increment, Job, RestoreParent, cancellation.Token,
            progress: new RestoreProgress(value => { cancelled.Add(value); if (value.Phase == FileRestorePhase.Publishing) cancellation.Cancel(); })));
        Assert.DoesNotContain(cancelled, value => value.Phase == FileRestorePhase.Completed);
        Assert.Equal(new[] { result.Directory }, Directory.GetDirectories(RestoreParent));
        Assert.Empty(Directory.GetDirectories(Job.TemporaryDirectory!, "file-restore-*"));
        Assert.Equal(before, JsonSerializer.Serialize(await catalog.ReadAsync()));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
