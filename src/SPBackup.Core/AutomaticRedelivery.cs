namespace SPBackup.Core;

// Called under the runner gate. One run per tick gives scheduled jobs priority between attempts.
internal sealed class AutomaticRedelivery(IBackupJobSource source, BackupRunHistory history,
    BackupRedelivery delivery, string workRoot)
{
    internal async Task<string?> TryNextAsync(DateTimeOffset now, CancellationToken token)
    {
        var due = (await history.ReadAsync(token))
            .Where(r => r.NextDeliveryUtc <= now || r.NextCleanupUtc <= now)
            .OrderBy(r => r.NextDeliveryUtc ?? r.NextCleanupUtc).ToArray();
        if (due.Length == 0) return null;

        var jobs = (await source.LoadAsync(token)).ToDictionary(job => job.Id);
        foreach (var run in due)
        {
            token.ThrowIfCancellationRequested();
            if (!jobs.TryGetValue(run.JobId, out var job) || !job.Enabled ||
                job.ExecutionConfiguration != run.Configuration || !ManagedJobBindings.Ready(job) ||
                job.Validate().Count > 0 || run.PendingDelivery?.Matches(run, job, workRoot) == false) continue;
            if (run.CleanupPending)
                return await delivery.RetryCleanupAsync(run, job, workRoot, now, token)
                    ? AgentText.Get("Рабочие файлы удалены.") : AgentText.Get("Не удалось очистить рабочую папку.");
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
