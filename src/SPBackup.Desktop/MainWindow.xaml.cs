using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using System.Text.Json;
using Microsoft.Win32;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow : Window
{
    internal bool SmokeReady => initializationCompleted && ready && !persisting && !jobFileTransfer && !copiesRefreshing && activeRun is null && !manualPending && copyVerification is null;
    internal bool SmokeExecutorAvailable => !backgroundBusy && !backgroundStarting;
    internal string? SmokeArchivePasswordKey => archivePasswordKey;
    private bool initializationCompleted;
    private readonly JobStore store = new(Path.Combine(DesktopPaths.DataDirectory, "jobs.json"), useLocalTime: true);
    private List<BackupJob> jobs = [];
    private readonly AgentSettingsStore agentSettingsStore = new(Path.Combine(DesktopPaths.DataDirectory, "agent.json"));
    private readonly AgentConfigurationCache agentCache = new(Path.Combine(DesktopPaths.DataDirectory, "server-jobs.json"));
    private AgentSettings? agentSettings;
    private Guid? editingId;
    private bool canSave;
    private bool configurationReady;
    private bool changingAgentConfiguration;
    private long? managedRevision;
    private bool persisting;
    private readonly BackupRunHistory history = new(Path.Combine(DesktopPaths.DataDirectory, "runs.json"));
    private readonly LocalBackupRunner runner;
    private readonly BackupCatalog catalog;
    private readonly BackupVerificationState verificationState;
    private readonly RoutedBackupStorage backupStorage;
    private readonly BackupEngineCoordinator engine;
    private readonly LocalAgentControlStore backgroundControl;
    private readonly DispatcherTimer backgroundTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private LocalAgentState? backgroundState;
    private bool backgroundBusy, backgroundStarting, refreshingBackground;
    private Process? launchedAgent;
    private DateTimeOffset lastBackgroundRefresh;
    private CancellationTokenSource? copyVerification;
    private bool checkingStorages;
    private Guid? storageCheckJobId;
    private bool copiesRefreshing;
    private int copiesRefreshVersion;
    private CancellationTokenSource? activeRun;
    private Guid? activeJobId;
    private readonly LocalBackupDispatcher dispatcher;
    private CancellationTokenSource? schedulerCancellation;
    private Task? schedulingTask;
    private bool schedulerStopping;
    private bool manualPending;
    private bool ready;
    private bool historyRefreshing;
    private List<BackupRun> historyRuns = [];
    private readonly WindowsFtpCredentialStore ftpCredentials = new();
    private string? archivePasswordKey;

    public MainWindow()
    {
        InitializeComponent();
        InitializeEditLock();
        LanguagePicker.SelectedValue = DesktopLanguage.Preference;
        ThemePicker.SelectedValue = DesktopTheme.Preference.ToString();
        AppVersion.Text = ApplicationBuildInfo.Version;
        AppVersion.ToolTip = ApplicationBuildInfo.SupportText;
        BuildInfo.Text = ApplicationBuildInfo.SupportText;
        InstalledVersion.Text = (DesktopLanguage.Text("UiInstalledVersion") + " ") + ApplicationBuildInfo.Version;
        AdditionalStorageList.ItemsSource = additionalDestinations;
        additionalDestinations.CollectionChanged += (_, _) => AdditionalStorageOptions.Header =
            string.Format(DesktopLanguage.Text("UiAlsoCopyToOtherLocations"), additionalDestinations.Count);
        JobEditor.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler(EditorFieldChanged));
        JobEditor.AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new SelectionChangedEventHandler(EditorFieldChanged));
        JobEditor.AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler(EditorFieldChanged));
        JobEditor.AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler(EditorFieldChanged));
        var dataDirectory = DesktopPaths.DataDirectory;
        engine = new BackupEngineCoordinator(dataDirectory);
        backgroundControl = new LocalAgentControlStore(dataDirectory);
        backupStorage = new RoutedBackupStorage(ftpCredentials, Path.Combine(dataDirectory, "ftp-verification"));
        catalog = new BackupCatalog(Path.Combine(dataDirectory, "copies.json"));
        verificationState = new BackupVerificationState(Path.Combine(dataDirectory, "verification-state.json"));
        runner = new LocalBackupRunner(new DatabaseBackupExecutor(new BackupProcessRunner()),
            new BackupCompletion(backupStorage, catalog),
            history, Path.Combine(dataDirectory, "work"), progress: value => Dispatcher.BeginInvoke(new Action(() => RenderBackupProgress(value))));
        dispatcher = new LocalBackupDispatcher(store, (job, token) =>
            Dispatcher.InvokeAsync(() => ExecuteJobAsync(job, token)).Task.Unwrap());
        Closing += WindowClosingToTray;
        SourceInitialized += (_, _) => FitInitialWindowToWorkArea();
        Kind.ItemsSource = Enum.GetValues<DatabaseKind>();
        Kind.SelectedItem = DatabaseKind.OneCFile;
        RefreshWizardChoices();
        Mon.IsChecked = true;

        SaveButton.IsEnabled = DeleteButton.IsEnabled = JobEditor.IsEnabled = false;
        Loaded += async (_, _) =>
        {
            InitializeTray();
            if (Application.Current is App { StartInTray: true } && TrayVisible) Hide();
            else ShowInTaskbar = true;
            try
            {
                agentSettings = await agentSettingsStore.LoadAsync();
                AgentIdentity.Text = (DesktopLanguage.Text("UiAgent2") + " ") + agentSettings.AgentId;
                AgentModePicker.SelectedValue = agentSettings.Mode;
                ServerAddress.Text = agentSettings.ServerAddress;
                SyncInterval.Text = agentSettings.SyncIntervalSeconds.ToString();
                await LoadEffectiveJobsAsync();
                await RefreshServerConnectionLabelAsync();
                try { using var lease = engine.Acquire(); await history.RecoverInterruptedDeliveriesAsync(jobs, EffectiveWorkDirectory, EffectiveCatalog, backupStorage); }
                catch (BackupEngineBusyException) { /* The background owner recovers its own history. */ }
                await RefreshHistoryAsync();
                SaveAgentSettingsButton.IsEnabled = true;
                ExternalMonitoringButton.IsEnabled = true;
                ready = true;
                try { CurrentUserAgentStartup.UpgradeOwnedLegacyEntry(); AgentStartup.IsChecked = CurrentUserAgentStartup.IsEnabled(); }
                catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); StartupStatus.Text = (DesktopLanguage.Text("UiCouldNotReadStartupSettings") + " ") + ex.Message; }
                await RefreshBackgroundStateAsync();
                backgroundTimer.Start();
                UpdateRunControls();
                await InitializeServiceAsync();
                await InitializeRemoteHubAsync();
                if (!SmokeMode) hubTask = new SPBackup.Remote.EmbeddedHub(DesktopPaths.DataDirectory).RunAsync(warning => Dispatcher.BeginInvoke(new Action(() => { if (warning is not null) HubStatus.Text = DesktopLanguage.Text("UiHubStartError"); })), hubShutdown.Token);
                _ = InitializeUpdatesAsync();
                if (Application.Current is App app)
                {
                    if (app.StartAgent && canStartBackground) StartBackground_Click(this, new RoutedEventArgs());
                    if (app.StartWindowSchedule) StartSchedule_Click(this, new RoutedEventArgs());
                    app.WindowReady();
                }
                initializationCompleted = true;
            }
            catch (Exception ex)
            { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex);
                ShowFromTray();
                canSave = false;
                configurationReady = false;
                JobEditor.IsEnabled = SaveButton.IsEnabled = DeleteButton.IsEnabled = RunButton.IsEnabled = false;
                Status.Text = (DesktopLanguage.Text("UiCouldNotReadSettingsSavingDisabledTo") + " ") + ex.Message;
            }
        };
        backgroundTimer.Tick += async (_, _) => { await RefreshBackgroundStateAsync(); await PollNotificationsAsync(); await PollServerMonitoringAsync(); };
        Closed += (_, _) => { hubShutdown.Cancel(); notificationCancellation.Cancel(); notificationClient.Dispose(); updateTimer.Stop(); updateCancellation?.Cancel(); DisposeTray(); backgroundTimer.Stop(); launchedAgent?.Dispose(); };
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!canSave || !editorOpen || wizardStep != 3) return;
        await SaveEditorAsync();
    }

    private async Task<bool> SaveEditorAsync()
    {
        if (ChangesLocked || !canSave || !editorOpen || persisting) return false;
        for (var step = 0; step < 3; step++) if (!ValidateWizardStep(step)) return false;
        var scheduleKind = (ScheduleKind)Schedule.SelectedValue;
        TimeOnly[] times = [new(23, 0)];
        if ((scheduleKind is ScheduleKind.Daily or ScheduleKind.Weekly && !TryParseRunTimes(DailyAt.Text, out times))
            || !int.TryParse(KeepLast.Text, out var keep))
        { Status.Text = DesktopLanguage.Text("UiEnter148UniqueTimesInHh"); return false; }
        var storageKind = (StorageKind)Storage.SelectedValue;
        OneCSettings? oneC = null;
        var oneCMethod = OneCMethodPicker.SelectedValue is OneCBackupMethod method ? method : OneCBackupMethod.PlatformDump;
        if (Kind.SelectedItem is DatabaseKind.OneCFile)
        {
            if (!int.TryParse(OneCTimeout.Text, out var timeout))
            {
                if (oneCMethod == OneCBackupMethod.PlatformDump) { Status.Text = DesktopLanguage.Text("UiEnterAWholeNumberOfMinutesFor2"); return false; }
                timeout = 120;
            }
            oneC = ReadOneCSettings(timeout);
        }
        var ftpPort = 21;
        SqlServerBackupSettings? sql = null;
        PostgreSqlBackupSettings? postgres = null;
        if (Kind.SelectedItem is DatabaseKind.SqlServer)
        {
            if (!int.TryParse(SqlBackupTimeout.Text, out var timeout))
            { Status.Text = DesktopLanguage.Text("UiEnterAWholeNumberOfMinutesFor3"); return false; }
            sql = ReadSqlSettings(timeout);
        }
        if (Kind.SelectedItem is DatabaseKind.PostgreSql)
        {
            if (!int.TryParse(PgPort.Text, out var port) || !int.TryParse(PgTimeout.Text, out var timeout))
            { Status.Text = DesktopLanguage.Text("UiEnterWholeNumbersForThePostgresqlPort"); return false; }
            postgres = ReadPostgreSqlSettings(port, timeout);
        }
        if (storageKind == StorageKind.Ftp && !int.TryParse(FtpPort.Text, out ftpPort))
        { Status.Text = DesktopLanguage.Text("UiEnterAWholeNumberForTheFtp"); return false; }
        var job = new BackupJob
        {
            Id = editingId ?? Guid.NewGuid(), Name = JobName.Text.Trim(), Kind = (DatabaseKind)Kind.SelectedItem,
            Source = Source.Text.Trim(), DestinationDirectory = Destination.Text.Trim(),
            TemporaryDirectory = string.IsNullOrWhiteSpace(TemporaryFolder.Text) ? null : TemporaryFolder.Text.Trim(),
            AdditionalDestinations = additionalDestinations.Count == 0 ? null : additionalDestinations.ToArray(),
            DailyAt = times[0], AdditionalDailyTimes = times.Length > 1 ? times.Skip(1).ToArray() : null,
            CatchUpWithinMinutes = ReadCatchUpWindow(scheduleKind),
            TimeZoneId = BackupSchedule.LocalTimeZone, KeepLast = keep, Enabled = Enabled.IsChecked == true,
            ArchiveCopies = ArchiveCopies.IsChecked == true,
            FileBackupMode = FileBackupModePicker.SelectedValue is FileBackupMode mode ? mode : FileBackupMode.Full,
            FullBackupEvery = int.TryParse(FullBackupEvery.Text, out var every) && every is >= 1 and <= 365 ? every : 7,
            FullBackupDayOfWeek = SelectedFullBackupDay,
            ArchivePasswordKey = EncryptArchive.IsChecked == true ? archivePasswordKey : null, StorageKind = storageKind,
            GoogleDrive = storageKind == StorageKind.GoogleDrive ? googleDriveSettings : null,
            NetworkShare = ReadNetworkShareSettings(),
            RemoteGateway = storageKind == StorageKind.RemoteGateway ? remoteGatewaySettings : null,
            ScheduleKind = scheduleKind, DaysOfWeek = SelectedDays(),
            OneC = oneC,
            OneCMethod = oneCMethod,
            AllowOpenOneCDatabase = AllowOpenOneCDatabase.IsChecked == true,
            SqlServer = sql, PostgreSql = postgres,
            WebDav = Kind.SelectedItem is DatabaseKind.WebDav ? new WebDavSettings { CredentialKey = WebDavKeyForSource ?? "", TimeoutMinutes = int.TryParse(WebDavTimeout.Text, out var davTimeout) ? davTimeout : 120 } : null,
            Ftp = storageKind == StorageKind.Ftp ? new FtpSettings
            {
                Host = FtpHost.Text.Trim(), Port = ftpPort, UseTls = FtpTls.IsChecked == true,
                CredentialKey = FtpKeyFor(ftpPort) ?? ""
            } : null
        };
        var errors = job.Validate();
        if (errors.Count > 0) { Status.Text = string.Join(" ", errors); return false; }
        if (EncryptArchive.IsChecked == true && archivePasswordKey is null)
        { Status.Text = DesktopLanguage.Text("UiSetTheArchivePasswordFirst"); return false; }
        if (jobs.FirstOrDefault(j => j.Id == job.Id) is { } old &&
            (old.Kind != job.Kind || old.Source != job.Source || BackupRecord.IdentifyDatabase(old) != BackupRecord.IdentifyDatabase(job)))
        {
            static string DescribeSource(BackupJob value) => value.Kind switch
            {
                DatabaseKind.SqlServer => $"MS SQL · {value.SqlServer?.Server} · {value.Source}",
                DatabaseKind.PostgreSql => $"PostgreSQL · {value.PostgreSql?.Host ?? "localhost"}:{value.PostgreSql?.Port ?? 5432} · {value.Source}",
                _ => value.Source
            };
            var choice = MessageBox.Show(this,
                string.Format(DesktopLanguage.Text("UiSourceChangedPreviousNewCreateASeparate"), old.Name, DescribeSource(old), DescribeSource(job)),
                DesktopLanguage.Text("UiChangeSource"), MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            if (choice == MessageBoxResult.Yes) job = job with { Id = Guid.NewGuid(), Enabled = false };
            else if (choice != MessageBoxResult.No) return false;
        }
        var updated = jobs.Where(j => j.Id != job.Id).Append(job).ToList();
        if (await PersistAsync(updated))
        {
            ResetJobSearch(); Jobs.SelectedItem = job; CloseEditor();
            Status.Text = DesktopLanguage.Text("UiJobSavedCheckSourceAndStorageThen");
            return true;
        }
        return false;
    }

    private async Task<bool> PersistAsync(List<BackupJob> updated)
    {
        if (ChangesLocked) return false;
        persisting = true;
        canSave = false;
        UpdateRunControls();
        try
        {
            // Prepare newly referenced database secrets before the running service can see the new job.
            // Merely entering a password in a discarded draft does not grant service access.
            var knownPgKeys = jobs.Where(job => job.Kind == DatabaseKind.PostgreSql)
                .Select(job => job.PostgreSql?.CredentialKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var key in updated.Where(job => job.Kind == DatabaseKind.PostgreSql)
                .Select(job => job.PostgreSql?.CredentialKey).OfType<string>().Distinct(StringComparer.Ordinal).Where(key => !knownPgKeys.Contains(key)))
                await new WindowsPostgreSqlCredentialStore().ExportForServiceAsync(key);
            var knownSqlKeys = jobs.Where(job => job.Kind == DatabaseKind.SqlServer && job.SqlServer?.Authentication == SqlServerAuthentication.SqlServer)
                .Select(job => job.SqlServer?.CredentialKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var key in updated.Where(job => job.Kind == DatabaseKind.SqlServer && job.SqlServer?.Authentication == SqlServerAuthentication.SqlServer)
                .Select(job => job.SqlServer?.CredentialKey).OfType<string>().Distinct(StringComparer.Ordinal).Where(key => !knownSqlKeys.Contains(key)))
                await new WindowsSqlServerCredentialStore().ExportForServiceAsync(key);
            var knownOneCKeys = jobs.Where(job => job.Kind == DatabaseKind.OneCFile && job.OneCMethod == OneCBackupMethod.PlatformDump)
                .Select(job => job.OneC?.CredentialKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var key in updated.Where(job => job.Kind == DatabaseKind.OneCFile && job.OneCMethod == OneCBackupMethod.PlatformDump)
                .Select(job => job.OneC?.CredentialKey).OfType<string>().Distinct(StringComparer.Ordinal).Where(key => !knownOneCKeys.Contains(key)))
                await new WindowsOneCCredentialStore().ExportForServiceAsync(key);
            var knownDavKeys = jobs.Where(job => job.Kind == DatabaseKind.WebDav)
                .Select(job => job.WebDav?.CredentialKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var key in updated.Where(job => job.Kind == DatabaseKind.WebDav)
                .Select(job => job.WebDav?.CredentialKey).OfType<string>().Distinct(StringComparer.Ordinal).Where(key => !knownDavKeys.Contains(key)))
                await new WindowsWebDavCredentialStore().ExportForServiceAsync(key);
            var knownNetworkKeys = jobs.SelectMany(job => job.StorageJobs).Select(job => job.NetworkShare?.CredentialKey)
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var key in updated.SelectMany(job => job.StorageJobs).Select(job => job.NetworkShare?.CredentialKey)
                .OfType<string>().Distinct(StringComparer.Ordinal).Where(key => !knownNetworkKeys.Contains(key)))
                await new WindowsNetworkShareCredentialStore().ExportForServiceAsync(key);
            if (engine.IsHeldElsewhere())
            {
                var live = await backgroundControl.ReadAsync();
                if (live is not { Phase: LocalAgentPhase.Running }) throw new IOException(DesktopLanguage.Text("UiWaitForAgentReadinessThenSaveAgain"));
                if (!live.CanUpdateLocalJobs) throw new InvalidOperationException(DesktopLanguage.Text("UiTheRunningServiceCannotApplySettingsReinstall"));
                await new LocalJobUpdates(DesktopPaths.DataDirectory).ApplyAsync(live, jobs, updated);
            }
            else
                await new JobStore(Path.Combine(DesktopPaths.DataDirectory, "jobs.json"), useLocalTime: true, coordinator: engine).SaveAsync(updated);
            jobs = updated;
            if (LatestJobRuns.Runs is not null) LatestJobRuns = JobRunOverview.From(historyRuns, jobs);
            BindAgentTasks();
            ApplyJobFilter();
            await RefreshCopiesAsync();
            return true;
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotSave") + " ") + ex.Message; return false; }
        finally
        {
            persisting = false;
            canSave = agentSettings?.Mode == AgentMode.Standalone;
            SaveButton.IsEnabled = DeleteButton.IsEnabled = JobEditor.IsEnabled = canSave;
            SaveAgentSettingsButton.IsEnabled = true;
            UpdateRunControls();
        }
    }

    private async Task LoadEffectiveJobsAsync()
    {
        configurationReady = false;
        canSave = false;
        JobEditor.IsEnabled = SaveButton.IsEnabled = DeleteButton.IsEnabled = false;
        jobs = []; BindAgentTasks(); editingId = null;
        archivedJobs = [];
        availabilityQuery?.Cancel();
        verifiedPoint = null;
        pointsByJob = Array.Empty<BackupRecord>().ToLookup(r => r.JobId);
        checksById = new Dictionary<Guid, BackupVerificationEntry>();
        copyCatalogOrder = []; copyRows = []; Copies.ItemsSource = copyRows; Copies.SelectedItem = null;
        UpdateCopyFilterChoices();
        ResetJobSearch();
        historyRuns = []; RunHistory.ItemsSource = historyRuns; LatestJobRuns = JobRunOverview.Unavailable; UpdateConsoleHistory([]);
        ApplyHistoryFilter();
        AgentConfiguration configuration;
        if (agentSettings!.Mode == AgentMode.Managed)
        {
            try
            {
                var connection = await ServerMonitoringDispatcher.LoadSettingsAsync(DesktopPaths.DataDirectory)
                    ?? throw new InvalidOperationException(DesktopLanguage.Text("UiConnectToTheServerUsingAnInvitation"));
                configuration = new ManagedAgentProfile(DesktopPaths.DataDirectory, agentSettings, connection).CreateConfiguration();
            }
            catch (Exception error)
            { Status.Text = (DesktopLanguage.Text("UiConfigureServerConnection") + " ") + error.Message + (" " + DesktopLanguage.Text("UiThenClickApplyMode")); UpdateRunControls(); return; }
        }
        else configuration = new AgentConfiguration(store, agentCache);
        var snapshot = await configuration.GetSnapshotAsync(agentSettings);
        jobs = snapshot.Jobs.ToList(); managedRevision = snapshot.Revision;
        if (Storage.ItemsSource is Dictionary<StorageKind, string> choices)
        {
            var showDav = agentSettings.Mode == AgentMode.Managed;
            if (showDav != choices.ContainsKey(StorageKind.WebDav))
            {
                var updated = new Dictionary<StorageKind, string>(choices);
                if (showDav) updated.Add(StorageKind.WebDav, "WebDAV");
                else updated.Remove(StorageKind.WebDav);
                Storage.ItemsSource = updated;
                Storage.SelectedValue = StorageKind.LocalDirectory;
            }
        }
        if (agentSettings.Mode == AgentMode.Managed)
        {
            var bindings = new ManagedAgentProfile(DesktopPaths.DataDirectory, agentSettings).Bindings;
            for (var i = 0; i < jobs.Count; i++) jobs[i] = await bindings.ResolveAsync(jobs[i]);
        }
        await RefreshObservationTasksAsync();
        BindAgentTasks();
        ApplyJobFilter();
        canSave = agentSettings!.Mode == AgentMode.Standalone;
        configurationReady = true;
        JobEditor.IsEnabled = SaveButton.IsEnabled = DeleteButton.IsEnabled = canSave;
        Status.Text = canSave ? jobs.Count == 0 ? DesktopLanguage.Text("UiCreateYourFirstJobChooseADatabase") : DesktopLanguage.Text("UiSelectAJobToCreateABackup")
            : managedRevision is null ? DesktopLanguage.Text("UiConnectionConfiguredClickEnableAutomaticallyToFetch")
            : jobs.Count == 0 ? DesktopLanguage.Text("UiNoServerJobsAssignedAddThemIn")
            : DesktopLanguage.Text("UiServerJobsReceivedRunThemManuallyHere");
        UpdateRunControls();
        await RefreshCopiesAsync();
    }

    private void AgentMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ServerPanel is not null)
            ServerPanel.Visibility = AgentModePicker.SelectedValue is AgentMode.Managed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SaveAgentSettings_Click(object sender, RoutedEventArgs e) => await ApplyAgentModeAsync();

    private void Jobs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (editorOpen) { UpdateRunControls(); return; }
        UpdateStorageOverview();
        RefreshAvailability();
        JobActionsScroll?.ScrollToTop();
        UpdateReadinessReportVisibility();
        if (Jobs.SelectedItem is not BackupJob job) { UpdateRunControls(); return; }
        LoadJobEditor(job);
    }

    private void LoadJobEditor(BackupJob job)
    {
        copiedSourceName = null;
        editingId = job.Id;
        AllowOpenOneCDatabase.IsChecked = job.AllowOpenOneCDatabase;
        ResetOneCBasePicker();
        AutoOneCPlatform.IsChecked = job.OneC?.AutoSelectPlatform ?? true;
        OneCPlatformVersion.Text = job.OneC?.PlatformVersion ?? "";
        OneCExecutable.Text = job.OneC?.ExecutablePath ?? "";
        if (job.Kind == DatabaseKind.OneCFile) _ = RefreshOneCBasesAsync();
        else ++oneCListGeneration;
        OneCTimeout.Text = (job.OneC?.TimeoutMinutes ?? 120).ToString();
        SqlBackupServer.Text = job.SqlServer?.Server ?? "";
        SqlServerDirectory.Text = job.SqlServer?.ServerBackupDirectory ?? "";
        SqlAgentDirectory.Text = job.SqlServer?.AgentReadDirectory ?? "";
        SqlBackupTimeout.Text = (job.SqlServer?.TimeoutMinutes ?? 120).ToString();
        SqlTrustServerCertificate.IsChecked = job.SqlServer?.TrustServerCertificate == true;
        SqlAllowUnencrypted.IsChecked = job.SqlServer?.AllowUnencryptedConnection == true;
        sqlCredentialKey = job.SqlServer?.CredentialKey;
        sqlCredentialServer = job.SqlServer?.Server.Trim();
        sqlUsername = new WindowsSqlServerCredentialStore().TryReadUsername(sqlCredentialKey);
        sqlCredentialsChanged = false;
        SqlAuthenticationPicker.SelectedValue = job.SqlServer?.Authentication ?? SqlServerAuthentication.Windows;
        UpdateSqlCredentialStatus();
        ResetPostgreSqlTools();
        PgTlsRequired.IsChecked = job.PostgreSql?.Tls is not null;
        PgTlsRootCertificate.Text = job.PostgreSql?.Tls?.RootCertificatePath ?? "";
        PgHost.Text = job.PostgreSql?.Host ?? "localhost"; PgPort.Text = (job.PostgreSql?.Port ?? 5432).ToString();
        PgUsername.Text = job.PostgreSql?.Username ?? "postgres";
        PgDumpPath.Text = job.PostgreSql?.PgDumpPath ?? ""; PgRestorePath.Text = job.PostgreSql?.PgRestorePath ?? "";
        PgTimeout.Text = (job.PostgreSql?.TimeoutMinutes ?? 120).ToString();
        postgreSqlAccess = job.PostgreSql;
        postgreSqlAccessEdited = false;
        PgAuthenticationPicker.SelectedIndex = postgreSqlAccess?.CredentialKey is null ? 1 : 0;
        UpdatePostgreSqlCredentialStatus();
        webDavCredentialKey = string.IsNullOrWhiteSpace(job.WebDav?.CredentialKey) ? null : job.WebDav.CredentialKey;
        webDavCredentialSource = job.WebDav is not null ? WebDavAddress(job.Source) : null;
        webDavUsername = new WindowsWebDavCredentialStore().TryReadUsername(webDavCredentialKey);
        webDavAccessEdited = false;
        WebDavTimeout.Text = (job.WebDav?.TimeoutMinutes ?? 120).ToString();
        JobName.Text = job.Name; Kind.SelectedItem = job.Kind; Source.Text = job.Source;
        UpdateWebDavCredentialStatus();
        oneCCredentialKey = job.OneC?.CredentialKey;
        oneCUsername = job.OneC?.Username;
        oneCCredentialSource = job.Source.Trim();
        oneCCredentialsChanged = false;
        UpdateOneCCredentialStatus();
        OneCMethodPicker.SelectedValue = job.OneCMethod;
        FileBackupModePicker.SelectedValue = job.FileBackupMode;
        FullBackupDayPicker.SelectedValue = job.FullBackupDayOfWeek is { } fullDay ? (int)fullDay : -1;
        FullBackupEvery.Text = job.FullBackupEvery.ToString(CultureInfo.InvariantCulture);
        googleDriveSettings = job.GoogleDrive;
        remoteGatewaySettings = job.RemoteGateway; UpdateRemoteGatewayStatus();
        googleDriveFolder = job.StorageKind == StorageKind.GoogleDrive ? job.DestinationDirectory : null;
        Destination.Text = job.DestinationDirectory;
        UpdateGoogleDriveStatus();
        TemporaryFolder.Text = job.TemporaryDirectory ?? "";
        additionalDestinations.Clear();
        foreach (var destination in job.AdditionalDestinations ?? []) additionalDestinations.Add(destination);
        DailyAt.Text = string.Join(", ", job.ScheduledTimes.Select(time => time.ToString("HH:mm", CultureInfo.InvariantCulture)));
        CatchUpMinutes.Text = (job.CatchUpWithinMinutes ?? 60).ToString(CultureInfo.InvariantCulture);
        CatchUpMissedRun.IsChecked = job.CatchUpWithinMinutes is not null;
        KeepLast.Text = job.KeepLast.ToString(); Enabled.IsChecked = job.Enabled;
        archivePasswordKey = job.ArchivePasswordKey;
        archivePasswordEdited = false;
        EncryptArchive.IsChecked = archivePasswordKey is not null;
        ArchiveCopies.IsChecked = job.ArchiveCopies;
        UpdateArchivePasswordStatus();
        UpdateOneCControls();
        Storage.SelectedValue = job.StorageKind;
        FtpHost.Text = job.Ftp?.Host ?? ""; FtpPort.Text = (job.Ftp?.Port ?? 21).ToString();
        (job.Ftp?.UseTls == false ? PlainFtp : FtpTls).IsChecked = true;
        ftpAccess = job.Ftp; ftpAccessEdited = false; UpdateFtpAccessStatus();
        networkShareSettings = job.NetworkShare;
        networkAccessEdited = false;
        NetworkUseCredentials.IsChecked = job.NetworkShare is not null; UpdateNetworkStatus();
        Schedule.SelectedValue = job.ScheduleKind;
        SetDays(job.DaysOfWeek);
        UpdateSchedulePreview();
        UpdateRunControls();
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (!NewJobButton.IsEnabled) return;
        selectionBeforeEdit = Jobs.SelectedItem as BackupJob;
        ResetJobSearch();
        Jobs.SelectedItem = null; editingId = null;
        webDavCredentialKey = webDavCredentialSource = webDavUsername = null;
        webDavAccessEdited = false;
        WebDavTimeout.Text = "120"; UpdateWebDavCredentialStatus();
        JobName.Clear(); Source.Clear(); Destination.Clear(); Kind.SelectedItem = DatabaseKind.OneCFile;
        TemporaryFolder.Clear();
        FileBackupModePicker.SelectedValue = FileBackupMode.Full; FullBackupDayPicker.SelectedValue = -1; FullBackupEvery.Text = "7";
        additionalDestinations.Clear();
        OneCMethodPicker.SelectedValue = OneCBackupMethod.FileArchive;
        AllowOpenOneCDatabase.IsChecked = false;
        ResetOneCBasePicker();
        AutoOneCPlatform.IsChecked = true; OneCPlatformVersion.Clear();
        OneCExecutable.Clear(); OneCTimeout.Text = "120";
        oneCCredentialKey = oneCUsername = oneCCredentialSource = null;
        oneCCredentialsChanged = false;
        UpdateOneCCredentialStatus();
        _ = RefreshOneCBasesAsync();
        SqlBackupServer.Clear(); SqlServerDirectory.Clear(); SqlAgentDirectory.Clear(); SqlBackupTimeout.Text = "120";
        SqlTrustServerCertificate.IsChecked = false;
        SqlAllowUnencrypted.IsChecked = false;
        sqlCredentialKey = sqlCredentialServer = sqlUsername = null;
        sqlCredentialsChanged = false;
        SqlAuthenticationPicker.SelectedValue = SqlServerAuthentication.Windows;
        UpdateSqlCredentialStatus();
        PgTlsRequired.IsChecked = false; PgTlsRootCertificate.Text = "";
        PgHost.Text = "localhost"; PgPort.Text = "5432"; PgUsername.Text = "postgres";
        postgreSqlAccess = null; postgreSqlAccessEdited = false; PgAuthenticationPicker.SelectedIndex = 0; UpdatePostgreSqlCredentialStatus();
        ResetPostgreSqlTools(); PgDumpPath.Clear(); PgRestorePath.Clear(); PgTimeout.Text = "120";
        DailyAt.Text = "23:00"; KeepLast.Text = "7"; Enabled.IsChecked = true;
        CatchUpMissedRun.IsChecked = false; CatchUpMinutes.Text = "60";
        archivePasswordKey = null; archivePasswordEdited = false; EncryptArchive.IsChecked = false;
        ArchiveCopies.IsChecked = false;
        UpdateArchivePasswordStatus();
        Storage.SelectedValue = StorageKind.LocalDirectory;
        FtpHost.Clear(); FtpPort.Text = "21"; FtpTls.IsChecked = true; ftpAccess = null; ftpAccessEdited = false; UpdateFtpAccessStatus();
        networkShareSettings = null; networkAccessEdited = false; NetworkUseCredentials.IsChecked = false; UpdateNetworkStatus();
        googleDriveSettings = null; googleDriveFolder = null; UpdateGoogleDriveStatus();
        remoteGatewaySettings = null; UpdateRemoteGatewayStatus();
        Schedule.SelectedValue = ScheduleKind.Daily; SetDays(WeekDays.Monday);
        UpdateSchedulePreview();
        UpdateOneCControls();
        UpdateRunControls();
        OpenEditor(sender as Button ?? NewTaskOptionsButton);
    }

    private void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        UpdateOneCControls();
        if (editorOpen && wizardStep == 0 && Kind.SelectedItem is DatabaseKind sourceKind)
            WizardHint.Text = BackupSetupGuidance.SourceExample(sourceKind);
    }

    private void OneCMethod_Changed(object sender, SelectionChangedEventArgs e) => UpdateOneCControls();

    private void OpenOneCDatabase_Changed(object sender, RoutedEventArgs e) => UpdateOneCControls();

    private void UpdateOneCControls()
    {
        if (OneCPanel is null || OneCMethodPanel is null || ArchiveCopies is null) return;
        var isOneC = Kind.SelectedItem is DatabaseKind.OneCFile;
        var isLocalFiles = Kind.SelectedItem is DatabaseKind.FilesAndFolders;
        var isWebDav = Kind.SelectedItem is DatabaseKind.WebDav;
        var isFiles = isLocalFiles || isWebDav;
        var fileArchive = isOneC && OneCMethodPicker.SelectedValue is OneCBackupMethod.FileArchive;
        OneCBasePickerPanel.Visibility = isOneC ? Visibility.Visible : Visibility.Collapsed;
        OneCMethodPanel.Visibility = isOneC ? Visibility.Visible : Visibility.Collapsed;
        if (OneCFileAccessPanel is not null) OneCFileAccessPanel.Visibility = fileArchive ? Visibility.Visible : Visibility.Collapsed;
        if (OpenOneCDatabaseWarning is not null)
        {
            OpenOneCDatabaseWarning.Visibility = fileArchive && AllowOpenOneCDatabase.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            OpenOneCDatabaseWarningText.Text = OneCFileArchiveExecutor.WarningText;
        }
        OneCPanel.Visibility = isOneC && !fileArchive ? Visibility.Visible : Visibility.Collapsed;
        UpdateOneCPlatformControls();
        SqlBackupPanel.Visibility = Kind.SelectedItem is DatabaseKind.SqlServer ? Visibility.Visible : Visibility.Collapsed;
        if (SqlTemporaryHint is not null) SqlTemporaryHint.Visibility = SqlBackupPanel.Visibility;
        PostgresBackupPanel.Visibility = Kind.SelectedItem is DatabaseKind.PostgreSql ? Visibility.Visible : Visibility.Collapsed;
        FileArchiveHint.Visibility = fileArchive && AllowOpenOneCDatabase.IsChecked != true ? Visibility.Visible : Visibility.Collapsed;
        ArchiveCopies.IsEnabled = !fileArchive && !isFiles;
        if (fileArchive || isFiles) ArchiveCopies.IsChecked = true;
        SourceBrowseButton.Visibility = isOneC || isLocalFiles ? Visibility.Visible : Visibility.Collapsed;
        SourceBrowseButton.Content = isFiles ? DesktopLanguage.Text("UiFolder") : DesktopLanguage.Text("UiChoose");
        SourceFileBrowseButton.Visibility = isLocalFiles ? Visibility.Visible : Visibility.Collapsed;
        FileBackupPanel.Visibility = isFiles ? Visibility.Visible : Visibility.Collapsed;
        WebDavPanel.Visibility = WebDavOptionsPanel.Visibility = WebDavCredentialsButton.Visibility = isWebDav ? Visibility.Visible : Visibility.Collapsed;
        FileSourceConsistencyHint.Text = isWebDav ? DesktopLanguage.Text("UiFilesAreCopiedIndividuallyWithoutAServer") : DesktopLanguage.Text("UiCloseProgramsThatModifyTheseFilesBefore");
        UpdateFileBackupControls();
        if (SourceLabel is not null) SourceLabel.Text = isWebDav ? DesktopLanguage.Text("UiWebdavFolderHttpsUrl") : isFiles ? DesktopLanguage.Text("UiSourceFileOrFolder") : isOneC ? fileArchive ? DesktopLanguage.Text("UiDatabaseFolderOrFile") : DesktopLanguage.Text("UiDatabaseFolder") : DesktopLanguage.Text("UiDatabaseName");
    }

    private void UpdateRunControls()
    {
        if (ExportDiagnosticsButton is not null) ExportDiagnosticsButton.IsEnabled = ready && !jobFileTransfer;
        UpdateTray();
        var idle = !changingAgentConfiguration && !serviceManaging && !installingUpdate && !trayStopping && !persisting && !jobFileTransfer && activeRun is null && !manualPending && !schedulerStopping && copyVerification is null;
        var engineAvailable = !backgroundBusy && !backgroundStarting;
        NewJobButton.IsEnabled = FirstJobButton.IsEnabled = ready && canSave && idle && !editorOpen;
        ImportJobSettingsMenuItem.IsEnabled = NewJobButton.IsEnabled && !editorOpen;
        FirstRunGuideMenuItem.IsEnabled = ready && !editorOpen && Jobs.SelectedItem is BackupJob;
        ExportJobSettingsMenuItem.IsEnabled = ready && !jobFileTransfer && !persisting && !editorOpen && Jobs.SelectedItem is BackupJob;
        var empty = jobs.Count + observationTasks.Count == 0;
        var firstJob = empty && agentSettings?.Mode != AgentMode.Managed && JobSearch.Text.Length == 0;
        FirstJobButton.Visibility = FirstCopyGuideButton.Visibility = firstJob ? Visibility.Visible : Visibility.Collapsed;
        NewJobButton.Visibility = NewBackupTaskMenuItem.Visibility = firstJob ? Visibility.Collapsed : Visibility.Visible;
        NewTaskOptionsButton.Content = firstJob ? DesktopLanguage.Text("UiSqlMonitoringAndImport") : "▾";
        JobSearchPanel.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        JobActionsContainer.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        JobActions.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        UpdateJobScheduleTime();
        EditJobButton.IsEnabled = ready && idle && !editorOpen && (canSave && Jobs.SelectedItem is BackupJob || Jobs.SelectedItem is ExternalBackupTask);
        NewObservationTaskButton.IsEnabled = NewTaskOptionsButton.IsEnabled = ready && idle && !editorOpen;
        NewBackupTaskMenuItem.IsEnabled = NewJobButton.IsEnabled;
        DuplicateJobButton.IsEnabled = ready && canSave && idle && !editorOpen && Jobs.SelectedItem is BackupJob;
        var scheduledJob = Jobs.SelectedItem as BackupJob;
        var hasSchedule = scheduledJob is { ScheduleKind: not ScheduleKind.Manual };
        EditJobButton.ToolTip = scheduledJob is { ScheduleKind: ScheduleKind.Manual }
            ? DesktopLanguage.Text("UiManualJobOpenScheduleToEnableAutomatic")
            : null;
        JobScheduleButton.Visibility = hasSchedule || Jobs.SelectedItem is ExternalBackupTask
            ? Visibility.Visible : Visibility.Collapsed;
        JobScheduleButton.IsEnabled = ready && canSave && idle && !editorOpen && hasSchedule;
        JobScheduleButton.Content = scheduledJob is { Enabled: true }
            ? DesktopLanguage.Text("UiDisableJobSchedule") : DesktopLanguage.Text("UiEnableJobSchedule");
        JobScheduleButton.ToolTip = !canSave ? DesktopLanguage.Text("UiCannotEditSettingsInTheCurrentAgent")
            : DesktopLanguage.Text("UiChangeOnlyThisJobSScheduleChanges");
        if (Jobs.SelectedItem is ExternalBackupTask observation)
        {
            JobScheduleButton.IsEnabled = ready && idle && !editorOpen;
            JobScheduleButton.Content = observation.Enabled ? DesktopLanguage.Text("UiDisablePolling") : DesktopLanguage.Text("UiEnablePolling");
            JobScheduleButton.ToolTip = DesktopLanguage.Text("UiChangePollingForThisMonitoringJobAgent");
        }
        PreviousStepButton.IsEnabled = ready && canSave && idle && wizardStep > 0;
        NextStepButton.IsEnabled = CancelEditorButton.IsEnabled = ready && canSave && idle;
        JobsSummary.Text = string.Format(DesktopLanguage.Text("UiTotalScheduled"), jobs.Count + observationTasks.Count, jobs.Count(job => job.Enabled && job.ScheduleKind != ScheduleKind.Manual)) + (observationTasks.Count == 0 ? "" : (" " + string.Format(DesktopLanguage.Text("UiMonitors"), observationTasks.Count)));
        var managedAccessJob = agentSettings?.Mode == AgentMode.Managed && scheduledJob?.ManagedSecrets is not null ? scheduledJob : null;
        ManagedAccessButton.Visibility = managedAccessJob is null ? Visibility.Collapsed : Visibility.Visible;
        var managedAccessAvailable = CanChangeManagedAccessInBackground || engineAvailable && automationService is not
            (AutomationService.Starting or AutomationService.Running or AutomationService.Stopping);
        ManagedAccessButton.IsEnabled = ready && idle && managedAccessAvailable
            && schedulingTask is null && !editorOpen && managedAccessJob is not null;
        ManagedAccessButton.Content = managedAccessJob is not null && ManagedJobBindings.Ready(managedAccessJob)
            ? DesktopLanguage.Text("UiChangeCredentials") : DesktopLanguage.Text("UiConfigureAccess");
        ManagedAccessButton.ToolTip = !managedAccessAvailable
            ? DesktopLanguage.Text("UiWaitForTheBackgroundAgentInServer")
            : !idle ? DesktopLanguage.Text("UiWaitForTheCurrentDesktopOperation")
            : DesktopLanguage.Text("UiChangeZipPasswordAndNetworkCredentialsFor");
        UpdateManualRunControl();
        var canInspectLocally = ready && idle && engineAvailable && schedulingTask is null && !editorOpen && Jobs.SelectedItem is BackupJob;
        CheckStorageButton.IsEnabled = ready && idle && !editorOpen && Jobs.SelectedItem is BackupJob
            && (engineAvailable || BackgroundAcceptsStorageChecks);
        CheckSourceButton.IsEnabled = canInspectLocally || ready && idle && !editorOpen && Jobs.SelectedItem is BackupJob && BackgroundAcceptsSourceChecks;
        var readinessUnavailable = ReadinessUnavailableReason(idle);
        CheckSourceButton.ToolTip = readinessUnavailable ?? (backgroundBusy && !BackgroundExecutionMatchesMode
            ? DesktopLanguage.Text("UiAgentRunningInAnotherModeStopIt")
            : BackgroundAcceptsSourceChecks
            ? DesktopLanguage.Text("UiCheckSourceAsTheRunningAgentWithout")
            : !engineAvailable ? DesktopLanguage.Text("UiUpdateAndRestartTheAgentOrService")
            : schedulingTask is not null ? DesktopLanguage.Text("UiStopDesktopSchedulingToCheckTheSource")
            : DesktopLanguage.Text("UiCheckTheDatabaseFileOrSqlConnection"));
        CheckStorageButton.ToolTip = readinessUnavailable ?? (BackgroundAcceptsStorageChecks
            ? DesktopLanguage.Text("UiCheckStorageAsTheRunningAgentScheduling")
            : !engineAvailable ? DesktopLanguage.Text("UiWaitForAgentReadinessIfChecksRequire")
            : DesktopLanguage.Text("UiCheckStorageAsTheDesktopUserUse"));
        CheckLatestCopiesButton.IsEnabled = canInspectLocally;
        CheckLatestCopiesButton.ToolTip = readinessUnavailable ?? (!engineAvailable || schedulingTask is not null
            ? DesktopLanguage.Text("UiStopAutomaticBackupsToVerifyLatestBackups")
            : DesktopLanguage.Text("UiCheckSizeAndSha256OfThe"));
        UpdateReadinessReportVisibility();
        CancelStorageCheckButton.Visibility = checkingStorages ? Visibility.Visible : Visibility.Collapsed;
        CancelStorageCheckButton.IsEnabled = checkingStorages && copyVerification is { IsCancellationRequested: false };
        CancelRunButton.Visibility = activeRun is null ? Visibility.Collapsed : Visibility.Visible;
        ShowLatestCopyButton.IsEnabled = ready && !copiesRefreshing && Jobs.SelectedItem is BackupJob copyJob
            && pointsByJob.Contains(copyJob.Id);
        ShowLatestRunButton.IsEnabled = ready && !historyRefreshing && (Jobs.SelectedItem is ExternalBackupTask || Jobs.SelectedItem is BackupJob runJob
            && LatestJobRuns.Runs?.ContainsKey(runJob.Id) == true);
        JobEditor.IsEnabled = SaveButton.IsEnabled = ready && canSave && idle;
        DeleteButton.Header = Jobs.SelectedItem is ExternalBackupTask ? DesktopLanguage.Text("UiDeleteMonitor") : DesktopLanguage.Text("UiDeleteJobLabel");
        DeleteButton.IsEnabled = ready && idle && (canSave && Jobs.SelectedItem is BackupJob || Jobs.SelectedItem is ExternalBackupTask);
        AgentModePicker.IsEnabled = SaveAgentSettingsButton.IsEnabled = ready && idle && engineAvailable && schedulingTask is null && !editorOpen;
        SaveAgentSettingsButton.ToolTip = editorOpen ? DesktopLanguage.Text("UiSaveTheJobOrCloseTheEditor") : null;
        ExternalMonitoringButton.IsEnabled = ready && idle && schedulingTask is null;
        StartScheduleButton.IsEnabled = ready && canSave && idle && engineAvailable && schedulingTask is null && !editorOpen;
        ArchivePasswordButton.IsEnabled = ready && canSave && idle && editorOpen;
        ArchivePasswordButton.ToolTip = !canSave ? DesktopLanguage.Text("UiServerManagesThisJobSSettings")
            : !idle ? DesktopLanguage.Text("UiWaitForTheCurrentDesktopAction")
            : DesktopLanguage.Text("UiSetAPasswordWhileTheAgentRuns");
        GoogleDriveConnectButton.IsEnabled = ready && canSave && idle && editorOpen;
        FtpCredentialsButton.IsEnabled = ready && canSave && idle && editorOpen;
        FtpCredentialsButton.ToolTip = !canSave ? DesktopLanguage.Text("UiServerManagesThisJobSSettings")
            : !idle ? DesktopLanguage.Text("UiWaitForTheCurrentDesktopAction")
            : DesktopLanguage.Text("UiSetCredentialsWhileTheAgentRunsChanges");
        // NAS drafts use a new Vault key, leaving running jobs unchanged.
        // A running executor publishes protected changes through its own leased job store.
        NetworkCredentialsButton.IsEnabled = ready && canSave && idle && editorOpen;
        NetworkCredentialsButton.ToolTip = !canSave ? DesktopLanguage.Text("UiServerManagesThisJobSSettings")
            : !idle ? DesktopLanguage.Text("UiWaitForTheCurrentDesktopAction")
            : DesktopLanguage.Text("UiSetCredentialsWhileTheAgentRunsSave");
        StopScheduleButton.IsEnabled = schedulingTask is not null && !schedulerStopping;
        RefreshCopiesButton.IsEnabled = ready && !copiesRefreshing;
        VerifyCopyButton.IsEnabled = ready && idle && engineAvailable && schedulingTask is null &&
            Copies.SelectedItem is BackupCopyRow selected && RecoveryJobs.Any(job => job.Id == selected.Record.JobId);
        ExportCopyButton.IsEnabled = VerifyCopyButton.IsEnabled;
        ExportCopyButton.ToolTip = !engineAvailable || schedulingTask is not null
            ? DesktopLanguage.Text("UiStopAutomaticBackupsToSaveTheSelected")
            : DesktopLanguage.Text("UiDownloadFromFtpOrCopyALocal");
        ExtractOneCButton.IsEnabled = ready && idle && engineAvailable && schedulingTask is null &&
            Copies.SelectedItem is BackupCopyRow extractable && RecoveryJobs.Any(job => job.Id == extractable.Record.JobId &&
                CanExtractCopy(extractable.Record, job));
        var isFileSnapshot = Copies.SelectedItem is BackupCopyRow fileCopy && fileCopy.Record.Backup.FileSnapshot is not null;
        RestoreFilesButton.Visibility = isFileSnapshot ? Visibility.Visible : Visibility.Collapsed;
        ExtractOneCButton.Visibility = Copies.SelectedItem is BackupCopyRow oneCCopy
            && RecoveryJobs.Any(job => job.Id == oneCCopy.Record.JobId && CanExtractCopy(oneCCopy.Record, job))
            ? Visibility.Visible : Visibility.Collapsed;
        var restoreAvailable = !preparingCopyRestore && !copiesRefreshing;
        ExtractOneCButton.IsEnabled &= restoreAvailable;
        RestoreFilesButton.IsEnabled = isFileSnapshot && restoreAvailable && VerifyCopyButton.IsEnabled && copyRestoreChainError is null;
        RecoveryKitsButton.IsEnabled = ready && idle && restoreAvailable && engineAvailable && schedulingTask is null;
        RestoreFilesButton.ToolTip = copyRestoreChainError ?? (!engineAvailable || schedulingTask is not null
            ? DesktopLanguage.Text("UiStopBackgroundOperationToRestoreThisBackup")
            : DesktopLanguage.Text("UiRestoreToANewSubfolder"));
        var isIncrement = Copies.SelectedItem is BackupCopyRow { Record.Backup.FileSnapshot.IsFull: false };
        ExportCopyButton.Content = isIncrement ? DesktopLanguage.Text("UiSaveThisArchive") : DesktopLanguage.Text("UiSaveBackup");
        if (isIncrement) ExportCopyButton.ToolTip += (" " + DesktopLanguage.Text("UiChangesOnlyRecoveryRequiresTheFullBase"));
        CancelCopyVerificationButton.IsEnabled = copyVerification is { IsCancellationRequested: false };
        CancelCopyVerificationButton.Visibility = copyVerification is not null && !checkingStorages ? Visibility.Visible : Visibility.Collapsed;
        ConfirmEmptySourceCleanupButton.Visibility = Copies.SelectedItem is BackupCopyRow { Record.Backup.FileCount: 0 } emptyCopy
            && jobs.Any(job => job.Id == emptyCopy.Record.JobId) ? Visibility.Visible : Visibility.Collapsed;
        ConfirmEmptySourceCleanupButton.IsEnabled = VerifyCopyButton.IsEnabled && !copiesRefreshing;
        OpenCopyDirectoryButton.IsEnabled = ready && Copies.SelectedItem is BackupCopyRow { CanOpenDirectory: true };
        StartBackgroundButton.IsEnabled = canStartBackground = ready && configurationReady && idle && engineAvailable && schedulingTask is null && !editorOpen && !backgroundStarting
            && automationService is AutomationService.None or AutomationService.Stopped or AutomationService.StartFailed;
        StopBackgroundButton.IsEnabled = ready && !serviceManaging && (backgroundBusy && backgroundState?.Phase == LocalAgentPhase.Running
            || schedulingTask is not null && !schedulerStopping || automationService == AutomationService.Running);
        var automationStarted = backgroundBusy || schedulingTask is not null || backgroundStarting
            || automationService is AutomationService.Starting or AutomationService.Running or AutomationService.Stopping;
        StartBackgroundButton.Visibility = automationStarted ? Visibility.Collapsed : Visibility.Visible;
        StopBackgroundButton.Visibility = automationStarted ? Visibility.Visible : Visibility.Collapsed;
        SaveStartupButton.IsEnabled = ready;
        RefreshHistoryButton.IsEnabled = ready && !historyRefreshing;
        ExportHistoryButton.IsEnabled = ready && !historyRefreshing && RunHistory.Items.Count != 0;
        OpenRunDirectoryButton.IsEnabled = ready && RunHistory.SelectedItem is BackupRun;
        UpdateSelectedJobSummary();
        UpdateSelectedSchedule();
        UpdateJobActionsLayout();
        UpdateRunGuidance();
        var retryAllowed = RunHistory.SelectedItem is BackupRun
            { CanRetryDelivery: true } partialRun
            && jobs.Any(j => j.Id == partialRun.JobId && (partialRun.Configuration is null
                ? agentSettings?.Mode == AgentMode.Standalone
                : agentSettings?.Mode == AgentMode.Managed
                    && partialRun.Configuration.Revision == managedRevision && ManagedJobBindings.Ready(j)
                    && partialRun.Configuration.ConnectionId == new ManagedAgentProfile(DesktopPaths.DataDirectory, agentSettings).ConnectionId
                    && partialRun.Configuration.JobScope == ManagedJobBindings.Scope(j)));
        RetryDeliveryButton.Visibility = redelivering || retryAllowed ? Visibility.Visible : Visibility.Collapsed;
        RetryDeliveryButton.Content = waitingForDelivery ? DesktopLanguage.Text("UiStopWaiting") :
            redelivering ? DesktopLanguage.Text("UiStopDelivery") : DesktopLanguage.Text("UiRetryDelivery");
        RetryDeliveryButton.IsEnabled = redelivering ? copyVerification is { IsCancellationRequested: false }
            : retryAllowed && ready && idle && configurationReady && (engineAvailable || CanSendDelivery) && schedulingTask is null &&
                !editorOpen && !copiesRefreshing && !historyRefreshing;
        RetryDeliveryButton.ToolTip = waitingForDelivery ? DesktopLanguage.Text("UiTheServiceWillFinishTheAcceptedCommand")
            : CanSendDelivery ? DesktopLanguage.Text("UiAskTheBackgroundAgentToRetryDelivery")
            : redelivering ? DesktopLanguage.Text("UiExistingBackupsWillRemain")
            : !engineAvailable || schedulingTask is not null ? DesktopLanguage.Text("UiStopBackgroundBackupsFirst")
            : DesktopLanguage.Text("UiSendTheExistingBackupOnlyToUnconfirmed");
        UpdateAutomationOverview();
    }

    private IDisposable? AcquireEngineOrReport()
    {
        try { return engine.Acquire(); }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCannotRun") + " ") + ex.Message; return null; }
    }

    private async Task RefreshBackgroundStateAsync()
    {
        if (refreshingBackground || changingAgentConfiguration) return;
        refreshingBackground = true;
        try
        {
            backgroundBusy = engine.IsHeldElsewhere();
            backgroundState = await backgroundControl.ReadAsync();
            UpdateManualRunControl();
            await RefreshManualRequestsAsync();
            await RefreshBackupProgressAsync();
            await RefreshMissedSchedulesAsync();
            if (launchedAgent is not null && launchedAgent.HasExited)
            {
                var code = launchedAgent.ExitCode;
                launchedAgent.Dispose(); launchedAgent = null; backgroundStarting = false;
                if (code != 0) Status.Text = string.Format(DesktopLanguage.Text("UiBackgroundAgentExitedWithCodeCheckMode"), code);
            }
            if (backgroundBusy) backgroundStarting = false;
            automationReadFailed = false;
            automationAutostartUnknown = false;
            if (!SmokeMode)
            {
                try { automationAutostart = CurrentUserAgentStartup.IsEnabled(); }
                catch { automationAutostart = false; automationAutostartUnknown = true; }
            }
            if (backgroundBusy && DateTimeOffset.UtcNow - lastBackgroundRefresh > TimeSpan.FromSeconds(10))
            {
                lastBackgroundRefresh = DateTimeOffset.UtcNow;
                if (agentSettings?.Mode == AgentMode.Managed) await RefreshManagedJobsAsync();
                await RefreshHistoryAsync(); await RefreshCopiesAsync(); await RefreshObservationTasksAsync();
            }
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); automationReadFailed = true; backgroundState = null; }
        finally { refreshingBackground = false; RefreshService(); UpdateRunControls(); }
    }

    private async void StartBackground_Click(object sender, RoutedEventArgs e)
    {
        if (!canStartBackground || (ChangesLocked && sender != this)) return;
        var executable = Path.Combine(AppContext.BaseDirectory, "SPBackup.Agent.exe");
        if (!File.Exists(executable)) { Status.Text = DesktopLanguage.Text("UiAgentMissingFromTheApplicationFolderUse"); return; }
        backgroundStarting = true; UpdateRunControls();
        try
        {
            await ValidateExecutionConnectionAsync();
            if (agentSettings?.Mode == AgentMode.Managed) await ExportServerMonitoringForServiceAsync();
            if (OwnService() is not null)
            {
                RequestOwnedServiceStart();
                await RefreshBackgroundStateAsync(); return;
            }
            if (WindowsAgentService.QueryInfo() is not null) throw new InvalidOperationException(DesktopLanguage.Text("UiServiceUsesAnotherProfileStopOrRemove"));
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--run"); start.ArgumentList.Add("--quiet");
            start.ArgumentList.Add("--data-dir");
            start.ArgumentList.Add(DesktopPaths.DataDirectory);
            backgroundStarting = true; UpdateRunControls();
            launchedAgent = Process.Start(start) ?? throw new InvalidOperationException(DesktopLanguage.Text("UiCouldNotCreateAgentProcess"));
            await RefreshBackgroundStateAsync();
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); backgroundStarting = false; Status.Text = (DesktopLanguage.Text("UiCouldNotStartAgent") + " ") + ex.Message; UpdateRunControls(); }
    }

    private async void StopBackground_Click(object sender, RoutedEventArgs e)
    {
        if (schedulingTask is not null) { StopSchedule_Click(sender, e); return; }
        if (!StopBackgroundButton.IsEnabled) return;
        try
        {
            if (!SmokeMode && OwnService() is { State: not 1 } && (!backgroundBusy || backgroundState?.RunsSchedules != false))
            {
                await StopOwnedServiceAsync(); await RefreshBackgroundStateAsync(); return;
            }
            if (backgroundState is null) return;
            await backgroundControl.RequestStopAsync(backgroundState.SessionId);
            BackgroundStatus.Text = DesktopLanguage.Text("UiAgentStopRequestedWaitForCompletion");
            StopBackgroundButton.IsEnabled = false;
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotStopAgent") + " ") + ex.Message; }
    }

    private void EnableStartupForSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        try
        {
            if (!configurationReady) throw new InvalidOperationException(DesktopLanguage.Text("UiApplyAgentSettingsFirst"));
            CurrentUserAgentStartup.Save(true);
            AgentStartup.IsChecked = true;
            StartupScheduleStatus.Text = DesktopLanguage.Text("UiStartupEnabledAgentStartsAtNextWindows");
            StartupStatus.Text = DesktopLanguage.Text("UiAgentWillStartWhenThisUserSigns");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex);
            StartupScheduleStatus.Text = (DesktopLanguage.Text("UiCouldNotEnableStartup") + " ") + ex.Message;
        }
    }

    private void SaveStartup_Click(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        try
        {
            if (AgentStartup.IsChecked == true && !configurationReady)
                throw new InvalidOperationException(DesktopLanguage.Text("UiApplyAgentSettingsFirst"));
            CurrentUserAgentStartup.Save(AgentStartup.IsChecked == true);
            StartupStatus.Text = AgentStartup.IsChecked == true ? DesktopLanguage.Text("UiAgentWillStartWhenThisUserSigns2")
                : DesktopLanguage.Text("UiStartupDisabledClickStopAgentToStop");
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); StartupStatus.Text = (DesktopLanguage.Text("UiCouldNotChangeStartupSettings") + " ") + ex.Message; }
    }

    private void JobsNavigation_Click(object sender, RoutedEventArgs e) => ShowPage("jobs");

    private void JobSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Jobs is not null && JobsEmptyTitle is not null) ApplyJobFilter(updateCounts: false);
    }

    private void ApplyJobFilter(bool updateCounts = true)
    {
        if (updateCounts) UpdateFilterLabels();
        var query = JobSearch.Text.Trim();
        var filtered = query.Length > 0 || (jobFilter != null && jobFilter != AllJobs && jobs.Count + observationTasks.Count > 0);
        var view = CollectionViewSource.GetDefaultView(Jobs.ItemsSource);
        if (view is not null)
        {
            view.Filter = item => MatchesConsoleFilter(item, jobFilter) && item switch
            {
                BackupJob job => MatchesTask(job.Name, job.Source, query),
                ExternalBackupTask task => MatchesTask(task.Name, task.Source + " · " + task.Kind, query),
                _ => false
            };
        }
        var managed = agentSettings?.Mode == AgentMode.Managed;
        JobsEmptyTitle.Text = filtered ? DesktopLanguage.Text("UiNoJobsFound")
            : managed ? DesktopLanguage.Text("UiNoServerJobs") : DesktopLanguage.Text("UiAddYourFirstJob");
        JobsEmptyHint.Text = filtered ? DesktopLanguage.Text("UiSelectAllAndClearTheSearchField")
            : managed ? DesktopLanguage.Text("UiAssignedJobsWillAppearAfterReceivingServer")
            : DesktopLanguage.Text("UiStartWithATestBackupOfA");
        UpdateRunControls();
    }

    private void BrowsePath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string target }) return;
        var field = target switch
        {
            "Source" or "SourceFile" => Source, "Destination" => Destination, "OneCExecutable" => OneCExecutable,
            "TemporaryFolder" => TemporaryFolder,
            "SqlAgentDirectory" => SqlAgentDirectory, "PgDumpPath" => PgDumpPath, "PgRestorePath" => PgRestorePath,
            _ => null
        };
        if (field is null) return;
        try
        {
            var fileSource = target == "Source" && Kind.SelectedItem is DatabaseKind.OneCFile && OneCMethodPicker.SelectedValue is OneCBackupMethod.FileArchive;
            if (fileSource || target is "SourceFile" or "OneCExecutable" or "PgDumpPath" or "PgRestorePath")
            {
                var dialog = new OpenFileDialog
                {
                    Title = target == "SourceFile" ? DesktopLanguage.Text("UiSelectFileToBackUp") : fileSource ? DesktopLanguage.Text("UiSelect1Cv81CdDatabaseFile") : DesktopLanguage.Text("UiSelectExecutable"),
                    Filter = target == "SourceFile" ? DesktopLanguage.Text("UiAllFiles2") : fileSource ? DesktopLanguage.Text("Ui1CDatabaseFile1Cv81Cd1Cv81Cd") : DesktopLanguage.Text("UiProgramsExeExe"),
                    CheckFileExists = true,
                    Multiselect = false
                };
                if (dialog.ShowDialog(this) == true) field.Text = dialog.FileName;
            }
            else
            {
                var dialog = new OpenFolderDialog { Title = target == "TemporaryFolder" ? DesktopLanguage.Text("UiSelectATemporaryFolderOnTheHard") : DesktopLanguage.Text("UiSelectFolder"), Multiselect = false };
                if (dialog.ShowDialog(this) == true) field.Text = dialog.FolderName;
            }
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotSelectPath") + " ") + ex.Message; }
    }
    private void HistoryNavigation_Click(object sender, RoutedEventArgs e) => ShowPage("history");
    private async void CopiesNavigation_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("copies");
        if (ready) await RefreshCopiesAsync();
    }
    private void AgentNavigation_Click(object sender, RoutedEventArgs e) => ShowPage("agent");

    private void ShowPage(string page)
    {
        JobsView.Visibility = page == "jobs" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "jobs") JobActionsScroll.ScrollToTop();
        HistoryView.Visibility = page == "history" ? Visibility.Visible : Visibility.Collapsed;
        CopiesView.Visibility = page == "copies" ? Visibility.Visible : Visibility.Collapsed;
        AgentView.Visibility = page == "agent" ? Visibility.Visible : Visibility.Collapsed;
        JobsNavigation.Tag = page == "jobs" ? "Active" : null;
        HistoryNavigation.Tag = page == "history" ? "Active" : null;
        CopiesNavigation.Tag = page == "copies" ? "Active" : null;
        AgentNavigation.Tag = page == "agent" ? "Active" : null;
        var (title, description) = page switch
        {
            "history" => ("UiHistory", "UiHistoryDescription"),
            "copies" => ("UiCopies", "UiCopiesDescription"),
            "agent" => ("UiSettings", null),
            _ => ("UiJobs", "UiJobsDescription")
        };
        PageTitle.SetResourceReference(TextBlock.TextProperty, title);
        if (description is null) PageDescription.Text = "";
        else PageDescription.SetResourceReference(TextBlock.TextProperty, description);
        PageDescription.Visibility = page == "agent" ? Visibility.Collapsed : Visibility.Visible;
        UpdateAutomationLayout();
    }

    private async Task RefreshHistoryAsync()
    {
        if (historyRefreshing) return;
        historyRefreshing = true;
        UpdateRunControls();
        try
        {
            var connectionId = agentSettings?.Mode == AgentMode.Managed
                ? new ManagedAgentProfile(DesktopPaths.DataDirectory, agentSettings).ConnectionId : null;
            historyRuns = (await history.ReadAsync()).Where(run => connectionId is null
                ? run.Configuration is null : run.Configuration?.ConnectionId == connectionId)
                .OrderByDescending(r => r.StartedUtc).ToList();
            LatestJobRuns = JobRunOverview.From(historyRuns, jobs);
            UpdateConsoleHistory(historyRuns);
            var selectedId = (RunHistory.SelectedItem as BackupRun)?.RunId;
            RunHistory.ItemsSource = historyRuns;
            ApplyHistoryFilter();
            RunHistory.SelectedItem = RunHistory.Items.OfType<BackupRun>().FirstOrDefault(run => run.RunId == selectedId);
        }
        catch
        {
            LatestJobRuns = JobRunOverview.Unavailable;
            historyRuns = [];
            RunHistory.ItemsSource = historyRuns;
            UpdateConsoleHistory([]);
            ApplyHistoryFilter();
            HistorySummary.Text = DesktopLanguage.Text("UiCannotReadHistoryClickRefreshToRetry");
            throw;
        }
        finally { historyRefreshing = false; UpdateRunControls(); }
    }

    private void HistorySearch_Changed(object sender, TextChangedEventArgs e) => ApplyHistoryFilter();
    private void HistoryFilter_Changed(object sender, SelectionChangedEventArgs e) => ApplyHistoryFilter();

    private void ApplyHistoryFilter()
    {
        if (RunHistory is null || HistorySummary is null || HistorySearch is null) return;
        var query = HistorySearch.Text.Trim();
        var today = DateTime.Today;
        int.TryParse((HistoryPeriod.SelectedItem as ComboBoxItem)?.Tag as string, out var days);
        bool InPeriod(BackupRun run)
        {
            if (days == 0) return true;
            var age = (today - run.StartedUtc.ToLocalTime().Date).Days;
            return age >= 0 && age < days;
        }
        var filter = (HistoryStatusFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        var view = CollectionViewSource.GetDefaultView(RunHistory.ItemsSource);
        if (view is not null)
        {
            view.Filter = item => item is BackupRun run
                && InPeriod(run)
                && (filter switch
            {
                "problems" => NeedsAttention(run),
                "succeeded" => run.Status == BackupRunStatus.Succeeded,
                "running" => run.Status == BackupRunStatus.Running,
                _ => true
            }) && (query.Length == 0 || run.JobName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || run.Details.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || GuidanceFor(run).Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || run.WorkDirectory.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || run.Destinations?.Any(target => JobRunOverview.DestinationDetails(target)
                    .Contains(query, StringComparison.CurrentCultureIgnoreCase)) == true);
        }
        if (RunHistory.SelectedItem is BackupRun selected && !RunHistory.Items.Contains(selected)) RunHistory.SelectedItem = null;
        DeliveryQueueButton.Content = $"{DesktopLanguage.Text("UiDeliveryQueue")} ({historyRuns.Count(r => r.CanRetryDelivery || r.CleanupPending)})";
        HistorySummary.Text = string.Format(DesktopLanguage.Text("UiHistoryCounts"), RunHistory.Items.Count, historyRuns.Count);
        if (ExportHistoryButton is not null) ExportHistoryButton.IsEnabled = ready && !historyRefreshing && RunHistory.Items.Count != 0;
    }

    private async void RefreshHistory_Click(object sender, RoutedEventArgs e)
    {
        try { if (ready) await RefreshHistoryAsync(); }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotRefreshHistory") + " ") + ex.Message; }
    }

    private void RunHistory_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RunDetails.Text = RunHistory.SelectedItem is BackupRun run ?
            (string.Format(DesktopLanguage.Text("UiJobResult"), run.JobName, run.StatusDescription) + "\n")
            + (JobRunOverview.Timing(run) is { Length: > 0 } timing ? timing + "\n" : "")
            + (GuidanceFor(run) is { Length: > 0 } advice ? advice + "\n" : "")
            + (run.Error is null ? "" : (DesktopLanguage.Text("UiError2") + " ") + run.Error + "\n")
            + (run.HasWarnings ? (DesktopLanguage.Text("UiWarnings2") + "\n") + string.Join("\n", run.Warnings!) + "\n" : "")
            + ((run.OpenDatabaseNote ? OneCFileArchiveExecutor.CommentText : run.Comment) is { } comment ? (DesktopLanguage.Text("UiComment") + " ") + comment + "\n" : "")
            + (run.Destinations is not { Count: > 0 } ? "" : (DesktopLanguage.Text("UiDeliveryByLocation") + "\n")
                + string.Join("\n", run.Destinations.Select(JobRunOverview.DestinationDetails)) + "\n")
            + (run.Backup is null ? "" : (run.Destinations is { Count: > 0 } ? "" : (string.Format(DesktopLanguage.Text("UiBackup5"), run.Backup.Location) + "\n"))
                + (string.Format(DesktopLanguage.Text("UiPrimaryBackupSizeBytes"), run.Backup.Length) + "\n"))
            + (string.Format(DesktopLanguage.Text("UiStarted2"), run.StartedUtc.ToLocalTime()) + "\n")
            + (string.Format(DesktopLanguage.Text("UiFinished2"), run.FinishedUtc?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? DesktopLanguage.Text("UiStillRunning")) + "\n")
            + (string.Format(DesktopLanguage.Text("UiWorkingFolderRunId"), run.WorkDirectory, run.RunId) + "\n")
            + (run.Backup is null ? "" : $"SHA256: {run.Backup.Sha256}\n")
            : DesktopLanguage.Text("UiSelectARunInTheTable");
        UpdateRunControls();
    }

    internal async Task ExportHistoryAsync(string path)
    {
        var profile = Path.GetFullPath(DesktopPaths.DataDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(path);
        if (target.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(DesktopLanguage.Text("UiSelectAFolderOutsideTheApplicationProfile2"));
        var snapshot = RunHistory.Items.OfType<BackupRun>().ToArray();
        var document = new { Application = "SP Backup", FormatVersion = 1, ExportedUtc = DateTimeOffset.UtcNow,
            TimeZone = "UTC", Runs = snapshot };
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, target, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async void ExportHistory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Title = DesktopLanguage.Text("UiExportRunHistory"), Filter = DesktopLanguage.Text("UiJsonLogJsonJson"),
            FileName = $"SP-Backup-history-{DateTime.Now:yyyyMMdd-HHmmss}.json", DefaultExt = ".json", AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        try { await ExportHistoryAsync(dialog.FileName); Status.Text = (DesktopLanguage.Text("UiHistoryExported") + " ") + dialog.FileName; }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotExportHistory") + " ") + ex.Message; }
    }

    private async void OpenRunDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (RunHistory.SelectedItem is not BackupRun run) return;
        try
        {
            if (!await Task.Run(() => Directory.Exists(run.WorkDirectory)))
            { Status.Text = (DesktopLanguage.Text("UiWorkingFolderUnavailableTemporaryFilesAreRemoved") + " ") + run.WorkDirectory; return; }
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            start.ArgumentList.Add(run.WorkDirectory);
            Process.Start(start)?.Dispose();
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotOpenWorkingFolder") + " ") + ex.Message; }
    }

    private readonly JobStore archivedStore = new(Path.Combine(DesktopPaths.DataDirectory, "archive", "jobs.json"), useLocalTime: true);
    private IReadOnlyList<BackupJob> archivedJobs = [];
    private IEnumerable<BackupJob> RecoveryJobs => agentSettings?.Mode == AgentMode.Standalone
        ? jobs.Concat(archivedJobs).DistinctBy(job => job.Id) : jobs;

    private async Task<bool> RefreshCopiesAsync()
    {
        var version = ++copiesRefreshVersion;
        copiesRefreshing = true;
        UpdateRunControls();
        try
        {
            var selectedCatalog = EffectiveCatalog;
            var records = await Task.Run(() => selectedCatalog.ReadAsync());
            IReadOnlyList<BackupVerificationEntry> checks = [];
            string? checkReadError = null;
            try { checks = await verificationState.ReadAsync(); }
            catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); checkReadError = ex.Message; }
            if (version != copiesRefreshVersion) return false;
            IReadOnlyList<BackupJob> archived = [];
            string? archiveError = null;
            if (agentSettings?.Mode == AgentMode.Standalone)
            {
                try { archived = await archivedStore.LoadAsync(); }
                catch (Exception ex) { archiveError = (DesktopLanguage.Text("UiCannotReadArchivedJobs") + " ") + ex.Message; }
            }
            if (version != copiesRefreshVersion) return false;
            archivedJobs = archived;
            var names = archived.ToDictionary(job => job.Id, job => job.Name + (" " + DesktopLanguage.Text("UiArchived")));
            foreach (var active in jobs) names[active.Id] = active.Name;
            copyCheckReadError = checkReadError;
            var indexedChecks = checks.GroupBy(c => c.BackupId).ToDictionary(g => g.Key, g => g.MaxBy(c => c.CheckedUtc)!);
            var rows = records.OrderByDescending(record => record.CompletedUtc).Select(record =>
                new BackupCopyRow(record, names.GetValueOrDefault(record.JobId)
                    ?? string.Format(DesktopLanguage.Text("UiJobUnavailable"), record.JobId.ToString("N")[..8]),
                    indexedChecks.TryGetValue(record.Id, out var check) && check.Matches(record) ? check : null, copyCheckReadError is not null)).ToList();
            var selectedId = (Copies.SelectedItem as BackupCopyRow)?.Record.Id;
            catalogUnavailable = false;
            pointsByJob = records.ToLookup(r => r.JobId);
            checksById = indexedChecks;
            copyCatalogOrder = records;
            copyRows = rows;
            Copies.ItemsSource = rows;
            UpdateCopyFilterChoices();
            ApplyCopyFilter();
            Copies.SelectedItem = Copies.Items.OfType<BackupCopyRow>().FirstOrDefault(row => row.Record.Id == selectedId);
            if (archiveError is not null) CopiesSummary.Text += " " + archiveError;
            return true;
        }
        catch (Exception ex)
        { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex);
            if (version != copiesRefreshVersion) return false;
            Copies.ItemsSource = null;
            catalogUnavailable = true;
            pointsByJob = Array.Empty<BackupRecord>().ToLookup(r => r.JobId);
            checksById = new Dictionary<Guid, BackupVerificationEntry>();
            copyCatalogOrder = []; copyRows = [];
            UpdateCopyFilterChoices();
            CopiesSummary.Text = (DesktopLanguage.Text("UiCannotReadBackupLog") + " ") + ex.Message;
            Status.Text = CopiesSummary.Text;
            return false;
        }
        finally
        {
            if (version == copiesRefreshVersion) { copiesRefreshing = false; UpdateRunControls(); RefreshAvailability(); }
        }
    }

    private async void RefreshCopies_Click(object sender, RoutedEventArgs e)
    {
        if (ready && !copiesRefreshing) await RefreshCopiesAsync();
    }

    private void Copies_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (copyVerification is null) CopyVerificationStatus.Text = "";
        CopyDetails.Visibility = Copies.SelectedItem is BackupCopyRow ? Visibility.Visible : Visibility.Collapsed;
        SelectedCopyPath.Text = Copies.SelectedItem is BackupCopyRow selectedCopy ? selectedCopy.Record.Backup.FileSnapshot is { } fileSnapshot
            ? (fileSnapshot.IsIncomplete ? (DesktopLanguage.Text("UiIncompleteBackup") + " ") : "") + (fileSnapshot.IsFull ? DesktopLanguage.Text("UiFullBackup1Archive")
                : string.Format(DesktopLanguage.Text("UiIncrementalBackupArchivesNeededForRecovery"), fileSnapshot.Depth + 1)) + " · " + selectedCopy.DisplayLocation
            : selectedCopy.DisplayLocation : "";
        UpdateCopyRestoreChain(Copies.SelectedItem as BackupCopyRow);
        CopyDetails.Text = Copies.SelectedItem is BackupCopyRow row
            ? string.Format(DesktopLanguage.Text("UiSizeBytesEncryptionSha256"), row.JobName, row.DisplayLocation, row.Record.Backup.Length, row.EncryptionDescription, row.Sha256, FileSnapshotDetails(row.Record.Backup.FileSnapshot), row.CheckHelp) : "";
        UpdateRunControls();
    }

    private async void VerifyCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!ready || activeRun is not null || manualPending || schedulingTask is not null ||
            copyVerification is not null || Copies.SelectedItem is not BackupCopyRow row) return;
        var job = RecoveryJobs.FirstOrDefault(job => job.Id == row.Record.JobId);
        if (job is null) { CopyVerificationStatus.Text = DesktopLanguage.Text("UiJobSettingsUnavailableCannotVerifyBackup"); return; }
        using var lease = AcquireEngineOrReport();
        if (lease is null) { CopyVerificationStatus.Text = Status.Text; return; }
        using var cancellation = new CancellationTokenSource();
        copyVerification = cancellation;
        UpdateRunControls();
        CopyVerificationStatus.Text = row.Record.Backup.FileSnapshot is null ? (DesktopLanguage.Text("UiCheckingSizeAndSha256") + " ") + row.DisplayLocation
            : (DesktopLanguage.Text("UiCheckingSizeAndSha256OfAll") + " ") + row.DisplayLocation;
        BackupVerificationOutcome outcome;
        string? error = null;
        try
        {
            var checkedArchives = await Task.Run(() => new BackupPointVerifier(backupStorage, EffectiveCatalog).VerifyAsync(row.Record, job, cancellation.Token));
            outcome = BackupVerificationOutcome.Verified;
            CopyVerificationStatus.Text = row.Record.Backup.FileSnapshot is null
                ? (DesktopLanguage.Text("UiSizeAndSha256MatchTheLog") + " ") + row.DisplayLocation + DesktopLanguage.Text("UiTestDatabaseRecoverySeparately")
                : string.Format(DesktopLanguage.Text("UiFileChainVerifiedArchivesSizeAndSha"), checkedArchives, row.JobName, row.DisplayLocation);
            if (row.Record.Backup.FileSnapshot?.IsIncomplete == true)
                CopyVerificationStatus.Text += "\n" + BackupCopyRow.IncompleteWarning;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { outcome = BackupVerificationOutcome.Cancelled; CopyVerificationStatus.Text = (DesktopLanguage.Text("UiCheckCanceled") + " ") + row.DisplayLocation; }
        catch (Exception ex)
        { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); outcome = BackupVerificationOutcome.Failed; error = ex.Message; CopyVerificationStatus.Text = (DesktopLanguage.Text("UiVerificationFailed2") + " ") + row.DisplayLocation + ". " + ex.Message; }
        try
        {
            var message = CopyVerificationStatus.Text;
            CopyVerificationStatus.Text = message + await RememberChecksAsync([BackupVerificationEntry.Create(row.Record,
                outcome, BackupVerificationOrigin.Manual, DateTimeOffset.UtcNow, error)]);
        }
        finally { copyVerification = null; UpdateRunControls(); }
    }

    private void CancelCopyVerification_Click(object sender, RoutedEventArgs e)
    {
        copyVerification?.Cancel();
        if (checkingStorages)
            StorageCheckResults.Header = Status.Text = checkingLatestCopies
                ? DesktopLanguage.Text("UiCancelingVerificationWaitForReadsToStop")
                : DesktopLanguage.Text("UiCancelingCheckWaitForTestFileCleanup");
        UpdateRunControls();
    }

    private async void ExtractOneC_Click(object sender, RoutedEventArgs e)
        => await ShowRestoreCopyAsync(files: false);

    internal async Task ExtractSelectedCopyAsync(string parentDirectory, string? passwordOverride = null)
    {
        if (!ExtractOneCButton.IsEnabled || Copies.SelectedItem is not BackupCopyRow row) return;
        var job = RecoveryJobs.FirstOrDefault(job => job.Id == row.Record.JobId);
        if (job is null) return;
        using var lease = AcquireEngineOrReport();
        if (lease is null) { CopyVerificationStatus.Text = Status.Text; return; }
        using var cancellation = new CancellationTokenSource();
        copyVerification = cancellation; UpdateRunControls();
        CopyVerificationStatus.Text = (DesktopLanguage.Text("UiVerifyingArchiveAndExtractingDatabaseToA") + " ") + parentDirectory;
        try
        {
            var extracted = await Task.Run(() => new OneCArchiveExtractor().ExtractAsync(row.Record, job, parentDirectory, cancellation.Token, passwordOverride));
            CopyVerificationStatus.Text = (DesktopLanguage.Text("UiDatabaseFileExtracted") + " ") + extracted.Path + DesktopLanguage.Text("UiAddThisFolderAsASeparateFile");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { CopyVerificationStatus.Text = DesktopLanguage.Text("UiExtractionCanceledOriginalArchiveRetained"); }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); CopyVerificationStatus.Text = (DesktopLanguage.Text("UiCannotExtractDatabase") + " ") + ex.Message; }
        finally { copyVerification = null; UpdateRunControls(); }
    }

    private async void OpenCopyDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (Copies.SelectedItem is not BackupCopyRow { CanOpenDirectory: true } row) return;
        try
        {
            var directory = Path.GetDirectoryName(row.Location)!;
            if (!await Task.Run(() => Directory.Exists(directory)))
            { CopyVerificationStatus.Text = (DesktopLanguage.Text("UiFolderUnavailable") + " ") + directory; return; }
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            start.ArgumentList.Add(directory);
            Process.Start(start)?.Dispose();
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); CopyVerificationStatus.Text = (DesktopLanguage.Text("UiCannotOpenFolder") + " ") + ex.Message; }
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (!RunButton.IsEnabled) return;
        if (Jobs.SelectedItem is ExternalBackupTask task) { await OpenObservationTaskAsync(task.Id, collect: true); return; }
        if (Jobs.SelectedItem is not BackupJob job) return;
        if (job.Kind == DatabaseKind.OneCFile && job.OneCMethod == OneCBackupMethod.PlatformDump && job.OneC is null)
        { Status.Text = DesktopLanguage.Text("UiEnterThePathTo1Cv8ExeAnd"); return; }
        ShowConsolePane(PropertiesTab);
        await RunManualAsync(job);
    }

    private async Task ExecuteJobAsync(BackupJob job, CancellationToken cancellationToken)
    {
        using var lease = engine.Acquire();
        ClearBackupProgress();
        activeJobId = job.Id;
        activeRun = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        UpdateRunControls();
        CancelRunButton.IsEnabled = true;
        Status.Text = (DesktopLanguage.Text("UiCreatingBackup2") + " ") + job.Name + DesktopLanguage.Text("UiUsingSavedSettings");
        try
        {
            // File hashing/ZIP may do synchronous work before their first await.
            var result = await Task.Run(() => runner.RunAsync(job, activeRun.Token));
            Status.Text = result.StatusDescription + ": " + result.Details;
            if (result.Status != BackupRunStatus.Succeeded) Status.Text += (" " + DesktopLanguage.Text("UiWorkingDirectory2") + " ") + result.WorkDirectory;
            await RefreshHistoryAsync();
            await RefreshCopiesAsync();
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotRunOrRecordResult") + " ") + ex.Message; }
        finally
        {
            activeRun.Dispose(); activeRun = null;
            activeJobId = null;
            CancelRunButton.IsEnabled = false;
            UpdateRunControls();
        }
    }

    private async void StartSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (!ready || !canSave || schedulingTask is not null || activeRun is not null || copyVerification is not null || manualPending) return;
        using var scheduleLease = AcquireEngineOrReport();
        if (scheduleLease is null) return;
        // Reserve the state before the first await, so another click cannot start a second loop.
        schedulerCancellation = new CancellationTokenSource();
        schedulingTask = Task.CompletedTask;
        UpdateRunControls();
        try
        {
            await dispatcher.LoadScheduledJobsAsync(schedulerCancellation.Token);
            SchedulerStatus.Text = DesktopLanguage.Text("UiSchedulerChecksEvery30SecondsWhileThe");
            schedulingTask = Task.Run(() => dispatcher.RunScheduleAsync(results =>
                Dispatcher.InvokeAsync(() =>
                {
                    var failures = results.Where(r => r.Error is not null).ToArray();
                    if (failures.Length != 0) Status.Text = (DesktopLanguage.Text("UiStartupErrors") + " ") + string.Join("; ", failures.Select(r => r.Error!.Message));
                    UpdateSchedulePreview();
                }).Task, schedulerCancellation.Token, redeliveryRunner: runner));
            await schedulingTask;
        }
        catch (OperationCanceledException) when (schedulerCancellation.IsCancellationRequested)
        { SchedulerStatus.Text = DesktopLanguage.Text("UiSchedulerStopped"); }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); SchedulerStatus.Text = (DesktopLanguage.Text("UiSchedulerStoppedWithAnError") + " ") + ex.Message; }
        finally
        {
            schedulerCancellation.Dispose(); schedulerCancellation = null;
            schedulingTask = null; schedulerStopping = false;
            UpdateRunControls();
        }
    }

    private void StopSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (schedulerCancellation is null || schedulerStopping) return;
        schedulerStopping = true;
        SchedulerStatus.Text = DesktopLanguage.Text("UiStoppingSchedulerAndCancelingTheCurrentScheduled");
        schedulerCancellation.Cancel();
        UpdateRunControls();
    }

    private void CancelRun_Click(object sender, RoutedEventArgs e)
    {
        activeRun?.Cancel();
        CancelRunButton.IsEnabled = false;
        Status.Text = DesktopLanguage.Text("UiStoppingOperationWaitForTheResultTo");
    }

    private async void ExternalMonitoring_Click(object sender, RoutedEventArgs e)
    {
        if (agentSettings is null || activeRun is not null || copyVerification is not null || schedulingTask is not null || manualPending) return;
        new ExternalMonitoringWindow(agentSettings, readOnly: ChangesLocked) { Owner = this }.ShowDialog();
        await RefreshObservationTasksAsync();
    }

    private (CheckBox Box, WeekDays Day)[] DayControls =>
    [ (Mon, WeekDays.Monday), (Tue, WeekDays.Tuesday), (Wed, WeekDays.Wednesday), (Thu, WeekDays.Thursday),
      (Fri, WeekDays.Friday), (Sat, WeekDays.Saturday), (Sun, WeekDays.Sunday) ];

    private WeekDays SelectedDays() => DayControls.Where(c => c.Box.IsChecked == true)
        .Aggregate(WeekDays.None, (days, c) => days | c.Day);

    private void SetDays(WeekDays days)
    {
        foreach (var control in DayControls) control.Box.IsChecked = days.HasFlag(control.Day);
    }

    private void Schedule_Changed(object sender, RoutedEventArgs e) => UpdateSchedulePreview();

    private static bool TryParseRunTimes(string text, out TimeOnly[] times)
    {
        times = [];
        var parts = text.Split([',', ';'], StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 48) return false;
        var parsed = new List<TimeOnly>();
        foreach (var part in parts)
        {
            if (!TimeOnly.TryParseExact(part, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                || parsed.Contains(time)) return false;
            parsed.Add(time);
        }
        times = parsed.Order().ToArray();
        return true;
    }

    private void UpdateSchedulePreview()
    {
        if (NextRun is null || Enabled is null || Schedule.SelectedValue is not ScheduleKind kind) return;
        DaysPanel.Visibility = kind == ScheduleKind.Weekly ? Visibility.Visible : Visibility.Collapsed;
        TimePanel.Visibility = kind is ScheduleKind.Manual or ScheduleKind.SystemStartup ? Visibility.Collapsed : Visibility.Visible;
        if (CatchUpMinutes is not null) CatchUpMinutes.IsEnabled = CatchUpMissedRun?.IsChecked == true;
        Enabled.Visibility = kind == ScheduleKind.Manual ? Visibility.Collapsed : Visibility.Visible;
        SchedulePreviewHint.Visibility = Visibility.Collapsed;
        if (StartupSchedulePanel is not null) StartupSchedulePanel.Visibility = kind == ScheduleKind.SystemStartup ? Visibility.Visible : Visibility.Collapsed;
        if (kind == ScheduleKind.Manual) { NextRun.Text = DesktopLanguage.Text("UiWizardManualHint"); return; }
        if (Enabled.IsChecked != true) { NextRun.Text = DesktopLanguage.Text("UiWizardDisabledHint"); return; }
        if (kind == ScheduleKind.SystemStartup)
        {
            NextRun.Text = DesktopLanguage.Text("UiWizardStartupHint");
            return;
        }
        if (!TryParseRunTimes(DailyAt.Text, out var times))
        { NextRun.Text = DesktopLanguage.Text("UiWizardTimeError"); return; }
        try
        {
            var job = new BackupJob { DailyAt = times[0], AdditionalDailyTimes = times.Skip(1).ToArray(),
                TimeZoneId = BackupSchedule.LocalTimeZone, ScheduleKind = kind, DaysOfWeek = SelectedDays() };
            var errors = job.ValidateSchedule();
            if (errors.Count != 0) { NextRun.Text = string.Join(" ", errors); return; }
            var after = DateTimeOffset.UtcNow;
            var upcoming = new List<string>();
            for (var index = 0; index < 3; index++)
            {
                var next = BackupSchedule.NextRun(job, after)!.Value;
                upcoming.Add(next.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture));
                after = next;
            }
            NextRun.Text = DesktopLanguage.Text("UiWizardUpcoming") + string.Join("\n", upcoming);
            SchedulePreviewHint.Visibility = Visibility.Visible;
        }
        catch (ArgumentException ex) { NextRun.Text = ex.Message.Split(Environment.NewLine)[0]; }
        catch (InvalidOperationException ex) { NextRun.Text = ex.Message; }
    }

    private void Storage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FtpPanel is not null)
            FtpPanel.Visibility = Storage.SelectedValue is StorageKind.Ftp ? Visibility.Visible : Visibility.Collapsed;
        if (NetworkSharePanel is not null) NetworkSharePanel.Visibility = Storage.SelectedValue is StorageKind.NetworkShare ? Visibility.Visible : Visibility.Collapsed;
        if (DestinationBrowseButton is not null)
            DestinationBrowseButton.Visibility = Storage.SelectedValue is StorageKind.Ftp or StorageKind.GoogleDrive or StorageKind.RemoteGateway ? Visibility.Collapsed : Visibility.Visible;
        if (GoogleDrivePanel is not null)
        {
            var cloud = Storage.SelectedValue is StorageKind.GoogleDrive;
            if (cloud && googleDriveFolder is not null) Destination.Text = googleDriveFolder;
            else if (!cloud && googleDriveFolder is not null && Destination.Text == googleDriveFolder) Destination.Clear();
            GoogleDrivePanel.Visibility = cloud ? Visibility.Visible : Visibility.Collapsed;
            StorageDestinationLabel.Visibility = StorageDestinationPanel.Visibility = cloud || Storage.SelectedValue is StorageKind.RemoteGateway ? Visibility.Collapsed : Visibility.Visible;
            UpdateGoogleDriveStatus();
        }
        if (RemoteGatewayPanel is not null) { RemoteGatewayPanel.Visibility = Storage.SelectedValue is StorageKind.RemoteGateway ? Visibility.Visible : Visibility.Collapsed; UpdateRemoteGatewayStatus(); }
    }

    private bool archivePasswordEdited;

    private void UpdateArchivePasswordStatus()
    {
        if (ArchivePasswordStatus is null) return;
        ArchivePasswordButton.Content = archivePasswordKey is null ? DesktopLanguage.Text("UiWizardSetPassword") : DesktopLanguage.Text("UiWizardChangePassword");
        ArchivePasswordStatus.Text = archivePasswordKey is null ? DesktopLanguage.Text("UiWizardNoPassword")
            : archivePasswordEdited ? DesktopLanguage.Text("UiWizardDraftPassword")
            : DesktopLanguage.Text("UiWizardSavedPassword");
    }

    private void Encryption_Changed(object sender, RoutedEventArgs e)
    {
        if (ArchiveCopies is not null && EncryptArchive.IsChecked == true) ArchiveCopies.IsChecked = true;
        UpdateArchivePasswordStatus();
    }

    internal Action<ArchivePasswordWindow>? ArchivePasswordDialogOpened { get; set; }
    private void ArchivePassword_Click(object sender, RoutedEventArgs e)
    {
        if (!editorOpen || !ArchivePasswordButton.IsEnabled) return;
        // SaveNew creates an independent key; old copies retain their existing password.
        var dialog = new ArchivePasswordWindow { Owner = this };
        dialog.ApplyButton.SetResourceReference(Button.ContentProperty, "UiSave");
        ArchivePasswordDialogOpened?.Invoke(dialog);
        if (dialog.ShowDialog() != true) return;
        archivePasswordKey = dialog.NewKey;
        archivePasswordEdited = true;
        EditorFieldChanged(sender, e);
        EncryptArchive.IsChecked = true;
        UpdateArchivePasswordStatus();
        Status.Text = DesktopLanguage.Text("UiNewPasswordSavedInWindowsSaveThe");
    }

    internal Action<DeleteJobWindow>? DeleteJobDialogOpened { get; set; }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Jobs.SelectedItem is ExternalBackupTask task) { await DeleteObservationTaskAsync(task); return; }
        if (!canSave || persisting || Jobs.SelectedItem is not BackupJob selected) return;
        var id = selected.Id;
        var dialog = new DeleteJobWindow(selected.Name) { Owner = this };
        DeleteJobDialogOpened?.Invoke(dialog);
        if (dialog.ShowDialog() != true) return;
        if (dialog.DeleteCopies)
        {
            if (schedulingTask is not null || engine.IsHeldElsewhere())
            {
                Status.Text = DesktopLanguage.Text("UiStopAutomaticBackupsAndRetryDeletion");
                return;
            }
            if (MessageBox.Show(this, string.Format(DesktopLanguage.Text("UiPermanentlyDeleteRegisteredBackupsForRunHistory"), selected.Name),
                DesktopLanguage.Text("UiConfirmBackupDeletion"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        // Publish recovery settings before removing the runnable job. A failed save leaves the active job authoritative.
        var original = jobs;
        persisting = true;
        UpdateRunControls();
        try
        {
            var previous = await archivedStore.LoadAsync();
            await archivedStore.SaveAsync(previous.Where(j => j.Id != id).Append(selected with { Enabled = false }).ToList());
        }
        catch (Exception ex) { Status.Text = (DesktopLanguage.Text("UiArchiveUnavailableJobRemainsInList") + " ") + ex.Message; return; }
        finally { persisting = false; UpdateRunControls(); }
        if (jobs != original || !canSave) { Status.Text = DesktopLanguage.Text("UiSettingsChangedRetryArchiving"); return; }
        if (await PersistAsync(jobs.Where(j => j.Id != id).ToList()))
        {
            if (jobs.Count == 0 && observationTasks.Count == 0) ResetJobSearch();
            Jobs.SelectedItem = null;
            editingId = null;
            CloseEditor();
            if (dialog.DeleteCopies) await DeleteArchivedJobCopiesAsync(selected);
            else Status.Text = string.Format(DesktopLanguage.Text("UiJobRemovedBackupsAvailableForRecovery"), selected.Name);
        }
    }

    private async Task DeleteArchivedJobCopiesAsync(BackupJob job)
    {
        persisting = true;
        UpdateRunControls();
        var deleted = 0;
        try
        {
            using var lease = engine.Acquire();
            var records = (await catalog.ReadAsync()).Where(record => record.JobId == job.Id)
                .OrderByDescending(record => record.Backup.FileSnapshot?.Depth ?? 0).ToArray();
            // Resolve all destinations before deleting anything. Old locations may require a separate cleanup.
            var targets = records.Select(record => (Record: record, Job: BackupCopyVerifier.GetStorageJob(record, job))).ToArray();
            foreach (var (record, target) in targets)
            {
                await backupStorage.DeleteAsync(record.Backup, target);
                await catalog.RemoveAsync(record.Id);
                deleted++;
            }
            Status.Text = string.Format(DesktopLanguage.Text("UiJobDeletedBackupsDeleted"), job.Name, deleted);
        }
        catch (Exception error)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, error, jobId: job.Id);
            Status.Text = string.Format(DesktopLanguage.Text("UiJobDeletedBackupsDeletedCleanupStopped"), deleted, error.Message);
        }
        finally
        {
            await RefreshCopiesAsync();
            persisting = false;
            UpdateRunControls();
        }
    }

}
