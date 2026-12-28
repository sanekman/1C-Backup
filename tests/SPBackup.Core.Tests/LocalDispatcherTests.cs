using SPBackup.Core;
using Xunit;

namespace SPBackup.Core.Tests;

public sealed class LocalDispatcherTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "OneCBackup-dispatcher-" + Guid.NewGuid());
    private JobStore Store => new(Path.Combine(root, "jobs.json"));
    private static DateTimeOffset Now => new(2026, 10, 11, 13, 0, 0, TimeSpan.Zero);
    private BackupJob Job => new()
    {
        Name = "File archive", Source = Path.Combine(root, "database"), DestinationDirectory = Path.Combine(root, "copies"),
        OneCMethod = OneCBackupMethod.FileArchive, DailyAt = new TimeOnly(13, 0), TimeZoneId = "UTC"
    };

    [Fact]
    public async Task ManualAndScheduledRunsShareGate()
    {
        var job = Job;
        await Store.SaveAsync([job]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var dispatcher = new LocalBackupDispatcher(Store, async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) { entered.SetResult(); await release.Task.WaitAsync(token); }
        });
        var manual = dispatcher.ExecuteAsync(job);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var schedule = dispatcher.RunScheduleAsync(_ => { cancellation.Cancel(); return Task.CompletedTask; },
            cancellation.Token, timeProvider: new FixedClock(Now));
        Assert.Equal(1, Volatile.Read(ref calls));
        release.SetResult();
        await manual;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => schedule);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancellingQueuedRunDoesNotStartItAndGateRemainsUsable()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var dispatcher = new LocalBackupDispatcher(Store, async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) { entered.SetResult(); await release.Task.WaitAsync(token); }
        });
        var first = dispatcher.ExecuteAsync(Job);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        var queued = dispatcher.ExecuteAsync(Job, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        release.SetResult(); await first;
        await dispatcher.ExecuteAsync(Job);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task OnlyOneScheduleLoopCanRunAndStopReleasesIt()
    {
        await Store.SaveAsync([Job]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new LocalBackupDispatcher(Store, async (_, token) =>
        { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); });
        using var cancellation = new CancellationTokenSource();
        var first = dispatcher.RunScheduleAsync(_ => Task.CompletedTask, cancellation.Token, timeProvider: new FixedClock(Now));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.RunScheduleAsync(_ => Task.CompletedTask));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        using var stopped = new CancellationTokenSource(); stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.RunScheduleAsync(_ => Task.CompletedTask, stopped.Token));
    }

    [Theory]
    [InlineData(ScheduleKind.Daily)]
    [InlineData(ScheduleKind.SystemStartup)]
    public async Task RestartDoesNotReplayConsumedSlot(ScheduleKind kind)
    {
        await Store.SaveAsync([Job with { ScheduleKind = kind }]);
        var calls = 0;
        var dispatcher = new LocalBackupDispatcher(Store, (_, _) => { calls++; return Task.CompletedTask; });
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.RunScheduleAsync(
            _ => { cancellation.Cancel(); return Task.CompletedTask; }, cancellation.Token, timeProvider: new FixedClock(Now)));
        Assert.Equal(1, calls);
        if (kind == ScheduleKind.SystemStartup)
            dispatcher = new LocalBackupDispatcher(Store, (_, _) => { calls++; return Task.CompletedTask; });
        using var secondCancellation = new CancellationTokenSource();
        var observedRead = new ReadCancellingClock(Now, secondCancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.RunScheduleAsync(
            _ => Task.CompletedTask, secondCancellation.Token, pollInterval: TimeSpan.FromMilliseconds(10), timeProvider: observedRead));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ReadsUpdatedSavedJobsAndAcceptsFtpSchedules()
    {
        var dispatcher = new LocalBackupDispatcher(Store, (_, _) => Task.CompletedTask);
        var job = Job;
        await Store.SaveAsync([job]);
        Assert.Equal(job, Assert.Single(await dispatcher.LoadScheduledJobsAsync()));
        await Store.SaveAsync([job with { Enabled = false }]);
        Assert.False(Assert.Single(await dispatcher.LoadScheduledJobsAsync()).Enabled);
        await Store.SaveAsync([job with { StorageKind = StorageKind.Ftp, DestinationDirectory = "/copies",
            Ftp = new FtpSettings { Host = "ftp.example.com", CredentialKey = "fixture" } }]);
        Assert.Equal(StorageKind.Ftp, Assert.Single(await dispatcher.LoadScheduledJobsAsync()).StorageKind);
        await Store.SaveAsync([job with { Kind = DatabaseKind.SqlServer, ScheduleKind = ScheduleKind.Manual }]);
        Assert.Single(await dispatcher.LoadScheduledJobsAsync());
    }

    [Theory]
    [InlineData(ScheduleKind.Daily)]
    [InlineData(ScheduleKind.SystemStartup)]
    public async Task ScheduleReachesRealFileArchiveRunnerAndPersistentHistory(ScheduleKind kind)
    {
        var job = Job with { ScheduleKind = kind };
        Directory.CreateDirectory(job.Source);
        await File.WriteAllTextAsync(Path.Combine(job.Source, "1Cv8.1CD"), "closed database fixture");
        await Store.SaveAsync([job]);
        var history = new BackupRunHistory(Path.Combine(root, "runs.json"));
        var runner = new LocalBackupRunner(new OneCFileArchiveExecutor(),
            new BackupCompletion(new FileBackupStorage(), new BackupCatalog(Path.Combine(root, "catalog.json"))),
            history, Path.Combine(root, "work"));
        var dispatcher = new LocalBackupDispatcher(Store, async (snapshot, token) => { await runner.RunAsync(snapshot, token); });
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.RunScheduleAsync(
            _ => { cancellation.Cancel(); return Task.CompletedTask; }, cancellation.Token, timeProvider: new FixedClock(Now)));
        var result = Assert.Single(await history.ReadAsync());
        Assert.Equal(BackupRunStatus.Succeeded, result.Status);
        Assert.True(File.Exists(result.Backup!.Location));
        Assert.EndsWith(".zip", result.Backup.Location);
    }

    [Fact]
    public async Task BusyExecutorLeavesDueTimeDurableUntilAdmission()
    {
        var job = Job with { CatchUpWithinMinutes = 60 };
        await Store.SaveAsync([job]);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var busy = new LocalBackupDispatcher(Store, (_, token) => Task.Delay(Timeout.Infinite, token));
        var manual = busy.ExecuteAsync(job, stop.Token);
        var pending = busy.RunScheduleAsync(_ => Task.CompletedTask, stop.Token, timeProvider: new FixedClock(Now));
        while (!File.Exists(Path.Combine(root, "calendar-schedule.json"))) await Task.Delay(10, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manual);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var starts = new List<DateTimeOffset?>();
        for (var i = 0; i < 2; i++)
        {
            using var restart = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var next = new LocalBackupDispatcher(Store, (j, _) => { starts.Add(j.ScheduledForUtc); return Task.CompletedTask; });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next.RunScheduleAsync(
                _ => Task.CompletedTask, restart.Token, TimeSpan.FromMilliseconds(20),
                new ReadCancellingClock(Now.AddMinutes(2), restart)));
        }
        Assert.Equal(Now, Assert.Single(starts));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("disable")]
    [InlineData("redirect")]
    [InlineData("reschedule")]
    public async Task ReloadsLaterJobsAfterEarlierExecution(string change)
    {
        var first = Job;
        var later = Job with { Name = "Later" };
        await Store.SaveAsync([first, later]);
        var started = new List<Guid>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var dispatcher = new LocalBackupDispatcher(Store, async (j, token) =>
        {
            started.Add(j.Id);
            var updated = change switch
            {
                "disable" => later with { Enabled = false },
                "redirect" => later with { DestinationDirectory = Path.Combine(root, "new") },
                "reschedule" => later with { DailyAt = new TimeOnly(14, 0) },
                _ => later
            };
            await Store.SaveAsync(change == "delete" ? [first] : [first, updated], token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.RunScheduleAsync(
            _ => { stop.Cancel(); return Task.CompletedTask; }, stop.Token, timeProvider: new FixedClock(Now)));
        Assert.Equal(first.Id, Assert.Single(started));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }
    private sealed class ReadCancellingClock(DateTimeOffset now, CancellationTokenSource cancellation) : TimeProvider
    {
        private int reads;
        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Increment(ref reads) == 2) cancellation.Cancel();
            return now;
        }
    }
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
}
