using System.IO;
using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

internal static partial class DesktopSmoke
{
    internal const string EnglishRestartMarker = "english-restart.fixture";
    private const string RestartJob = "English restart fixture";

    private static async Task PrepareEnglishRestartAsync()
    {
        var profile = DesktopPaths.DataDirectory;
        var store = new JobStore(Path.Combine(profile, "jobs.json"));
        await store.SaveAsync([new BackupJob
        {
            Name = RestartJob,
            Source = profile,
            Enabled = false,
            ScheduleKind = ScheduleKind.Manual,
            DestinationDirectory = Path.Combine(profile, "english-storage")
        }]);
        DesktopLanguage.Select("en");
        File.WriteAllText(Path.Combine(profile, EnglishRestartMarker), "");
    }

    internal static async Task VerifyEnglishRestartAsync(MainWindow window, string output)
    {
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Click(string name)
        {
            var button = Control<Button>(name);
            if (!button.IsEnabled || !button.IsVisible)
                throw new InvalidOperationException($"Button unavailable: {name}.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
        }

        try
        {
            await WaitUntil(() => window.SmokeReady, "Restarted window did not finish loading.");
            if (DesktopLanguage.Preference != "en" ||
                !BackupDiskSpace.Format(123456).Contains("bytes", StringComparison.Ordinal))
                throw new InvalidOperationException("The new process did not load English from the saved profile.");

            foreach (var theme in new[] { "Light", "Dark" })
            {
                await VerifyEditLockThemeAsync(window, output, theme);
                Click("JobsNavigation");
                var jobs = Control<DataGrid>("Jobs");
                jobs.SelectedItem = jobs.Items.OfType<BackupJob>().Single(job => job.Name == RestartJob);

                async Task CheckStorageAsync(string expected)
                {
                    var command = Control<MenuItem>("CheckStorageButton");
                    if (!command.IsEnabled) throw new InvalidOperationException("Storage check is unavailable.");
                    command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    var result = Control<Expander>("StorageCheckResults");
                    await WaitUntil(() => window.SmokeReady &&
                        result.Header.ToString()!.StartsWith(expected, StringComparison.Ordinal),
                        $"Expected storage status: {expected} ({theme}).");
                    CheckEnglishLabels(result.Header.ToString()!, Control<TextBox>("StorageCheckDetails").Text);
                }

                await CheckStorageAsync("All storage accessible");
                var destination = Path.Combine(DesktopPaths.DataDirectory, "english-storage");
                // The successful probe may create its destination directory.
                if (Directory.Exists(destination)) Directory.Delete(destination);
                File.WriteAllText(destination, "File in place of the storage directory.");
                try { await CheckStorageAsync("Storage verified: 0 of 1"); }
                finally { File.Delete(destination); }

                Click("NewJobButton");
                Control<TextBox>("JobName").Text = "Unsaved English fixture";
                var dialogTitle = "";
                window.UnsavedJobDialogOpened = dialog => dialog.Loaded += (_, _) =>
                {
                    dialogTitle = dialog.Title;
                    ((Button)dialog.FindName("DiscardDraftButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                };
                try { Click("CancelEditorButton"); }
                finally { window.UnsavedJobDialogOpened = null; }
                await WaitUntil(() => !window.HasUnsavedJob, "The confirmation did not discard the draft.");
                if (dialogTitle != "Unsaved job") throw new InvalidOperationException("Expected the English confirmation.");

                window.SmokeMode = false;
                try { window.Close(); }
                finally { window.SmokeMode = true; }
                var hint = window.TrayHint;
                if (window.IsVisible || !window.TrayVisible || string.IsNullOrWhiteSpace(hint.Text)
                    || hint.Title != "SP Backup is running in the tray")
                    throw new InvalidOperationException("Expected the English tray notification.");
                CheckEnglishLabels(hint.Title, hint.Text);
                window.ShowFromTray();
            }
            Finish(output, true, "English after process restart. Storage success and failure, password dialog, discard confirmation and tray notification checked in both themes.");
        }
        catch (Exception ex) { Finish(output, false, ex.ToString()); }
    }
}
