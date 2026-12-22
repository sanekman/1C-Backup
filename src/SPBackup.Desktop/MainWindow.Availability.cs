using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private ILookup<Guid, BackupRecord> pointsByJob = Array.Empty<BackupRecord>().ToLookup(r => r.JobId);
    private IReadOnlyDictionary<Guid, BackupVerificationEntry> checksById = new Dictionary<Guid, BackupVerificationEntry>();
    private CancellationTokenSource? availabilityQuery;
    private BackupRecord? verifiedPoint;
    private bool redelivering;
    private bool catalogUnavailable;

    private void AvailabilityPane_Changed(object sender, DependencyPropertyChangedEventArgs e) => RefreshAvailability();
    private void RefreshCapacity_Click(object sender, RoutedEventArgs e) => RefreshAvailability();

    private async void RefreshAvailability()
    {
        availabilityQuery?.Cancel();
        verifiedPoint = null;
        if (VerifiedPointButton is null || CapacityPanel is null) return;
        VerifiedPointButton.Visibility = CapacityPanel.Visibility = Visibility.Collapsed;
        AvailabilityText.Text = CapacityText.Text = "";
        if (Jobs.SelectedItem is not BackupJob job || (!JobActionsScroll.IsVisible && !StorageOverview.IsVisible)) return;
        using var query = new CancellationTokenSource();
        availabilityQuery = query;
        var token = query.Token;
        var points = pointsByJob[job.Id] as IReadOnlyList<BackupRecord> ?? pointsByJob[job.Id].ToArray();
        var checks = checksById;
        var capacity = StorageOverview.IsVisible;
        try
        {
            if (capacity)
            {
                CapacityPanel.Visibility = Visibility.Visible;
                CapacityText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MutedBrush");
                CapacityText.Text = "Получение сведений о свободном месте…";
            }
            else AvailabilityText.Text = "Поиск проверенной копии…";
            // Do not start disk or network calls for every row crossed during keyboard navigation.
            await Task.Delay(250, token);
            if (!capacity)
            {
                if (catalogUnavailable || copyCheckReadError is not null)
                {
                    AvailabilityText.Text = "Сведения о проверенных копиях недоступны. Обновите список резервных копий.";
                    return;
                }
                var point = await Task.Run(() => BackupAvailability.LatestVerifiedAsync(job, points, checks, token), token);
                token.ThrowIfCancellationRequested();
                if (point is null)
                {
                    AvailabilityText.Text = points.Count == 0 ? "В каталоге нет копий этого задания."
                        : "Нет проверенной точки без пропусков для текущего источника. Откройте «Резервные копии» и проверьте целостность.";
                    return;
                }
                verifiedPoint = point;
                AvailabilityText.Text = $"Последняя проверенная копия от {point.CompletedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss} · целостность проверена {checks[point.Id].CheckedUtc.ToLocalTime():dd.MM.yyyy HH:mm}.";
                VerifiedPointButton.Visibility = Visibility.Visible;
                return;
            }
            var lines = new List<string>();
            var targets = job.StorageJobs;
            var warning = false;
            for (var i = 0; i < targets.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var target = targets[i];
                var prefix = $"№{i + 1} · ";
                if (target.StorageKind is not (StorageKind.LocalDirectory or StorageKind.NetworkShare))
                {
                    lines.Add(prefix + "Квота этого хранилища не предоставляется.");
                    continue;
                }
                try
                {
                    var forecast = await Task.Run(() => BackupAvailability.CapacityAsync(backupStorage, target, points, token), token)
                        .WaitAsync(TimeSpan.FromSeconds(10), token);
                    if (forecast.FreeBytes is not long free)
                        lines.Add(prefix + "Свободное место неизвестно. Проверьте доступ к папке.");
                    else
                    {
                        var remaining = forecast.CopiesRemaining;
                        var low = remaining is < 2 || free == 0;
                        warning |= low;
                        var culture = CultureInfo.GetCultureInfo("ru-RU");
                        var available = (free / 1048576d).ToString("N1", culture);
                        var estimate = remaining is long count
                            ? $"Примерное число новых копий — {count.ToString("N0", culture)}. Расчёт по среднему размеру (копий в выборке — {forecast.Samples})."
                            : "Пока нет данных для прогноза.";
                        lines.Add(prefix + (low ? "Мало места. " : "") + $"Свободно {available} МБ. " + estimate);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { lines.Add(prefix + "Не удалось получить объём. Проверьте путь и доступ к хранилищу."); }
                token.ThrowIfCancellationRequested();
                CapacityText.Text = string.Join(Environment.NewLine, lines);
            }
            token.ThrowIfCancellationRequested();
            CapacityText.Text = string.Join(Environment.NewLine, lines) +
                "\nОценка для этого задания без очистки и других записей. Квота службы может отличаться.";
            CapacityText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, warning ? "WarningBrush" : "MutedBrush");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Warning, ex);
            if (capacity) CapacityText.Text = "Сведения о хранилищах недоступны.";
            else AvailabilityText.Text = "Не удалось определить проверенную копию. Проверьте доступ к источнику.";
        }
        finally { if (availabilityQuery == query) availabilityQuery = null; }
    }

    private async void OpenVerifiedPoint_Click(object sender, RoutedEventArgs e)
    {
        if (verifiedPoint is not { } point || copiesRefreshing || Jobs.SelectedItem is not BackupJob job) return;
        if (!await RefreshCopiesAsync() || !ReferenceEquals(Jobs.SelectedItem, job) || !JobActionsScroll.IsVisible) return;
        var row = copyRows.FirstOrDefault(r => r.Record == point && r.Verification?.Outcome == BackupVerificationOutcome.Verified);
        if (row is null) { Status.Text = "Результат проверки изменился. Выберите копию заново."; return; }
        ShowPage("copies");
        SelectCopiesForJob(job.Id);
        Copies.SelectedItem = row;
        Copies.ScrollIntoView(row);
        CopyVerificationStatus.Text = "Выбрана проверенная копия. Для подтверждения восстановления извлеките данные в новую папку.";
    }

    private bool waitingForDelivery;

    private async void RetryDelivery_Click(object sender, RoutedEventArgs e)
    {
        if (redelivering) { copyVerification?.Cancel(); return; }
        if (!RetryDeliveryButton.IsEnabled || RunHistory.SelectedItem is not BackupRun run ||
            run.Destinations is not { } destinations || jobs.FirstOrDefault(j => j.Id == run.JobId) is not { } job) return;
        var missing = destinations.Where(d => d.Record is null).Select(d => d.Destination);
        if (MessageBox.Show(this, $"Повторить доставку копии «{run.JobName}» от {run.StartedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss}?\n" +
            string.Join("\n", missing) + "\n\nБудет использован архив этого запуска. Для временного файла потребуется место на диске.",
            "Повторная доставка", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes
            || !RetryDeliveryButton.IsEnabled || !ReferenceEquals(RunHistory.SelectedItem, run)) return;
        using var cancellation = new CancellationTokenSource();
        copyVerification = cancellation;
        redelivering = true;
        UpdateRunControls();
        Status.Text = "Повторная доставка и проверка архивов…";
        try
        {
            if (CanSendDelivery)
            {
                waitingForDelivery = true;
                UpdateRunControls();
                Status.Text = "Ожидание результата доставки от службы…";
                var requests = new LocalDeliveryQueue(DesktopPaths.DataDirectory, backgroundState!.SessionId);
                Status.Text = await requests.SubmitAsync(run, job, cancellation.Token);
                return;
            }
            var work = EffectiveWorkDirectory;
            using var lease = engine.Acquire();
            var token = cancellation.Token;
            var settings = await agentSettingsStore.LoadAsync(token);
            if (settings.Mode != agentSettings?.Mode)
                throw new InvalidOperationException("Режим агента изменился. Обновите список заданий.");
            IBackupJobSource source = store;
            if (settings.Mode == AgentMode.Managed)
            {
                var connection = await ServerMonitoringDispatcher.LoadSettingsAsync(DesktopPaths.DataDirectory)
                    ?? throw new InvalidOperationException("Проверьте подключение к серверу.");
                var profile = new ManagedAgentProfile(DesktopPaths.DataDirectory, settings, connection);
                source = new AgentExecutionJobSource(profile.CreateConfiguration(), settings, profile.Bindings);
            }
            var saved = (await source.LoadAsync(token)).SingleOrDefault(item => item.Id == job.Id);
            if (saved is null || JsonSerializer.Serialize(saved) != JsonSerializer.Serialize(job))
                throw new InvalidOperationException("Настройки изменились. Обновите список заданий.");
            var retry = new BackupRedelivery(backupStorage, EffectiveCatalog, history, new WindowsArchivePasswordStore());
            Status.Text = await Task.Run(() => retry.RetryAsync(run.RunId, saved, work, token), token);
        }
        catch (OperationCanceledException) { Status.Text = waitingForDelivery ? "Ожидание завершено. Результат принятой команды появится в истории." : "Повтор остановлен. Уже подтверждённые копии сохранены."; }
        catch (Exception ex)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Warning, ex);
            Status.Text = "Повторная доставка не завершена. " + ex.Message;
        }
        finally
        {
            try { await RefreshHistoryAsync(); await RefreshCopiesAsync(); }
            catch (Exception ex) { Status.Text = "Обновите историю и каталог. " + ex.Message; }
            waitingForDelivery = false;
            redelivering = false;
            copyVerification = null;
            UpdateRunControls();
        }
    }
}
