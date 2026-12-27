using System.IO;
using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private void CheckDraftStorage_Click(object sender, RoutedEventArgs e)
    {
        if (!editorOpen || persisting || wizardStep != 1) return;
        if (!ValidateWizardStep(1, out var job) || job is null) return;
        WizardError.Visibility = Visibility.Collapsed;
        var checker = new StorageReadinessChecker(backupStorage, Path.Combine(DesktopPaths.DataDirectory, "work"));
        new DraftStorageCheckWindow(checker, job) { Owner = this }.ShowDialog();
    }
}

public partial class DraftStorageCheckWindow : Window
{
    internal DraftStorageCheckWindow(StorageReadinessChecker checker, BackupJob job)
    {
        InitializeComponent();
        var cancellation = new CancellationTokenSource();
        var running = true;
        Closing += (_, args) =>
        {
            if (!running) return;
            args.Cancel = true;
            ActionButton.IsEnabled = false;
            cancellation.Cancel();
        };
        ContentRendered += RunCheck;

        async void RunCheck(object? sender, EventArgs args)
        {
            ContentRendered -= RunCheck;
            try
            {
                var report = await Task.Run(() => checker.CheckAsync(job, cancellation.Token));
                var ok = (string)FindResource("UiDraftAvailable");
                var lines = new List<string>
                {
                    $"{FindResource("UiDraftTemporary")} · {report.TemporaryDirectory}\n{report.TemporaryError ?? ok}"
                };
                foreach (var target in report.Destinations)
                    lines.Add($"{target.Destination}\n{(target.Succeeded ? ok : target.Error ?? (string)FindResource("UiError"))}");
                if (report.Cancelled) lines.Add((string)FindResource("UiDraftCancelled"));
                Report.Text = string.Join("\n\n", lines);
            }
            catch (OperationCanceledException) { Report.Text = (string)FindResource("UiDraftCancelled"); }
            catch (Exception error) { Report.Text = error.Message; }
            finally
            {
                running = false;
                cancellation.Dispose();
                ActionButton.IsEnabled = true;
                ActionButton.SetResourceReference(Button.ContentProperty, "UiClose");
                ActionButton.Focus();
            }
        }
    }
}
