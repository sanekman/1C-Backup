using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    internal Func<SaveFileDialog, bool?>? DiagnosticExportDialogOverride { get; set; }
    private async void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (!ExportDiagnosticsButton.IsEnabled) return;
        var dialog = new SaveFileDialog { Title = DesktopLanguage.Text("UiSaveDiagnosticsForAnalysis"), FileName = "SP-Backup-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip",
            DefaultExt = ".zip", Filter = DesktopLanguage.Text("UiDiagnosticsZipZipZip"), AddExtension = true, OverwritePrompt = false, CheckPathExists = true };
        if ((DiagnosticExportDialogOverride is null ? dialog.ShowDialog(this) : DiagnosticExportDialogOverride(dialog)) != true) return;
        jobFileTransfer = true; UpdateRunControls();
        DiagnosticsStatus.Text = Status.Text = DesktopLanguage.Text("UiCollectingLogsAndApplicationDetailsBackupsAnd");
        try
        {
            // Freeze only the saved plan; never export the editor or raw agent settings.
            var snapshot = DiagnosticWindowSnapshot.Capture(jobs, agentSettings?.Mode, managedRevision,
                configurationReady, schedulerCancellation is not null, activeJobId);
            var result = await Task.Run(() => new DiagnosticBundle(DesktopPaths.DataDirectory, ApplicationBuildInfo.Version,
                ApplicationBuildInfo.Revision, snapshot).ExportAsync(dialog.FileName));
            DiagnosticsStatus.Text = string.Format(DesktopLanguage.Text("UiDiagnosticsSavedEventsLogFilesRunsSend"), result.Path, result.Events, result.LogFiles, result.Runs)
                + (result.Skipped > 0 ? (" " + string.Format(DesktopLanguage.Text("UiSkippedUnavailableOrIncompleteRecords"), result.Skipped)) : "")
                + (result.LogFiles == 0 ? (" " + DesktopLanguage.Text("UiNoLogsLoggingStatusIncludedInZip")) : "");
            Status.Text = DesktopLanguage.Text("UiDiagnosticsReadySendTheZipWithThe");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.DiagnosticExportFailed, DiagnosticLevel.Error, ex);
            DiagnosticsStatus.Text = Status.Text = (DesktopLanguage.Text("UiCouldNotSaveDiagnostics") + " ") + ex.Message;
        }
        finally { jobFileTransfer = false; UpdateRunControls(); }
    }
    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = Path.Combine(DesktopPaths.DataDirectory, "logs");
            if (!Directory.Exists(path)) { DiagnosticsStatus.Text = DesktopLanguage.Text("UiLogFolderNotCreatedYetSaveDiagnostics"); return; }
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = '"' + path + '"', UseShellExecute = true });
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); DiagnosticsStatus.Text = (DesktopLanguage.Text("UiCouldNotOpenLogs") + " ") + ex.Message; }
    }
}
