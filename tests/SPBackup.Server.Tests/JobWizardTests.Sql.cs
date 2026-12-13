using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using SPBackup.Server;
using Xunit;

namespace SPBackup.Server.Tests;

public sealed partial class JobWizardTests
{
    [Fact]
    public void SqlDraftPreservesAgentSettingsAndRejectsConnectionStrings()
    {
        var draft = new FileJobDraft
        {
            Name = "Backup", Kind = "SqlServer", Source = "Accounting", SqlInstance = @"SQL01\EXPRESS",
            SqlDirectory = @"D:\Stage", SqlReadDirectory = @"\\SQL01\Stage", Destination = @"E:\Copies",
            Encrypt = true, BackupMode = "Incremental", Schedule = "Daily"
        };
        var job = draft.Build();
        Assert.Equal(job.SqlServer, FileJobDraft.From(job, 2).Build().SqlServer);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
        };
        var backup = JsonSerializer.Deserialize<Core.BackupJob>(JsonSerializer.Serialize(job, options), options)!;
        Assert.Equal(Core.DatabaseKind.SqlServer, backup.Kind);
        Assert.Equal(Core.SqlServerAuthentication.Windows, backup.SqlServer!.Authentication);
        Assert.Equal(draft.SqlReadDirectory, backup.SqlServer.AgentReadDirectory);
        Assert.True(backup.ArchiveCopies);
        Assert.Equal("Full", job.FileBackupMode);
        if (OperatingSystem.IsWindows()) Assert.Empty(backup.Validate());
        draft.SqlInstance = "server;Password=secret";
        Assert.NotEmpty(draft.ValidateStep(1));
        draft.SqlInstance = "SQL01";
        draft.Destination = draft.SqlReadDirectory;
        Assert.NotEmpty(draft.ValidateStep(3));
    }

    [ServerFact]
    public async Task SqlPlanRequiresSupportAtPublicationAndDownload()
    {
        var agent = await fixture.EnrollAsync();
        var path = Url(agent.AgentId);
        var first = await Post(path, await Get(path), "next", new()
        {
            ["Model.Kind"] = "SqlServer", ["Model.Source"] = "Accounting", ["Model.SqlInstance"] = "SQL01",
            ["Model.SqlDirectory"] = @"D:\Stage", ["Model.SqlReadDirectory"] = @"D:\Stage"
        });
        var second = await Post(path, first.Html, "next", new() { ["Model.Schedule"] = "Daily" });
        var review = await Post(path, second.Html, "next", new() { ["Model.Destination"] = @"E:\Copies" });
        Assert.Contains("SQL01", review.Html);
        var denied = await Post(path, review.Html, "publish");
        Assert.Contains("не подтвердил поддержку MS SQL", WebUtility.HtmlDecode(denied.Html));
        Assert.Equal(1, (await fixture.Store.ReadFileConfigurationAsync(agent.AgentId, default)).Revision);
        await fixture.Store.SaveMonitoringAsync(agent.AgentId, new(DateTimeOffset.UtcNow, "test", [], null, 0)
        {
            ExecutionMode = "Managed", ConfigurationRevision = 1, BackupExecutionAvailable = true,
            ConfigurationCapabilities = [AgentCapabilities.ManagedExecutionV1, AgentCapabilities.ManagedSqlServerV1]
        }, default);
        var saved = await Post(path, review.Html, "publish");
        Assert.Contains("Задание сохранено", WebUtility.HtmlDecode(saved.Html));
        using var client = fixture.Client();
        client.DefaultRequestHeaders.Authorization = new("Bearer", agent.Token);
        client.DefaultRequestHeaders.Add(AgentCapabilities.Header, "configuration-v1,strict-configuration-v1,managed-execution-v1");
        var url = $"api/v1/agents/{agent.AgentId}/configuration";
        using var legacy = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Conflict, legacy.StatusCode);
        client.DefaultRequestHeaders.Add(AgentCapabilities.Header, AgentCapabilities.ManagedSqlServerV1);
        using var current = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Contains("Accounting", await current.Content.ReadAsStringAsync());
    }
}
