namespace SPBackup.Core;

// Separate from manual backup commands so a retry can never start a new dump.
public sealed class LocalDeliveryQueue(string directory, Guid session)
{
    private sealed record Request(Guid Id, Guid Session, Guid Run, Guid Job, string Fingerprint, DateTimeOffset Created);
    private sealed record Reply(Guid Id, string Message);
    private string Root => Path.Combine(directory, "delivery-requests", session.ToString("N"));
    private string Name(Guid id, string extension) => Path.Combine(Root, id.ToString("N") + extension);

    public async Task<string> SubmitAsync(BackupRun run, BackupJob job, CancellationToken token)
    {
        if (session == Guid.Empty || !run.CanRetryDelivery || run.JobId != job.Id)
            throw new InvalidOperationException(AgentText.Get("Обновите историю и выберите запуск для доставки."));
        var id = Guid.NewGuid();
        var request = new Request(id, session, run.RunId, job.Id, LocalStorageCheckRequest.Fingerprint(job), DateTimeOffset.UtcNow);
        Directory.CreateDirectory(Root);
        FileBackupPaths.RejectReparse(Root);
        if (Directory.EnumerateFiles(Root, "*.request").Take(32).Count() >= 32)
            throw new IOException(AgentText.Get("Очередь запросов доставки заполнена."));
        var pending = Name(id, ".request");
        var reply = new AgentJsonFile<Reply>(Name(id, ".reply"));
        var control = new LocalAgentControlStore(directory);
        await new AgentJsonFile<Request>(pending).WriteAsync(request, token);
        try
        {
            while (true)
            {
                await Task.Delay(1000, token);
                var result = await reply.ReadBoundedAsync(128 * 1024, token);
                if (result?.Id == id) return result.Message;
                if (DateTimeOffset.UtcNow - request.Created > TimeSpan.FromMinutes(30))
                    throw new IOException(AgentText.Get("Истекло время ожидания ответа. Проверьте историю запуска."));
                var state = await control.ReadAsync(token);
                if (state?.SessionId != session || state.Phase != LocalAgentPhase.Running ||
                    DateTimeOffset.UtcNow - state.UpdatedUtc > TimeSpan.FromSeconds(15))
                    throw new IOException(AgentText.Get("Связь со службой потеряна. Обновите историю доставки."));
            }
        }
        finally
        {
            File.Delete(pending);
            File.Delete(Name(id, ".reply"));
        }
    }

    internal async Task ProcessAsync(LocalBackupRunner runner, IBackupJobSource source,
        BackupRedelivery delivery, string workRoot, CancellationToken token)
    {
        if (!Directory.Exists(Root)) return;
        FileBackupPaths.RejectReparse(Root);
        foreach (var path in Directory.EnumerateFiles(Root, "*.request").Take(32))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
            var result = await runner.TryWhenIdleAsync(async () =>
            {
                var claimed = Name(id, ".active");
                try { File.Move(path, claimed); }
                catch (FileNotFoundException) { return ""; }
                try
                {
                    var r = await new AgentJsonFile<Request>(claimed).ReadBoundedAsync(8192, token);
                    if (r is null || r.Session != session || r.Id != id || r.Created < DateTimeOffset.UtcNow.AddMinutes(-30))
                        throw new InvalidOperationException(AgentText.Get("Запрос устарел. Обновите историю."));
                    var job = (await source.LoadAsync(token)).SingleOrDefault(j => j.Id == r.Job);
                    if (job is null || r.Fingerprint != LocalStorageCheckRequest.Fingerprint(job))
                        throw new InvalidOperationException(AgentText.Get("Задание изменилось. Обновите список заданий."));
                    return await delivery.RetryAsync(r.Run, job, workRoot, token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                { return AgentText.Get("Повторная доставка не завершена. ") + ex.Message; }
                finally { File.Delete(claimed); }
            }, token);
            if (!string.IsNullOrEmpty(result))
                await new AgentJsonFile<Reply>(Name(id, ".reply")).WriteAsync(new(id, result), token);
            return;
        }
    }
}
