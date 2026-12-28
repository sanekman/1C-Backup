using System.IO;
using System.Windows;
using Microsoft.Win32;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private bool jobFileTransfer;
    internal Func<SaveFileDialog, bool?>? JobExportDialogOverride { get; set; }
    internal Func<OpenFileDialog, bool?>? JobImportDialogOverride { get; set; }

    private async void ExportJobSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!ExportJobSettingsMenuItem.IsEnabled || Jobs.SelectedItem is not BackupJob job) return;
        var dialog = new SaveFileDialog { Title = DesktopLanguage.Text("UiSaveJobSettings"), FileName = "backup-job.json",
            DefaultExt = ".json", Filter = DesktopLanguage.Text("UiJobSettingsJsonJson"), AddExtension = true, OverwritePrompt = false, CheckPathExists = true };
        if ((JobExportDialogOverride is null ? dialog.ShowDialog(this) : JobExportDialogOverride(dialog)) != true) return;
        jobFileTransfer = true; UpdateRunControls();
        Status.Text = DesktopLanguage.Text("UiSavingJobSettings");
        try
        {
            var profile = Path.GetFullPath(DesktopPaths.DataDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(dialog.FileName).StartsWith(profile, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(DesktopLanguage.Text("UiSelectAFolderOutsideTheApplicationProfile"));
            await Task.Run(() => BackupJobTransfer.ExportAsync(job, dialog.FileName));
            Status.Text = (DesktopLanguage.Text("UiSettingsSaved") + " ") + dialog.FileName + DesktopLanguage.Text("UiPasswordsAreExcludedReEnterThemOn");
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotSaveJobSettings") + " ") + ex.Message; }
        finally { jobFileTransfer = false; UpdateRunControls(); }
    }

    private async void ImportJobSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!ImportJobSettingsMenuItem.IsEnabled) return;
        var dialog = new OpenFileDialog { Title = DesktopLanguage.Text("UiLoadJobSettings"), Filter = DesktopLanguage.Text("UiJobSettingsJsonJson"), CheckFileExists = true };
        if ((JobImportDialogOverride is null ? dialog.ShowDialog(this) : JobImportDialogOverride(dialog)) != true) return;
        jobFileTransfer = true; UpdateRunControls();
        Status.Text = DesktopLanguage.Text("UiReadingJobSettings");
        try
        {
            var imported = await Task.Run(() => BackupJobTransfer.ImportAsync(dialog.FileName));
            // A file from elsewhere cannot authorize sending an existing NAS secret.
            imported = imported with {
                NetworkShare = imported.NetworkShare is { } network ? network with { CredentialKey = "" } : null,
                AdditionalDestinations = imported.AdditionalDestinations?.Select(d => d with {
                    NetworkShare = d.NetworkShare is { } extra ? extra with { CredentialKey = "" } : null }).ToArray() };
            var requiresPostgreSqlPassword = imported.Kind == DatabaseKind.PostgreSql && imported.PostgreSql?.CredentialKey is not null;
            // An imported file cannot authorize reusing an infobase password for its selected path.
            if (imported.Kind==DatabaseKind.OneCFile && imported.OneC?.CredentialKey is not null)
                imported=imported with { OneC=imported.OneC with { CredentialKey=null } };
            if (requiresPostgreSqlPassword && imported.PostgreSql is { } pg)
            {
                var known = jobs.Any(local => local.Kind == DatabaseKind.PostgreSql && local.PostgreSql is { } trusted
                    && trusted.CredentialKey == pg.CredentialKey && trusted.Port == pg.Port
                    && string.Equals(trusted.Host.Trim(), pg.Host.Trim(), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(trusted.Username, pg.Username, StringComparison.Ordinal));
                var available = false;
                if (known)
                {
                    try { var credential = await new WindowsPostgreSqlCredentialStore().GetAsync(pg.CredentialKey!);
                        available = credential.UserName == pg.Username; }
                    catch { /* Ask for a new password instead of using an unavailable binding. */ }
                }
                if (!available) imported = imported with { PostgreSql = pg with { CredentialKey = null } };
            }
            var passwordUnavailable = false;
            if (imported.ArchivePasswordKey is not null)
            {
                try { await new WindowsArchivePasswordStore().GetAsync(imported.ArchivePasswordKey); }
                catch { passwordUnavailable = true; }
            }
            if (imported.Kind == DatabaseKind.WebDav && imported.WebDav is { } dav)
            {
                var address = WebDavAddress(imported.Source);
                var known = address is not null && jobs.Any(local => local.Kind == DatabaseKind.WebDav
                    && local.WebDav?.CredentialKey == dav.CredentialKey && WebDavAddress(local.Source) == address);
                var available = false;
                if (known)
                {
                    try { await new WindowsWebDavCredentialStore().GetAsync(dav.CredentialKey); available = true; }
                    catch { /* The saved entry is unavailable on this computer. */ }
                }
                if (!available) imported = imported with { WebDav = dav with { CredentialKey = "" } };
            }
            if (imported.SqlServer is { Authentication: SqlServerAuthentication.SqlServer } sql)
            {
                // An imported reference is not permission to send an existing secret to a new server.
                var knownServer = jobs.Any(local => local.Kind == DatabaseKind.SqlServer
                    && local.SqlServer is { Authentication: SqlServerAuthentication.SqlServer } trusted
                    && trusted.CredentialKey == sql.CredentialKey
                    && string.Equals(trusted.Server.Trim(), sql.Server.Trim(), StringComparison.OrdinalIgnoreCase));
                var available = false;
                if (knownServer)
                {
                    try { await new WindowsSqlServerCredentialStore().GetAsync(sql.CredentialKey!); available = true; }
                    catch { /* Enter the password again instead of accepting an unavailable binding. */ }
                }
                if (!available) imported = imported with { SqlServer = sql with { CredentialKey = null } };
            }
            selectionBeforeEdit = Jobs.SelectedItem as BackupJob;
            LoadJobEditor(imported);
            if (requiresPostgreSqlPassword) PgAuthenticationPicker.SelectedIndex = 0;
            editingId = null;
            var name = imported.Name + (" " + DesktopLanguage.Text("UiImport"));
            var suffix = 2;
            while (jobs.Any(job => string.Equals(job.Name, name, StringComparison.OrdinalIgnoreCase)))
                name = imported.Name + (" " + DesktopLanguage.Text("UiImport") + " ") + suffix++;
            JobName.Text = name; Enabled.IsChecked = false;
            if (passwordUnavailable)
            {
                archivePasswordKey = null;
                EncryptArchive.IsChecked = true;
                UpdateArchivePasswordStatus();
            }
            OpenEditor(NewTaskOptionsButton);
            WizardHint.Text = DesktopLanguage.Text("UiSettingsLoadedIntoANewUnsavedJob")
                + (passwordUnavailable ? (" " + DesktopLanguage.Text("UiArchivePasswordUnavailableSetItAgainUnder")) : "");
            Status.Text = DesktopLanguage.Text("UiReviewTheImportedJobInTheWizard");
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotLoadJobSettings") + " ") + ex.Message; }
        finally { jobFileTransfer = false; UpdateRunControls(); }
    }
}
