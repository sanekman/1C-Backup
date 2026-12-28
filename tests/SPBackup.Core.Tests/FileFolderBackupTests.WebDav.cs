using System.Net;
using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

public sealed partial class FileFolderBackupTests
{
    private sealed class DavEndpoint : HttpMessageHandler, IFtpCredentialStore
    {
        public bool Offline = true;
        public byte[]? Bytes;
        public int Uploads;
        public Uri? UploadedTo;
        public bool LoseReply;
        public Task<NetworkCredential> GetAsync(string key, CancellationToken token = default)
        {
            Assert.Equal("dav-key", key);
            return Task.FromResult(new NetworkCredential("user", "secret"));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            Assert.StartsWith("https://dav.example/backups/", request.RequestUri!.AbsoluteUri);
            if (Offline) return new(HttpStatusCode.ServiceUnavailable);
            if (request.Method == HttpMethod.Put)
            {
                Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
                Uploads++;
                Bytes = await request.Content!.ReadAsByteArrayAsync(token);
                UploadedTo = request.RequestUri;
                if (LoseReply) throw new IOException("lost");
                return new(HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal("\"version1\"", Assert.Single(request.Headers.IfMatch).Tag);
                Bytes = null;
                return new(HttpStatusCode.NoContent);
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            if (Bytes is null || request.RequestUri != UploadedTo) return new(HttpStatusCode.NotFound);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes!) };
            response.Headers.ETag = new("\"version1\"");
            return response;
        }
    }

    [Fact]
    public async Task WebDavReusesVerifiedObjectAfterLostReply()
    {
        using var endpoint = new DavEndpoint { Offline = false, LoseReply = true };
        var storage = new WebDavBackupStorage(new NetworkCredential("user", "secret"), endpoint);
        var run = Guid.NewGuid();
        var job = Job with { StorageKind = StorageKind.WebDav, DestinationDirectory = "https://dav.example/backups",
            Delivery = new(run, 1, root, false) };
        var path = Path.Combine(root, "copy.zip");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        await Assert.ThrowsAsync<IOException>(() => storage.StoreAsync(path, job));
        job = job with { Delivery = new(run, 1, root, true) };
        var stored = await storage.StoreAsync(path, job);
        Assert.Equal(endpoint.UploadedTo!.AbsoluteUri, stored.Location);
        endpoint.Bytes = [3, 2, 1];
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.StoreAsync(path, job));
        Assert.Equal(1, endpoint.Uploads);
    }

    [Fact]
    public async Task ManagedWebDavRetriesOnlyMissingTargetThenRestoresAndChecksDeletion()
    {
        using var endpoint = new DavEndpoint();
        var routed = new RoutedBackupStorage(endpoint, root, webDavCredentials: endpoint,
            webDavFactory: login => new WebDavBackupStorage(login, endpoint));
        var job = Job with
        {
            AdditionalDestinations = [new() { StorageKind = StorageKind.WebDav, DestinationDirectory = "https://dav.example/backups" }],
            ManagedSecrets = new(false, []) { WebDav = true }
        };
        var bindings = new ManagedJobBindings(Path.Combine(root, "access"));
        var scope = ManagedJobBindings.Scope(job);
        await bindings.SaveAsync(job, new(job.Id, scope, null, new Dictionary<int, string>())
            { WebDavKeys = new Dictionary<int, string> { [1] = "dav-key" } });
        job = (await bindings.ResolveAsync(job)) with { ExecutionConfiguration = new(new string('a', 64), 2) { JobScope = scope } };
        Assert.True(ManagedJobBindings.Ready(job));
        var changed = job with { AdditionalDestinations = [job.AdditionalDestinations![0] with { DestinationDirectory = "https://other.example/" }] };
        Assert.False(ManagedJobBindings.Ready(await bindings.ResolveAsync(changed)));
        var work = Path.Combine(root, "work");
        var runner = new LocalBackupRunner(new NoDatabase(), new BackupCompletion(routed, catalog), history, work);
        await File.WriteAllTextAsync(Path.Combine(Source, "test.txt"), "original");
        var partial = await runner.RunAsync(job);
        Assert.Equal(BackupRunStatus.PartiallySucceeded, partial.Status);
        var local = Assert.Single(await catalog.ReadAsync());
        endpoint.Offline = false;
        var retry = new BackupRedelivery(routed, catalog, history, new Passwords());
        await Assert.ThrowsAsync<InvalidOperationException>(() => retry.RetryAsync(partial.RunId,
            job with { ExecutionConfiguration = job.ExecutionConfiguration with { Revision = 3 } }, work, default));
        await retry.RetryAsync(partial.RunId, job, work, default);
        await retry.RetryAsync(partial.RunId, job, work, default);
        Assert.Equal(1, endpoint.Uploads);
        var entries = await catalog.ReadAsync();
        Assert.Contains(local, entries);
        var remote = Assert.Single(entries, r => r.Id != local.Id);
        File.Delete(local.Backup.Location);
        var restored = await new FileBackupRestorer(routed, catalog, work, new Passwords()).RestoreAsync(remote, job, RestoreParent);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(restored.Directory, "test.txt")));
        var target = job.StorageJobs[1];
        await Assert.ThrowsAsync<InvalidDataException>(() => routed.DeleteAsync(remote.Backup with { Location = "https://other.example/archive" }, target));
        endpoint.Bytes![0] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => routed.DeleteAsync(remote.Backup, target));
        endpoint.Bytes![0] ^= 1;
        await routed.DeleteAsync(remote.Backup, target);
        Assert.Null(endpoint.Bytes);
    }
}
