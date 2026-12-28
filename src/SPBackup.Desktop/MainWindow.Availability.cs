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
                CapacityText.Text = DesktopLanguage.Text("UiCheckingFreeSpace");
            }
            else AvailabilityText.Text = DesktopLanguage.Text("UiFindingAVerifiedBackup");
            // Do not start disk or network calls for every row crossed during keyboard navigation.
            await Task.Delay(250, token);
            if (!capacity)
            {
                if (catalogUnavailable || copyCheckReadError is not null)
                {
                    AvailabilityText.Text = DesktopLanguage.Text("UiVerificationDataUnavailableRefreshTheBackupList");
                    return;
                }
                var point = await Task.Run(() => BackupAvailability.LatestVerifiedAsync(job, points, checks, token), token);
                token.ThrowIfCancellationRequested();
                if (point is null)
                {
                    AvailabilityText.Text = points.Count == 0 ? DesktopLanguage.Text("UiNoBackupsForThisJobInThe")
                        : DesktopLanguage.Text("UiNoCompleteVerifiedRecoveryPointForThis");
                    return;
                }
                verifiedPoint = point;
                AvailabilityText.Text = string.Format(DesktopLanguage.Text("UiLatestVerifiedBackupFromIntegrityChecked"), point.CompletedUtc.ToLocalTime(), checks[point.Id].CheckedUtc.ToLocalTime());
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
                    lines.Add(prefix + DesktopLanguage.Text("UiStorageQuotaUnavailable"));
                    continue;
                }
                try
                {
                    var forecast = await Task.Run(() => BackupAvailability.CapacityAsync(backupStorage, target, points, token), token)
                        .WaitAsync(TimeSpan.FromSeconds(10), token);
                    if (forecast.FreeBytes is not long free)
                        lines.Add(prefix + DesktopLanguage.Text("UiFreeSpaceUnknownCheckFolderAccess"));
                    else
                    {
                        var remaining = forecast.CopiesRemaining;
                        var low = remaining is < 2 || free == 0;
                        warning |= low;
                        var culture = CultureInfo.GetCultureInfo(DesktopLanguage.Preference == "en" ? "en-US" : "ru-RU");
                        var available = (free / 1048576d).ToString("N1", culture);
                        var estimate = remaining is long count
                            ? string.Format(DesktopLanguage.Text("UiEstimatedCapacityMoreBackupsBasedOnThe"), count.ToString("N0", culture), forecast.Samples)
                            : DesktopLanguage.Text("UiInsufficientDataForAnEstimate");
                        lines.Add(prefix + (low ? (DesktopLanguage.Text("UiLowSpace") + " ") : "") + (string.Format(DesktopLanguage.Text("UiFreeSpaceMb"), available) + " ") + estimate);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { lines.Add(prefix + DesktopLanguage.Text("UiCouldNotDetermineCapacityCheckStoragePath")); }
                token.ThrowIfCancellationRequested();
                CapacityText.Text = string.Join(Environment.NewLine, lines);
            }
            token.ThrowIfCancellationRequested();
            CapacityText.Text = string.Join(Environment.NewLine, lines) +
                ("\n" + DesktopLanguage.Text("UiEstimateForThisJobExcludesCleanupAnd"));
            CapacityText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, warning ? "WarningBrush" : "MutedBrush");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Warning, ex);
            if (capacity) CapacityText.Text = DesktopLanguage.Text("UiStorageDetailsUnavailable");
            else AvailabilityText.Text = DesktopLanguage.Text("UiCannotIdentifyAVerifiedBackupCheckSource");
        }
        finally { if (availabilityQuery == query) availabilityQuery = null; }
    }

    private async void OpenVerifiedPoint_Click(object sender, RoutedEventArgs e)
    {
        if (verifiedPoint is not { } point || copiesRefreshing || Jobs.SelectedItem is not BackupJob job) return;
        if (!await RefreshCopiesAsync() || !ReferenceEquals(Jobs.SelectedItem, job) || !JobActionsScroll.IsVisible) return;
        var row = copyRows.FirstOrDefault(r => r.Record == point && r.Verification?.Outcome == BackupVerificationOutcome.Verified);
        if (row is null) { Status.Text = DesktopLanguage.Text("UiVerificationResultChangedSelectTheBackupAgain"); return; }
        ShowPage("copies");
        SelectCopiesForJob(job.Id);
        Copies.SelectedItem = row;
        Copies.ScrollIntoView(row);
        CopyVerificationStatus.Text = DesktopLanguage.Text("UiVerifiedBackupSelectedExtractToANew");
    }

    private bool waitingForDelivery;

    private async void RetryDelivery_Click(object sender, RoutedEventArgs e)
    {
        if (redelivering) { copyVerification?.Cancel(); return; }
        if (!RetryDeliveryButton.IsEnabled || RunHistory.SelectedItem is not BackupRun run ||
            run.Destinations is not { } destinations || jobs.FirstOrDefault(j => j.Id == run.JobId) is not { } job) return;
        var missing = destinations.Where(d => d.Record is null).Select(d => d.Destination);
        if (MessageBox.Show(this, (string.Format(DesktopLanguage.Text("UiRetryDeliveryOfFrom"), run.JobName, run.StartedUtc.ToLocalTime()) + "\n") +
            string.Join("\n", missing) + ("\n\n" + DesktopLanguage.Text("UiThisUsesTheOriginalArchiveAllowDisk")),
            DesktopLanguage.Text("UiRetryDelivery2"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes
            || !RetryDeliveryButton.IsEnabled || !ReferenceEquals(RunHistory.SelectedItem, run)) return;
        using var cancellation = new CancellationTokenSource();
        copyVerification = cancellation;
        redelivering = true;
        UpdateRunControls();
        Status.Text = DesktopLanguage.Text("UiRetryingDeliveryAndVerifyingArchives");
        try
        {
            if (CanSendDelivery)
            {
                waitingForDelivery = true;
                UpdateRunControls();
                Status.Text = DesktopLanguage.Text("UiWaitingForTheServiceToReportDelivery");
                var requests = new LocalDeliveryQueue(DesktopPaths.DataDirectory, backgroundState!.SessionId);
                Status.Text = await requests.SubmitAsync(run, job, cancellation.Token);
                return;
            }
            var work = EffectiveWorkDirectory;
            using var lease = engine.Acquire();
            var token = cancellation.Token;
            var settings = await agentSettingsStore.LoadAsync(token);
            if (settings.Mode != agentSettings?.Mode)
                throw new InvalidOperationException(DesktopLanguage.Text("UiAgentModeChangedRefreshJobs"));
            IBackupJobSource source = store;
            if (settings.Mode == AgentMode.Managed)
            {
                var connection = await ServerMonitoringDispatcher.LoadSettingsAsync(DesktopPaths.DataDirectory)
                    ?? throw new InvalidOperationException(DesktopLanguage.Text("UiCheckTheServerConnection"));
                var profile = new ManagedAgentProfile(DesktopPaths.DataDirectory, settings, connection);
                source = new AgentExecutionJobSource(profile.CreateConfiguration(), settings, profile.Bindings);
            }
            var saved = (await source.LoadAsync(token)).SingleOrDefault(item => item.Id == job.Id);
            if (saved is null || JsonSerializer.Serialize(saved) != JsonSerializer.Serialize(job))
                throw new InvalidOperationException(DesktopLanguage.Text("UiSettingsChangedRefreshJobs"));
            var retry = new BackupRedelivery(backupStorage, EffectiveCatalog, history, new WindowsArchivePasswordStore());
            Status.Text = await Task.Run(() => retry.RetryAsync(run.RunId, saved, work, token), token);
        }
        catch (OperationCanceledException) { Status.Text = waitingForDelivery ? DesktopLanguage.Text("UiStoppedWaitingTheAcceptedCommandSResult") : DesktopLanguage.Text("UiRetryStoppedConfirmedBackupsRetained"); }
        catch (Exception ex)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Warning, ex);
            Status.Text = (DesktopLanguage.Text("UiDeliveryRetryIncomplete") + " ") + ex.Message;
        }
        finally
        {
            try { await RefreshHistoryAsync(); await RefreshCopiesAsync(); }
            catch (Exception ex) { Status.Text = (DesktopLanguage.Text("UiRefreshHistoryAndCatalog") + " ") + ex.Message; }
            waitingForDelivery = false;
            redelivering = false;
            copyVerification = null;
            UpdateRunControls();
        }
    }
}
