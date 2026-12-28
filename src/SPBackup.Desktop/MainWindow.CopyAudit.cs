using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private bool checkingLatestCopies;
    private async void CheckLatestCopies_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckLatestCopiesButton.IsEnabled || Jobs.SelectedItem is not BackupJob job) return;
        ShowConsolePane(PropertiesTab);
        using var lease = AcquireEngineOrReport();
        if (lease is null) return;
        using var cancellation = new CancellationTokenSource();
        copyVerification = cancellation;
        checkingLatestCopies = checkingStorages = true;
        BeginReadinessReport(job, ReadinessKind.Copies);
        StorageCheckResults.Visibility = Visibility.Visible;
        StorageCheckResults.IsExpanded = false;
        StorageCheckResults.Header = Status.Text = (DesktopLanguage.Text("UiCheckingLatestBackups") + " ") + job.Name;
        StorageCheckDetails.Text = DesktopLanguage.Text("UiVerifyingSizeAndSha256OfThe");
        UpdateRunControls();
        var started = DateTimeOffset.UtcNow;
        var identity = readinessWindowIdentity;
        try
        {
            var checker = new LatestBackupAudit(backupStorage, EffectiveCatalog);
            var report = await Task.Run(() => checker.CheckAsync(job, cancellation.Token));
            var passed = report.Destinations.Count(result => result.Status == BackupAuditStatus.Verified);
            var incomplete = report.Destinations.Count(result => result.Record?.Backup.FileSnapshot?.IsIncomplete == true);
            var older = report.Destinations.Count(result => result.OlderThanLatestPoint);
            var all = !report.Cancelled && report.Destinations.Count > 0 && report.Destinations.Count == job.StorageJobs.Count && passed == report.Destinations.Count;
            readinessOutcome = report.Cancelled ? ReadinessOutcome.Cancelled : all ? incomplete + older > 0 ? ReadinessOutcome.Warning : ReadinessOutcome.Success : ReadinessOutcome.Failed;
            StorageCheckResults.Header = Status.Text = report.Cancelled ? (DesktopLanguage.Text("UiBackupVerificationCanceled") + " ") + job.Name
                : report.Destinations.Count == 0 ? (DesktopLanguage.Text("UiNoVerificationResults") + " ") + job.Name
                : all ? string.Format(DesktopLanguage.Text("UiAllLatestBackupsVerified"), passed, job.Name)
                : string.Format(DesktopLanguage.Text("UiLatestBackupsVerifiedOf"), passed, report.Destinations.Count, job.Name);
            if (incomplete > 0)
            {
                Status.Text += (" " + string.Format(DesktopLanguage.Text("UiIncompleteBackups"), incomplete));
                StorageCheckResults.Header = Status.Text;
            }
            if (older > 0)
            {
                Status.Text += (" " + string.Format(DesktopLanguage.Text("UiLocationsWithAnEarlierVersion"), older));
                StorageCheckResults.Header = Status.Text;
            }
            var details = new List<string> { (DesktopLanguage.Text("UiJob2") + " ") + job.Name, (DesktopLanguage.Text("UiCheckedInTheDesktopAppBy") + " ") + (identity?.Account ?? DesktopLanguage.Text("UiUnknown2")), ReadinessTime(started, DateTimeOffset.UtcNow) };
            details.Add(string.Format(DesktopLanguage.Text("UiLocationsVerifiedMissingErrorsCanceled"), job.StorageJobs.Count, passed, report.Destinations.Count(result => result.Status == BackupAuditStatus.Missing), report.Destinations.Count(result => result.Status == BackupAuditStatus.Failed), report.Destinations.Count(result => result.Status == BackupAuditStatus.Cancelled)));
            details.AddRange(report.Destinations.OrderBy(result => result.Status == BackupAuditStatus.Verified).Select(result =>
                result.Destination + "\n" + (result.Status == BackupAuditStatus.Verified ? result.Record?.Backup.FileSnapshot is { } snapshot
                    ? string.Format(DesktopLanguage.Text("UiAllArchivesInTheChainVerifiedSize"), snapshot.Depth + 1)
                    : DesktopLanguage.Text("UiSizeAndSha256Match")
                    : result.Status == BackupAuditStatus.Missing ? DesktopLanguage.Text("UiNoRegisteredBackup")
                    : result.Status == BackupAuditStatus.Cancelled ? DesktopLanguage.Text("UiCanceledOrUnchecked") : DesktopLanguage.Text("UiVerificationFailed"))
                + (result.OlderThanLatestPoint ? ("\n" + DesktopLanguage.Text("UiEarlierVersionVerifiedAnotherLocationHasA")) : "")
                + (result.Record?.Backup.FileSnapshot?.IsIncomplete == true ? "\n" + BackupCopyRow.IncompleteWarning : "")
                + (result.Record is null ? "" : ("\n" + DesktopLanguage.Text("UiBackup3") + " ") + result.Record.Backup.Location
                    + ("\n" + DesktopLanguage.Text("UiCreated2") + " ") + result.Record.CompletedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"))
                + (result.Error is null ? "" : "\n" + result.Error)));
            details.Add(DesktopLanguage.Text("UiOnlyTheLatestRegisteredBackupsInCurrent"));
            StorageCheckDetails.Text = string.Join("\n\n", details);
            StorageCheckResults.IsExpanded = !all || incomplete + older > 0;
            var attempted = report.Destinations.Where(result => result.Record is not null && result.CheckedUtc is not null)
                .Select(result => BackupVerificationEntry.Create(result.Record!, result.Status switch
                { BackupAuditStatus.Verified => BackupVerificationOutcome.Verified,
                    BackupAuditStatus.Cancelled => BackupVerificationOutcome.Cancelled, _ => BackupVerificationOutcome.Failed },
                    BackupVerificationOrigin.LatestCopies, result.CheckedUtc!.Value, result.Error)).ToArray();
            if (attempted.Length > 0)
            {
                var warning = await RememberChecksAsync(attempted);
                if (warning.Length > 0) { readinessOutcome = readinessOutcome == ReadinessOutcome.Success ? ReadinessOutcome.Warning : readinessOutcome; StorageCheckDetails.Text += "\n\n" + warning; StorageCheckResults.IsExpanded = true; }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            readinessOutcome = ReadinessOutcome.Cancelled;
            StorageCheckResults.IsExpanded = true;
            StorageCheckResults.Header = Status.Text = (DesktopLanguage.Text("UiBackupVerificationCanceled") + " ") + job.Name;
            StorageCheckDetails.Text = ReadinessFailureDetails(job, DesktopLanguage.Text("UiCheckCanceledSomeBackupsMayHaveBeen"));
        }
        catch (Exception ex)
        { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex);
            StorageCheckResults.Header = Status.Text = (DesktopLanguage.Text("UiBackupsNotVerified") + " ") + job.Name;
            readinessOutcome = ReadinessOutcome.Failed;
            StorageCheckDetails.Text = ReadinessFailureDetails(job, ex.Message);
            StorageCheckResults.IsExpanded = true;
        }
        finally
        {
            checkingLatestCopies = checkingStorages = false;
            copyVerification = null;
            StorageCheckResults.Visibility = Jobs.SelectedItem is BackupJob selected && selected.Id == job.Id
                ? Visibility.Visible : Visibility.Collapsed;
            UpdateRunControls();
        }
    }
}
