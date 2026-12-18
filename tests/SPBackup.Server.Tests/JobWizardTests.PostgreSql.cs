using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using SPBackup.Server;
using Xunit;

namespace SPBackup.Server.Tests;

public sealed partial class JobWizardTests
{
    [Fact]
    public void PostgresPlanBindsCredentialsToEndpointAndKeepsToolsLocal()
    {
        var draft = new FileJobDraft
        {
            Name = "Company", Kind = "PostgreSql", Source = "Accounting", PgHost = "db.example.org",
            PgUser = "backup", PgPort = "5433", Destination = @"E:\Copies", Encrypt = true
        };
        var job = draft.Build();
        Assert.Equal(job.ManagedSecrets!.PostgreSql, FileJobDraft.From(job, 2).Build().ManagedSecrets!.PostgreSql);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
        };
        var json = JsonSerializer.Serialize(job, options);
        Assert.DoesNotContain("pgDumpPath", json);
        Assert.DoesNotContain("credentialKey", json);
        var backup = JsonSerializer.Deserialize<Core.BackupJob>(json, options)!;
        Assert.Equal(Core.DatabaseKind.PostgreSql, backup.Kind);
        Assert.False(Core.ManagedJobBindings.Ready(backup));
        Assert.True(backup.ArchiveCopies);
        var secrets = backup.ManagedSecrets!;
        var changed = backup with { ManagedSecrets = secrets with { PostgreSql = secrets.PostgreSql! with { Host = "other.example.org" } } };
        Assert.NotEqual(Core.ManagedJobBindings.Scope(backup), Core.ManagedJobBindings.Scope(changed));
        if (OperatingSystem.IsWindows()) Assert.Empty(backup.Validate());
        draft.Source = "host=other";
        Assert.NotEmpty(draft.ValidateStep(1));
        draft.Source = "Company";
        draft.PgPort = "65536";
        Assert.NotEmpty(draft.ValidateStep(1));
    }

    [ServerFact]
    public async Task PostgresPlanRequiresSupportAtPublicationAndDownload()
    {
        var agent = await fixture.EnrollAsync();
        var path = Url(agent.AgentId);
        var first = await Post(path, await Get(path), "next", new()
        {
            ["Model.Kind"] = "PostgreSql", ["Model.Source"] = "Accounting", ["Model.PgHost"] = "db.example.org",
            ["Model.PgUser"] = "backup", ["Model.PgPort"] = "5432"
        });
        var second = await Post(path, first.Html, "next", new() { ["Model.Schedule"] = "Daily" });
        var review = await Post(path, second.Html, "next", new() { ["Model.Destination"] = @"E:\Copies" });
        Assert.Contains("db.example.org", review.Html);
        var denied = await Post(path, review.Html, "publish");
        Assert.Contains("не подтвердил поддержку PostgreSQL", WebUtility.HtmlDecode(denied.Html));
        Assert.Equal(1, (await fixture.Store.ReadFileConfigurationAsync(agent.AgentId, default)).Revision);
        await fixture.Store.SaveMonitoringAsync(agent.AgentId, new(DateTimeOffset.UtcNow, "test", [], null, 0)
        {
            ExecutionMode = "Managed", ConfigurationRevision = 1, BackupExecutionAvailable = true,
            ConfigurationCapabilities = [AgentCapabilities.ManagedExecutionV1, AgentCapabilities.ManagedPostgreSqlV1]
        }, default);
        var saved = await Post(path, review.Html, "publish");
        Assert.Contains("Задание сохранено", WebUtility.HtmlDecode(saved.Html));
        using var client = fixture.Client();
        client.DefaultRequestHeaders.Authorization = new("Bearer", agent.Token);
        client.DefaultRequestHeaders.Add(AgentCapabilities.Header, "configuration-v1,strict-configuration-v1,managed-execution-v1,managed-secrets-v1");
        var url = $"api/v1/agents/{agent.AgentId}/configuration";
        using var legacy = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Conflict, legacy.StatusCode);
        client.DefaultRequestHeaders.Add(AgentCapabilities.Header, AgentCapabilities.ManagedPostgreSqlV1);
        using var current = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Contains("Accounting", await current.Content.ReadAsStringAsync());
    }
}
