using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    internal Func<OpenFolderDialog, bool>? RecoveryKitExportFolderOverride { get; set; }
    internal Func<OpenFileDialog, bool>? RecoveryKitOpenFileOverride { get; set; }
    internal Action<ContextMenu>? RecoveryKitMenuOpened { get; set; }
    internal Action<RecoveryKitWindow>? RecoveryKitDialogOpened { get; set; }

    private void RecoveryKits_Click(object sender, RoutedEventArgs e)
    {
        if (!RecoveryKitsButton.IsEnabled) return;
        var menu = new ContextMenu { PlacementTarget = RecoveryKitsButton, Placement = PlacementMode.Bottom };
        var open = new MenuItem { Header = DesktopLanguage.Text("UiOpenKit") };
        open.Click += OpenRecoveryKit_Click;
        var create = new MenuItem { Header = DesktopLanguage.Text("UiSaveKitForSelectedBackup"), IsEnabled = RestoreFilesButton.IsEnabled };
        create.Click += ExportRecoveryKit_Click;
        menu.Items.Add(open);
        menu.Items.Add(create);
        RecoveryKitMenuOpened?.Invoke(menu);
        menu.IsOpen = true;
    }

    private async void ExportRecoveryKit_Click(object sender, RoutedEventArgs e)
    {
        if (!RestoreFilesButton.IsEnabled || Copies.SelectedItem is not BackupCopyRow row
            || RecoveryJobs.FirstOrDefault(job => job.Id == row.Record.JobId) is not { } job) return;
        var historical = ReadFormerStorage(row.Record, job);
        if (historical is not null)
        {
            if (MessageBox.Show(this, string.Format(DesktopLanguage.Text("UiReadArchivesFromPreviousLocationAsThe"), historical.DestinationDirectory),
                DesktopLanguage.Text("UiSaveKit"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
            job = historical;
        }
        var chain = copyRestoreChain;
        var records = copyRows.Select(copy => copy.Record).ToArray();
        var picker = new OpenFolderDialog { Title = DesktopLanguage.Text("UiSelectARecoveryKitFolder") };
        if (!(RecoveryKitExportFolderOverride?.Invoke(picker) ?? picker.ShowDialog(this) == true)) return;
        using var lease = AcquireEngineOrReport();
        if (lease is null) return;
        using var cancellation = new CancellationTokenSource();
        copyVerification = cancellation;
        UpdateRunControls();
        try
        {
            var progress = BeginCopyExportProgress();
            CopyVerificationStatus.Text = DesktopLanguage.Text("UiSavingAndVerifyingRecoveryArchives");
            var selectedCatalog = EffectiveCatalog;
            var mixed = (chain.Count == 0 || await Task.Run(() => FirstMissingLocalArchive(chain), cancellation.Token) is not null)
                && await Task.Run(() => TryMultiStorageChain(row.Record, job, records, checkLocalAvailability: true), cancellation.Token) is not null;
            var allowOtherDestinations = false;
            if (mixed || job.StorageJobs.Count > 1)
            {
                var decision = MessageBox.Show(this, mixed
                        ? DesktopLanguage.Text("UiTheKitRequiresAdditionalStorageLocationsAllow")
                        : DesktopLanguage.Text("UiIfAnArchiveIsUnavailableAllowReading"),
                    DesktopLanguage.Text("UiSaveKit"), mixed ? MessageBoxButton.OKCancel : MessageBoxButton.YesNoCancel, MessageBoxImage.Information);
                if (decision == MessageBoxResult.Cancel)
                {
                    CopyVerificationStatus.Text = DesktopLanguage.Text("UiKitSaveCanceled");
                    return;
                }
                allowOtherDestinations = decision is MessageBoxResult.Yes or MessageBoxResult.OK;
            }
            var path = await Task.Run(() => new FileRecoveryKit(backupStorage).ExportAsync(row.Record, job, selectedCatalog,
                picker.FolderName, allowOtherDestinations, cancellation.Token, progress));
            CopyVerificationStatus.Text = (DesktopLanguage.Text("UiKitSaved") + " ") + path + (row.Record.Backup.ArchivePasswordKey is null
                ? "" : DesktopLanguage.Text("UiRecoveryRequiresTheArchivePassword"));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { CopyVerificationStatus.Text = DesktopLanguage.Text("UiKitSaveCanceled"); }
        catch (Exception error)
        { CopyVerificationStatus.Text = (DesktopLanguage.Text("UiKitNotSaved") + " ") + error.Message; }
        finally { EndCopyExportProgress(); copyVerification = null; UpdateRunControls(); }
    }

    private async void OpenRecoveryKit_Click(object sender, RoutedEventArgs e)
    {
        if (!RecoveryKitsButton.IsEnabled) return;
        var picker = new OpenFileDialog { Title = DesktopLanguage.Text("UiOpenRecoveryKitManifest"),
            Filter = DesktopLanguage.Text("UiSpBackupKitManifestRecoveryJson"), CheckFileExists = true };
        if (!(RecoveryKitOpenFileOverride?.Invoke(picker) ?? picker.ShowDialog(this) == true)) return;
        var folder = Path.GetDirectoryName(picker.FileName);
        if (folder is null || !string.Equals(Path.GetFileName(picker.FileName), FileRecoveryKit.ManifestName, StringComparison.OrdinalIgnoreCase))
        {
            CopyVerificationStatus.Text = DesktopLanguage.Text("UiSelectRecoveryJsonFromTheKit");
            return;
        }
        using var lease = AcquireEngineOrReport();
        if (lease is null) return;
        using var cancellation = new CancellationTokenSource();
        copyVerification = cancellation;
        UpdateRunControls();
        try
        {
            var summary = await Task.Run(() => FileRecoveryKit.InspectAsync(folder, cancellation.Token));
            cancellation.Token.ThrowIfCancellationRequested();
            var dialog = new RecoveryKitWindow(summary) { Owner = this };
            RecoveryKitDialogOpened?.Invoke(dialog);
            if (dialog.ShowDialog() != true || dialog.RestoreParent is not { } parent) return;
            var progress = BeginFileRestoreProgress();
            var workRoot = EffectiveWorkDirectory;
            var result = await Task.Run(() => FileRecoveryKit.RestoreAsync(folder, parent, workRoot, dialog.ArchivePassword,
                cancellation.Token, progress));
            CopyVerificationStatus.Text = string.Format(DesktopLanguage.Text("UiFilesRestoredFromKitFolder"), result.Files, result.Directory)
                + (result.SkippedPaths is { Count: > 0 } skipped ? (" " + string.Format(DesktopLanguage.Text("UiFilesMissingCurrentVersions"), skipped.Count)) : "");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { CopyVerificationStatus.Text = DesktopLanguage.Text("UiKitRecoveryCanceled"); }
        catch (Exception error)
        { CopyVerificationStatus.Text = (DesktopLanguage.Text("UiCouldNotRestoreKit") + " ") + error.Message; }
        finally { EndCopyExportProgress(); copyVerification = null; UpdateRunControls(); }
    }
}
