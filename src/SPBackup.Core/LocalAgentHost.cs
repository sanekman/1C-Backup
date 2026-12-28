using System.Reflection;

namespace SPBackup.Core;

/// <summary>One leased executor. Managed jobs come only from the enrolled connection's accepted cache.</summary>
public sealed class LocalAgentHost(string directory, IBackupExecutor executor, IFtpCredentialStore credentials)
{
    public async Task<int> RunAsync(Guid? runJobId = null, TimeSpan? pollInterval = null,
        Func<BackupRun, Task>? report = null, CancellationToken cancellationToken = default)
    {
        DiagnosticLog.Current.Write(DiagnosticEvent.AgentStarted);
        AgentText.ReadPreference(directory);
        var coordinator = new BackupEngineCoordinator(directory);
        using var lease = coordinator.Acquire();
        var warnings = new AgentRuntimeWarnings();
        AgentSettings? settings = null;
        try { settings = await new AgentSettingsStore(Path.Combine(directory, "agent.json")).LoadAsync(cancellationToken); }
        catch (Exception error) when (runJobId is null && AgentRuntimeWarnings.Recoverable(error)) { warnings.Set("Настройки агента", error); }
        var store = new JobStore(Path.Combine(directory, "jobs.json"), useLocalTime: true, coordinator: coordinator);
        ServerMonitoringSettings? connection = null;
        ManagedAgentProfile? managedProfile = null;
        if (settings?.Mode == AgentMode.Managed)
        {
            connection = await new AgentJsonFile<ServerMonitoringSettings>(Path.Combine(directory, "server-monitoring.json")).ReadAsync(cancellationToken)
                ?? throw new InvalidDataException(AgentText.Get("Сначала подключите агент к серверу мониторинга."));
            managedProfile = new(directory, settings, connection);
        }
        using var managedApi = connection is null ? null : AgentApiClient.ForManagedHost(connection, credentials);
        var managedConfiguration = managedProfile?.CreateConfiguration(managedApi);
        var managedJobs = managedConfiguration is null ? null : new AgentExecutionJobSource(managedConfiguration, settings!, managedProfile!.Bindings);
        IBackupJobSource source = managedJobs is null ? store : managedJobs;
        var workRoot = managedProfile?.WorkDirectory ?? Path.Combine(directory, "work");
        var jobs = runJobId is not null ? await source.LoadAsync(cancellationToken) : [];
        var manual = runJobId is Guid id ? jobs.SingleOrDefault(job => job.Id == id)
            ?? throw new InvalidDataException(AgentText.Get("Задание не найдено.")) : null;
        var history = new BackupRunHistory(Path.Combine(directory, "runs.json"));
        var storage = new RoutedBackupStorage(credentials, Path.Combine(directory, "ftp-verification"));
        var catalog = new BackupCatalog(managedProfile?.CatalogPath ?? Path.Combine(directory, "copies.json"));
        var progressStore = new BackupProgressStore(directory);
        var runGate = new object();
        CancellationTokenSource? runningCancellation = null;
        Guid? runningId = null;
        var runner = new LocalBackupRunner(executor, new BackupCompletion(storage, catalog), history, workRoot, progress: snapshot =>
        {
            lock (runGate) runningId = snapshot.Finished ? null : snapshot.RunId;
            try { progressStore.Write(snapshot); warnings.Set("Состояние выполнения задания", null); }
            catch (Exception error) when (AgentRuntimeWarnings.Recoverable(error)) { warnings.Set("Состояние выполнения задания", error); }
        });
        var control = new LocalAgentControlStore(directory);
        var now = DateTimeOffset.UtcNow;
        var state = new LocalAgentState(Guid.NewGuid(), Environment.ProcessId, now, now, LocalAgentPhase.Running)
        { CanCancelCurrentRun = true, CanUpdateLocalJobs = managedProfile is null && settings?.Mode == AgentMode.Standalone, RunsSchedules = manual is null, ExecutionMode = settings?.Mode };
        var stateGate = new object();
        IReadOnlyList<LocalManualRunReceipt>? abandonedManualReceipts = null;
        if (manual is null)
        {
            try
            {
                // Capture the prior session before publishing a new session clients can use.
                abandonedManualReceipts = await new LocalManualRunQueue(directory).AbandonedAsync(state.SessionId, cancellationToken);
                state = state with { CanRunManually = true };
            }
            catch (Exception error) when (AgentRuntimeWarnings.Recoverable(error)) { warnings.Set("Восстановление ручных команд", error); }
        }
        try { await control.WriteAsync(state, cancellationToken); }
        catch (Exception error) when (manual is null && AgentRuntimeWarnings.Recoverable(error)) { warnings.Set("Управление агентом", error); }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string? lastError = null;
        string? monitorError = null;
        string? notificationError = null;
        string? hubError = null;
        BackupRun? lastRun = null;
        var dispatcher = new LocalBackupDispatcher(source, managedProfile?.StartupSchedulePath ?? store.StartupSchedulePath, async (job, token) =>
        {
            using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (runGate) { runningCancellation = runCancellation; runningId = null; }
            try { lastRun = await runner.RunAsync(job, runCancellation.Token); }
            finally { lock (runGate) { runningCancellation = null; runningId = null; } }
            Volatile.Write(ref lastError, lastRun.Status is BackupRunStatus.Failed or BackupRunStatus.PartiallySucceeded ? job.Name + ": " + lastRun.Error
                : lastRun.Warnings?.Count > 0 ? job.Name + ": " + lastRun.Warnings[0] : null);
            if (report is not null) await report(lastRun);
        });

        async Task ControlLoop()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(lifetime.Token))
            {
                try
                {
                    if (await control.StopRequestedAsync(state.SessionId, lifetime.Token))
                    {
                        try { await control.WriteAsync(Volatile.Read(ref state) with { Phase = LocalAgentPhase.Stopping, UpdatedUtc = DateTimeOffset.UtcNow }, CancellationToken.None); }
                        catch (Exception error) when (AgentRuntimeWarnings.Recoverable(error)) { warnings.Set("Управление агентом", error); }
                        finally { DiagnosticLog.Current.Write(DiagnosticEvent.AgentStopRequested); lifetime.Cancel(); }
                        return;
                    }
                    AgentText.ReadPreference(directory);
                    await new LocalJobUpdates(directory).ProcessAsync(state.SessionId, store, state.CanUpdateLocalJobs, lifetime.Token);
                    var cancel = await control.ReadCancelRunAsync(lifetime.Token);
                    if (cancel?.SessionId == state.SessionId)
                    {
                        lock (runGate)
                            if (cancel.RunId == runningId) runningCancellation?.Cancel();
                    }
                    warnings.Set("Чтение команд агента", null);
                }
                catch (Exception error) when (!lifetime.IsCancellationRequested && AgentRuntimeWarnings.Recoverable(error))
                { warnings.Set("Чтение команд агента", error); }
                try
                {
                    var notices = new[] { warnings.Summary, Volatile.Read(ref lastError), Volatile.Read(ref monitorError), Volatile.Read(ref notificationError), Volatile.Read(ref hubError) }.Where(text => !string.IsNullOrEmpty(text)).ToArray();
                    await control.WriteAsync(Volatile.Read(ref state) with { UpdatedUtc = DateTimeOffset.UtcNow, Error = Volatile.Read(ref lastError),
                        MonitoringError = Volatile.Read(ref monitorError), Warning = notices.Length == 0 ? null : string.Join("\n", notices) }, lifetime.Token);
                    warnings.Set("Управление агентом", null);
                }
                catch (Exception error) when (!lifetime.IsCancellationRequested && AgentRuntimeWarnings.Recoverable(error))
                { warnings.Set("Управление агентом", error); }
            }
        }

        var controlTask = ControlLoop();
        async Task InitializeExecutionAsync()
        {
            while (true)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                try
                {
                    settings ??= await new AgentSettingsStore(Path.Combine(directory, "agent.json")).LoadAsync(lifetime.Token);
                    if (settings.Mode == AgentMode.Managed && managedProfile is null)
                        throw new InvalidDataException(AgentText.Get("Настройки серверного режима восстановлены. Перезапустите агент для подключения без подстановки локальных заданий."));
                    await history.RecoverInterruptedDeliveriesAsync(source, workRoot, catalog, storage, lifetime.Token);
                    var revision = managedConfiguration is null ? null : await managedConfiguration.GetActiveRevisionAsync(settings, lifetime.Token);
                    lock (stateGate) Volatile.Write(ref state, state with { ExecutionMode = settings.Mode, ConfigurationRevision = revision, CanUpdateLocalJobs = managedProfile is null && settings.Mode == AgentMode.Standalone });
                    warnings.Set("Настройки агента", null); warnings.Set("История запусков", null);
                    return;
                }
                catch (Exception error) when (manual is null && !lifetime.IsCancellationRequested && AgentRuntimeWarnings.Recoverable(error))
                { warnings.Set(settings is null ? AgentText.Get("Настройки агента") : AgentText.Get("История запусков"), error); }
                await Task.Delay(pollInterval ?? TimeSpan.FromSeconds(30), lifetime.Token);
            }
        }
        var initialized = InitializeExecutionAsync();
        async Task DeliveryLoop()
        {
            await initialized;
            if (!OperatingSystem.IsWindows()) return;
            var requests = new LocalDeliveryQueue(directory, state.SessionId);
            var retry = new BackupRedelivery(storage, catalog, history, new WindowsArchivePasswordStore());
            lock (stateGate) Volatile.Write(ref state, state with { CanRetryDelivery = true });
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(lifetime.Token))
            {
                try
                {
                    await requests.ProcessAsync(runner, source, retry, workRoot, lifetime.Token);
                    warnings.Set("Запрос доставки", null);
                }
                catch (Exception error) when (!lifetime.IsCancellationRequested)
                { warnings.Set("Запрос доставки", error); }
            }
        }
        var deliveriesTask = manual is null && OperatingSystem.IsWindows() ? DeliveryLoop() : Task.CompletedTask;
        async Task StorageCheckLoop()
        {
            await initialized;
            lock (stateGate) Volatile.Write(ref state, state with { CanCheckStorages = true });
            await new LocalStorageCheckProcessor(directory, source, new(storage, workRoot))
                .RunAsync(state.SessionId, error => warnings.Set("Проверка хранилищ", error), lifetime.Token);
        }
        var storageChecksTask = manual is null ? StorageCheckLoop() : Task.CompletedTask;
        async Task SourceCheckLoop()
        {
            await initialized;
            lock (stateGate) Volatile.Write(ref state, state with { CanCheckSources = true });
            await new LocalSourceCheckProcessor(directory, source, new(new BackupProcessRunner(), workRoot))
                .RunAsync(state.SessionId, error => warnings.Set("Проверка источника", error), lifetime.Token);
        }
        var sourceChecksTask = manual is null ? SourceCheckLoop() : Task.CompletedTask;
        async Task MonitorLoop()
        {
            await initialized;
            var monitorStore = new ExternalBackupMonitorStore(Path.Combine(directory, "external-monitors.json"));
            var poller = new ExternalBackupPoller(monitorStore,
                new ExternalBackupOutbox(Path.Combine(directory, "external-backups.json")), settings!,
                new ExternalBackupPollingStatusStore(directory));
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            var failures = new Dictionary<Guid, string>();
            do
            {
                try
                {
                    var results = await poller.PollAsync(DateTimeOffset.UtcNow, lifetime.Token);
                    var enabledIds = (await monitorStore.LoadAsync(lifetime.Token)).Where(m => m.Enabled).Select(m => m.Id);
                    foreach (var removed in failures.Keys.Except(enabledIds).ToArray()) failures.Remove(removed);
                    foreach (var result in results)
                        if (result.Error is null) failures.Remove(result.MonitorId);
                        else
                        {
                            if (!failures.ContainsKey(result.MonitorId)) DiagnosticLog.Current.Write(DiagnosticEvent.MonitoringFailed, DiagnosticLevel.Warning);
                            failures[result.MonitorId] = result.MonitorName + ": " + result.Error;
                        }
                    Volatile.Write(ref monitorError, failures.Count == 0 ? null : string.Join("; ", failures.Values));
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
                catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.MonitoringFailed, DiagnosticLevel.Error, ex); Volatile.Write(ref monitorError, AgentText.Get("Мониторинг SQL: ") + ex.Message); }
            } while (await timer.WaitForNextTickAsync(lifetime.Token));
        }
        async Task ExecuteLoop()
        {
            await initialized;
            if (manual is not null) { await dispatcher.ExecuteAsync(manual, lifetime.Token); return; }
            await dispatcher.RunScheduleAsync(results =>
            {
                warnings.Set("Запуск по расписанию", results.FirstOrDefault(result => result.Error is not null)?.Error);
                return Task.CompletedTask;
            }, lifetime.Token, pollInterval, reportWarning: error =>
            {
                warnings.Set("Чтение расписания", error); return Task.CompletedTask;
            }, redeliveryRunner: runner, deliveryWarning: error => warnings.Set("Повторная доставка", error));
        }
        var executionTask = ExecuteLoop();
        var monitoringTask = manual is null ? MonitorLoop() : Task.CompletedTask;
        async Task NotificationTestLoop()
        {
            using var client = BotNotificationSender.CreateClient();
            IFtpCredentialStore secrets = OperatingSystem.IsWindows() ? new WindowsNotificationCredentialStore() : credentials;
            var tests = new LocalNotificationTests(directory);
            var sender = new BotNotificationSender(client, secrets);
            lock (stateGate) Volatile.Write(ref state, state with { CanTestNotifications = true });
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                try { await tests.ProcessAsync(state.SessionId, sender, lifetime.Token); }
                catch (Exception error) when (!lifetime.IsCancellationRequested && AgentRuntimeWarnings.Recoverable(error))
                { DiagnosticLog.Current.Write(DiagnosticEvent.NotificationFailed, DiagnosticLevel.Warning); }
            } while (await timer.WaitForNextTickAsync(lifetime.Token));
        }
        var notificationTestTask = manual is null ? NotificationTestLoop() : Task.CompletedTask;
        async Task NotificationLoop()
        {
            using var client = BotNotificationSender.CreateClient();
            IFtpCredentialStore secrets = OperatingSystem.IsWindows() ? new WindowsNotificationCredentialStore() : credentials;
            var notifications = new BackupNotificationDispatcher(directory, new BotNotificationSender(client, secrets));
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            do { Volatile.Write(ref notificationError, await notifications.PollAsync(lifetime.Token)); }
            while (await timer.WaitForNextTickAsync(lifetime.Token));
        }
        async Task ServerReportsLoop()
        {
            await initialized;
            await new ServerMonitoringDispatcher(directory, credentials, managedJobs, connection)
                .RunAsync(error => warnings.Set("Сервер мониторинга", error), lifetime.Token);
        }
        var serverMonitoringTask = manual is null ? ServerReportsLoop() : Task.CompletedTask;
        async Task RecoveryKitLoop()
        {
            await initialized;
            await new RecoveryKitDelivery(directory, credentials, connection, source, catalog, storage, runner, history)
                .RunAsync(error => warnings.Set("Комплекты восстановления", error), lifetime.Token);
        }
        var recoveryKitsTask = manual is null ? RecoveryKitLoop() : Task.CompletedTask;
        async Task ConnectionLoop()
        {
            await initialized;
            var version = typeof(LocalAgentHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
            var agent = new BackupAgent(managedConfiguration!, version);
            try
            {
                while (true)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    try
                    {
                        var result = await agent.ConnectOnceAsync(settings!, DateTimeOffset.UtcNow, true, lifetime.Token);
                        if (result is not null)
                            warnings.Set("Настройки сервера", result.Synchronization.Error ?? result.HeartbeatError
                                ?? (result.Synchronization.ReceiptPending ? new IOException(AgentText.Get("Подтверждение настроек ожидает передачи серверу.")) : null));
                        var revision = await managedConfiguration!.GetActiveRevisionAsync(settings!, lifetime.Token);
                        lock (stateGate) Volatile.Write(ref state, state with { ConfigurationRevision = revision });
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
                    catch (Exception error) { warnings.Set("Настройки сервера", error); }
                    await Task.Delay(TimeSpan.FromSeconds(1), lifetime.Token);
                }
            }
            finally
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await managedConfiguration!.SendHeartbeatAsync(settings!, new(settings!.AgentId, version, false,
                    Volatile.Read(ref state).ConfigurationRevision, DateTimeOffset.UtcNow), deadline.Token); }
                catch (Exception) { /* Best effort; an offline server still expires the last observed readiness. */ }
            }
        }
        var connectionTask = manual is null && managedConfiguration is not null ? ConnectionLoop() : Task.CompletedTask;
        async Task RemoteCommandsLoop()
        {
            await initialized;
            await new RemoteRunProcessor(Path.Combine(managedProfile!.DirectoryPath, "remote-runs"), settings!, managedApi!,
                managedJobs!, dispatcher, () => lastRun).RunAsync(error => warnings.Set("Удалённый запуск", error), lifetime.Token);
        }
        var remoteCommandsTask = manual is null && managedProfile is not null ? RemoteCommandsLoop() : Task.CompletedTask;
        async Task ManualRequestLoop()
        {
            await initialized;
            var queue = new LocalManualRunQueue(directory);
            var pendingReceipts = (abandonedManualReceipts ?? []).ToDictionary(receipt => receipt.RequestId);
            var abandonedReceiptsLoaded = abandonedManualReceipts is not null;
            var failures = new Dictionary<Guid, (DateTimeOffset RetryAfter, Exception Error)>();
            async Task FlushReceipt(LocalManualRunReceipt receipt)
            {
                pendingReceipts[receipt.RequestId] = receipt;
                await queue.WriteReceiptAsync(receipt, CancellationToken.None);
                pendingReceipts.Remove(receipt.RequestId);
            }
            async Task TryCommand(Guid id, Func<Task> action)
            {
                if (failures.TryGetValue(id, out var failed) && failed.RetryAfter > DateTimeOffset.UtcNow) return;
                try { await action(); failures.Remove(id); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    failures[id] = (DateTimeOffset.UtcNow.AddSeconds(2), error);
                    warnings.Set("Очередь ручных запусков", error);
                }
            }
            async Task HandleRequest(LocalManualRunRequest request)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var receipt = new LocalManualRunReceipt(request.RequestId, request.SessionId, request.JobId, LocalManualRunPhase.Accepted);
                LocalManualRunReceipt? existing;
                try { existing = await queue.ReadReceiptAsync(request.RequestId, lifetime.Token); }
                catch (Exception error) when (error is System.Text.Json.JsonException or InvalidDataException)
                {
                    await FlushReceipt(receipt with { Phase = LocalManualRunPhase.Rejected, Error = AgentText.Get("Подтверждение команды повреждено. Проверьте историю перед повторным запуском.") });
                    queue.Consume(request.RequestId); return;
                }
                if (existing is not null && (existing.SessionId != request.SessionId || existing.JobId != request.JobId))
                {
                    // A restored/corrupt command must not replace the receipt belonging to another binding.
                    warnings.Set("Ручной запуск", new InvalidDataException(AgentText.Get("Команда ручного запуска не совпадает с её подтверждением. Проверьте историю перед повторным запуском.")));
                    queue.Consume(request.RequestId); return;
                }
                if (existing is { Phase: not LocalManualRunPhase.Accepted }) { queue.Consume(request.RequestId); return; }
                if (request.SessionId != state.SessionId)
                {
                    await FlushReceipt(receipt with { Phase = LocalManualRunPhase.Rejected, Error = AgentText.Get("Сеанс агента завершён. Повторите ручной запуск.") });
                    queue.Consume(request.RequestId); return;
                }
                var job = (await source.LoadAsync(lifetime.Token)).FirstOrDefault(j => j.Id == request.JobId);
                if (job is null)
                {
                    await FlushReceipt(receipt with { Phase = LocalManualRunPhase.Rejected, Error = AgentText.Get("Сохранённое задание не найдено.") });
                    queue.Consume(request.RequestId); return;
                }
                // Never run without a durable acceptance; remove the command before execution to avoid replay.
                await queue.WriteReceiptAsync(receipt, lifetime.Token);
                queue.Consume(request.RequestId);
                LocalManualRunReceipt completedReceipt;
                try
                {
                    await dispatcher.ExecuteAsync(job, lifetime.Token);
                    lifetime.Token.ThrowIfCancellationRequested();
                    completedReceipt = receipt with { Phase = LocalManualRunPhase.Finished };
                    warnings.Set("Ручной запуск", null);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                { await FlushReceipt(receipt with { Phase = LocalManualRunPhase.Interrupted, Error = AgentText.Get("Агент остановлен. Проверьте историю запусков.") }); throw; }
                catch (Exception error)
                {
                    completedReceipt = receipt with { Phase = LocalManualRunPhase.Rejected, Error = AgentText.Get("Запуск не завершён. Проверьте историю и журнал агента.") };
                    warnings.Set("Ручной запуск", error);
                }
                await FlushReceipt(completedReceipt);
            }
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            do
            {
                try
                {
                    if (!abandonedReceiptsLoaded)
                    {
                        foreach (var abandoned in await queue.AbandonedAsync(state.SessionId, lifetime.Token))
                            pendingReceipts[abandoned.RequestId] = abandoned;
                        abandonedReceiptsLoaded = true;
                        warnings.Set("Восстановление ручных команд", null);
                        // Advertise readiness only after the old-session snapshot is captured.
                        // A client can then create new receipts without racing startup recovery.
                        lock (stateGate) Volatile.Write(ref state, state with { CanRunManually = true });
                    }
                    foreach (var receipt in pendingReceipts.Values.ToArray())
                        await TryCommand(receipt.RequestId, () => FlushReceipt(receipt));
                    var requests = await queue.PendingAsync(lifetime.Token);
                    var outstanding = requests.Select(r => r.RequestId).Concat(pendingReceipts.Keys).ToHashSet();
                    foreach (var removed in failures.Keys.Where(id => !outstanding.Contains(id)).ToArray()) failures.Remove(removed);
                    foreach (var request in requests)
                        await TryCommand(request.RequestId, () => HandleRequest(request));
                    warnings.Set("Очередь ручных запусков", failures.Values.Select(f => f.Error).FirstOrDefault());
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
                catch (Exception error) { warnings.Set("Очередь ручных запусков", error); }
            } while (await timer.WaitForNextTickAsync(lifetime.Token));
        }
        var manualRequestsTask = manual is null ? ManualRequestLoop() : Task.CompletedTask;
        var notificationTask = manual is null ? NotificationLoop() : Task.CompletedTask;
        var hubTask = manual is null ? new SPBackup.Remote.EmbeddedHub(directory).RunAsync(warning => Volatile.Write(ref hubError, warning), lifetime.Token) : Task.CompletedTask;
        Exception? failure = null;
        try
        {
            Task[] supervised = [executionTask, controlTask, monitoringTask, manualRequestsTask, storageChecksTask, sourceChecksTask];
            if (OperatingSystem.IsWindows()) supervised = [.. supervised, deliveriesTask];
            if (managedProfile is not null) supervised = [.. supervised, remoteCommandsTask];
            var completed = manual is null ? await Task.WhenAny(supervised) : await Task.WhenAny(executionTask, controlTask);
            await completed;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.AgentFailed, DiagnosticLevel.Error, ex); failure = ex; }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(executionTask, deliveriesTask, controlTask, monitoringTask, notificationTask, notificationTestTask, hubTask, serverMonitoringTask, recoveryKitsTask, manualRequestsTask, storageChecksTask, sourceChecksTask, connectionTask, remoteCommandsTask); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex) { failure ??= ex; }
            var error = failure?.Message ?? (manual is not null && (lastRun?.Status is BackupRunStatus.Failed or BackupRunStatus.PartiallySucceeded) ? lastRun.Error : null);
            try { await control.WriteAsync(Volatile.Read(ref state) with { UpdatedUtc = DateTimeOffset.UtcNow,
                Phase = error is null ? LocalAgentPhase.Stopped : LocalAgentPhase.Faulted, Error = error,
                MonitoringError = Volatile.Read(ref monitorError), Warning = warnings.Summary }, CancellationToken.None); }
            catch (Exception writeError) when (AgentRuntimeWarnings.Recoverable(writeError)) { warnings.Set("Запись состояния агента", writeError); }
        }
        DiagnosticLog.Current.Write(DiagnosticEvent.AgentStopped, failure is null ? DiagnosticLevel.Info : DiagnosticLevel.Error);
        return failure is not null || manual is not null && (lastRun?.Status is BackupRunStatus.Failed or BackupRunStatus.PartiallySucceeded) ? 1 : 0;
    }
}
