using System.IO;
using System.Net.Http;
using System.Windows;
using SPBackup.Core;
namespace SPBackup.Desktop;
public partial class MainWindow
{
    private ServerMonitoringSettings? displayedServerConnection;
    private bool checkingServerConnection;
    private bool serverMonitoringBusy;
    internal bool MonitoringSendFailedInWindow { get; private set; }

    private void ShowServerConnection(ServerMonitoringSettings? connection)
    {
        if (displayedServerConnection != connection)
        {
            MonitoringSendFailedInWindow = false;
            ServerConnectionLastSuccess.Text = connection is null ? "" : DesktopLanguage.Text("UiNoSuccessfulResponseToTheAppYet");
        }
        displayedServerConnection = connection;
        ServerAddress.Text = connection?.Address ?? DesktopLanguage.Text("UiServerDisconnected");
        ServerConnectionCheckStatus.Text = "";
        ServerMonitoringStatus.Text = connection is null ? "" : DesktopLanguage.Text("UiWaitingForStatusDeliveryResult");
        ConnectServerMonitoringButton.Content = connection is null ? DesktopLanguage.Text("UiServerConnect") : DesktopLanguage.Text("UiChangeConnection");
        CheckServerConnectionButton.Visibility = DisconnectServerMonitoringButton.Visibility =
            connection is null ? Visibility.Collapsed : Visibility.Visible;
        RecoveryKitExportButton.Visibility = connection is null ? Visibility.Collapsed : Visibility.Visible;
        RecoveryKitExportButton.Content = connection?.AllowRecoveryKitExport == true
            ? DesktopLanguage.Text("UiDisableBackupDownloadsViaServer") : DesktopLanguage.Text("UiAllowBackupDownloadsThroughTheServer");
        CheckServerConnectionButton.IsEnabled = connection is not null && !checkingServerConnection;
        DisconnectServerMonitoringButton.IsEnabled = connection is not null;
    }

    private async void RecoveryKitExport_Click(object sender, RoutedEventArgs e)
    {
        if (!ready || ConfigurationWorkInProgress || displayedServerConnection is not { } displayed) return;
        if (!displayed.AllowRecoveryKitExport && MessageBox.Show(this,
            DesktopLanguage.Text("UiTheBackgroundAgentCanSendRegisteredFile"),
            DesktopLanguage.Text("UiFileBackupDownloads"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        RecoveryKitExportButton.IsEnabled = false;
        changingAgentConfiguration = true;
        try
        {
            var current = await ServerMonitoringDispatcher.LoadSettingsAsync(DesktopPaths.DataDirectory, notificationCancellation.Token);
            if (displayed != current) throw new InvalidDataException(DesktopLanguage.Text("UiConnectionChangedCheckServerSettings"));
            var updated = displayed with { AllowRecoveryKitExport = !displayed.AllowRecoveryKitExport };
            await ServerMonitoringDispatcher.SaveSettingsAsync(DesktopPaths.DataDirectory, updated, notificationCancellation.Token);
            ShowServerConnection(updated);
            ServerMonitoringStatus.Text = updated.AllowRecoveryKitExport
                ? DesktopLanguage.Text("UiDownloadsEnabledForThisServerTheBackground") : DesktopLanguage.Text("UiDownloadsDisabled");
        }
        catch (OperationCanceledException) when (notificationCancellation.IsCancellationRequested) { }
        catch (Exception error) { ServerMonitoringStatus.Text = error.Message; }
        finally
        {
            changingAgentConfiguration = false;
            RecoveryKitExportButton.IsEnabled = true;
            UpdateRunControls();
        }
    }

    private async void CheckServerConnection_Click(object sender, RoutedEventArgs e)
    {
        if (checkingServerConnection || displayedServerConnection is not { } connection) return;
        checkingServerConnection = true;
        CheckServerConnectionButton.IsEnabled = false;
        ServerConnectionCheckStatus.Text = DesktopLanguage.Text("UiCheckingServerResponseFromApp");
        string result;
        try
        {
            using var client = new ServerMonitoringClient(connection);
            var available = await client.CheckReadinessAsync(notificationCancellation.Token);
            if (available && ReferenceEquals(displayedServerConnection, connection))
                ServerConnectionLastSuccess.Text = string.Format(DesktopLanguage.Text("UiLastSuccessfulResponseToApp"), DateTime.Now);
            result = available ? DesktopLanguage.Text("UiServerRespondedAndIsReady") : DesktopLanguage.Text("UiServerRespondedReadinessUnconfirmed");
        }
        catch (OperationCanceledException) when (notificationCancellation.IsCancellationRequested) { return; }
        catch (OperationCanceledException) { result = DesktopLanguage.Text("UiServerTimedOut"); }
        catch (HttpRequestException) { result = DesktopLanguage.Text("UiNoHttpsResponseCheckNetworkAddressAnd"); }
        catch (InvalidDataException) { result = DesktopLanguage.Text("UiCheckServerAddressAndCertificateSettings"); }
        finally
        {
            checkingServerConnection = false;
            CheckServerConnectionButton.IsEnabled = displayedServerConnection is not null;
        }
        if (ReferenceEquals(displayedServerConnection, connection))
            ServerConnectionCheckStatus.Text = string.Format(DesktopLanguage.Text("UiAppCheckAt"), DateTime.Now, result);
    }

    private DateTimeOffset serverMonitoringNext;
    private async Task PollServerMonitoringAsync()
    {
        if (!ready || SmokeMode || serverMonitoringBusy || backgroundBusy || DateTimeOffset.UtcNow < serverMonitoringNext) return;
        if (displayedServerConnection is not { } connection) return;
        serverMonitoringBusy=true;
        serverMonitoringNext=DateTimeOffset.UtcNow.AddSeconds(15);
        try
        {
            await new ServerMonitoringDispatcher(DesktopPaths.DataDirectory, ftpCredentials).PollAsync(notificationCancellation.Token);
            if (ReferenceEquals(displayedServerConnection, connection))
            {
                MonitoringSendFailedInWindow = false;
                ServerMonitoringStatus.Text = string.Format(DesktopLanguage.Text("UiLastSentByApp"), DateTime.Now);
            }
        }
        catch (OperationCanceledException) when (notificationCancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (ReferenceEquals(displayedServerConnection, connection))
            {
                MonitoringSendFailedInWindow = true;
                ServerMonitoringStatus.Text = DesktopLanguage.Text("UiCouldNotSendFromAppHistoryStored");
            }
        }
        finally { serverMonitoringBusy=false; }
    }
    private async Task ExportServerMonitoringForServiceAsync()
    {
        var path=Path.Combine(DesktopPaths.DataDirectory,"server-monitoring.json");
        if (!File.Exists(path)) return;
        var settings=System.Text.Json.JsonSerializer.Deserialize<ServerMonitoringSettings>(await File.ReadAllTextAsync(path))
            ?? throw new InvalidDataException(DesktopLanguage.Text("UiCouldNotReadMonitoringSettings"));
        await ftpCredentials.ExportForServiceAsync(settings.CredentialKey);
    }
    private async void ConnectServerMonitoring_Click(object sender,RoutedEventArgs e)
    {
        if (!ready || agentSettings is null) return;
        if (ConfigurationWorkInProgress || agentSettings.Mode == AgentMode.Managed && !RequireConfigurationIdle())
        { Status.Text = DesktopLanguage.Text("UiWaitForOperationsToFinishAndStop"); return; }
        using var lease = agentSettings.Mode == AgentMode.Managed ? AcquireEngineOrReport() : null;
        if (agentSettings.Mode == AgentMode.Managed && lease is null) return;
        changingAgentConfiguration = true; UpdateRunControls();
        try
        {
            if (new ServerMonitoringWindow(agentSettings.AgentId,ftpCredentials) { Owner=this }.ShowDialog()!=true) return;
            if (agentSettings.Mode == AgentMode.Managed)
            {
                configurationReady = false;
                var connection = await ServerMonitoringDispatcher.LoadSettingsAsync(DesktopPaths.DataDirectory);
                var updated = AgentModeTransition.Prepare(agentSettings, AgentMode.Managed, connection);
                await agentSettingsStore.SaveAsync(updated); agentSettings = updated;
                await LoadEffectiveJobsAsync(); await RefreshHistoryAsync();
            }
            await RefreshServerConnectionLabelAsync();
            serverMonitoringNext=DateTimeOffset.MinValue;
            ServerMonitoringStatus.Text=DesktopLanguage.Text("UiServerConnectedChooseAJobSourceAnd");
        }
        catch (Exception error) { Status.Text = (DesktopLanguage.Text("UiConnectionNeedsAttention") + " ") + error.Message + (" " + DesktopLanguage.Text("UiClickApplyModeAfterCorrectingSettings")); }
        finally { changingAgentConfiguration = false; UpdateRunControls(); }
    }
    private void DisconnectServerMonitoring_Click(object sender,RoutedEventArgs e)
    {
        if (ConfigurationWorkInProgress) { Status.Text = DesktopLanguage.Text("UiWaitForOperationsToFinishFirst"); return; }
        if (agentSettings?.Mode != AgentMode.Standalone)
        { Status.Text = DesktopLanguage.Text("UiSelectJobsOnThisComputerAndClick"); return; }
        try
        {
            File.Delete(Path.Combine(DesktopPaths.DataDirectory,"server-monitoring.json"));
            ShowServerConnection(null);
            ServerMonitoringStatus.Text=DesktopLanguage.Text("UiMonitoringDisabledRevokeAccessInTheServer");
        }
        catch (Exception error) { ServerMonitoringStatus.Text=error.Message; }
    }
}
