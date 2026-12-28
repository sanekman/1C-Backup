using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    internal Func<SaveFileDialog, bool?>? ReadinessReportExportDialogOverride { get; set; }

    private string ReadinessReportText() => ApplicationBuildInfo.SupportText + "\n\n"
        + StorageCheckResults.Header + "\n" + ReadinessReportState.Text + "\n\n" + StorageCheckDetails.Text
        + ("\n\n" + DesktopLanguage.Text("UiReportContainsPathsAndTheBackupAccount") + "\n");

    private void CopyReadinessReport_Click(object sender, RoutedEventArgs e)
    {
        if (!CopyReadinessReportButton.IsEnabled) return;
        try
        {
            Clipboard.SetText(ReadinessReportText());
            ReadinessReportActionStatus.Text = DesktopLanguage.Text("UiReportCopiedReviewPathsAndUsernameBefore");
        }
        catch (ExternalException)
        { ReadinessReportActionStatus.Text = DesktopLanguage.Text("UiClipboardBusyRetryOrSelectTheReport"); }
    }

    private async void SaveReadinessReport_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveReadinessReportButton.IsEnabled) return;
        var text = ReadinessReportText();
        var dialog = new SaveFileDialog { Title = DesktopLanguage.Text("UiSaveVerificationReport"), FileName = "SP-Backup-check-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt",
            Filter = DesktopLanguage.Text("UiTextReportTxtTxt"), DefaultExt = ".txt", AddExtension = true,
            OverwritePrompt = false, CheckPathExists = true };
        if ((ReadinessReportExportDialogOverride is null ? dialog.ShowDialog(this) : ReadinessReportExportDialogOverride(dialog)) != true) return;
        jobFileTransfer = true; UpdateRunControls();
        try
        {
            var target = Path.GetFullPath(dialog.FileName);
            var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(DesktopPaths.DataDirectory)) + Path.DirectorySeparatorChar;
            if (target.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(DesktopLanguage.Text("UiSelectAFolderOutsideTheApplicationProfile"));
            await ReadinessReportFile.SaveNewAsync(target, text);
            ReadinessReportActionStatus.Text = (DesktopLanguage.Text("UiReportSaved") + " ") + target + DesktopLanguage.Text("UiReviewContentsBeforeSharing");
        }
        catch (IOException ex) when (File.Exists(dialog.FileName))
        { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Warning, ex); ReadinessReportActionStatus.Text = DesktopLanguage.Text("UiFileAlreadyExistsChooseAnotherNameExisting"); }
        catch (Exception ex)
        { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); ReadinessReportActionStatus.Text = (DesktopLanguage.Text("UiCouldNotSaveReport") + " ") + ex.Message; }
        finally { jobFileTransfer = false; UpdateRunControls(); }
    }

    private void ClearReadinessReport_Click(object sender, RoutedEventArgs e)
    {
        if (!ClearReadinessReportButton.IsEnabled) return;
        readinessKind = null; readinessOutcome = null;
        storageCheckJobId = null; readinessJobFingerprint = null; readinessReportStale = false;
        StorageCheckDetails.Clear(); StorageCheckResults.IsExpanded = false;
        ReadinessReportState.Text = ReadinessReportActionStatus.Text = "";
        Status.Text = DesktopLanguage.Text("UiReportClearedJobsHistoryAndBackupsRetained");
        UpdateRunControls();
    }
}
