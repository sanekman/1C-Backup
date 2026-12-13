using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

public sealed class ApplicationUpdateTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "onec-update-test-" + Guid.NewGuid());
    private static byte[] Installer => "MZfixture installer content"u8.ToArray();
    private static UpdateManifest Manifest(string version = "0.1.0-preview.42") => new(1, version, "win-x64", "nsis",
        "1C-Backup-windows-x64-setup.exe", Installer.Length, Convert.ToHexString(SHA256.HashData(Installer)).ToLowerInvariant());
    private static ApplicationUpdate Update => new(Manifest(), "distribution/windows-x64-preview.42");
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => respond(request, token);
    }
    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static object Release(string version, bool draft = false, bool preview = true, string notes = "") => new
    { tag_name = "v" + version, draft, prerelease = preview, body = "<!-- onec-update-manifest: distribution/windows-x64-" + version + " -->\n" + notes };

    [Theory]
    [InlineData("0.1.0-preview.9", "0.1.0-preview.10", -1)]
    [InlineData("0.1.0-preview.39", "0.1.0-preview.40", -1)]
    [InlineData("0.1.0", "0.1.0-preview.999", 1)]
    [InlineData("0.2.0-alpha.1", "0.1.0", 1)]
    [InlineData("0.2.0-alpha.1", "0.1.0-preview.45", 1)]
    [InlineData("0.1.0-alpha", "0.1.0-preview.1", -1)]
    [InlineData("0.1.0-preview.1+buildA", "0.1.0-preview.1+buildB", 0)]
    public void VersionOrderingPreventsDowngrades(string left, string right, int expected)
        => Assert.Equal(expected, Math.Sign(ApplicationReleaseVersion.Parse(left).CompareTo(ApplicationReleaseVersion.Parse(right))));

    [Fact]
    public async Task SelectsHighestNewPublishedVersionAndUsesOnlyFixedAuthenticatedApi()
    {
        var requests = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            requests++;
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Assert.StartsWith("/repositories/1413316996/", request.RequestUri.AbsolutePath);
            Assert.Equal("https", request.RequestUri.Scheme);
            Assert.DoesNotContain("ghp_fixture", request.RequestUri.ToString());
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("ghp_fixture", request.Headers.Authorization.Parameter);
            Assert.Equal(HttpVersion.Version11, request.Version);
            return Task.FromResult(request.RequestUri.AbsolutePath.EndsWith("/releases")
                ? Json(new[] { Release("0.1.0-preview.41"), Release("0.1.0-preview.43", draft: true), Release("0.1.0-preview.42") })
                : Json(Manifest()));
        }));
        var found = await new GitHubApplicationUpdates(client).CheckAsync("0.1.0-preview.40", true, "ghp_fixture");
        Assert.Equal("0.1.0-preview.42", found!.Manifest.Version);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData(false, "0.1.2")]
    [InlineData(true, "0.2.0-preview.42")]
    public async Task SelectsHighestEligibleReleaseAcrossPagesWhoseCombinedSizeExceedsTheLimit(bool includePreview, string expected)
    {
        var queries = new List<string>();
        var notes = new string('x', 400_000);
        using var client = new HttpClient(new Handler((request, _) =>
        {
            var uri = request.RequestUri!;
            Assert.Equal("api.github.com", uri.Host);
            Assert.StartsWith("/repositories/1413316996/", uri.AbsolutePath);
            Assert.Equal("ghp_fixture", request.Headers.Authorization!.Parameter);
            queries.Add(uri.Query);
            var response = uri.Query switch
            {
                "?per_page=10&page=1" => Json(new[] { Release("0.1.1", preview: false, notes: notes) }),
                "?per_page=10&page=2" => Json(new[] { Release("0.2.0-preview.42", notes: notes) }),
                "?per_page=10&page=3" => Json(new[] { Release("0.1.2", preview: false, notes: notes), Release("0.3.0", draft: true) }),
                _ => Json(Manifest(expected))
            };
            if (queries.Count < 3)
                response.Headers.Add("Link", "<https://untrusted.example/rewind>; rel=\"prev\", <https://untrusted.example/skip>; rel=\"next\"");
            else if (queries.Count == 3)
                response.Headers.Add("Link", "<https://untrusted.example/rewind>; rel=\"prev\"");
            return Task.FromResult(response);
        }));

        var update = await new GitHubApplicationUpdates(client).CheckAsync("0.1.0", includePreview, "ghp_fixture");

        Assert.Equal(expected, update!.Manifest.Version);
        Assert.Equal(["?per_page=10&page=1", "?per_page=10&page=2", "?per_page=10&page=3",
            "?ref=distribution%2Fwindows-x64-" + expected], queries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedLaterPageResumesAtSameReleaseOrFailsIfOneReleaseExceedsLimit(bool singleReleaseTooLarge)
    {
        var requests = new List<string>();
        var notes = new string('x', singleReleaseTooLarge ? 1024 * 1024 : 550_000);
        var laterRelease = Release("0.2.0-preview.44", notes: notes);
        using var client = new HttpClient(new Handler((request, _) =>
        {
            var query = request.RequestUri!.Query;
            requests.Add(query);
            var response = query switch
            {
                "?per_page=10&page=1" => Json(Enumerable.Repeat(Release("0.2.0-preview.42"), 10)),
                "?per_page=10&page=2" or "?per_page=5&page=3" =>
                    Json(new[] { laterRelease, Release("0.2.0-preview.43", notes: notes) }),
                "?per_page=1&page=11" => Json(new[] { laterRelease }),
                "?per_page=1&page=12" => Json(new[] { Release("0.2.0-preview.43", notes: notes) }),
                "?ref=distribution%2Fwindows-x64-0.2.0-preview.44" => Json(Manifest("0.2.0-preview.44")),
                _ => throw new InvalidOperationException("Unexpected update request: " + query)
            };
            if (query is "?per_page=10&page=1" or "?per_page=1&page=11")
                response.Headers.Add("Link", "<https://untrusted.example/next>; rel=\"next\"");
            return Task.FromResult(response);
        }));
        var service = new GitHubApplicationUpdates(client);

        if (singleReleaseTooLarge)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync("0.1.0", true));
            Assert.Contains("Описание одного выпуска превышает", error.Message);
            Assert.Equal(["?per_page=10&page=1", "?per_page=10&page=2", "?per_page=5&page=3",
                "?per_page=1&page=11"], requests);
            return;
        }

        var update = await service.CheckAsync("0.1.0", true);
        Assert.Equal("0.2.0-preview.44", update!.Manifest.Version);
        Assert.Equal(["?per_page=10&page=1", "?per_page=10&page=2", "?per_page=5&page=3",
            "?per_page=1&page=11", "?per_page=1&page=12",
            "?ref=distribution%2Fwindows-x64-0.2.0-preview.44"], requests);
    }

    [Theory]
    [InlineData("abc.def_ghi-jkl~123+/==")]
    [InlineData("ghp_fixture")]
    public async Task StandardBearerTokenCharactersAreAcceptedWithoutBeingPlacedInUrl(string secret)
    {
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(secret, request.Headers.Authorization!.Parameter);
            Assert.DoesNotContain(secret, request.RequestUri!.ToString());
            return Task.FromResult(Json(Array.Empty<object>()));
        }));
        Assert.Null(await new GitHubApplicationUpdates(client).CheckAsync("0.1.0-preview.40", true, secret));
        Assert.False(GitHubApplicationUpdates.IsValidToken("token\r\nInjected: header"));
        Assert.False(GitHubApplicationUpdates.IsValidToken("token with spaces"));
    }

    [Fact]
    public async Task StableChannelExcludesPreviewAndPublishedFlagMismatch()
    {
        using var client = new HttpClient(new Handler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith("/releases")
                ? Json(new[] { Release("0.2.0-preview.1"), Release("0.1.1", preview: false), Release("0.3.0-preview.9", preview: false) })
                : Json(Manifest("0.1.1")))));
        Assert.Equal("0.1.1", (await new GitHubApplicationUpdates(client).CheckAsync("0.1.0", false))!.Manifest.Version);
    }

    [Fact]
    public async Task SameOrOlderVersionsDoNotFetchOrInstallManifest()
    {
        var requests = 0;
        using var client = new HttpClient(new Handler((_, _) => { requests++; return Task.FromResult(Json(new[] { Release("0.1.0-preview.40"), Release("0.1.0-preview.39") })); }));
        Assert.Null(await new GitHubApplicationUpdates(client).CheckAsync("0.1.0-preview.40", true));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(401)] [InlineData(403)] [InlineData(404)] [InlineData(302)]
    public async Task AccessErrorsAndRedirectsDoNotExposeSecretOrFetchExternalUrls(int status)
    {
        var requests = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            requests++;
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.Location = new Uri("https://untrusted.example/installer");
            return Task.FromResult(response);
        }));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => new GitHubApplicationUpdates(client).CheckAsync("0.1.0", true, "ghp_fixture"));
        Assert.DoesNotContain("ghp_fixture", error.Message); Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ManifestMustMatchSelectedReleaseAndExpectedInstallerFormat()
    {
        var bad = new[] { Manifest() with { Version = "0.1.0-preview.39" }, Manifest() with { Platform = "linux-x64" },
            Manifest() with { InstallerFile = "../../other.exe" }, Manifest() with { Sha256 = "invalid" },
            Manifest() with { SchemaVersion = 2 }, Manifest() with { Size = 101L * 1024 * 1024 }, Manifest() with { InstallerKind = "unsupported" } };
        foreach (var manifest in bad)
        {
            using var client = new HttpClient(new Handler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/releases")
                ? Json(new[] { Release("0.1.0-preview.42") }) : Json(manifest))));
            await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubApplicationUpdates(client).CheckAsync("0.1.0-preview.40", true));
        }
    }

    [Fact]
    public async Task DownloadVerifiesBytesAndReusesOnlyVerifiedCachedInstaller()
    {
        var requests = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        { requests++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Installer) }); }));
        var service = new GitHubApplicationUpdates(client);
        var path = await service.DownloadAsync(Update, directory);
        Assert.Equal(Installer, await File.ReadAllBytesAsync(path));
        Assert.True(await GitHubApplicationUpdates.IsVerifiedAsync(path, Update.Manifest));
        Assert.Equal(path, await service.DownloadAsync(Update, directory)); Assert.Equal(1, requests);
        await File.WriteAllTextAsync(path, "corrupt cache");
        Assert.Equal(path, await service.DownloadAsync(Update, directory)); Assert.Equal(2, requests);
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task CorruptOrNonExecutableDownloadsAreNotPublished(bool missingHeader)
    {
        var bytes = Installer;
        bytes[missingHeader ? 0 : bytes.Length - 1] ^= 1;
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) })));
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubApplicationUpdates(client).DownloadAsync(Update, directory));
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task TruncatedInstallerIsRejectedBeforePublishing()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Installer[..^1]) })));
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubApplicationUpdates(client).DownloadAsync(Update, directory));
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task CancellationLeavesNoExecutableOrPartialDownload()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new Handler((_, token) =>
        { cancellation.Cancel(); return Task.FromCanceled<HttpResponseMessage>(token); }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GitHubApplicationUpdates(client).DownloadAsync(Update, directory, token: cancellation.Token));
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task PreferencesPersistWithoutTokenValue()
    {
        var path = Path.Combine(directory, "updates.json");
        var store = new ApplicationUpdateSettingsStore(path);
        Assert.False((await store.LoadAsync()).UpdateOnExit);
        var settings = new ApplicationUpdateSettings { AutomaticChecks = true, UpdateOnExit = true, IncludePreview = false, HasGitHubToken = true };
        await store.SaveAsync(settings);
        Assert.Equal(settings, await store.LoadAsync());
        Assert.DoesNotContain("ghp_", await File.ReadAllTextAsync(path));
    }

    private sealed class TlsCloseFailure(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position >= Length) throw new IOException("Received an unexpected EOF or 0 bytes from the transport stream.");
            return base.ReadAsync(buffer, token);
        }
    }
    private static HttpResponseMessage TlsResponse(byte[] bytes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TlsCloseFailure(bytes)) };
        response.Content.Headers.ContentLength = Installer.Length; return response;
    }
    [Fact]
    public async Task TlsCloseErrorAfterAllBytesAcceptsOnlyVerifiedInstallerAndReports100AfterVerification()
    {
        var requests = 0; var reported = new List<int>();
        using var client = new HttpClient(new Handler((_, _) => { requests++; return Task.FromResult(TlsResponse(Installer)); }));
        var path = await new GitHubApplicationUpdates(client).DownloadAsync(Update, directory, progress: new InlineProgress<int>(percent =>
        {
            reported.Add(percent);
            if (percent == 100)
            {
                Assert.Single(Directory.GetFiles(directory, "*.exe"));
                Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
            }
        }));
        Assert.True(await GitHubApplicationUpdates.IsVerifiedAsync(path, Update.Manifest));
        Assert.Equal(1, requests); Assert.Equal(100, reported[^1]); Assert.Single(reported, percent => percent == 100);
    }
    [Fact]
    public async Task TlsCloseErrorCannotMakeWrongHashAcceptableAndDoesNotRetryIntegrityFailure()
    {
        var requests = 0; var bytes = Installer; bytes[^1] ^= 1;
        using var client = new HttpClient(new Handler((_, _) => { requests++; return Task.FromResult(TlsResponse(bytes)); }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubApplicationUpdates(client).DownloadAsync(Update, directory));
        Assert.Equal(1, requests); Assert.Empty(Directory.GetFiles(directory));
    }
    [Fact]
    public async Task InterruptedPartialTransferRestartsAndPublishesOnlyCompleteVerifiedFile()
    {
        var requests = 0; var notices = new List<UpdateRetryNotice>();
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(++requests == 1 ? TlsResponse(Installer[..5])
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Installer) })));
        var path = await new GitHubApplicationUpdates(client).DownloadAsync(Update, directory, retry: new InlineProgress<UpdateRetryNotice>(notices.Add));
        Assert.Equal(2, requests); Assert.Equal(new UpdateRetryNotice(UpdateRequestPhase.Downloading, 2, 3), Assert.Single(notices));
        Assert.Equal(Installer, await File.ReadAllBytesAsync(path)); Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    [Fact]
    public async Task PersistentTransportFailureStopsAfterThreeAttemptsWithNoPartialFile()
    {
        var requests = 0;
        using var client = new HttpClient(new Handler((_, _) => { requests++; return Task.FromResult(TlsResponse(Installer[..5])); }));
        var error = await Assert.ThrowsAsync<IOException>(() => new GitHubApplicationUpdates(client).DownloadAsync(Update, directory));
        Assert.Contains("трёх попыток", error.Message); Assert.Equal(3, requests); Assert.Empty(Directory.GetFiles(directory));
    }
    [Fact]
    public async Task CancellingDuringRetryDoesNotMakeAnotherRequestOrLeavePartialFile()
    {
        var requests = 0; using var stop = new CancellationTokenSource();
        using var client = new HttpClient(new Handler((_, _) => { requests++; return Task.FromResult(TlsResponse(Installer[..5])); }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GitHubApplicationUpdates(client).DownloadAsync(Update, directory,
            token: stop.Token, retry: new InlineProgress<UpdateRetryNotice>(_ => stop.Cancel())));
        Assert.Equal(1, requests); Assert.Empty(Directory.GetFiles(directory));
    }
    [Fact]
    public async Task TemporaryGitHubErrorRetriesReleaseCheckWithoutChangingTrustedEndpoint()
    {
        var requests = 0; var notices = new List<UpdateRetryNotice>();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Assert.StartsWith("/repositories/1413316996/", request.RequestUri.AbsolutePath); requests++;
            return Task.FromResult(requests == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : request.RequestUri.AbsolutePath.EndsWith("/releases") ? Json(new[] { Release("0.1.0-preview.42") }) : Json(Manifest()));
        }));
        var update = await new GitHubApplicationUpdates(client).CheckAsync("0.1.0-preview.40", true, retry: new InlineProgress<UpdateRetryNotice>(notices.Add));
        Assert.Equal(Update.Manifest, update!.Manifest); Assert.Equal(3, requests);
        Assert.Equal(UpdateRequestPhase.Checking, Assert.Single(notices).Phase);
    }
    [Fact]
    public async Task DiskFailureDoesNotTriggerNetworkRetry()
    {
        Directory.CreateDirectory(directory); var file = Path.Combine(directory, "file"); await File.WriteAllTextAsync(file, "existing");
        var requests = 0; using var client = new HttpClient(new Handler((_, _) => { requests++; throw new InvalidOperationException(); }));
        await Assert.ThrowsAnyAsync<IOException>(() => new GitHubApplicationUpdates(client).DownloadAsync(Update, Path.Combine(file, "updates")));
        Assert.Equal(0, requests); Assert.Equal("existing", await File.ReadAllTextAsync(file));
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
}
