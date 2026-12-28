namespace SPBackup.Core;

public sealed record ExternalBackupPollResult(Guid MonitorId, string MonitorName, DateTimeOffset PolledUtc,
    int Observations, int Added, string? Error = null)
{
    public string? ErrorCode { get; init; }
    public string? SourceFingerprint { get; init; }
}

public sealed class ExternalBackupPollingStatusStore(string directory)
{
    private readonly AgentJsonFile<List<ExternalBackupPollResult>> file = new(Path.Combine(directory, "external-poll-status.json"));
    public async Task<IReadOnlyList<ExternalBackupPollResult>> ReadAsync(CancellationToken cancellationToken = default)
    {
        var values = await file.ReadAsync(cancellationToken) ?? [];
        if (values.Any(value => value is null || value.MonitorId == Guid.Empty || string.IsNullOrWhiteSpace(value.MonitorName) ||
            value.PolledUtc == default || value.Observations < 0 || value.Added < 0 || !ExternalBackupSourceIdentity.Valid(value.SourceFingerprint)) ||
            values.Select(value => value.MonitorId).Distinct().Count() != values.Count)
            throw new InvalidDataException(AgentText.Get("Некорректный журнал опроса источников."));
        return values;
    }
    internal Task WriteAsync(IReadOnlyList<ExternalBackupPollResult> values, CancellationToken cancellationToken) =>
        file.WriteAsync(values.ToList(), cancellationToken);

    // The caller holds the engine lease, just like the automatic poller.
    public async Task RecordAsync(ExternalBackupPollResult result, CancellationToken cancellationToken = default)
    {
        if (result.MonitorId == Guid.Empty || string.IsNullOrWhiteSpace(result.MonitorName) || result.PolledUtc == default
            || result.Observations < 0 || result.Added < 0 || !ExternalBackupSourceIdentity.Valid(result.SourceFingerprint)) throw new InvalidDataException(AgentText.Get("Некорректный результат опроса."));
        var previous = await ReadAsync(cancellationToken);
        await WriteAsync(previous.Where(value => value.MonitorId != result.MonitorId).Append(result).ToList(), cancellationToken);
    }
}

/// <summary>One loop per engine owner. A failed source does not prevent collecting other sources.</summary>
public sealed class ExternalBackupPoller(ExternalBackupMonitorStore store, ExternalBackupOutbox outbox,
    AgentSettings settings, ExternalBackupPollingStatusStore status,
    Func<ExternalBackupMonitor, IExternalBackupSource>? sourceFactory = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<Guid, (ExternalBackupMonitor Settings, DateTimeOffset Next)> pending = [];

    public async Task<IReadOnlyList<ExternalBackupPollResult>> PollAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var monitors = await store.LoadAsync(cancellationToken);
            foreach (var removed in pending.Keys.Except(monitors.Where(m => m.Enabled).Select(m => m.Id)).ToArray()) pending.Remove(removed);
            var results = new List<ExternalBackupPollResult>();
            foreach (var monitor in monitors.Where(m => m.Enabled))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pending.TryGetValue(monitor.Id, out var next) && next.Settings == monitor && next.Next > now) continue;
                pending[monitor.Id] = (monitor, now.AddSeconds(monitor.PollIntervalSeconds));
                try
                {
                    var source = sourceFactory?.Invoke(monitor) ?? (monitor.Kind == ExternalBackupSourceKind.SqlServerHistory
                        ? (IExternalBackupSource)new SqlServerBackupHistorySource() : new PostgreSqlBackupReportSource());
                    var observations = await source.ReadAsync(monitor, cancellationToken);
                    var added = await outbox.ObserveAsync(settings, monitor, observations, cancellationToken);
                    results.Add(new ExternalBackupPollResult(monitor.Id, monitor.Name, now.ToUniversalTime(), observations.Count, added)
                        { SourceFingerprint = ExternalBackupSourceIdentity.Fingerprint(monitor) });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    DiagnosticLog.Current.Write(DiagnosticEvent.MonitoringFailed, DiagnosticLevel.Warning, ex,
                        sourceKind: monitor.Kind == ExternalBackupSourceKind.SqlServerHistory ? DatabaseKind.SqlServer : DatabaseKind.PostgreSql);
                    results.Add(new ExternalBackupPollResult(monitor.Id, monitor.Name, now.ToUniversalTime(), 0, 0, ex.Message)
                        { ErrorCode = ExternalBackupPollErrors.Classify(ex), SourceFingerprint = ExternalBackupSourceIdentity.Fingerprint(monitor) });
                }
            }
            var old = await status.ReadAsync(cancellationToken);
            var currentIds = monitors.Select(m => m.Id).ToHashSet();
            if (results.Count != 0 || old.Any(value => !currentIds.Contains(value.MonitorId)))
            {
                await status.WriteAsync(old.Where(value => currentIds.Contains(value.MonitorId) && !results.Any(r => r.MonitorId == value.MonitorId))
                    .Concat(results).ToList(), cancellationToken);
            }
            return results;
        }
        finally { gate.Release(); }
    }
}
