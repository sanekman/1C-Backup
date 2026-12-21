using System.IO;
using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;
public partial class MainWindow
{
    private readonly Dictionary<Guid, (string Fingerprint, bool ThroughAgent, StorageCheckReport Report)> lastStorageAccessChecks = [];
    internal Func<BackupJob, bool>? ManagedAccessConfirmation { get; set; }
    internal Action<ArchivePasswordWindow>? ManagedArchiveDialogOpened { get; set; }
    private bool CanChangeManagedAccessInBackground => BackgroundExecutionMatchesMode && BackgroundAcceptsStorageChecks;

    private async void ManagedAccess_Click(object sender, RoutedEventArgs e) => await ConfigureManagedAccessAsync();
    private async Task ConfigureManagedAccessAsync()
    {
        if (!ManagedAccessButton.IsEnabled || agentSettings?.Mode != AgentMode.Managed || Jobs.SelectedItem is not BackupJob { ManagedSecrets: { } required } job
            || ConfigurationWorkInProgress) return;
        var live = CanChangeManagedAccessInBackground;
        if (!live && !RequireConfigurationIdle()) return;
        using var lease = live ? null : AcquireEngineOrReport();
        if (!live && lease is null) return;
        var executor = automationService == AutomationService.Running
            ? serviceExecutionAccount ?? "учётная запись службы Windows"
            : StorageCheckIdentity.Current().Account;
        var ftp = new WindowsFtpCredentialStore();
        var drive = new WindowsGoogleDriveCredentialStore();
        var remoteKeys = new Dictionary<int, string>();
        var dav = new WindowsWebDavCredentialStore();
        var davKeys = new Dictionary<int, string>();
        var postgres = new WindowsPostgreSqlCredentialStore();
        string? postgresKey = null, postgresCa = null;
        var archive = new WindowsArchivePasswordStore();
        var network = new WindowsNetworkShareCredentialStore();
        string? passwordKey = null;
        var keys = new Dictionary<int, string>();
        var saved = false;
        try
        {
            changingAgentConfiguration = true;
            UpdateRunControls();
            var fingerprint = LocalStorageCheckRequest.Fingerprint(job);
            var requirements = required.NetworkDestinations.Select(index => $"Хранилище {index + 1} · {job.StorageJobs[index].DestinationDirectory}\n"
                + ManagedAccessCheck(job.Id, index, fingerprint));
            if (required.ArchivePassword) requirements = requirements.Prepend("Пароль ZIP для новых архивов");
            if (required.PostgreSql is { } source)
                requirements = requirements.Prepend($"PostgreSQL · {source.Host}:{source.Port} · {source.Username}");
            var davTargets = job.StorageJobs.Select((target, index) => (target, index))
                .Where(pair => pair.target.StorageKind == StorageKind.WebDav).ToArray();
            requirements = requirements.Concat(davTargets.Select(pair => $"WebDAV · {pair.target.DestinationDirectory}"));
            var remoteTargets = job.StorageJobs.Select((target, index) => (target, index))
                .Where(pair => pair.target.StorageKind is StorageKind.Ftp or StorageKind.GoogleDrive).ToArray();
            requirements = requirements.Concat(remoteTargets.Select(pair => pair.target.Ftp is { } server
                ? $"{(server.UseTls ? "FTPS" : "FTP без шифрования")} · {server.Host}:{server.Port}{pair.target.DestinationDirectory}"
                : $"Google Drive · {pair.target.DestinationDirectory}"));
            var summary = $"Задание: {job.Name}\nИсточник: {job.Source}\n\n" + string.Join("\n", requirements)
                + $"\n\nИсполнитель: {executor}. Новые параметры будут использованы со следующего запуска.";
            if (!(ManagedAccessConfirmation?.Invoke(job) ?? (MessageBox.Show(this, summary,
                "Настроить доступ серверного задания", MessageBoxButton.OKCancel, MessageBoxImage.Information) == MessageBoxResult.OK)))
            {
                Status.Text = "Настройка доступа отменена.";
                return;
            }
            if (required.PostgreSql is { } pg)
            {
                var tools = PostgreSqlToolDiscovery.DefaultInstallation()
                    ?? throw new InvalidDataException("Установите комплект pg_dump и pg_restore на агенте.");
                var key = Guid.NewGuid().ToString("N");
                var dialog = new FtpCredentialsWindow(key, postgres.Save, "Пароль PostgreSQL") { Owner = this };
                dialog.DescribeJobDraft($"{pg.Host}:{pg.Port} · {job.Source}", pg.Username, "Пользователь PostgreSQL",
                    $"{tools.Label}. Оставьте путь пустым, если сертификат уже есть в профиле исполнителя. Службе нужен доступ на чтение файла.");
                dialog.CertificatePanel.Visibility = Visibility.Visible;
                dialog.CertificatePath.Text = job.PostgreSql?.Tls?.RootCertificatePath ?? "";
                dialog.Height = 480;
                ((System.Windows.Controls.TextBox)dialog.FindName("Username")).IsReadOnly = true;
                if (dialog.ShowDialog() != true)
                {
                    Status.Text = "Настройка доступа отменена.";
                    return;
                }
                postgresKey = key;
                postgresCa = string.IsNullOrWhiteSpace(dialog.CertificatePath.Text) ? null : dialog.CertificatePath.Text.Trim();
            }
            if (required.ArchivePassword)
            {
                var dialog = new ArchivePasswordWindow { Owner = this };
                dialog.Instructions.Text = $"Задание «{job.Name}». Пароль применяется к новым архивам после подтверждения всех окон. Ранее созданные архивы открываются со своими паролями.";
                dialog.ApplyButton.Content = "Подтвердить пароль";
                ManagedArchiveDialogOpened?.Invoke(dialog);
                if (dialog.ShowDialog() != true)
                {
                    Status.Text = "Настройка доступа отменена.";
                    return;
                }
                passwordKey = dialog.NewKey;
            }
            foreach (var (target, index) in remoteTargets)
            {
                if (target.StorageKind == StorageKind.GoogleDrive)
                {
                    var dialog = new GoogleDriveWindow(target.DestinationDirectory, target.GoogleDrive?.CredentialKey is { Length: > 0 } previous ? previous : null) { Owner = this };
                    if (dialog.ShowDialog() != true || dialog.Settings == null)
                    {
                        Status.Text = "Настройка доступа отменена.";
                        return;
                    }
                    remoteKeys.Add(index, dialog.Settings.CredentialKey);
                }
                else
                {
                    var server = target.Ftp ?? throw new InvalidDataException("Проверьте адрес FTP в плане.");
                    var key = Guid.NewGuid().ToString("N");
                    var dialog = new FtpCredentialsWindow(key, ftp.Save, $"Хранилище {index + 1} · {(server.UseTls ? "FTPS" : "FTP")}") { Owner = this };
                    dialog.DescribeJobDraft($"{server.Host}:{server.Port}{target.DestinationDirectory}",
                        ftp.TryReadUsername(server.CredentialKey), "Логин FTP", server.UseTls
                            ? "Явный TLS для входа и передачи файлов." : "FTP передаёт пароль и данные без шифрования.");
                    if (dialog.ShowDialog() != true)
                    {
                        Status.Text = "Настройка доступа отменена.";
                        return;
                    }
                    remoteKeys.Add(index, key);
                }
            }
            foreach (var (target, index) in davTargets)
            {
                var key = Guid.NewGuid().ToString("N");
                var dialog = new FtpCredentialsWindow(key, dav.Save, $"WebDAV — хранилище {index + 1}") { Owner = this };
                dialog.DescribeJobDraft(target.DestinationDirectory, dav.TryReadUsername(target.WebDavStorageKey),
                    "Логин WebDAV", "Введите пароль приложения для этой папки.");
                if (dialog.ShowDialog() != true)
                {
                    Status.Text = "Настройка доступа отменена.";
                    return;
                }
                davKeys.Add(index, key);
            }
            foreach (var index in required.NetworkDestinations)
            {
                var target = job.StorageJobs[index];
                var key = "managed-smb-" + Guid.NewGuid().ToString("N");
                var dialog = new FtpCredentialsWindow(key, network.Save, $"Сетевой вход — хранилище {index + 1}") { Owner = this };
                dialog.DescribeJobDraft("Папка копий: " + target.DestinationDirectory,
                    network.TryReadUsername(target.NetworkShare?.CredentialKey), "Логин NAS",
                    "Доступ сохранится на этом компьютере после подтверждения всех окон. Запущенное копирование продолжится со своими настройками.");
                dialog.CredentialSaveButton.Content = "Подтвердить доступ";
                NetworkShareCredentialsDialogOpened?.Invoke(dialog);
                if (dialog.ShowDialog() != true)
                {
                    Status.Text = "Настройка доступа отменена.";
                    return;
                }
                keys.Add(index, key);
            }
            var profile = new ManagedAgentProfile(DesktopPaths.DataDirectory, agentSettings);
            var resolved = job with { WebDavStorageKey = davKeys.GetValueOrDefault(0), ArchivePasswordKey = passwordKey,
                NetworkShare = keys.TryGetValue(0, out var primary) ? new() { ShareRoot = NetworkShareSettings.Root(job.DestinationDirectory), CredentialKey = primary } : null,
                AdditionalDestinations = job.AdditionalDestinations?.Select((d, i) => d with { WebDavStorageKey = davKeys.GetValueOrDefault(i + 1), NetworkShare = keys.TryGetValue(i + 1, out var key)
                    ? new() { ShareRoot = NetworkShareSettings.Root(d.DestinationDirectory), CredentialKey = key } : null }).ToArray() };
            var scope = ManagedJobBindings.Scope(job);
            var snapshot = await profile.CreateConfiguration().GetSnapshotAsync(agentSettings);
            if (snapshot.Jobs.FirstOrDefault(candidate => candidate.Id == job.Id) is not { } current
                || ManagedJobBindings.Scope(current) != scope)
                throw new InvalidDataException("В серверном задании изменились источник или хранилища. Обновите задания и настройте доступ заново.");
            if (required.RemoteFolders) resolved = ManagedJobBindings.BindRemoteFolders(resolved, remoteKeys);
            await WindowsFtpCredentialStore.ExportProfileForServiceAsync([resolved], []);
            if (postgresKey != null) await postgres.ExportForServiceAsync(postgresKey);
            await profile.Bindings.SaveAsync(job, new(job.Id, scope, passwordKey, keys) { PostgreSqlKey = postgresKey, PostgreSqlRootCertificatePath = postgresCa, WebDavKeys = davKeys, RemoteKeys = remoteKeys });
            saved = true;
            await LoadEffectiveJobsAsync();
            Jobs.SelectedItem = jobs.FirstOrDefault(j => j.Id == job.Id);
            Status.Text = $"Доступ сохранён в {DateTimeOffset.Now:HH:mm:ss}. Новые параметры будут использованы со следующего запуска. " +
                (live ? $"Нажмите «Проверить хранилища», чтобы проверить доступ от имени {executor}."
                    : "Для проверки под учётной записью службы запустите её и нажмите «Проверить хранилища».");
        }
        catch (Exception error)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, error);
            Status.Text = saved ? "Доступ сохранён. Обновите список заданий, чтобы увидеть результат."
                : error is InvalidDataException ? error.Message
                : "Не удалось сохранить доступ. Проверьте настройки службы и повторите настройку выбранного задания.";
        }
        finally
        {
            if (!saved)
            {
                foreach (var (index, key) in remoteKeys)
                {
                    try
                    {
                        if (job.StorageJobs[index].StorageKind == StorageKind.GoogleDrive) drive.Delete(key);
                        else ftp.Delete(key);
                    }
                    catch (Exception) { }
                }
                foreach (var key in davKeys.Values) try { dav.Delete(key); } catch (Exception) { }
                if (postgresKey != null) try { postgres.Delete(postgresKey); } catch (Exception) { }
                if (passwordKey is not null) try { archive.Delete(passwordKey); } catch (Exception) { }
                foreach (var key in keys.Values) try { network.Delete(key); } catch (Exception) { }
            }
            changingAgentConfiguration = false;
            UpdateRunControls();
        }
    }

    private string ManagedAccessCheck(Guid jobId, int index, string fingerprint)
    {
        if (!lastStorageAccessChecks.TryGetValue(jobId, out var check) || check.Fingerprint != fingerprint
            || index >= check.Report.Destinations.Count || check.Report.FinishedUtc is not { } finished)
            return "Для текущих настроек в этом сеансе ещё нет результата проверки.";
        var result = check.Report.Destinations[index];
        return (result.Succeeded ? "Доступ проверен" : "Проверка доступа завершилась ошибкой")
            + $" · {finished.ToLocalTime():dd.MM.yyyy HH:mm} · "
            + (check.ThroughAgent ? "Фоновый исполнитель: " : "Окно программы: ") + check.Report.ExecutionIdentity!.Account;
    }
}
