using System.IO;
using System.Windows;
using Microsoft.Win32;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    internal Func<SaveFileDialog, bool?>? CopyExportDialogOverride { get; set; }

    private async void ExportCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!ExportCopyButton.IsEnabled || Copies.SelectedItem is not BackupCopyRow row) return;
        var job = RecoveryJobs.FirstOrDefault(job => job.Id == row.Record.JobId);
        if (job is null) { CopyVerificationStatus.Text = DesktopLanguage.Text("UiJobSettingsUnavailableCannotSaveBackup"); return; }
        try
        {
            BackupCopyVerifier.GetStorageJob(row.Record, job);
            var name = row.Record.Backup.OriginalFileName ?? (row.StorageCategory == "ftp" && Uri.TryCreate(row.Location, UriKind.Absolute, out var uri)
                ? Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath)) : Path.GetFileName(row.Location));
            var dialog = new SaveFileDialog { Title = row.Record.Backup.FileSnapshot is { IsFull: false }
                ? DesktopLanguage.Text("UiSaveIncrementalArchiveRecoveryRequiresTheFull") : DesktopLanguage.Text("UiSaveBackupToThisComputer"), FileName = name,
                Filter = DesktopLanguage.Text("UiAllFiles"), DefaultExt = Path.GetExtension(name), AddExtension = true, OverwritePrompt = false, CheckPathExists = true };
            var chosen = CopyExportDialogOverride is null ? dialog.ShowDialog(this) : CopyExportDialogOverride(dialog);
            if (chosen != true) return;
            using var lease = AcquireEngineOrReport();
            if (lease is null) { CopyVerificationStatus.Text = Status.Text; return; }
            using var cancellation = new CancellationTokenSource();
            copyVerification = cancellation;
            UpdateRunControls();
            var progress = BeginCopyExportProgress();
            CopyVerificationStatus.Text = Status.Text = (DesktopLanguage.Text("UiSavingAndVerifyingSizeAndSha256") + " ") + row.DisplayLocation;
            try
            {
                var exported = await Task.Run(() => new BackupCopyExporter(backupStorage).ExportAsync(row.Record, job,
                    dialog.FileName, cancellation.Token, progress));
                CopyVerificationStatus.Text = (DesktopLanguage.Text("UiBackupSavedSizeAndSha256Match") + " ") + exported.Path
                    + (row.Record.Backup.ArchivePasswordKey is not null ? DesktopLanguage.Text("UiArchiveRemainsEncryptedPasswordRequiredForExtraction") : "")
                    + (row.Record.Backup.FileSnapshot is { IsFull: false } snapshot
                        ? string.Format(DesktopLanguage.Text("UiIncrementalArchiveRecoveryRequiresTheFullChain"), snapshot.Depth + 1)
                        : row.Record.Backup.FileSnapshot is not null ? DesktopLanguage.Text("UiClickRestoreFilesToCheckContents")
                        : DesktopLanguage.Text("UiTestDatabaseRecoverySeparately"));
                Status.Text = (DesktopLanguage.Text("UiBackupSaved") + " ") + exported.Path;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            { CopyVerificationStatus.Text = Status.Text = DesktopLanguage.Text("UiSaveCanceledNoFinalFileCreated"); }
            catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); CopyVerificationStatus.Text = Status.Text = (DesktopLanguage.Text("UiBackupNotSaved") + " ") + ex.Message; }
            finally { EndCopyExportProgress(); copyVerification = null; UpdateRunControls(); }
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); CopyVerificationStatus.Text = Status.Text = (DesktopLanguage.Text("UiBackupNotSaved") + " ") + ex.Message; }
    }
}
