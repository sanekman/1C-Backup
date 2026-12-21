namespace SPBackup.Core;

// Called under the runner gate. One run per tick gives scheduled jobs priority between attempts.
internal sealed class AutomaticRedelivery(IBackupJobSource source, BackupRunHistory history,
    BackupRedelivery delivery, string workRoot)
{
    internal async Task<string?> TryNextAsync(DateTimeOffset now, CancellationToken token)
    {
        var due = (await history.ReadAsync(token))
            .Where(r => r.PendingDelivery is not null && r.CanRetryDelivery)
            .Select(r => (Run: r, Last: r.Destinations!.Max(d => d.LastRetryUtc)))
            .Where(item => item.Last is null ? item.Run.FinishedUtc <= now.AddMinutes(-1)
                : item.Last <= now.AddMinutes(-5))
            .OrderBy(item => item.Last ?? item.Run.FinishedUtc).ToArray();
        if (due.Length == 0) return null;

        var jobs = (await source.LoadAsync(token)).ToDictionary(job => job.Id);
        foreach (var (run, _) in due)
        {
            token.ThrowIfCancellationRequested();
            if (!jobs.TryGetValue(run.JobId, out var job) || !job.Enabled ||
                job.ExecutionConfiguration != run.Configuration || !ManagedJobBindings.Ready(job) ||
                job.Validate().Count > 0 || !run.PendingDelivery!.Matches(run, job, workRoot)) continue;
            try { return await delivery.RetryAsync(run.RunId, job, workRoot, token); }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                // A source/credential failure before the destination loop must also yield to other runs.
                var index = run.Destinations!.ToList().FindIndex(d => d.Record is null);
                var failed = run.Destinations![index];
                await history.RecordRedeliveryAsync(run.RunId, run.Configuration, index, failed, failed with
                {
                    LastRetryUtc = now, RetryError = error.Message.Length > 1024 ? error.Message[..1024] : error.Message
                });
                throw;
            }
        }
        return null;
    }
}
