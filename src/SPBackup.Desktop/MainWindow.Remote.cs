using System.IO;
using System.Windows;
using Microsoft.Win32;
using SPBackup.Core;
using SPBackup.Remote;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private RemoteGatewaySettings? remoteGatewaySettings;
    private readonly CancellationTokenSource hubShutdown = new();
    private Task? hubTask;
    private void StorageBridgeHelp_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Help", "storage-bridge.txt")) { UseShellExecute = true }); }
        catch { Status.Text = DesktopLanguage.Text("UiSeeHelpStorageBridgeTxtInThe"); }
    }
    private async Task InitializeRemoteHubAsync()
    {
        try
        {
            var path = Path.Combine(DesktopPaths.DataDirectory, "remote-hub.json");
            if (File.Exists(path))
            { var options = await RemoteConfiguration.ReadAsync<HubOptions>(path); options.Validate(); HubStatus.Text = options.Enabled ? (DesktopLanguage.Text("UiHubEnabledLocalPort") + " ") + options.Port + DesktopLanguage.Text("UiServeOverHttpsUsingCaddyIisOr") : DesktopLanguage.Text("UiHubDisabled"); }
        }
        catch { HubStatus.Text = DesktopLanguage.Text("UiCouldNotReadPublicHubSettings"); }
    }
    private void UpdateRemoteGatewayStatus()
    {
        if (RemoteGatewayStatus is not null) RemoteGatewayStatus.Text = remoteGatewaySettings is null ? DesktopLanguage.Text("UiGatewayDisconnectedImportClientPairingJsonFrom")
            : (DesktopLanguage.Text("UiWizardGatewayShort") + " ") + remoteGatewaySettings.GatewayId.ToString("N")[..8] + " · " + remoteGatewaySettings.Endpoint;
    }
    private async void RemoteGatewayImport_Click(object sender, RoutedEventArgs e)
    {
        if (!editorOpen || persisting) return;
        var file = new OpenFileDialog { Filter = DesktopLanguage.Text("UiGatewayConnectionJsonJson"), Title = DesktopLanguage.Text("UiConnectStorageGateway") };
        if (file.ShowDialog(this) != true) return;
        try
        {
            remoteGatewaySettings = await new WindowsRemoteGatewayConnections(DesktopPaths.DataDirectory).ImportAsync(file.FileName);
            Destination.Text = "remote"; EncryptArchive.IsChecked = true; ArchiveCopies.IsChecked = true;
            UpdateRemoteGatewayStatus(); EditorFieldChanged(sender, e);
            Status.Text = DesktopLanguage.Text("UiGatewayConnectedSetAnArchivePasswordKeep");
        }
        catch (Exception error) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, error); Status.Text = DesktopLanguage.Text("UiCouldNotImportGatewayConnectionCheckFile"); }
    }
    private async void HubImport_Click(object sender, RoutedEventArgs e)
    {
        var file = new OpenFileDialog { Filter = DesktopLanguage.Text("UiPublicHubSettingsJsonJson"), Title = DesktopLanguage.Text("UiImportHubJson2") };
        if (file.ShowDialog(this) != true) return;
        try
        {
            var options = await RemoteConfiguration.ReadAsync<HubOptions>(file.FileName); options.Validate();
            if (!options.Enabled) throw new InvalidDataException();
            var target = Path.Combine(DesktopPaths.DataDirectory, "remote-hub.json");
            if (File.Exists(target))
            {
                var existing = await RemoteConfiguration.ReadAsync<HubOptions>(target); existing.Validate();
                options = options with { Peers = existing.Peers.Concat(options.Peers).GroupBy(peer => peer.GatewayId).Select(group => group.Last()).ToArray() };
                options.Validate();
            }
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { await File.WriteAllTextAsync(temporary, System.Text.Json.JsonSerializer.Serialize(options, RemoteConfiguration.Json)); File.Move(temporary, target, true); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            HubStatus.Text = (DesktopLanguage.Text("UiHubEnabledOnLocalPort") + " ") + options.Port + DesktopLanguage.Text("UiPublishViaCaddyIisOrApacheWith");
        }
        catch (Exception error) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, error); HubStatus.Text = DesktopLanguage.Text("UiCouldNotImportPublicHubSettings"); }
    }
    private async void HubDisable_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = Path.Combine(DesktopPaths.DataDirectory, "remote-hub.json");
            var options = File.Exists(path) ? await RemoteConfiguration.ReadAsync<HubOptions>(path) : new HubOptions();
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { await File.WriteAllTextAsync(temporary, System.Text.Json.JsonSerializer.Serialize(options with { Enabled = false }, RemoteConfiguration.Json)); File.Move(temporary, path, true); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            HubStatus.Text = DesktopLanguage.Text("UiDisablingPublicHubGatewayConnectionsWillClose");
        }
        catch { HubStatus.Text = DesktopLanguage.Text("UiCouldNotDisableHubCheckProfileAccess"); }
    }
}
