using System.IO;
using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

internal static partial class DesktopSmoke
{
    private static async Task VerifyFtpCredentialDraftsAsync(MainWindow window, Action<string> screenshot)
    {
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        void Click(string name)
        {
            var button = Control<Button>(name); button.BringIntoView(); window.UpdateLayout();
            Require(button.IsVisible && button.IsEnabled, "FTP action unavailable: " + name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.UpdateLayout();
        }
        var credentials = new WindowsFtpCredentialStore();
        var keys = new List<string>();
        string? expectedLogin = null;
        var value = "FTP original fixture secret"; var cancel = false;
        void Fill(FtpCredentialsWindow dialog)
        {
            keys.Add(dialog.CredentialKey);
            dialog.Loaded += (_, _) => dialog.Dispatcher.BeginInvoke(() => {
                if (expectedLogin is not null)
                {
                    Require(dialog.Username.Text == expectedLogin, "Existing FTP login was not offered for the same server.");
                    Require(dialog.Password.Password.Length == 0, "A stored password was prefilled.");
                }
                if (cancel) { dialog.DialogResult = false; return; }
                ((TextBox)dialog.FindName("Username")).Text = "ftp-fixture";
                ((PasswordBox)dialog.FindName("Password")).Password = value;
                dialog.UpdateLayout();
                var save = (Button)dialog.FindName("CredentialSaveButton");
                Require(save.TransformToAncestor(dialog).Transform(new Point(0, save.ActualHeight)).Y <= dialog.ActualHeight,
                    "FTP credential Save button is outside its dialog.");
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
        }
        var archiveKeys = new List<string>(); var archiveStore = new WindowsArchivePasswordStore();
        const string archiveOriginal = "Archive original fixture password";
        var archiveValue = archiveOriginal; var cancelArchive = false;
        void FillArchive(ArchivePasswordWindow dialog)
        {
            dialog.Loaded += (_, _) => dialog.Dispatcher.BeginInvoke(() => {
                if (cancelArchive) { dialog.DialogResult = false; return; }
                ((PasswordBox)dialog.FindName("Password")).Password = archiveValue;
                ((PasswordBox)dialog.FindName("Confirmation")).Password = archiveValue;
                ((Button)dialog.FindName("ApplyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(dialog.NewKey is not null, "Archive password dialog did not save.");
                archiveKeys.Add(dialog.NewKey!);
            });
        }
        var path = Path.Combine(DesktopPaths.DataDirectory, "jobs.json");
        try
        {
            window.FtpCredentialsDialogOpened = Fill;
            window.ArchivePasswordDialogOpened = FillArchive;
            window.LanguagePicker.SelectedValue = "en";
            DesktopLanguage.Initialize();
            Require(DesktopLanguage.Preference == "en" && window.HistorySummary.Text.StartsWith("Showing"),
                "English history and language preference were not restored.");
            Click("JobsNavigation"); Click("NewJobButton");
            Control<ComboBox>("Kind").SelectedItem = DatabaseKind.FilesAndFolders;
            Control<TextBox>("JobName").Text = "FTP credential draft fixture";
            Control<TextBox>("Source").Text = DesktopPaths.DataDirectory;
            Click("NextStepButton");
            Control<ComboBox>("Storage").SelectedValue = StorageKind.Ftp;
            Control<TextBox>("Destination").Text = "/copies";
            window.LanguagePicker.SelectedValue = "ru";
            window.LanguagePicker.SelectedValue = "en";
            Require(window.Storage.SelectedValue is StorageKind.Ftp && window.Destination.Text == "/copies"
                && window.JobName.Text == "FTP credential draft fixture" && window.Source.Text == DesktopPaths.DataDirectory,
                "Language change modified the draft.");
            window.FtpPort.Text = "0";
            Require(window.FtpAccessStatus.Text.Contains("FTP port"), "FTP validation is not in English.");
            window.FtpPort.Text = "21";
            Control<TextBox>("FtpHost").Text = "ftp-fixture.invalid";
            using (new BackupEngineCoordinator(DesktopPaths.DataDirectory).Acquire())
            {
                await WaitUntil(() => window.SmokeReady && !window.SmokeExecutorAvailable,
                    "FTP fixture did not observe the executor lock.");
                Click("FtpCredentialsButton");
                Control<CheckBox>("EncryptArchive").IsChecked = true; Click("ArchivePasswordButton");
                Require(await archiveStore.GetAsync(archiveKeys[^1]) == archiveOriginal, "Archive draft password is unavailable.");
                screenshot("ftp-and-archive-login-with-agent");
                Require((await credentials.GetAsync(keys[^1])).Password == value, "FTP credentials were not saved in Windows.");
                Require(!(await new JobStore(path).LoadAsync()).Any(j => j.Name == "FTP credential draft fixture"),
                    "Entering FTP credentials published an unfinished job.");
            }
            Click("NextStepButton"); Control<ComboBox>("Schedule").SelectedValue = ScheduleKind.Manual;
            Control<CheckBox>("Enabled").IsChecked = false; Click("NextStepButton");
            Require(window.WizardSummary.Text.Contains("FTP server: ftp-fixture.invalid") &&
                window.ReviewSchedule.Text == "Manual only", "FTP review was not localized.");
            var originalTheme = window.ThemePicker.SelectedValue;
            foreach (var theme in new[] { "Light", "Dark" })
            {
                window.ThemePicker.SelectedValue = theme;
                window.UpdateLayout();
                CheckEnglishLabels(window.ReviewSchedule.Text, window.FtpAccessStatus.Text, window.ReviewFormat.Text,
                    window.ReviewStorages.Text, window.EditorTitle.Text);
                screenshot("ftp-english-review-" + theme);
            }
            window.ThemePicker.SelectedValue = originalTheme;
            Click("SaveButton");
            await WaitUntil(() => window.SmokeReady && Control<Border>("JobListCard").IsVisible, "FTP job did not save.");
            window.LanguagePicker.SelectedValue = "ru";
            var job = (await new JobStore(path).LoadAsync()).Single(j => j.Name == "FTP credential draft fixture");
            var originalKey = job.Ftp!.CredentialKey;
            var originalArchiveKey = job.ArchivePasswordKey;
            Require(originalArchiveKey == archiveKeys[^1], "Archive draft was not bound to the saved job.");
            Require(originalKey == keys[^1], "FTP draft binding did not reach the saved job.");
            Click("EditJobButton"); Click("NextStepButton");
            using (new BackupEngineCoordinator(DesktopPaths.DataDirectory).Acquire())
            {
                await WaitUntil(() => window.SmokeReady && !window.SmokeExecutorAvailable,
                    "FTP edit did not observe the executor lock.");
                var host = Control<TextBox>("FtpHost");
                var port = Control<TextBox>("FtpPort");
                var tls = Control<RadioButton>("FtpTls");
                var plain = Control<RadioButton>("PlainFtp");
                Require(tls.IsChecked == true && plain.IsChecked == false, "Expected FTPS by default.");
                host.Text = "different-ftp.invalid"; Click("NextStepButton");
                Require(Control<TextBlock>("WizardError").IsVisible, "FTP access was reused for a different host.");
                host.Text = job.Ftp.Host;
                port.Text = "2121"; Click("NextStepButton");
                Require(Control<TextBlock>("WizardError").IsVisible, "FTP access was reused for a different port.");
                port.Text = job.Ftp.Port.ToString();
                plain.IsChecked = true;
                Require(tls.IsChecked == false, "Plain FTP must disable TLS.");
                Click("NextStepButton");
                Require(Control<TextBlock>("WizardError").IsVisible, "FTP access was reused for a different protection mode.");
                tls.IsChecked = true;
                expectedLogin = "ftp-fixture";
                cancel = true; Click("FtpCredentialsButton");
                Require(Control<TextBlock>("FtpAccessStatus").Text.StartsWith("Доступ задан."), "Cancel lost the saved FTP binding.");
                cancel = false; value = "FTP replacement fixture secret"; Click("FtpCredentialsButton");
                expectedLogin = null;
                Require(keys[^1] != originalKey, "Editing replaced the existing FTP Vault entry.");
                Require((await credentials.GetAsync(originalKey)).Password == "FTP original fixture secret", "FTP editing changed a running job's password.");
                Require((await new JobStore(path).LoadAsync()).Single(j => j.Id == job.Id).Ftp!.CredentialKey == originalKey,
                    "FTP editing changed the saved profile before Save.");
                cancelArchive = true; Click("ArchivePasswordButton");
                Require(window.SmokeArchivePasswordKey == originalArchiveKey, "Cancel replaced the archive password binding.");
                cancelArchive = false; archiveValue = "Archive replacement fixture password"; Click("ArchivePasswordButton");
                Require(archiveKeys[^1] != originalArchiveKey && window.SmokeArchivePasswordKey == archiveKeys[^1], "Archive edit did not isolate its new key.");
                Require(await archiveStore.GetAsync(originalArchiveKey!) == archiveOriginal, "Archive editing changed the password for existing copies.");
                Require((await new JobStore(path).LoadAsync()).Single(j => j.Id == job.Id).ArchivePasswordKey == originalArchiveKey, "Archive draft changed the saved job.");
                screenshot("ftp-and-archive-edit-isolated-draft");
            }
            Click("CancelEditorButton");
            Require((await new JobStore(path).LoadAsync()).Single(j => j.Id == job.Id).Ftp!.CredentialKey == originalKey,
                "Discarding the editor replaced the FTP binding.");
            Require((await new JobStore(path).LoadAsync()).Single(j => j.Id == job.Id).ArchivePasswordKey == originalArchiveKey,
                "Discarding the editor replaced the saved archive password.");
            Require(!(await File.ReadAllTextAsync(path)).Contains(archiveValue), "Archive password leaked to the profile.");
            // An additional storage editor must also isolate a shared credential reference.
            var extra = new DestinationWindow(credentials, new() { StorageKind = StorageKind.Ftp,
                DestinationDirectory = "/additional", Ftp = job.Ftp }) { Owner = window };
            extra.FtpCredentialsDialogOpened = Fill;
            extra.Loaded += (_, _) => extra.Dispatcher.BeginInvoke(() => {
                var button = FindCredentialsButton(extra);
                var host = (TextBox)extra.FindName("FtpHost");
                var save = (Button)extra.FindName("SaveButton");
                host.Text = "different-ftp.invalid";
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(extra.Result is null && extra.IsVisible, "Additional FTP reused access for a different host.");
                host.Text = job.Ftp.Host;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                extra.DialogResult = false;
            });
            Require(extra.ShowDialog() == false, "Additional FTP editor did not cancel.");
            Require((await credentials.GetAsync(originalKey)).Password == "FTP original fixture secret",
                "Canceling additional FTP storage changed a shared password.");
            Require(!(await File.ReadAllTextAsync(path)).Contains(value), "FTP password leaked to the profile.");
        }
        finally
        {
            window.FtpCredentialsDialogOpened = null;
            window.ArchivePasswordDialogOpened = null;
            foreach (var key in archiveKeys.Distinct()) archiveStore.Delete(key);
            foreach (var key in keys.Distinct()) credentials.Delete(key);
        }
    }
    private static Button FindCredentialsButton(DestinationWindow dialog)
    {
        // The additional-storage action is the named button in the FTP panel.
        return (Button)dialog.FindName("FtpCredentialsButton");
    }
}
