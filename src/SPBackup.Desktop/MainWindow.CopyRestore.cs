using System.IO;
using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private IReadOnlyList<BackupRecord> copyRestoreChain = [];
    private string? copyRestoreChainError;
    private bool preparingCopyRestore;
    internal Action<RestoreCopyWindow>? CopyRestoreDialogOpened { get; set; }

    private void UpdateCopyRestoreChain(BackupCopyRow? row)
    {
        copyRestoreChain = [];
        copyRestoreChainError = null;
        CopyRestoreReadiness.Visibility = row?.Record.Backup.FileSnapshot is not null ? Visibility.Visible : Visibility.Collapsed;
        CopyRestoreReadiness.Text = "";
        if (row?.Record.Backup.FileSnapshot is null) return;
        try
        {
            copyRestoreChain = FileBackupChains.Resolve(row.Record, copyRows.Select(copy => copy.Record));
            CopyRestoreReadiness.Text = string.Format(DesktopLanguage.Text("UiAllArchivesFoundInCatalogClickVerify"), copyRestoreChain.Count);
        }
        catch (InvalidDataException error)
        {
            copyRestoreChainError = error.Message;
            CopyRestoreReadiness.Text = (DesktopLanguage.Text("UiChainUnavailable") + " ") + error.Message;
            if (RecoveryJobs.FirstOrDefault(job => job.Id == row.Record.JobId) is { } job
                && TryMultiStorageChain(row.Record, job, copyRows.Select(copy => copy.Record)) is not null)
            {
                copyRestoreChainError = null;
                CopyRestoreReadiness.Text = DesktopLanguage.Text("UiRecoveryCanCombineArchivesFromSeveralLocations");
            }
        }
    }

    private async Task ShowRestoreCopyAsync(bool files)
    {
        if (!(files ? RestoreFilesButton.IsEnabled : ExtractOneCButton.IsEnabled) || Copies.SelectedItem is not BackupCopyRow row) return;
        var chain = files ? copyRestoreChain : new[] { row.Record };
        var job = files ? RecoveryJobs.FirstOrDefault(job => job.Id == row.Record.JobId) : null;
        var historical = job is null ? null : ReadFormerStorage(row.Record, job);
        if (historical is not null)
        {
            var message = (DesktopLanguage.Text("UiThisBackupIsInAPreviousLocation") + "\n") + historical.DestinationDirectory
                + ("\n\n" + DesktopLanguage.Text("UiSpBackupWillReadArchivesAsThe"));
            if (MessageBox.Show(this, message, DesktopLanguage.Text("UiOpenPreviousLocation"), MessageBoxButton.OKCancel, MessageBoxImage.Information)
                != MessageBoxResult.OK) return;
            job = historical;
        }
        IReadOnlyList<BackupRecord>? alternate = null;
        var original = RecoveryJobs.FirstOrDefault(j => j.Id == row.Record.JobId);
        if (original is null) return;
        long? workFree = null;
        var size = row.Record.Backup.RestoredBytes;
        preparingCopyRestore = true;
        UpdateRunControls();
        try
        {
            var records = files ? copyRows.Select(copy => copy.Record).ToArray() : [];
            var missing = await Task.Run(() => FirstMissingLocalArchive(chain));
            if (files)
            {
                var work = job?.TemporaryDirectory ?? EffectiveWorkDirectory;
                workFree = await Task.Run(() => BackupDiskSpace.AvailableBytes(work));
            }
            else if (missing is null)
                size = await Task.Run(() => OneCArchiveExtractor.ReadSizeAsync(row.Record, original));
            if (job is not null && (missing is not null || chain.Count == 0))
                alternate = await Task.Run(() => TryMultiStorageChain(row.Record, job, records, checkLocalAvailability: true));
            if (!CopiesView.IsVisible || Copies.SelectedItem is not BackupCopyRow current || current.Record != row.Record) return;
            if ((missing is not null || chain.Count == 0) && alternate is null)
            {
                CopyVerificationStatus.Text = missing is null ? DesktopLanguage.Text("UiCannotRestoreSomeChainArchivesAreMissing")
                    : (DesktopLanguage.Text("UiCannotRestoreMissingArchive") + " ") + missing;
                return;
            }
        }
        catch (Exception error)
        {
            CopyVerificationStatus.Text = (DesktopLanguage.Text("UiCouldNotPrepareRecovery") + " ") + error.Message;
            return;
        }
        finally
        {
            preparingCopyRestore = false;
            UpdateRunControls();
        }
        if (!(files ? RestoreFilesButton.IsEnabled : ExtractOneCButton.IsEnabled)) return;
        var dialog = new RestoreCopyWindow(row, files, alternate?.Count ?? chain.Count,
            alternate?.Select(record => record.StorageIdentity).Distinct().Count() ?? 0,
            canReadOtherDestinations: job?.StorageJobs.Count > 1,
            requireOtherDestinations: alternate is not null) { Owner = this };
        if (job is not null)
        {
            var restorer = new FileBackupRestorer(backupStorage, EffectiveCatalog, EffectiveWorkDirectory, new WindowsArchivePasswordStore());
            dialog.ReadContents = async (password, useOtherDestinations, verifyChain, token) =>
            {
                using var lease = AcquireEngineOrReport();
                if (lease is null) throw new InvalidOperationException(Status.Text);
                var selected = dialog.SelectedPaths;
                return await Task.Run(() => restorer.InspectAsync(row.Record, job, token, password, useOtherDestinations, verifyChain, selected), token);
            };
        }
        var choices = Copies.Items.OfType<BackupCopyRow>().Where(copy => copy.Record.JobId == row.Record.JobId &&
            (files ? copy.Record.Backup.FileSnapshot?.SourceIdentity == row.Record.Backup.FileSnapshot!.SourceIdentity :
                CanExtractCopy(copy.Record, original)));
        dialog.SetPlan(row, choices, alternate ?? chain, size, workFree, files, job?.TemporaryDirectory ?? EffectiveWorkDirectory);
        CopyRestoreDialogOpened?.Invoke(dialog);
        var accepted = dialog.ShowDialog();
        if (dialog.RequestedPoint is { } point && Copies.Items.Contains(point))
        {
            Copies.SelectedItem = point;
            Copies.ScrollIntoView(point);
            if (files && copyRestoreChainError is not null) CopyVerificationStatus.Text = copyRestoreChainError;
            else await ShowRestoreCopyAsync(files);
            return;
        }
        if (accepted != true || dialog.ParentDirectory is not { } parent
            || Copies.SelectedItem is not BackupCopyRow selected || selected.Record != row.Record) return;
        if (files) await RestoreSelectedFilesAsync(parent, dialog.PasswordOverride, dialog.SelectedPaths, dialog.UseOtherDestinations, historical);
        else await ExtractSelectedCopyAsync(parent, dialog.PasswordOverride);
    }

    private static BackupJob? ReadFormerStorage(BackupRecord point, BackupJob job)
    {
        try { return HistoricalFileCopy.CreateReadJob(point, job); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or NotSupportedException) { return null; }
    }

    private static IReadOnlyList<BackupRecord>? TryMultiStorageChain(BackupRecord point, BackupJob job,
        IEnumerable<BackupRecord> records, bool checkLocalAvailability = false)
    {
        try
        {
            var chain = FileBackupChains.ResolveAcrossStorages(point, job, records, checkLocalAvailability);
            return chain.Any(record => record.StorageIdentity != point.StorageIdentity)
                && (!checkLocalAvailability || FirstMissingLocalArchive(chain) is null) ? chain : null;
        }
        catch (InvalidDataException) { return null; }
    }

    private static string? FirstMissingLocalArchive(IReadOnlyList<BackupRecord> chain)
    {
        foreach (var record in chain)
        {
            var path = record.Backup.Location;
            if (!record.StorageIdentity.StartsWith("LocalDirectory:", StringComparison.Ordinal)
                || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            try { if (File.GetAttributes(path).HasFlag(FileAttributes.Directory)) return path; }
            catch (FileNotFoundException) { return path; }
            catch (DirectoryNotFoundException) { return path; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { /* The restore operation reports errors from opening and validating the archive. */ }
        }
        return null;
    }
}
