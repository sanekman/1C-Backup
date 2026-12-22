using System.Net;
using SPBackup.Server;
using Xunit;

namespace SPBackup.Server.Tests;

public sealed partial class JobWizardTests
{
    [Theory]
    [InlineData("ftp://cloud.example/../copies")]
    [InlineData("ftps://user:pass@cloud.example/backups")]
    [InlineData("ftp://cloud.example/backups?token=secret")]
    [InlineData("ftp://cloud.example/%0a")]
    [InlineData("gdrive:")]
    [InlineData("gdrive:folder/id")]
    public void InvalidRemoteFoldersAreRejected(string path)
    {
        var model = new FileJobDraft { Destination = path };
        Assert.NotEmpty(model.ValidateStep(3));
        model.Destination = @"D:\Backups";
        model.AdditionalDestinations.Add(new() { Destination = path });
        Assert.NotEmpty(model.ValidateStep(3));
    }

    [ServerFact]
    public async Task RemoteFoldersRequireManagedCapabilityAndSurvivesWizardEdit()
    {
        // Start with a fresh enrollment rate limit for this additional wizard scenario.
        await fixture.RestartAsync();
        var agent = await fixture.EnrollAsync();
        var path = Url(agent.AgentId);
        var first = await Post(path, await Get(path), "next", Source());
        var storage = await Post(path, first.Html, "next");
        var added = await Post(path, storage.Html, "add-storage");
        var review = await Post(path, added.Html, "next", new()
        {
            ["Model.Destination"] = "ftps://backup.example.org:21/copies",
            ["Model.AdditionalDestinations[0].Destination"] = "gdrive:folder_A"
        });
        Assert.Contains("gdrive:folder_A", review.Html);
        var denied = await Post(path, review.Html, "publish");
        Assert.Contains("не подтвердил поддержку FTP и Google Drive", WebUtility.HtmlDecode(denied.Html));
        await fixture.Store.SaveMonitoringAsync(agent.AgentId, new(DateTimeOffset.UtcNow, "test", [], null, 0)
        {
            ExecutionMode = "Managed", ConfigurationRevision = 1, BackupExecutionAvailable = true,
            ConfigurationCapabilities = [AgentCapabilities.ManagedExecutionV1, AgentCapabilities.ManagedSecretsV1, AgentCapabilities.ManagedRemoteFoldersV1]
        }, default);
        var saved = await Post(path, review.Html, "publish");
        Assert.Contains("Задание сохранено", WebUtility.HtmlDecode(saved.Html));
        var config = await fixture.Store.ReadFileConfigurationAsync(agent.AgentId, default);
        var job = FileJobDraft.From(Assert.Single(config.Jobs), config.Revision).Build();
        Assert.True(job.ManagedSecrets!.RemoteFolders);
        Assert.Equal("Ftp", job.StorageKind);
        Assert.Equal("GoogleDrive", Assert.Single(job.AdditionalDestinations!).StorageKind);
        using var client = fixture.Client();
        client.DefaultRequestHeaders.Authorization = new("Bearer", agent.Token);
        client.DefaultRequestHeaders.Add(AgentCapabilities.Header, "configuration-v1,strict-configuration-v1,managed-execution-v1,managed-secrets-v1");
        var url = $"api/v1/agents/{agent.AgentId}/configuration";
        using var legacy = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Conflict, legacy.StatusCode);
        client.DefaultRequestHeaders.Add(AgentCapabilities.Header, AgentCapabilities.ManagedRemoteFoldersV1);
        using var current = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }
}
