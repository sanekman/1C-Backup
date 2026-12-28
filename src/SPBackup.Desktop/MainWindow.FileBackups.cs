using System.IO;
using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private static string FileSnapshotDetails(FileBackupSnapshot? snapshot) => snapshot is null ? "" :
        (snapshot.IsIncomplete ? (DesktopLanguage.Text("UiIncompleteBackupSomeCurrentFilesWereSkipped2") + "\n") : "")
        + (snapshot.IsFull
        ? (DesktopLanguage.Text("UiFullFileBackupThisArchiveAloneIs") + "\n")
        : (string.Format(DesktopLanguage.Text("UiIncrementalFileBackupRecoveryRequiresTheFull"), snapshot.Depth + 1) + "\n"));
    private DayOfWeek? SelectedFullBackupDay => FullBackupDayPicker?.SelectedValue is int day && day is >= 0 and <= 6 ? (DayOfWeek)day : null;
    private string FullBackupPlanDescription => SelectedFullBackupDay is null
        ? DesktopLanguage.Text("UiWizardChainLimit") + FullBackupEvery.Text.Trim() + DesktopLanguage.Text("UiWizardArchives")
        : DesktopLanguage.Text("UiWizardDayFull") + ((KeyValuePair<int, string>)FullBackupDayPicker.SelectedItem).Value
            + DesktopLanguage.Text("UiWizardDayRule");
    private void FileBackupMode_Changed(object sender, SelectionChangedEventArgs e) => UpdateFileBackupControls();
    private void UpdateFileBackupControls()
    {
        if (FileIncrementalOptions is null || FileBackupModePicker is null) return;
        FileIncrementalOptions.Visibility = FileBackupModePicker.SelectedValue is FileBackupMode.Incremental ? Visibility.Visible : Visibility.Collapsed;
        if (FullBackupDayOptions is not null) FullBackupDayOptions.Visibility = FileIncrementalOptions.Visibility;
        if (FullBackupEvery is not null) FullBackupEvery.IsEnabled = SelectedFullBackupDay is null;
        if (WizardHeading is null || WizardHint is null || JobEditor is null) return;
        var compactSource = wizardStep == 0 && Kind.SelectedItem is DatabaseKind.FilesAndFolders or DatabaseKind.WebDav;
        WizardHeading.Visibility = compactSource ? Visibility.Collapsed : Visibility.Visible;
        WizardHint.Margin = new Thickness(0, 6, 0, compactSource || wizardStep == 3 ? 8 : 16);
        JobEditor.Margin = new Thickness(20, compactSource || wizardStep == 3 ? 8 : 16, 20, compactSource || wizardStep == 3 ? 8 : 16);
    }
    private async void RestoreFiles_Click(object sender, RoutedEventArgs e)
        => await ShowRestoreCopyAsync(files: true);

    internal async Task RestoreSelectedFilesAsync(string parentDirectory, string? passwordOverride = null,
        IReadOnlyCollection<string>? selectedPaths = null, bool allowOtherDestinations = false, BackupJob? historicalJob = null)
    {
        if (!RestoreFilesButton.IsEnabled || Copies.SelectedItem is not BackupCopyRow row) return;
        var job = historicalJob ?? RecoveryJobs.FirstOrDefault(job => job.Id == row.Record.JobId);
        if (job is null)
        {
            CopyVerificationStatus.Text = DesktopLanguage.Text("UiJobSettingsUnavailableRefreshBackups");
            return;
        }
        using var lease = AcquireEngineOrReport(); if (lease is null) { CopyVerificationStatus.Text = Status.Text; return; }
        using var cancellation = new CancellationTokenSource(); copyVerification = cancellation; UpdateRunControls();
        CopyVerificationStatus.Text = Status.Text = DesktopLanguage.Text("UiVerifyingTheChainAndRestoringToA");
        var progress = BeginFileRestoreProgress();
        try
        {
            var result = await Task.Run(() => new FileBackupRestorer(backupStorage, EffectiveCatalog, EffectiveWorkDirectory, new WindowsArchivePasswordStore())
                .RestoreAsync(row.Record, job, parentDirectory, cancellation.Token, passwordOverride, progress, selectedPaths, allowOtherDestinations));
            CopyVerificationStatus.Text = string.Format(DesktopLanguage.Text("UiFilesRestoredArchivesInChainFolder"), result.Files, result.Archives, result.Directory);
            Status.Text = string.Format(DesktopLanguage.Text("UiRestoredToANewFolderFilesArchives"), result.Files, result.Archives);
            if (result.SkippedPaths is { Count: > 0 } skipped)
            {
                CopyVerificationStatus.Text += ("\n" + DesktopLanguage.Text("UiWarningIncompleteBackupCurrentVersionsUnavailable") + " ") + string.Join(", ", skipped.Take(100))
                    + DesktopLanguage.Text("UiEarlierVersionsWereRestoredWhereAvailableIn");
                Status.Text += (" " + DesktopLanguage.Text("UiWarningSourceBackupIncomplete"));
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { CopyVerificationStatus.Text = Status.Text = DesktopLanguage.Text("UiRecoveryCanceledSourceDataAndBackupsRetained"); }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); CopyVerificationStatus.Text = Status.Text = (DesktopLanguage.Text("UiCouldNotRestoreFiles") + " ") + ex.Message; }
        finally { EndCopyExportProgress(); copyVerification = null; UpdateRunControls(); }
    }

    internal Action<FileRestoreProgress>? FileRestoreProgressObserved { get; set; }
    private IProgress<FileRestoreProgress> BeginFileRestoreProgress()
    {
        BeginCopyExportProgress();
        var generation = exportProgressGeneration;
        latestFileRestoreProgress = new(FileRestorePhase.PreparingArchive, 0, 0, 0, 0);
        RenderCopyExportProgress();
        return new Progress<FileRestoreProgress>(value =>
        {
            if (generation != exportProgressGeneration) return;
            latestFileRestoreProgress = value; RenderCopyExportProgress(); FileRestoreProgressObserved?.Invoke(value);
        });
    }
    private void RenderFileRestoreProgress(FileRestoreProgress value)
    {
        var time = exportClock.Elapsed.TotalHours >= 1 ? exportClock.Elapsed.ToString(@"h\:mm\:ss") : exportClock.Elapsed.ToString(@"mm\:ss");
        var phase = value.Phase switch
        {
            FileRestorePhase.TransferringArchive => DesktopLanguage.Text("UiRetrievingArchive"),
            FileRestorePhase.VerifyingArchive => DesktopLanguage.Text("UiCheckingArchiveSha256"),
            FileRestorePhase.ApplyingSnapshot => DesktopLanguage.Text("UiAssemblingFiles"),
            FileRestorePhase.VerifyingFiles => DesktopLanguage.Text("UiFinalFileVerification"),
            FileRestorePhase.Publishing => DesktopLanguage.Text("UiSavingCompletedFolder"),
            FileRestorePhase.Completed => DesktopLanguage.Text("UiFilesRestored"),
            _ => DesktopLanguage.Text("UiConnectingToStorage")
        };
        var filePhase = value.Phase is FileRestorePhase.ApplyingSnapshot or FileRestorePhase.VerifyingFiles;
        var bytesPhase = value.Phase is FileRestorePhase.TransferringArchive or FileRestorePhase.VerifyingArchive;
        var units = bytesPhase ? string.Format(DesktopLanguage.Text("UiOf2"), ExportSize(value.Completed), ExportSize(value.Total))
            : filePhase ? string.Format(DesktopLanguage.Text("UiFilesOf"), value.Completed, value.Total) : "";
        var cancelled = copyVerification?.IsCancellationRequested == true;
        CopyExportProgressLabel.Text = cancelled ? (DesktopLanguage.Text("UiCancelingRecoveryAndRemovingTemporaryFiles") + " ") + time
            : phase + (value.Archives > 0 ? (" " + string.Format(DesktopLanguage.Text("UiArchiveOf"), value.ArchiveNumber, value.Archives)) : "")
                + (units.Length > 0 ? " · " + units : "") + " · " + time;
        CopyExportProgressBar.IsIndeterminate = cancelled || value.Total == 0 || !bytesPhase && !filePhase;
        CopyExportProgressBar.Value = value.Total == 0 ? 0 : Math.Clamp((double)value.Completed / value.Total, 0, 1);
    }
}
