using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private ApplicationUpdateSettings updateSettings = new();
    private readonly ApplicationUpdateSettingsStore updateSettingsStore = new(Path.Combine(DesktopPaths.DataDirectory, "updates.json"));
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(6) };
    private ApplicationUpdate? availableUpdate;
    private string? preparedUpdatePath;
    private bool updateBusy, savingUpdatePreferences, updateInitialized, installingUpdate;
    private CancellationTokenSource? updateCancellation;

    private async Task InitializeUpdatesAsync()
    {
        try
        {
            updateSettings = await updateSettingsStore.LoadAsync();
            AutomaticUpdateChecks.IsChecked = updateSettings.AutomaticChecks;
            UpdateOnExit.IsChecked = updateSettings.UpdateOnExit;
            IncludePreviewUpdates.IsChecked = updateSettings.IncludePreview;
            UpdateTokenStatus.Text = updateSettings.HasGitHubToken ? DesktopLanguage.Text("UiTokenSavedInWindows") : DesktopLanguage.Text("UiTokenMissingPrivateRepositoriesRequireOne");
            var resultPath = Path.Combine(DesktopPaths.DataDirectory, "updates", "update-result.json");
            if (File.Exists(resultPath) && new FileInfo(resultPath).Length <= 8192)
            {
                using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
                DiagnosticLog.Current.Write(DiagnosticEvent.UpdateResultLoaded, values: new(Code: result.RootElement.GetProperty("Success").GetBoolean() ? 0 : 1));
                UpdateResultStatus.Visibility = Visibility.Visible;
                UpdateResultStatus.Text = result.RootElement.GetProperty("Success").GetBoolean()
                    ? (DesktopLanguage.Text("UiCurrentVersion") + " ") + ApplicationBuildInfo.Version + (DesktopLanguage.Text("UiLastInstalledUpdate") + " ") + result.RootElement.GetProperty("Version").GetString() + "."
                    : (DesktopLanguage.Text("UiLatestUpdateNotInstalled") + " ") + result.RootElement.GetProperty("Message").GetString();
            }
            updateInitialized = true; UpdateUpdateControls();
            if (SmokeMode) return;
            updateTimer.Tick += async (_, _) => { if (updateSettings.AutomaticChecks && !trayStopping) await CheckUpdatesAsync(); };
            updateTimer.Start();
            if (updateSettings.AutomaticChecks) await CheckUpdatesAsync();
        }
        catch (Exception error) { UpdateStatus.Text = (DesktopLanguage.Text("UiCouldNotLoadUpdateSettings") + " ") + error.Message; }
    }

    private void UpdateUpdateControls()
    {
        CheckUpdatesButton.IsEnabled = updateInitialized && !updateBusy && !trayStopping;
        UpdateReleaseButton.IsEnabled = availableUpdate is not null && !trayStopping;
        InstallUpdateButton.IsEnabled = updateInitialized && availableUpdate is not null && !updateBusy && !trayStopping;
        AutomaticUpdateChecks.IsEnabled = UpdateOnExit.IsEnabled = IncludePreviewUpdates.IsEnabled = updateInitialized && !updateBusy && !savingUpdatePreferences;
        UpdateAccessPanel.IsEnabled = updateInitialized && !updateBusy && !savingUpdatePreferences;
        CancelUpdateButton.Visibility = updateBusy ? Visibility.Visible : Visibility.Collapsed;
    }
    private async Task<string?> UpdateSecretAsync(CancellationToken token) => updateSettings.HasGitHubToken
        ? await new WindowsUpdateCredentialStore().GetAsync(token) : null;

    private async void UpdatePreference_Click(object sender, RoutedEventArgs e)
    {
        if (!updateInitialized || savingUpdatePreferences || updateBusy) return;
        savingUpdatePreferences = true; UpdateUpdateControls();
        var previous = updateSettings;
        try
        {
            updateSettings = updateSettings with { AutomaticChecks = AutomaticUpdateChecks.IsChecked == true,
                UpdateOnExit = UpdateOnExit.IsChecked == true, IncludePreview = IncludePreviewUpdates.IsChecked == true };
            if (updateSettings.UpdateOnExit) { updateSettings = updateSettings with { AutomaticChecks = true }; AutomaticUpdateChecks.IsChecked = true; }
            await updateSettingsStore.SaveAsync(updateSettings);
            if (previous.IncludePreview != updateSettings.IncludePreview) { availableUpdate = null; preparedUpdatePath = null; }
            UpdateStatus.Text = updateSettings.UpdateOnExit ? DesktopLanguage.Text("UiAutomaticUpdatesEnabledInstallationStartsOnFull")
                : DesktopLanguage.Text("UiUpdateSettingsSaved");
        }
        catch (Exception error)
        {
            updateSettings = previous;
            AutomaticUpdateChecks.IsChecked = previous.AutomaticChecks; UpdateOnExit.IsChecked = previous.UpdateOnExit;
            IncludePreviewUpdates.IsChecked = previous.IncludePreview;
            UpdateStatus.Text = (DesktopLanguage.Text("UiCouldNotSaveUpdateSettings") + " ") + error.Message;
        }
        finally { savingUpdatePreferences = false; UpdateUpdateControls(); }
        if (!SmokeMode && updateSettings.AutomaticChecks) await CheckUpdatesAsync();
    }
    private async void SaveUpdateToken_Click(object sender, RoutedEventArgs e)
    {
        if (!updateInitialized || updateBusy || savingUpdatePreferences) return;
        savingUpdatePreferences = true; UpdateUpdateControls();
        try
        {
            new WindowsUpdateCredentialStore().Save(GitHubUpdateToken.Password.Trim());
            GitHubUpdateToken.Clear();
            updateSettings = updateSettings with { HasGitHubToken = true };
            await updateSettingsStore.SaveAsync(updateSettings);
            UpdateTokenStatus.Text = DesktopLanguage.Text("UiTokenSavedSecurelyInWindows");
        }
        catch (Exception error) { UpdateTokenStatus.Text = (DesktopLanguage.Text("UiCouldNotSaveCredentials") + " ") + error.Message; }
        finally { GitHubUpdateToken.Clear(); savingUpdatePreferences = false; UpdateUpdateControls(); }
        if (updateSettings.HasGitHubToken) await CheckUpdatesAsync();
    }
    private async void DeleteUpdateToken_Click(object sender, RoutedEventArgs e)
    {
        if (!updateInitialized || updateBusy || savingUpdatePreferences) return;
        savingUpdatePreferences = true; UpdateUpdateControls();
        try
        {
            new WindowsUpdateCredentialStore().Delete();
            updateSettings = updateSettings with { HasGitHubToken = false };
            await updateSettingsStore.SaveAsync(updateSettings);
            GitHubUpdateToken.Clear(); UpdateTokenStatus.Text = DesktopLanguage.Text("UiTokenRemovedFromWindows");
        }
        catch (Exception error) { UpdateTokenStatus.Text = error.Message; }
        finally { savingUpdatePreferences = false; UpdateUpdateControls(); }
    }
    private void OpenUpdateRelease_Click(object sender, RoutedEventArgs e)
    {
        if (availableUpdate is null) return;
        OpenUpdateWebPage(availableUpdate.ReleaseAddress);
    }
    private void CreateUpdateToken_Click(object sender, RoutedEventArgs e) => OpenUpdateWebPage("https://github.com/settings/personal-access-tokens/new");
    private void OpenUpdateWebPage(string address)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Exception error) { UpdateStatus.Text = (DesktopLanguage.Text("UiCouldNotOpenBrowser") + " ") + error.Message; }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckUpdatesAsync();
    private void CancelUpdate_Click(object sender, RoutedEventArgs e) => updateCancellation?.Cancel();

    private async Task CheckUpdatesAsync()
    {
        if (!updateInitialized || updateBusy || trayStopping || savingUpdatePreferences) return;
        updateBusy = true; updateCancellation = new(); UpdateUpdateControls();
        var token = updateCancellation.Token;
        using var client = GitHubApplicationUpdates.CreateClient();
        try
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.UpdateCheckStarted);
            UpdateStatus.Text = DesktopLanguage.Text("UiCheckingForUpdates");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var secret = await UpdateSecretAsync(token);
            var candidate = await new GitHubApplicationUpdates(client).CheckAsync(ApplicationBuildInfo.Version, updateSettings.IncludePreview, secret, deadline.Token, UpdateRetryProgress());
            if (candidate?.Manifest.Version != availableUpdate?.Manifest.Version) preparedUpdatePath = null;
            availableUpdate = candidate;
            DiagnosticLog.Current.Write(DiagnosticEvent.UpdateCheckCompleted, values: new(Count: candidate is null ? 0 : 1));
            if (candidate is null) { UpdateStatus.Text = DesktopLanguage.Text("UiYouHaveTheLatestVersion"); return; }
            UpdateStatus.Text = (DesktopLanguage.Text("UiAvailableVersion") + " ") + candidate.Manifest.Version + "."
                + (ApplicationUpdateHandoff.IsInstalled() ? "" : (" " + DesktopLanguage.Text("UiUpdateThePortableEditionManuallyFromThe")));
            if (updateSettings.UpdateOnExit && ApplicationUpdateHandoff.IsInstalled())
            {
                preparedUpdatePath = await DownloadUpdateAsync(client, candidate, secret, token);
                UpdateStatus.Text = (DesktopLanguage.Text("UiVersion") + " ") + candidate.Manifest.Version + (" " + DesktopLanguage.Text("UiDownloadedAndVerifiedInstallationStartsOnFull"));
            }
        }
        catch (OperationCanceledException) { UpdateStatus.Text = DesktopLanguage.Text("UiCheckOrDownloadCanceledOrTimedOut"); }
        catch (Exception error)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.UpdateFailed, DiagnosticLevel.Warning, error);
            UpdateStatus.Text = (DesktopLanguage.Text("UiUpdateUnavailable") + " ") + error.Message;
        }
        finally
        {
            updateCancellation.Dispose(); updateCancellation = null; updateBusy = false;
            UpdateProgress.Visibility = Visibility.Collapsed; UpdateUpdateControls();
        }
    }
    private async Task<string> DownloadUpdateAsync(HttpClient client, ApplicationUpdate candidate, string? secret, CancellationToken token)
    {
        UpdateProgress.Visibility = Visibility.Visible; UpdateProgress.Value = 0;
        var active = true;
        var progress = new Progress<int>(percent =>
        {
            if (!active || !updateBusy) return;
            UpdateProgress.Value = percent;
            UpdateStatus.Text = (DesktopLanguage.Text("UiDownloading") + " ") + candidate.Manifest.Version + ": " + percent + "%";
        });
        string path;
        try { path = await new GitHubApplicationUpdates(client).DownloadAsync(candidate, Path.Combine(DesktopPaths.DataDirectory, "updates"), secret, progress, token, UpdateRetryProgress(candidate.Manifest.Version)); }
        finally { active = false; }
        DiagnosticLog.Current.Write(DiagnosticEvent.UpdateDownloaded, values: new(Bytes: candidate.Manifest.Size));
        // Keep the current and one previous download slot; never touch arbitrary EXEs or active helper files.
        foreach (var old in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.exe")
            .Where(file => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(file), "^[a-f0-9]{64}\\.exe$"))
            .OrderByDescending(File.GetLastWriteTimeUtc).Where(file => file != path).Skip(1))
        {
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return path;
    }
    private IProgress<UpdateRetryNotice> UpdateRetryProgress(string? version = null) => new Progress<UpdateRetryNotice>(notice =>
    {
        if (!updateBusy) return;
        DiagnosticLog.Current.Write(DiagnosticEvent.UpdateRetrying, DiagnosticLevel.Warning, values: new(Count: notice.Attempt, Code: (int)notice.Phase));
        UpdateStatus.Text = (DesktopLanguage.Text("UiConnectionInterruptedRetrying") + " ") + (notice.Phase == UpdateRequestPhase.Checking ? DesktopLanguage.Text("UiCheck2") : (DesktopLanguage.Text("UiDownload") + " ") + version)
            + (DesktopLanguage.Text("UiAttempt") + " ") + notice.Attempt + (" " + DesktopLanguage.Text("UiOf3") + " ") + notice.TotalAttempts + ".";
    });
    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (updateBusy || trayStopping || availableUpdate is null) return;
        if (editorOpen || OwnedWindows.Cast<Window>().Any(window => window.IsVisible))
        { UpdateStatus.Text = DesktopLanguage.Text("UiSaveOrDiscardChangesAndCloseOther"); return; }
        if (!ApplicationUpdateHandoff.IsInstalled())
        { UpdateStatus.Text = DesktopLanguage.Text("UiAutomaticUpdatesRequireAnInstalledCopyUpdate2"); return; }
        if (MessageBox.Show(this, DesktopLanguage.Text("UiSpBackupWillStopTheAgentAnd"),
            DesktopLanguage.Text("UiUpdateSpBackup"), MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;
        var candidate = availableUpdate;
        installingUpdate = true; UpdateRunControls();
        updateBusy = true; updateCancellation = new(); UpdateUpdateControls();
        try
        {
            using var client = GitHubApplicationUpdates.CreateClient();
            preparedUpdatePath = await DownloadUpdateAsync(client, candidate, await UpdateSecretAsync(updateCancellation.Token), updateCancellation.Token);
        }
        catch (OperationCanceledException) { UpdateStatus.Text = DesktopLanguage.Text("UiDownloadCanceled"); return; }
        catch (Exception error)
        { DiagnosticLog.Current.Write(DiagnosticEvent.UpdateFailed, DiagnosticLevel.Warning, error); UpdateStatus.Text = (DesktopLanguage.Text("UiUpdateNotInstalled") + " ") + error.Message; return; }
        finally
        {
            updateCancellation.Dispose(); updateCancellation = null; updateBusy = false;
            installingUpdate = false; UpdateRunControls();
            UpdateProgress.Visibility = Visibility.Collapsed; UpdateUpdateControls();
        }
        var restartAgent = backgroundBusy || backgroundStarting;
        var restartWindowSchedule = schedulingTask is not null;
        await StopFromTrayAsync(true, () => ApplicationUpdateHandoff.StartAsync(candidate, preparedUpdatePath!, restart: true, restartAgent, restartWindowSchedule));
    }
}
