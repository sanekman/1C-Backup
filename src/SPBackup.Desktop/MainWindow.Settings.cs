using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    internal Action<string>? UserGuideOpenOverride { get; set; }
    private void OpenUserGuide_Click(object sender, RoutedEventArgs e) => OpenUserGuide();

    private void OpenFirstCopyGuide_Click(object sender, RoutedEventArgs e) => OpenUserGuide(2);

    private void OpenWizardHelp_Click(object sender, RoutedEventArgs e) => OpenUserGuide(wizardStep switch
    {
        0 => Kind.SelectedItem switch
        {
            DatabaseKind.OneCFile => 7,
            DatabaseKind.SqlServer or DatabaseKind.PostgreSql => 9,
            DatabaseKind.WebDav => 15,
            _ => 2
        },
        1 => 8,
        2 => 4,
        _ => 3
    });

    private void OpenUserGuide(int? section = null)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Help", "user-guide.html");
        try
        {
            if (!File.Exists(path)) throw new FileNotFoundException(DesktopLanguage.Text("UiGuideFileNotFound"), path);
            var target = section is null ? path : new Uri(path).AbsoluteUri + "#section-" + section;
            if (UserGuideOpenOverride is { } open) open(target);
            else Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) { Status.Text = (DesktopLanguage.Text("UiCouldNotOpenGuide") + " ") + error.Message + (" " + DesktopLanguage.Text("UiFile2") + " ") + path; }
    }

    private void RefreshWizardChoices()
    {
        var previousAgentModePicker = AgentModePicker.SelectedValue;
        AgentModePicker.ItemsSource = new Dictionary<AgentMode, string>
        {
            [AgentMode.Standalone] = DesktopLanguage.Text("UiWizardLocalJobs"),
            [AgentMode.Managed] = DesktopLanguage.Text("UiWizardManagedJobs")
        };
        AgentModePicker.SelectedValue = previousAgentModePicker ?? AgentMode.Standalone;
        var previousFullBackupDayPicker = FullBackupDayPicker.SelectedValue;
        FullBackupDayPicker.ItemsSource = new Dictionary<int, string>
        {
            [-1] = DesktopLanguage.Text("UiWizardCount"), [1] = DesktopLanguage.Text("UiWizardMon"), [2] = DesktopLanguage.Text("UiWizardTue"), [3] = DesktopLanguage.Text("UiWizardWed"),
            [4] = DesktopLanguage.Text("UiWizardThu"), [5] = DesktopLanguage.Text("UiWizardFri"), [6] = DesktopLanguage.Text("UiWizardSat"), [0] = DesktopLanguage.Text("UiWizardSun")
        };
        FullBackupDayPicker.SelectedValue = previousFullBackupDayPicker ?? -1;
        var previousOneCMethodPicker = OneCMethodPicker.SelectedValue;
        OneCMethodPicker.ItemsSource = new Dictionary<OneCBackupMethod, string>
        {
            [OneCBackupMethod.PlatformDump] = DesktopLanguage.Text("UiWizardDump"),
            [OneCBackupMethod.FileArchive] = DesktopLanguage.Text("UiWizardArchive")
        };
        OneCMethodPicker.SelectedValue = previousOneCMethodPicker ?? OneCBackupMethod.PlatformDump;
        var previousStorage = Storage.SelectedValue;
        Storage.ItemsSource = new Dictionary<StorageKind, string>
        {
            [StorageKind.LocalDirectory] = DesktopLanguage.Text("UiWizardDisk"),
            [StorageKind.NetworkShare] = DesktopLanguage.Text("UiWizardShare"),
            [StorageKind.Ftp] = "FTP / FTPS",
            [StorageKind.GoogleDrive] = "Google Drive",
            [StorageKind.RemoteGateway] = DesktopLanguage.Text("UiWizardGateway")
        };
        Storage.SelectedValue = previousStorage ?? StorageKind.LocalDirectory;
        var previousSchedule = Schedule.SelectedValue;
        Schedule.ItemsSource = new Dictionary<ScheduleKind, string>
        {
            [ScheduleKind.Manual] = DesktopLanguage.Text("UiWizardManual"),
            [ScheduleKind.Daily] = DesktopLanguage.Text("UiWizardDaily"),
            [ScheduleKind.Weekly] = DesktopLanguage.Text("UiWizardWeekly"),
            [ScheduleKind.SystemStartup] = DesktopLanguage.Text("UiWizardStartup")
        };
        Schedule.SelectedValue = previousSchedule ?? ScheduleKind.Daily;
    }

    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || LanguagePicker.SelectedValue is not string language) return;
        try
        {
            DesktopLanguage.Select(language);
            var destination = Destination.Text;
            RefreshWizardChoices();
            if (Destination.Text != destination) Destination.Text = destination;
            UpdateSchedulePreview();
            UpdateArchivePasswordStatus();
            UpdateFtpAccessStatus();
            RefreshService();
            ConnectServerMonitoringButton.Content = DesktopLanguage.Text(displayedServerConnection is null
                ? "UiServerConnect" : "UiChangeConnection");
            RecoveryKitExportButton.Content = DesktopLanguage.Text(displayedServerConnection?.AllowRecoveryKitExport == true
                ? "UiDisableBackupDownloadsViaServer" : "UiAllowBackupDownloadsThroughTheServer");
            if (displayedServerConnection is null) ServerAddress.Text = DesktopLanguage.Text("UiServerDisconnected");
            UpdateOneCCredentialStatus();
            UpdatePostgreSqlCredentialStatus();
            UpdateWebDavCredentialStatus();
            UpdateSqlCredentialStatus();
            UpdateSqlAuthenticationHelp();
            AdditionalStorageList.Items.Refresh();
            AdditionalStorageOptions.Header = string.Format(DesktopLanguage.Text("UiAlsoCopyToOtherLocations"), additionalDestinations.Count);
            AppVersion.ToolTip = BuildInfo.Text = ApplicationBuildInfo.SupportText;
            InstalledVersion.Text = DesktopLanguage.Text("UiInstalledVersion") + " " + ApplicationBuildInfo.Version;
            if (agentSettings is not null) AgentIdentity.Text = DesktopLanguage.Text("UiAgent2") + " " + agentSettings.AgentId;
            if (updateInitialized) UpdateTokenStatus.Text = DesktopLanguage.Text(updateSettings.HasGitHubToken
                ? "UiTokenSavedInWindows" : "UiTokenMissingPrivateRepositoriesRequireOne");
            if (trayMenu is not null && trayMenu.Items.Count >= 5)
            {
                trayMenu.Items[0].Text = DesktopLanguage.Text("UiOpenSpBackup");
                trayMenu.Items[1].Text = DesktopLanguage.Text("UiStopCurrentJob");
                trayMenu.Items[2].Text = DesktopLanguage.Text("UiStopAutomaticBackups");
                trayMenu.Items[4].Text = DesktopLanguage.Text("UiExitCompletely");
            }
            Jobs.Items.Refresh();
            UpdateFilterLabels();
            UpdateCopyFilterChoices();
            ApplyCopyFilter();
            ApplyHistoryFilter();
            UpdateAutomationOverview();
            UpdateRunControls();
            UpdateSelectedJobSummary();
            if (editorOpen)
            {
                EditorTitle.Text = DesktopLanguage.Text(editingId is null ? "UiWizardNew" : "UiWizardEdit");
                SetWizardStep(wizardStep);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LanguagePicker.SelectedValue = DesktopLanguage.Preference;
            Status.Text = (string)FindResource("UiLanguageError") + " " + error.Message;
        }
    }

    private void SettingsSection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: string selected }) return;
        foreach (var (button, panel, key) in new[]
        {
            (GeneralSettingsButton, GeneralSettingsSection, "general"),
            (BackgroundSettingsButton, BackgroundSettingsSection, "background"),
            (UpdatesSettingsButton, UpdatesSettingsSection, "updates"),
            (ConnectionsSettingsButton, ConnectionsSettingsSection, "connections"),
            (HelpSettingsButton, HelpSettingsSection, "help")
        })
        {
            var active = key == selected;
            panel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            button.Tag = active ? "Active" : null;
        }
        SettingsContentScroll.ScrollToTop();
        UpdateAutomationLayout();
    }
}
