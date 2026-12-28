using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

[CollectionDefinition("Agent language", DisableParallelization = true)]
public sealed class AgentLanguageCollection { }

[Collection("Agent language")]
public sealed class AgentLanguageTests
{
    [Fact]
    public void LanguageChangesPresentationWithoutChangingDataOrJobIdentity()
    {
        var job = new BackupJob
        {
            Name = "Бухгалтерия {0}",
            Source = @"C:\Данные",
            DestinationDirectory = @"D:\Архив",
            ScheduleKind = ScheduleKind.Daily,
            AdditionalDestinations = [new() { DestinationDirectory = @"E:\Копии" }]
        };
        var stamp = LocalStorageCheckRequest.Fingerprint(job);
        var run = new BackupRun(Guid.NewGuid(), job.Id, job.Name, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, BackupRunStatus.Succeeded, "work",
            Warnings: [OneCFileArchiveExecutor.OpenDatabaseWarning]);
        try
        {
            AgentText.Select("en");
            Assert.Equal(stamp, LocalStorageCheckRequest.Fingerprint(job));
            Assert.Contains("Daily", job.ScheduleDescription);
            Assert.Contains(@"E:\Копии", job.AdditionalDestinations[0].Description);
            Assert.Contains("bytes", BackupDiskSpace.Format(1048576));
            Assert.True(run.OpenDatabaseNote);
            Assert.Equal("Successful", run.StatusDescription);
            var message = BotNotificationSender.Format(run);
            Assert.Contains("Job: " + job.Name, message);
            Assert.Contains("Result: Successful", message);
            Assert.DoesNotContain(job.Source, message);
            Assert.Contains("1C", OneCFileArchiveExecutor.WarningText);
        }
        finally { AgentText.Select("ru"); }
        Assert.Equal("Успешно", run.StatusDescription);
        Assert.Contains("байт", BackupDiskSpace.Format(1048576));
    }
}
