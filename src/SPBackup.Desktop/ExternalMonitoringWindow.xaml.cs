using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class ExternalMonitoringWindow : Window
{
    internal bool SmokeReady => ready && !busy && !refreshing;
    private readonly ExternalBackupMonitorStore store;
    private readonly ExternalBackupOutbox outbox;
    private readonly ExternalBackupPollingStatusStore pollingStatus;
    private readonly BackupEngineCoordinator engine;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    private bool refreshing;
    private int refreshVersion;
    private readonly AgentSettings settings;
    private List<ExternalBackupMonitor> monitors = [];
    private Guid? editingId;
    private bool ready;
    private readonly CancellationTokenSource lifetime = new();
    private bool busy;
    private object? savedDraft;
    private bool restoringSelection;
    internal Func<bool>? ConfirmMonitorDiscard { get; set; }

    private object MonitorDraft() => new
    {
        Name = MonitorName.Text, Kind = SourceKind.SelectedValue, Server = SqlServer.Text,
        Authentication = SqlAuthentication.SelectedValue, sqlCredentialKey,
        Trust = SqlTrustServerCertificate.IsChecked, Unencrypted = SqlAllowUnencrypted.IsChecked,
        SourceDatabase = Database.Text, Period = Days.Text, Directory = ReportDirectory.Text,
        CheckAge = FreshnessEnabled.IsChecked, Age = FreshnessHours.Text,
        Enabled = MonitorEnabled.IsChecked, Interval = PollInterval.Text
    };

    private bool DraftChanged => ready && !Equals(savedDraft, MonitorDraft());
    private bool CanDiscardMonitor() => !DraftChanged || (ConfirmMonitorDiscard?.Invoke() ??
        MessageBox.Show(this, DesktopLanguage.Text("UiDiscardUnsavedChangesToThisMonitoringJob"),
            DesktopLanguage.Text("UiSqlMonitoringLabel"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);

    private bool deliveryConnected;
    private readonly HashSet<Guid> sentReports = [];
    private readonly HashSet<Guid> declinedReports = [];
    private readonly bool taskMode;
    private CancellationTokenSource? collectionCancellation;

    private readonly bool readOnly;

    public ExternalMonitoringWindow(AgentSettings settings, Guid? taskId = null, bool createNew = false, bool collect = false, bool readOnly = false)
    {
        this.readOnly = readOnly;
        this.settings = settings;
        taskMode = taskId is not null || createNew;
        var directory = DesktopPaths.DataDirectory;
        store = new ExternalBackupMonitorStore(Path.Combine(directory, "external-monitors.json"));
        outbox = new ExternalBackupOutbox(Path.Combine(directory, "external-backups.json"));
        pollingStatus = new ExternalBackupPollingStatusStore(directory);
        engine = new BackupEngineCoordinator(directory);
        InitializeComponent();
        SourceSettings.IsEnabled = !readOnly;
        if (taskMode)
        {
            Title = createNew ? DesktopLanguage.Text("UiNewSqlMonitoringJob") : DesktopLanguage.Text("UiSqlMonitoringJob");
            Sources.Visibility = NewMonitorButton.Visibility = Visibility.Collapsed;
            SourceSettings.Header = DesktopLanguage.Text("UiJobSettings");
            DatabaseLabel.Text = DesktopLanguage.Text("UiDatabaseToMonitor");
        }
        SqlAuthentication.ItemsSource = new Dictionary<SqlServerAuthentication, string>
        {
            [SqlServerAuthentication.Windows] = DesktopLanguage.Text("UiAgentWindowsAccount"),
            [SqlServerAuthentication.SqlServer] = DesktopLanguage.Text("UiMsSqlCredentials")
        };
        SqlAuthentication.SelectedValue = SqlServerAuthentication.Windows;
        SourceKind.ItemsSource = new Dictionary<ExternalBackupSourceKind, string>
        {
            [ExternalBackupSourceKind.SqlServerHistory] = DesktopLanguage.Text("UiSqlServerMsdbHistory"),
            [ExternalBackupSourceKind.PostgreSqlReports] = DesktopLanguage.Text("UiPostgresqlScriptReports")
        };
        SourceKind.SelectedValue = ExternalBackupSourceKind.SqlServerHistory;
        Editor.IsEnabled = false;
        Sources.IsEnabled = false;
        Loaded += async (_, _) =>
        {
            try
            {
                monitors = (await store.LoadAsync(lifetime.Token)).ToList();
                BindMonitorSources(taskId ?? (createNew ? null : monitors.FirstOrDefault()?.Id));
                if (createNew) ClearMonitorEditor();
                WorkspaceTabs.SelectedItem = !readOnly && (monitors.Count == 0 || taskMode && !collect) ? SourceSettings : HistoryTab;
                await RefreshAsync();
                savedDraft = MonitorDraft();
                ready = true; Editor.IsEnabled = true;
                UpdateMonitorControls();
                Status.Text = DesktopLanguage.Text("UiTheBackgroundAgentPollsEnabledSourcesAutomatically");
                timer.Start();
                if (taskId is { } selectedTask) SelectTaskReports(selectedTask);
                if (!readOnly && collect) Collect_Click(this, new RoutedEventArgs());
            }
            catch (Exception ex) { Status.Text = (DesktopLanguage.Text("UiCouldNotReadSettingsOrHistory") + " ") + ex.Message; }
        };
        Closing += (_, e) =>
        {
            if (!busy) { e.Cancel = !CanDiscardMonitor(); return; }
            e.Cancel = true; lifetime.Cancel();
            Status.Text = DesktopLanguage.Text("UiStoppingCheckWaitUntilItFinishesBefore");
        };
        timer.Tick += async (_, _) => await RefreshSafelyAsync();
        Closed += (_, _) => { timer.Stop(); lifetime.Dispose(); };
    }

    private async Task RefreshAsync()
    {
        var version = ++refreshVersion;
        var nextReports = (await outbox.ReadAsync(lifetime.Token))
            .Where(r => r.AgentId == settings.AgentId).OrderByDescending(r => r.ObservedUtc).ToList();
        var nextPolls = (await pollingStatus.ReadAsync(lifetime.Token)).OrderByDescending(p => p.PolledUtc).ToList();
        if (version != refreshVersion) return;
        var selectedId = (Reports.SelectedItem as ExternalBackupReport)?.ReportId;
        try { await RefreshDeliveryAsync(nextReports); }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            sentReports.Clear();
            declinedReports.Clear();
            deliveryConnected = true;
            DeliveryStatus.Text = DesktopLanguage.Text("UiDeliveryStatusUnavailableLocalHistoryLoaded");
        }
        var selectedPoll = (PollStatuses.SelectedItem as ExternalBackupPollResult)?.MonitorId;
        var sorting = Reports.ItemsSource is null ? [] : System.Windows.Data.CollectionViewSource
            .GetDefaultView(Reports.ItemsSource).SortDescriptions.ToArray();
        reports = nextReports;
        Reports.ItemsSource = reports;
        UpdateReportSourceChoices();
        ApplyReportFilter();
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(Reports.ItemsSource);
        foreach (var sort in sorting) view.SortDescriptions.Add(sort);
        Reports.SelectedItem = Reports.Items.OfType<ExternalBackupReport>().FirstOrDefault(report => report.ReportId == selectedId);
        PollStatuses.ItemsSource = nextPolls;
        PollStatuses.SelectedItem = nextPolls.FirstOrDefault(poll => poll.MonitorId == selectedPoll);
    }

    private async Task RefreshSafelyAsync(bool preserveStatus = false)
    {
        if (!ready || refreshing || lifetime.IsCancellationRequested) return;
        refreshing = true;
        try { await RefreshAsync(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!preserveStatus) Status.Text = (DesktopLanguage.Text("UiCouldNotReadHistory") + " ") + ex.Message; }
        finally { refreshing = false; }
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshSafelyAsync();

    private void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SqlPanel is null || PostgresPanel is null) return;
        var sql = SourceKind.SelectedValue is ExternalBackupSourceKind.SqlServerHistory;
        SqlPanel.Visibility = sql ? Visibility.Visible : Visibility.Collapsed;
        PostgresPanel.Visibility = sql ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DeleteMonitorButton is null || restoringSelection) return;
        if (!busy && !CanDiscardMonitor())
        {
            restoringSelection = true;
            try { Sources.SelectedItem = e.RemovedItems.Count == 0 ? null : e.RemovedItems[0]; }
            finally { restoringSelection = false; }
            return;
        }
        UpdateMonitorControls();
        if (SelectedMonitor is not { } monitor) return;
        editingId = monitor.Id; MonitorName.Text = monitor.Name; SourceKind.SelectedValue = monitor.Kind;
        loadingSqlSource = true;
        try
        {
            SqlServer.Text = monitor.SqlServer; sqlCredentialKey = monitor.SqlCredentialKey;
            sqlCredentialServer = monitor.SqlServer; SqlAuthentication.SelectedValue = monitor.SqlAuthentication;
            UpdateSqlCredentialStatus();
        }
        finally { loadingSqlSource = false; }
        SqlTrustServerCertificate.IsChecked = monitor.TrustServerCertificate;
        SqlAllowUnencrypted.IsChecked = monitor.AllowUnencryptedConnection;
        Database.Text = monitor.DatabaseName;
        Days.Text = monitor.LookbackDays.ToString(); ReportDirectory.Text = monitor.ReportDirectory;
        FreshnessEnabled.IsChecked = monitor.MaximumBackupAgeHours is not null; FreshnessHours.Text = (monitor.MaximumBackupAgeHours ?? 26).ToString();
        MonitorEnabled.IsChecked = monitor.Enabled; PollInterval.Text = monitor.PollIntervalSeconds.ToString();
        savedDraft = MonitorDraft();
        _ = RefreshSafelyAsync(preserveStatus: true);
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly) return;
        if (!ready || busy || !CanDiscardMonitor()) return;
        WorkspaceTabs.SelectedItem = SourceSettings;
        ReportDetailsPanel.IsExpanded = PollStatusesPanel.IsExpanded = false;
        ClearMonitorEditor();
        MonitorName.Focus();
    }

    private void ClearMonitorEditor()
    {
        restoringSelection = true;
        try { Sources.SelectedItem = null; }
        finally { restoringSelection = false; }
        editingId = null; MonitorName.Clear(); SqlServer.Clear(); Database.Clear();
        SqlTrustServerCertificate.IsChecked = false;
        SqlAllowUnencrypted.IsChecked = false;
        sqlCredentialKey = null; sqlCredentialServer = null;
        SqlAuthentication.SelectedValue = SqlServerAuthentication.Windows; UpdateSqlCredentialStatus();
        ReportDirectory.Clear(); Days.Text = "30";
        FreshnessEnabled.IsChecked = false; FreshnessHours.Text = "26";
        MonitorEnabled.IsChecked = true; PollInterval.Text = "60";
        savedDraft = MonitorDraft();
        UpdateMonitorControls();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly) return;
        if (!ready || busy) return;
        busy = true; Editor.IsEnabled = false;
        UpdateMonitorControls();
        try
        {
            var previous = monitors.FirstOrDefault(value => value.Id == editingId);
            var monitor = new ExternalBackupMonitor
            {
                Id = editingId ?? Guid.NewGuid(), Name = MonitorName.Text.Trim(),
                Kind = (ExternalBackupSourceKind)SourceKind.SelectedValue,
                SqlAuthentication = SourceKind.SelectedValue is ExternalBackupSourceKind.SqlServerHistory ? SelectedSqlAuthentication : SqlServerAuthentication.Windows,
                SqlCredentialKey = SourceKind.SelectedValue is ExternalBackupSourceKind.SqlServerHistory && SelectedSqlAuthentication == SqlServerAuthentication.SqlServer ? sqlCredentialKey : null,
                TrustServerCertificate = SourceKind.SelectedValue is ExternalBackupSourceKind.SqlServerHistory && SqlTrustServerCertificate.IsChecked == true,
                AllowUnencryptedConnection = SourceKind.SelectedValue is ExternalBackupSourceKind.SqlServerHistory && SqlAllowUnencrypted.IsChecked == true,
                SqlServer = SqlServer.Text.Trim(), DatabaseName = Database.Text.Trim(),
                TimeZoneId = previous?.TimeZoneId ?? TimeZoneInfo.Local.Id,
                LookbackDays = int.TryParse(Days.Text, out var days) ? days : 0, ReportDirectory = ReportDirectory.Text.Trim(),
                MaximumBackupAgeHours = FreshnessEnabled.IsChecked == true ? int.TryParse(FreshnessHours.Text, out var hours) ? hours : 0 : null,
                Enabled = MonitorEnabled.IsChecked == true, PollIntervalSeconds = int.TryParse(PollInterval.Text, out var interval) ? interval : 0
            };
            monitor.Validate();
            var keepingAllDatabases = previous is not null && previous.Kind == monitor.Kind
                && string.IsNullOrWhiteSpace(previous.DatabaseName);
            if (taskMode && string.IsNullOrWhiteSpace(monitor.DatabaseName) && !keepingAllDatabases)
                throw new InvalidDataException(DesktopLanguage.Text("UiSpecifyTheDatabaseWhoseBackupsYouWant"));
            var updated = monitors.Where(m => m.Id != monitor.Id).Append(monitor).ToList();
            if (monitor.SqlAuthentication == SqlServerAuthentication.SqlServer && monitor.SqlCredentialKey is { } key
                && key != previous?.SqlCredentialKey)
                await new WindowsSqlServerCredentialStore().ExportForServiceAsync(key, lifetime.Token);
            await store.SaveAsync(updated, lifetime.Token);
            monitors = updated; BindMonitorSources(monitor.Id);
            savedDraft = MonitorDraft();
            UpdateReportSourceChoices();
            if (taskMode) SelectTaskReports(monitor.Id);
            ApplyReportFilter();
            WorkspaceTabs.SelectedItem = HistoryTab;
            Status.Text = monitor.Kind == ExternalBackupSourceKind.SqlServerHistory
                ? (DesktopLanguage.Text("UiJobSavedSqlServerCertificateValidationIs") + " ") + (monitor.TrustServerCertificate ? (DesktopLanguage.Text("UiOff") + " ") : (DesktopLanguage.Text("UiOn") + " "))
                    + (monitor.AllowUnencryptedConnection ? DesktopLanguage.Text("UiEncryptionDependsOnTheServer") : DesktopLanguage.Text("UiEncryptionRequired"))
                : DesktopLanguage.Text("UiMonitoringJobSavedChecksUseTheSaved");
        }
        catch (Exception ex) { Status.Text = (DesktopLanguage.Text("UiCouldNotSave") + " ") + ex.Message; }
        finally { busy = false; Editor.IsEnabled = !lifetime.IsCancellationRequested; UpdateMonitorControls(); }
    }

    private async void Collect_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly) return;
        if (!ready || busy || SelectedMonitor is not { } monitor) return;
        if (monitor.Kind == ExternalBackupSourceKind.SqlServerHistory
            && (monitor.TrustServerCertificate != (SqlTrustServerCertificate.IsChecked == true)
                || monitor.AllowUnencryptedConnection != (SqlAllowUnencrypted.IsChecked == true)))
        {
            WorkspaceTabs.SelectedItem = SourceSettings;
            Status.Text = DesktopLanguage.Text("UiCertificateOrEncryptionSettingsChangedClickSave");
            SaveMonitorButton.Focus();
            return;
        }
        if (DraftChanged)
        {
            WorkspaceTabs.SelectedItem = SourceSettings;
            Status.Text = DesktopLanguage.Text("UiSaveChangesToTheMonitoringJobFirst");
            SaveMonitorButton.Focus();
            return;
        }
        WorkspaceTabs.SelectedItem = HistoryTab;
        busy = true; Editor.IsEnabled = false; Status.Text = DesktopLanguage.Text("UiReadingExternalBackupDetails");
        UpdateMonitorControls();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        collectionCancellation = cancellation; CancelCollectButton.IsEnabled = true; CancelCollectButton.Visibility = Visibility.Visible;
        int? recordsRead = null;
        try
        {
            using var lease = engine.Acquire();
            try
            {
                IExternalBackupSource source = monitor.Kind == ExternalBackupSourceKind.SqlServerHistory
                    ? new SqlServerBackupHistorySource() : new PostgreSqlBackupReportSource();
                var observations = await Task.Run(() => source.ReadAsync(monitor, cancellation.Token));
                recordsRead = observations.Count;
                Status.Text = string.Format(DesktopLanguage.Text("UiReadRecordsSavingObservations"), recordsRead);
                var added = await outbox.ObserveAsync(settings, monitor, observations, cancellation.Token);
                await pollingStatus.RecordAsync(new(monitor.Id, monitor.Name, DateTimeOffset.UtcNow, observations.Count, added)
                    { SourceFingerprint = ExternalBackupSourceIdentity.Fingerprint(monitor) }, cancellation.Token);
                Status.Text = string.Format(DesktopLanguage.Text("UiReadRecordsNew"), observations.Count, added);
                await RefreshSafelyAsync(preserveStatus: true);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                await pollingStatus.RecordAsync(new(monitor.Id, monitor.Name, DateTimeOffset.UtcNow, 0, 0, error.Message)
                    { ErrorCode = ExternalBackupPollErrors.Classify(error), SourceFingerprint = ExternalBackupSourceIdentity.Fingerprint(monitor) });
                throw;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { Status.Text = DesktopLanguage.Text("UiCheckCanceledPreviousObservationsRetained"); }
        catch (Exception ex)
        {
            Status.Text = recordsRead is { } count
                ? (string.Format(DesktopLanguage.Text("UiReadRecordsCouldNotSaveObservations"), count) + " ") + ex.Message
                : (DesktopLanguage.Text("UiCouldNotReadTheLogPreviousHistory") + " ") + ex.Message;
        }
        finally
        {
            collectionCancellation = null; CancelCollectButton.IsEnabled = false; CancelCollectButton.Visibility = Visibility.Collapsed;
            busy = false; Editor.IsEnabled = !lifetime.IsCancellationRequested;
            UpdateMonitorControls();
        }
    }

    private void CancelCollect_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly) return;
        collectionCancellation?.Cancel(); CancelCollectButton.IsEnabled = false;
        Status.Text = DesktopLanguage.Text("UiCancelingManualCheck");
    }

    private void BrowseReports_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = DesktopLanguage.Text("UiPostgresqlReportFolder") };
        if (Directory.Exists(ReportDirectory.Text)) dialog.InitialDirectory = ReportDirectory.Text;
        if (dialog.ShowDialog(this) == true) ReportDirectory.Text = dialog.FolderName;
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (readOnly) return;
        if (!ready || busy || SelectedMonitor is not { } monitor) return;
        if (!CanDiscardMonitor()) return;
        if (MessageBox.Show(this, string.Format(DesktopLanguage.Text("UiDeleteSourceSavedObservationsAndExternalBackups"), monitor.Name),
            DesktopLanguage.Text("UiDeleteSource"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        busy = true; Editor.IsEnabled = false;
        UpdateMonitorControls();
        try
        {
            var updated = monitors.Where(source => source.Id != monitor.Id).ToList();
            await store.SaveAsync(updated, lifetime.Token);
            monitors = updated; BindMonitorSources(null);
            ClearMonitorEditor();
            UpdateReportSourceChoices(); ApplyReportFilter();
            WorkspaceTabs.SelectedItem = monitors.Count == 0 ? SourceSettings : HistoryTab;
            Status.Text = DesktopLanguage.Text("UiSourceDeletedAnyCurrentPollMayFinish");
        }
        catch (Exception ex) { Status.Text = (DesktopLanguage.Text("UiCouldNotDeleteSource") + " ") + ex.Message; }
        finally { busy = false; Editor.IsEnabled = !lifetime.IsCancellationRequested; UpdateMonitorControls(); }
    }

    private async Task RefreshDeliveryAsync(IReadOnlyList<ExternalBackupReport> observations)
    {
        var connection = await ServerMonitoringDispatcher.LoadSettingsAsync(DesktopPaths.DataDirectory, lifetime.Token);
        var delivery = connection is null ? null : await ServerMonitoringDispatcher.ReadDeliveryAsync(
            DesktopPaths.DataDirectory, connection, lifetime.Token);
        deliveryConnected = connection is not null;
        sentReports.Clear();
        declinedReports.Clear();
        if (delivery is { } result)
        {
            sentReports.UnionWith(result.Sent);
            declinedReports.UnionWith(result.Rejected);
        }
        var current = observations.Where(report => SelectedMonitor is null || report.MonitorId == SelectedMonitor.Id).ToArray();
        var sent = current.Count(report => sentReports.Contains(report.ReportId));
        var declined = current.Count(report => declinedReports.Contains(report.ReportId));
        var worker = connection is null ? null
            : await new LocalAgentControlStore(DesktopPaths.DataDirectory).ReadAsync(lifetime.Token);
        var activeWorker = worker is { Phase: LocalAgentPhase.Running }
            && DateTimeOffset.UtcNow - worker.UpdatedUtc < TimeSpan.FromSeconds(30);
        var sendError = activeWorker ? !string.IsNullOrEmpty(worker!.MonitoringError)
            : (Owner as MainWindow)?.MonitoringSendFailedInWindow == true;
        DeliveryStatus.Text = connection is null ? DesktopLanguage.Text("UiDeliveryServerDisconnected")
            : current.Length == 0 ? "" : string.Format(DesktopLanguage.Text("UiDeliveryConfirmedPendingRejected"), sent, current.Length - sent - declined, declined)
            + (sendError ? (" " + DesktopLanguage.Text("UiLastDeliveryFailed")) : "");
    }

    private string DeliveryOf(ExternalBackupReport report) => sentReports.Contains(report.ReportId) ? DesktopLanguage.Text("UiSent")
        : declinedReports.Contains(report.ReportId) ? DesktopLanguage.Text("UiServerRejectedTheReportTheAgentWill")
        : deliveryConnected ? DesktopLanguage.Text("UiPendingDelivery") : DesktopLanguage.Text("UiLocalHistory");

    private void Report_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Reports.SelectedItem is not ExternalBackupReport report)
        { ReportDetails.Text = DesktopLanguage.Text("UiSelectAnObservationInTheTable"); return; }
        var observation = report.Observation;
        ReportDetails.Text = (string.Format(DesktopLanguage.Text("UiSourceDatabaseInstanceResult"), MonitorLabel(report.MonitorId), observation.DatabaseName, observation.Instance, observation.OutcomeDescription) + "\n")
            + (string.Format(DesktopLanguage.Text("UiBackupTypeStarted"), observation.BackupTypeDescription, new ObservationLocalTimeConverter().Convert(observation, typeof(string), "Start", System.Globalization.CultureInfo.CurrentCulture)) + "\n")
            + (string.Format(DesktopLanguage.Text("UiFinished2"), new ObservationLocalTimeConverter().Convert(observation, typeof(string), "Finish", System.Globalization.CultureInfo.CurrentCulture)) + "\n")
            + (string.Format(DesktopLanguage.Text("UiSizeBytesPaths"), observation.SizeBytes?.ToString() ?? DesktopLanguage.Text("UiUnspecified2"), observation.LocationDescription) + "\n")
            + (string.Format(DesktopLanguage.Text("UiReasonDelivery"), observation.EvidenceDescription, DeliveryOf(report)) + "\n")
            + (string.Format(DesktopLanguage.Text("UiReceivedByAgent"), report.ObservedUtc.ToLocalTime()) + "\n")
            + (report.DeliveredUtc is null ? "" : (string.Format(DesktopLanguage.Text("UiSent2"), report.DeliveredUtc.Value.ToLocalTime()) + "\n"))
            + (string.Format(DesktopLanguage.Text("UiSourceIdObservationId"), report.MonitorId, report.ReportId) + "\n") + (observation.Error is null ? "" : (DesktopLanguage.Text("UiError2") + " ") + observation.Error)
            + ("\n" + DesktopLanguage.Text("UiCommandCompletionDoesNotGuaranteeTheFile"));
    }
}
