using System.Text.Json;
using SPBackup.Core;
using Xunit;
namespace SPBackup.Core.Tests;
public sealed class ManagedJobBindingsTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "managed-access-" + Guid.NewGuid().ToString("N"));
    private readonly BackupJob job = new() { Name = "Protected", Kind = DatabaseKind.FilesAndFolders, Source = @"C:\Data",
        StorageKind = StorageKind.NetworkShare, DestinationDirectory = @"\\nas\copies\a", ManagedSecrets = new(true, [0]),
        AdditionalDestinations = [new() { StorageKind = StorageKind.NetworkShare, DestinationDirectory = @"\\nas2\copy\a" }] };
    [Theory]
    [InlineData("ftps://files.example/copies", 21, true)]
    [InlineData("ftp://files.example:2121/copies", 2121, false)]
    public async Task RemoteFoldersRequireExactLocalBindings(string address, int port, bool tls)
    {
        var plan = job with
        {
            Source = root, StorageKind = StorageKind.Ftp, DestinationDirectory = address,
            ManagedSecrets = new(false, []) { RemoteFolders = true },
            AdditionalDestinations = [new() { StorageKind = StorageKind.GoogleDrive, DestinationDirectory = "gdrive:folder_A" }]
        };
        Assert.Empty(plan.Validate());
        var cache = new AgentConfigurationCache(Path.Combine(root, "configuration.json"));
        await cache.SaveAsync(new("https://server.example", new(Guid.NewGuid(), 1, [plan]), DateTimeOffset.UtcNow));
        plan = Assert.Single((await cache.LoadAsync())!.Configuration.Jobs);
        Assert.Null(plan.Ftp);
        Assert.Null(Assert.Single(plan.AdditionalDestinations!).GoogleDrive);
        var store = new ManagedJobBindings(root);
        var pending = await store.ResolveAsync(plan);
        Assert.False(ManagedJobBindings.Ready(pending));
        Assert.Equal(ManagedJobBindings.Scope(plan), ManagedJobBindings.Scope(pending));
        var access = new ManagedJobAccess(plan.Id, ManagedJobBindings.Scope(pending), null, new Dictionary<int, string>());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(plan, access with
            { RemoteKeys = new Dictionary<int, string> { [0] = "ftp-key", [2] = "drive-key" } }));
        await store.SaveAsync(pending, access with
            { RemoteKeys = new Dictionary<int, string> { [0] = "ftp-key", [1] = "drive-key" } });
        var ready = await store.ResolveAsync(plan);
        Assert.True(ManagedJobBindings.Ready(ready));
        Assert.Equal("files.example", ready.Ftp!.Host);
        Assert.Equal(port, ready.Ftp.Port);
        Assert.Equal(tls, ready.Ftp.UseTls);
        Assert.Equal("/copies", ready.DestinationDirectory);
        Assert.Equal("ftp-key", ready.Ftp.CredentialKey);
        var drive = Assert.Single(ready.AdditionalDestinations!);
        Assert.Equal("folder_A", drive.DestinationDirectory);
        Assert.Equal("drive-key", drive.GoogleDrive!.CredentialKey);
        Assert.DoesNotContain("ftp-key", JsonSerializer.Serialize(plan));
        Assert.DoesNotContain("drive-key", JsonSerializer.Serialize(plan));
        foreach (var changed in new[]
        {
            ready with { Ftp = ready.Ftp with { UseTls = !tls } },
            ready with { Ftp = ready.Ftp with { Host = "other.example" } },
            ready with { Ftp = ready.Ftp with { Port = port + 1 } },
            ready with { DestinationDirectory = "/other" },
            ready with { AdditionalDestinations = [drive with { DestinationDirectory = "folder_B" }] }
        })
            Assert.False(ManagedJobBindings.Ready(await store.ResolveAsync(changed)));
    }

    [Fact]
    public async Task PostgresAccessRequiresLocalToolsAndMatchingEndpoint()
    {
        var source = new ManagedPostgreSqlSource("db.example.org", 5433, "backup");
        var plan = job with
        {
            Kind = DatabaseKind.PostgreSql, Source = "Company",
            ManagedSecrets = new(false, []) { PostgreSql = source }
        };
        var tools = new PostgreSqlToolInstallation(root, "17", Path.Combine(root, "pg_dump"), Path.Combine(root, "pg_restore"), false);
        var bindings = new ManagedJobBindings(root, () => tools);
        var access = new ManagedJobAccess(plan.Id, ManagedJobBindings.Scope(plan), null, new Dictionary<int, string>());
        await Assert.ThrowsAsync<InvalidDataException>(() => bindings.SaveAsync(plan, access));
        await bindings.SaveAsync(plan, access with { PostgreSqlKey = "local-key" });
        var ready = await bindings.ResolveAsync(plan);
        Assert.True(ManagedJobBindings.Ready(ready));
        Assert.Equal("local-key", ready.PostgreSql!.CredentialKey);
        Assert.Equal(tools.PgDumpPath, ready.PostgreSql.PgDumpPath);
        Assert.Equal(tools.PgRestorePath, ready.PostgreSql.PgRestorePath);
        Assert.NotNull(ready.PostgreSql.Tls);
        Assert.Null(ready.PostgreSql.Tls.RootCertificatePath);
        var certificate = Path.Combine(root, "ca.pem");
        var bound = access with { PostgreSqlKey = "local-key", PostgreSqlRootCertificatePath = certificate };
        await Assert.ThrowsAsync<InvalidDataException>(() => bindings.SaveAsync(plan, bound with { PostgreSqlRootCertificatePath = "relative.crt" }));
        await bindings.SaveAsync(plan, bound);
        ready = await bindings.ResolveAsync(plan);
        Assert.Equal(certificate, ready.PostgreSql!.Tls!.RootCertificatePath);
        Assert.Equal(5433, ready.PostgreSql.Port);
        Assert.False(ManagedJobBindings.Ready(await new ManagedJobBindings(root, () => null).ResolveAsync(ready)));
        var changed = ready with { ManagedSecrets = plan.ManagedSecrets with { PostgreSql = source with { Port = 5432 } } };
        Assert.Null((await bindings.ResolveAsync(changed)).PostgreSql);
    }

    [Fact]
    public async Task LocalReferencesResolveOnlyForExactSourceAndDestinationScope()
    {
        var store = new ManagedJobBindings(root);
        Assert.False(ManagedJobBindings.Ready(await store.ResolveAsync(job)));
        await store.SaveAsync(job, new(job.Id, ManagedJobBindings.Scope(job), "archive-key", new Dictionary<int,string> { [0] = "smb-key" }));
        var resolved = await store.ResolveAsync(job);
        Assert.True(ManagedJobBindings.Ready(resolved)); Assert.Equal("archive-key", resolved.ArchivePasswordKey);
        Assert.Equal("smb-key", resolved.NetworkShare!.CredentialKey);
        Assert.Null(resolved.AdditionalDestinations![0].NetworkShare);
        Assert.True(ManagedJobBindings.Ready(await store.ResolveAsync(job with { Name = "Renamed", DailyAt = new(4, 0) })));
        Assert.False(ManagedJobBindings.Ready(await store.ResolveAsync(job with { Source = @"C:\Other" })));
        Assert.False(ManagedJobBindings.Ready(await store.ResolveAsync(job with { DestinationDirectory = @"\\nas\copies\other" })));
        Assert.False(ManagedJobBindings.Ready(await store.ResolveAsync(resolved with { Source = @"C:\Other" })));
        Assert.DoesNotContain("archive-key", JsonSerializer.Serialize(job));
        Assert.DoesNotContain("smb-key", JsonSerializer.Serialize(job));
    }
    [Fact]
    public async Task ResolvingNewAccessDoesNotMutateAnAlreadyAdmittedJob()
    {
        var bindings = new ManagedJobBindings(root);
        var scope = ManagedJobBindings.Scope(job);
        await bindings.SaveAsync(job, new(job.Id, scope, "old-archive", new Dictionary<int, string> { [0] = "old-network" }));
        var runningJob = await bindings.ResolveAsync(job);

        await bindings.SaveAsync(job, new(job.Id, scope, "new-archive", new Dictionary<int, string> { [0] = "new-network" }));
        var nextJob = await bindings.ResolveAsync(job);

        Assert.Equal("old-archive", runningJob.ArchivePasswordKey);
        Assert.Equal("old-network", runningJob.NetworkShare!.CredentialKey);
        Assert.Equal("new-archive", nextJob.ArchivePasswordKey);
        Assert.Equal("new-network", nextJob.NetworkShare!.CredentialKey);
    }

    [Fact]
    public async Task OtherEnrollmentAndCorruptBindingCannotInheritAccess()
    {
        var store = new ManagedJobBindings(root);
        await store.SaveAsync(job, new(job.Id, ManagedJobBindings.Scope(job), "archive-key", new Dictionary<int,string> { [0] = "smb-key" }));
        Assert.False(ManagedJobBindings.Ready(await new ManagedJobBindings(root + "-new").ResolveAsync(job)));
        await File.WriteAllTextAsync(Path.Combine(root, job.Id.ToString("N") + ".json"), "broken");
        Assert.False(ManagedJobBindings.Ready(await store.ResolveAsync(job)));
    }
    [Fact]
    public async Task MissingRequiredKeysAreNotSaved()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => new ManagedJobBindings(root)
            .SaveAsync(job, new(job.Id, ManagedJobBindings.Scope(job), null, new Dictionary<int,string>())));
        Assert.False(Directory.Exists(root));
    }
    private sealed class NeverRun : IBackupExecutor
    {
        public Task<string> CreateAsync(BackupJob job, string workDirectory, CancellationToken token = default) => throw new Exception("Protected source must not be read");
    }
    [Fact]
    public async Task UnboundRequiredPasswordFailsBeforeSourceOrStorageAndPreservesOldCopies()
    {
        Directory.CreateDirectory(Path.Combine(root, "copies"));
        var old = Path.Combine(root, "copies", "old.zip"); await File.WriteAllTextAsync(old, "previous copy");
        var selected = new BackupJob { Name = "Protected", Kind = DatabaseKind.OneCFile, OneCMethod = OneCBackupMethod.FileArchive,
            Source = Path.Combine(root, "source"), DestinationDirectory = Path.Combine(root, "copies"), ManagedSecrets = new(true, []) };
        var history = new BackupRunHistory(Path.Combine(root, "runs.json"));
        var catalog = new BackupCatalog(Path.Combine(root, "catalog.json"));
        var run = await new LocalBackupRunner(new NeverRun(), new(new FileBackupStorage(), catalog), history, Path.Combine(root, "work")).RunAsync(selected);
        Assert.Equal(BackupRunStatus.Failed, run.Status); Assert.Contains("Не задан защищённый доступ", run.Error);
        Assert.Equal("previous copy", await File.ReadAllTextAsync(old)); Assert.Empty(await catalog.ReadAsync());
        Assert.Single(Directory.EnumerateFiles(Path.Combine(root, "copies")));
    }
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
