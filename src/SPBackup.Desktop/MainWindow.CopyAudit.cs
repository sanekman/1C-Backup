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
        StorageCheckResults.Header = Status.Text = "Проверяются последние копии: " + job.Name;
        StorageCheckDetails.Text = "Для каждого хранилища проверяется размер и SHA-256 последней зарегистрированной копии. База не копируется.";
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
            StorageCheckResults.Header = Status.Text = report.Cancelled ? "Проверка копий отменена: " + job.Name
                : report.Destinations.Count == 0 ? "Результаты проверки копий не получены: " + job.Name
                : all ? $"Все последние копии проверены: {passed} — {job.Name}"
                : $"Проверено последних копий: {passed} из {report.Destinations.Count} — {job.Name}";
            if (incomplete > 0)
            {
                Status.Text += $" · Неполных копий: {incomplete}";
                StorageCheckResults.Header = Status.Text;
            }
            if (older > 0)
            {
                Status.Text += $" · Хранилищ с предыдущей версией: {older}";
                StorageCheckResults.Header = Status.Text;
            }
            var details = new List<string> { "Задание: " + job.Name, "Проверка из окна программы. Пользователь: " + (identity?.Account ?? "не определён"), ReadinessTime(started, DateTimeOffset.UtcNow) };
            details.Add($"Хранилищ в задании: {job.StorageJobs.Count}. Проверено: {passed}. Нет копии: {report.Destinations.Count(result => result.Status == BackupAuditStatus.Missing)}. Ошибок: {report.Destinations.Count(result => result.Status == BackupAuditStatus.Failed)}. Отменено: {report.Destinations.Count(result => result.Status == BackupAuditStatus.Cancelled)}.");
            details.AddRange(report.Destinations.OrderBy(result => result.Status == BackupAuditStatus.Verified).Select(result =>
                result.Destination + "\n" + (result.Status == BackupAuditStatus.Verified ? result.Record?.Backup.FileSnapshot is { } snapshot
                    ? $"Проверены все архивы файловой цепочки: {snapshot.Depth + 1}. Размер и SHA-256 совпадают."
                    : "Размер и SHA-256 совпадают."
                    : result.Status == BackupAuditStatus.Missing ? "Нет зарегистрированной копии."
                    : result.Status == BackupAuditStatus.Cancelled ? "Отменено или не проверено." : "Ошибка проверки.")
                + (result.OlderThanLatestPoint ? "\nПроверена предыдущая версия. В другом назначении зарегистрирован более новый снимок." : "")
                + (result.Record?.Backup.FileSnapshot?.IsIncomplete == true ? "\n" + BackupCopyRow.IncompleteWarning : "")
                + (result.Record is null ? "" : "\nКопия: " + result.Record.Backup.Location
                    + "\nСоздана: " + result.Record.CompletedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"))
                + (result.Error is null ? "" : "\n" + result.Error)));
            details.Add("Проверены только последние зарегистрированные копии в текущих хранилищах. Проверка не изменяет файлы, каталог, историю запусков или правила хранения. Совпадение SHA-256 не заменяет пробное восстановление базы.");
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
            StorageCheckResults.Header = Status.Text = "Проверка копий отменена: " + job.Name;
            StorageCheckDetails.Text = ReadinessFailureDetails(job, "Проверка отменена. Часть копий могла быть прочитана; целостность остальных не подтверждена.");
        }
        catch (Exception ex)
        { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex);
            StorageCheckResults.Header = Status.Text = "Проверка копий не выполнена: " + job.Name;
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
