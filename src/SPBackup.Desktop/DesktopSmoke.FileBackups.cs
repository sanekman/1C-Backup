using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

internal static partial class DesktopSmoke
{
    private static async Task VerifyFileBackupsAsync(MainWindow window, Action<string> screenshot, Action<string, Window> screenshotDialog)
    {
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Click(string name)
        {
            window.UpdateLayout();
            if (window.FindName(name) is MenuItem item)
            {
                if (!item.IsEnabled || !Control<MenuItem>("CheckMenu").IsVisible)
                    throw new InvalidOperationException("Команда проверки недоступна: " + name);
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                window.UpdateLayout();
                return;
            }
            var button = Control<Button>(name);
            if (!button.IsEnabled || !button.IsVisible) throw new InvalidOperationException("Кнопка недоступна: " + name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
        }
        var fixture = Path.GetDirectoryName(DesktopPaths.DataDirectory)!;
        var source = Path.Combine(fixture, "ordinary-files"); Directory.CreateDirectory(source);
        Directory.CreateDirectory(Path.Combine(source, "empty"));
        await File.WriteAllTextAsync(Path.Combine(source, "stable.txt"), "unchanged");
        await File.WriteAllTextAsync(Path.Combine(source, "change.txt"), "before");
        await File.WriteAllTextAsync(Path.Combine(source, "remove.txt"), "removed");
        Click("JobsNavigation"); Click("NewJobButton");
        Control<TextBox>("JobName").Text = "Документы — инкрементная копия";
        Control<ComboBox>("Kind").SelectedItem = DatabaseKind.FilesAndFolders;
        Control<TextBox>("Source").Text = source;
        Control<ComboBox>("FileBackupModePicker").SelectedValue = FileBackupMode.Incremental;
        Control<TextBox>("FullBackupEvery").Text = "0";
        Click("NextStepButton");
        if (!Control<StackPanel>("BaseStep").IsVisible || !Control<TextBlock>("WizardError").IsVisible)
            throw new InvalidOperationException("Мастер принял нулевую длину инкрементной цепочки.");
        Control<TextBox>("FullBackupEvery").Text = "3";
        window.Width = 900; window.Height = 580; window.UpdateLayout();
        VerifyGuideLink(window, "WizardHelpButton", 2, "Сделать первую копию на безопасном примере");
        foreach (var name in new[] { "FileBackupModePicker", "FullBackupEvery", "FullBackupDayPicker" })
        {
            var element = Control<FrameworkElement>(name); var scroll = Control<ScrollViewer>("EditorScroll");
            var point = element.TranslatePoint(new Point(), scroll);
            if (!element.IsVisible || point.Y < 0 || point.Y + element.ActualHeight > scroll.ActualHeight + 1)
                throw new InvalidOperationException("Файловый режим не виден без прокрутки в компактном мастере: " + name);
        }
        Control<ComboBox>("FullBackupDayPicker").SelectedValue = (int)DayOfWeek.Friday;
        if (Control<TextBox>("FullBackupEvery").IsEnabled)
            throw new InvalidOperationException("Выбор дня недели не отключил план по числу архивов.");
        screenshot("files-incremental-source-compact");
        Click("NextStepButton");
        Control<TextBox>("Destination").Text = Path.Combine(fixture, "ordinary-copies");
        VerifyGuideLink(window, "WizardHelpButton", 8, "Использовать внешний диск или сетевую папку");
        Control<TextBox>("TemporaryFolder").Text = Path.Combine(fixture, "ordinary-HDD-work");
        Click("NextStepButton");
        Control<TextBox>("KeepLast").Text = "1"; Control<CheckBox>("Enabled").IsChecked = false;
        VerifyGuideLink(window, "WizardHelpButton", 4, "Настроить ежедневное копирование");
        Click("NextStepButton");
        VerifyGuideLink(window, "WizardHelpButton", 3, "Убедиться, что копия действительно восстанавливается");
        if (!Control<TextBox>("WizardSummary").Text.Contains("Инкремент") || !Control<TextBox>("WizardSummary").Text.Contains("Пятница"))
            throw new InvalidOperationException("Итог мастера потерял файловый режим и длину цепочки.");
        screenshot("files-incremental-review-compact");
        Click("SaveButton");
        await WaitUntil(() => window.SmokeReady && Control<Border>("JobListCard").IsVisible, "Файловое задание не сохранено.");
        var store = new JobStore(Path.Combine(DesktopPaths.DataDirectory, "jobs.json"));
        var job = (await store.LoadAsync()).Single(job => job.Name == "Документы — инкрементная копия");
        if (job.Kind != DatabaseKind.FilesAndFolders || job.FileBackupMode != FileBackupMode.Incremental || job.FullBackupEvery != 3 || job.FullBackupDayOfWeek != DayOfWeek.Friday)
            throw new InvalidOperationException("Файловые настройки потеряны при сохранении.");
        Control<DataGrid>("Jobs").SelectedItem = Control<DataGrid>("Jobs").Items.OfType<BackupJob>().Single(item => item.Id == job.Id);
        if (!Control<TextBlock>("SelectedJobSummary").Text.Contains("Полная: пятница"))
            throw new InvalidOperationException("Карточка задания не показывает день полной копии.");
        Click("EditJobButton");
        if ((int?)Control<ComboBox>("FullBackupDayPicker").SelectedValue != (int)DayOfWeek.Friday
            || Control<TextBox>("FullBackupEvery").IsEnabled)
            throw new InvalidOperationException("Редактор потерял сохранённый день полной копии.");
        Control<ComboBox>("FullBackupDayPicker").SelectedValue = -1;
        if (!Control<TextBox>("FullBackupEvery").IsEnabled)
            throw new InvalidOperationException("Возврат к числу архивов не включил настройку цепочки.");
        Click("NextStepButton"); Click("NextStepButton"); Click("NextStepButton"); Click("SaveButton");
        await WaitUntil(() => window.SmokeReady && Control<Border>("JobListCard").IsVisible, "Изменение плана полной копии не сохранено.");
        job = (await store.LoadAsync()).Single(item => item.Id == job.Id);
        if (job.FullBackupDayOfWeek is not null) throw new InvalidOperationException("Отмена выбора дня не сохранена.");
        Control<DataGrid>("Jobs").SelectedItem = Control<DataGrid>("Jobs").Items.OfType<BackupJob>().Single(item => item.Id == job.Id);
        if (!Control<TextBlock>("SelectedJobSummary").Text.Contains("до 3 архивов в цепочке"))
            throw new InvalidOperationException("Карточка задания не обновила план полной копии.");
        var catalog = new BackupCatalog(Path.Combine(DesktopPaths.DataDirectory, "copies.json"));
        var history = new BackupRunHistory(Path.Combine(DesktopPaths.DataDirectory, "runs.json"));
        // A separate host owns the engine, as a background process or Windows service would.
        // This saved job has its schedule disabled and must still accept a manual command.
        using (var stopHost = new CancellationTokenSource())
        {
            var host = Task.Run(() => new LocalAgentHost(DesktopPaths.DataDirectory,
                new DatabaseBackupExecutor(new BackupProcessRunner()), new WindowsFtpCredentialStore())
                .RunAsync(cancellationToken: stopHost.Token));
            try
            {
                await WaitUntil(() => window.SmokeBackgroundManualReady
                    && Control<Button>("RunButton").IsEnabled, "Фоновый агент блокирует ручное задание без расписания.");
                await WaitUntil(() => window.SmokeBackgroundStorageReady && Control<MenuItem>("CheckStorageButton").IsEnabled,
                    "Работающий агент не принимает проверку хранилищ.");
                var beforeProbeHistory = await history.ReadAsync(); var beforeProbeCatalog = await catalog.ReadAsync();
                Click("CheckStorageButton");
                await WaitUntil(() => window.SmokeReady && Control<Expander>("StorageCheckResults").Header.ToString()!.Contains("доступны (агент)"),
                    "Проверка хранилищ через агента не завершилась.");
                if (!Control<TextBox>("StorageCheckDetails").Text.Contains("Проверка через работающего агента.")
                    || !Control<TextBox>("StorageCheckDetails").Text.Contains("Пользователь:")
                    || beforeProbeHistory.Count != (await history.ReadAsync()).Count || beforeProbeCatalog.Count != (await catalog.ReadAsync()).Count
                    || host.IsCompleted)
                    throw new InvalidOperationException("Проверка не показывает своего исполнителя или создаёт копию/останавливает агент.");
                Control<Expander>("StorageCheckResults").IsExpanded = true;
                await Task.Delay(100); window.UpdateLayout(); Control<Expander>("StorageCheckResults").BringIntoView();
                window.UpdateLayout(); screenshot("storage-check-through-agent");
                Control<Expander>("StorageCheckResults").IsExpanded = false;
                Click("RunButton");
                if (Control<Button>("RunButton").IsEnabled) throw new InvalidOperationException("Повторный щелчок дублирует принятый ручной запуск.");
                await WaitUntil(() => window.SmokeReady && Control<Button>("RunButton").IsEnabled,
                    "Агент не подтвердил завершение ручного копирования.");
                if (host.IsCompleted) throw new InvalidOperationException("Ручной запуск остановил фоновый агент.");
                screenshot("manual-job-with-background-schedule");
            }
            finally { stopHost.Cancel(); await host.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        await WaitUntil(() => !window.SmokeBackgroundManualReady && !window.SmokeBackgroundStorageReady
            && Control<MenuItem>("CheckStorageButton").IsEnabled && Control<Button>("RunButton").IsEnabled,
            "Окно не подтвердило остановку агента и готовность локального исполнителя.");
        var first = (await catalog.ReadAsync()).Single(record => record.JobId == job.Id);
        if (first.Backup.FileSnapshot?.IsFull != true) throw new InvalidOperationException("Первая копия не полная.");
        await File.WriteAllTextAsync(Path.Combine(source, "change.txt"), "after"); File.Delete(Path.Combine(source, "remove.txt"));
        await File.WriteAllTextAsync(Path.Combine(source, "added.txt"), "added");
        await WaitUntil(() => window.SmokeReady && Control<Button>("RunButton").IsEnabled, "Повторный ручной запуск файлов не готов.");
        Click("RunButton"); await WaitUntil(() => window.SmokeReady, "Инкрементная файловая копия не завершилась.");
        var copies = (await catalog.ReadAsync()).Where(record => record.JobId == job.Id).ToArray();
        var latest = copies.Single(record => record.Backup.FileSnapshot?.Depth == 1);
        if (copies.Length != 2 || latest.Backup.FileSnapshot!.ParentSnapshotId != first.Backup.FileSnapshot!.SnapshotId)
            throw new InvalidOperationException("Лимит хранения удалил основу файловой цепочки.");
        var beforeCatalog = JsonSerializer.Serialize(await catalog.ReadAsync()); var beforeHistory = JsonSerializer.Serialize(await history.ReadAsync());
        Click("CopiesNavigation"); await WaitUntil(() => window.SmokeReady, "Каталог файловых копий не загрузился.");
        Control<ComboBox>("CopyJobFilter").SelectedValue = job.Id;
        var localDate = latest.CompletedUtc.ToLocalTime().Date;
        var dateFilter = Control<ComboBox>("CopyDateFilter");
        var dates = dateFilter.Items.OfType<KeyValuePair<DateTime?, string>>().ToArray();
        var otherDate = localDate.AddDays(1);
        if (dates[0].Value != "Все даты" || !dates.Any(option => option.Key == localDate)
            || dates.Any(option => option.Key == otherDate))
            throw new InvalidOperationException("Фильтр не предлагает реальные даты из журнала.");
        dateFilter.ItemsSource = dates.Append(new KeyValuePair<DateTime?, string>(otherDate, "Дата без копий")).ToArray();
        dateFilter.SelectedValue = otherDate;
        if (Control<DataGrid>("Copies").Items.Count != 0)
            throw new InvalidOperationException("Фильтр даты показал копии за другой день.");
        dateFilter.ItemsSource = dates;
        dateFilter.SelectedValue = localDate;
        Control<DataGrid>("Copies").SelectedItem = Control<DataGrid>("Copies").Items.OfType<BackupCopyRow>().Single(row => row.Record.Id == latest.Id);
        await WaitUntil(() => window.SmokeReady && Control<Button>("RestoreFilesButton").IsEnabled, "Копии не готовы к проверке и восстановлению после обновления состояния агента.");
        window.UpdateLayout();
        if (!Control<Button>("RestoreFilesButton").IsVisible || !Control<Button>("RestoreFilesButton").IsEnabled
            || Control<Button>("ExtractOneCButton").IsVisible) throw new InvalidOperationException(
                $"Каталог не предлагает восстановление файлов: видимость {Control<Button>("RestoreFilesButton").Visibility}, доступ {Control<Button>("RestoreFilesButton").IsEnabled}, видимость извлечения 1С {Control<Button>("ExtractOneCButton").Visibility}.");
        if (!Control<TextBlock>("SelectedCopyPath").Text.Contains("архивов для восстановления: 2")
            || !Control<Button>("ExportCopyButton").Content.ToString()!.Contains("этот архив"))
            throw new InvalidOperationException("Каталог не объясняет зависимость инкремента от цепочки.");
        screenshot("files-incremental-catalog-compact");
        dateFilter.SelectedIndex = 0;
        Click("VerifyCopyButton"); await WaitUntil(() => window.SmokeReady, "Проверка файловой цепочки не завершилась.");
        if (!Control<TextBlock>("CopyVerificationStatus").Text.Contains("Файловая цепочка проверена: архивов 2"))
            throw new InvalidOperationException("Ручная проверка не проверила всю файловую цепочку.");
        var exported = Path.Combine(fixture, "exported-increment.zip");
        window.CopyExportDialogOverride = dialog => { dialog.FileName = exported; return true; };
        try
        {
            Click("ExportCopyButton"); await WaitUntil(() => window.SmokeReady, "Экспорт инкремента не завершился.");
            var exportedBytes = await File.ReadAllBytesAsync(exported);
            var originalBytes = await File.ReadAllBytesAsync(latest.Backup.Location);
            if (!Control<TextBlock>("CopyVerificationStatus").Text.Contains("полной основой (архивов: 2)")
                || !exportedBytes.SequenceEqual(originalBytes))
                throw new InvalidOperationException("Экспорт инкремента потерял архив или пояснение о цепочке.");
        }
        finally { window.CopyExportDialogOverride = null; }
        var parent = Path.Combine(fixture, "ordinary-restores"); Directory.CreateDirectory(parent);
        var savedTheme = window.ThemePicker.SelectedValue;
        try
        {
            window.LanguagePicker.SelectedValue = "en";
            foreach (var theme in new[] { "Light", "Dark" })
            {
                window.ThemePicker.SelectedValue = theme;
                var inspected = false;
                window.CopyRestoreDialogOpened = dialog => dialog.Dispatcher.BeginInvoke(() =>
                {
                    dialog.UpdateLayout();
                    inspected = dialog.Title == "Restore backup" && dialog.ChainStatus.Text.Contains("All 2 chain archives");
                    CheckEnglishLabels(dialog.Title, dialog.ChainStatus.Text, dialog.PasswordHint.Text,
                        dialog.FolderHint.Text, dialog.SpaceSummary.Text, dialog.SelectionStatus.Text);
                    screenshotDialog("restore-english-" + theme, dialog);
                    dialog.DialogResult = false;
                });
                Click("RestoreFilesButton");
                await WaitUntil(() => inspected && window.SmokeReady, "English restore plan was not displayed.");
            }
        }
        finally
        {
            window.CopyRestoreDialogOpened = null;
            window.ThemePicker.SelectedValue = savedTheme;
            window.LanguagePicker.SelectedValue = "ru";
        }
        var missing = first.Backup.Location + ".unavailable";
        File.Move(first.Backup.Location, missing);
        var dialogOpened = false;
        window.CopyRestoreDialogOpened = dialog => dialog.Dispatcher.BeginInvoke(() =>
        {
            dialogOpened = true;
            dialog.DialogResult = false;
        });
        try
        {
            Click("RestoreFilesButton");
            await WaitUntil(() => dialogOpened || Control<TextBlock>("CopyVerificationStatus").Text.Contains("Не найден архив"),
                "Проверка наличия полной основы не завершилась.");
            if (dialogOpened || !Control<TextBlock>("CopyVerificationStatus").Text.Contains(first.Backup.Location)
                || Directory.GetFileSystemEntries(parent).Length != 0)
                throw new InvalidOperationException("Восстановление начато без полной основы.");
        }
        finally
        {
            window.CopyRestoreDialogOpened = null;
            File.Move(missing, first.Backup.Location);
        }
        var restoreProgress = new List<FileRestoreProgress>();
        var progressCaptured = false;
        var selectionInspected = false;
        window.FileRestoreProgressObserved = value =>
        {
            restoreProgress.Add(value);
            if (!progressCaptured && value.Phase == FileRestorePhase.VerifyingFiles)
            { progressCaptured = true; screenshot("files-restore-progress-compact"); }
        };
        window.CopyRestoreDialogOpened = dialog => dialog.Dispatcher.BeginInvoke(async () =>
        {
            if (!Control<Button>("RecoveryKitsButton").IsVisible ||
                !((Button)dialog.FindName("ChooseFilesButton")).IsVisible ||
                File.ReadAllText(Path.Combine(DesktopPaths.DataDirectory, "desktop-restore-view.txt")) != "classic")
                throw new InvalidOperationException("После обновления скрыты комплекты, выбор файлов или изменена старая настройка.");
            var restore = (Button)dialog.FindName("ReviewButton");
            if (restore.IsEnabled || !((TextBlock)dialog.FindName("ChainStatus")).Text.Contains("(2)")
                || !((TextBlock)dialog.FindName("PasswordHint")).Text.Contains("не требуется"))
                throw new InvalidOperationException("Окно восстановления не показывает состояние цепочки или требует лишний пароль.");
            dialog.PickFolderOverride = picker => { picker.FolderName = parent; return true; };
            ((Button)dialog.FindName("PickFolderButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(() => !dialog.CheckingVolume, "Restore volume check did not complete.");
            if (!restore.IsEnabled || ((TextBox)dialog.FindName("TargetFolder")).Text != parent)
                throw new InvalidOperationException("Папка восстановления не видна до подтверждения.");
            dialog.UpdateLayout();
            screenshotDialog("files-restore-confirm", dialog);
            dialog.SelectionDialogOpened = selection => selection.Dispatcher.BeginInvoke(() =>
            {
                var search = (TextBox)selection.FindName("Search");
                var entries = (ListBox)selection.FindName("Entries");
                search.Text = "change.txt";
                if (entries.Items.Count != 1 || ((Button)selection.FindName("ApplyButton")).IsEnabled)
                    throw new InvalidOperationException("Содержимое копии не фильтруется по пути.");
                selection.UpdateLayout();
                screenshotDialog("files-restore-selection", selection);
                selectionInspected = true;
                selection.DialogResult = false;
                dialog.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                    () => ReviewAndRestore(dialog));
            });
            ((Button)dialog.FindName("ChooseFilesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        try
        {
            Click("RestoreFilesButton");
            await WaitUntil(() => window.SmokeReady && Control<TextBlock>("CopyVerificationStatus").Text.StartsWith("Восстановлено файлов"),
                "Восстановление через диалог не завершилось.");
        }
        finally
        {
            window.FileRestoreProgressObserved = null;
            window.CopyRestoreDialogOpened = null;
        }
        if (!Control<TextBlock>("CopyVerificationStatus").Text.Contains("Восстановлено файлов: 3; архивов в цепочке: 2"))
            throw new InvalidOperationException(Control<TextBlock>("CopyVerificationStatus").Text);
        if (!selectionInspected || !restoreProgress.Any(value => value.Phase == FileRestorePhase.TransferringArchive)
            || !restoreProgress.Any(value => value.Phase == FileRestorePhase.VerifyingFiles)
            || Control<Border>("CopyExportProgressPanel").Visibility != Visibility.Collapsed
            || !Control<TextBlock>("Status").Text.Contains("Файлы восстановлены"))
            throw new InvalidOperationException("Ход или конечный результат восстановления не показан в интерфейсе.");
        var restored = Directory.GetDirectories(parent).Single();
        if (await File.ReadAllTextAsync(Path.Combine(restored, "stable.txt")) != "unchanged"
            || await File.ReadAllTextAsync(Path.Combine(restored, "change.txt")) != "after"
            || await File.ReadAllTextAsync(Path.Combine(restored, "added.txt")) != "added"
            || File.Exists(Path.Combine(restored, "remove.txt")) || !Directory.Exists(Path.Combine(restored, "empty"))
            || beforeCatalog != JsonSerializer.Serialize(await catalog.ReadAsync()) || beforeHistory != JsonSerializer.Serialize(await history.ReadAsync()))
            throw new InvalidOperationException("Восстановленная цепочка или неизменность журнала не подтверждены.");
        screenshot("files-incremental-restored-compact");

        // A verified archive can still omit source files. Exercise the real source sharing
        // failure, manual verification, latest-copy audit, and restore warning together.
        var blocked = Path.Combine(source, "blocked.txt");
        await File.WriteAllTextAsync(blocked, "must be reported as skipped");
        Click("JobsNavigation");
        Control<DataGrid>("Jobs").SelectedItem = Control<DataGrid>("Jobs").Items.OfType<BackupJob>().Single(item => item.Id == job.Id);
        await WaitUntil(() => window.SmokeReady && Control<Button>("RunButton").IsEnabled, "Запуск неполной копии не готов.");
        using (var locked = new FileStream(blocked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Click("RunButton");
            await WaitUntil(() => window.SmokeReady, "Копирование доступных файлов не завершилось.");
        }
        var partial = (await catalog.ReadAsync()).Single(record => record.JobId == job.Id && record.Backup.FileSnapshot?.IsIncomplete == true);
        if (partial.Backup.FileSnapshot!.IsFull || partial.Backup.FileSnapshot.ParentSnapshotId != latest.Backup.FileSnapshot!.SnapshotId)
            throw new InvalidOperationException("Ошибка отдельного файла превратила инкремент в полную копию.");
        await WaitUntil(() => Control<TextBlock>("SelectedJobSummary").Text.Contains("Копия создана, есть предупреждения"),
            "Результат копирования с пропусками не обновился.");
        var summaryBrush = Control<TextBlock>("SelectedJobSummary").Foreground as System.Windows.Media.SolidColorBrush;
        var warningBrush = (System.Windows.Media.SolidColorBrush)window.FindResource("WarningBrush");
        if (summaryBrush?.Color != warningBrush.Color)
            throw new InvalidOperationException("Успешная копия с предупреждениями окрашена как ошибка.");
        if (!File.Exists(first.Backup.Location) || !File.Exists(latest.Backup.Location))
            throw new InvalidOperationException("Неполная копия удалила предыдущую файловую цепочку.");
        Click("CheckLatestCopiesButton");
        await WaitUntil(() => window.SmokeReady, "Проверка последней неполной копии не завершилась.");
        if (!Control<Expander>("StorageCheckResults").IsExpanded
            || !Control<Expander>("StorageCheckResults").Header.ToString()!.Contains("Неполных копий: 1")
            || !Control<TextBox>("StorageCheckDetails").Text.Contains(BackupCopyRow.IncompleteWarning))
            throw new InvalidOperationException("Проверка последних копий скрыла предупреждение о пропусках.");
        screenshot("files-partial-audit-compact");
        Click("CopiesNavigation");
        await WaitUntil(() => window.SmokeReady, "Каталог неполной копии не загрузился.");
        Control<ComboBox>("CopyJobFilter").SelectedValue = job.Id;
        Control<DataGrid>("Copies").SelectedItem = Control<DataGrid>("Copies").Items.OfType<BackupCopyRow>().Single(row => row.Record.Id == partial.Id);
        await WaitUntil(() => window.SmokeReady && Control<Button>("VerifyCopyButton").IsEnabled, "Проверка неполной копии недоступна.");
        if (!Control<TextBlock>("SelectedCopyPath").Text.StartsWith("Неполная копия"))
            throw new InvalidOperationException("Подпись выбранной копии скрывает пропущенные файлы.");
        if (!Control<TextBlock>("SelectedCopyPath").Text.Contains("Инкрементная копия")
            || !Control<TextBlock>("SelectedCopyPath").Text.Contains($"архивов для восстановления: {partial.Backup.FileSnapshot.Depth + 1}"))
            throw new InvalidOperationException("Подпись неполного инкремента скрывает зависимости восстановления.");
        Click("VerifyCopyButton");
        await WaitUntil(() => window.SmokeReady, "Ручная проверка неполной копии не завершилась.");
        var checkedPartial = Control<DataGrid>("Copies").Items.OfType<BackupCopyRow>().Single(row => row.Record.Id == partial.Id);
        if (!Control<TextBlock>("CopyVerificationStatus").Text.Contains(BackupCopyRow.IncompleteWarning)
            || !checkedPartial.CheckSummary.StartsWith("С пропусками") || checkedPartial.CheckTone != StatusTone.Warning
            || !checkedPartial.CheckHelp.Contains(BackupCopyRow.IncompleteWarning))
            throw new InvalidOperationException("Проверка целостности показала неполную копию как полную.");
        var partialParent = Path.Combine(fixture, "partial-restores"); Directory.CreateDirectory(partialParent);
        await window.RestoreSelectedFilesAsync(partialParent);
        var partialDirectory = Directory.GetDirectories(partialParent).Single();
        if (File.Exists(Path.Combine(partialDirectory, "blocked.txt"))
            || await File.ReadAllTextAsync(Path.Combine(partialDirectory, "stable.txt")) != "unchanged"
            || !Control<TextBlock>("CopyVerificationStatus").Text.Contains("blocked.txt")
            || !Control<TextBlock>("CopyVerificationStatus").Text.Contains("исходная копия неполная"))
            throw new InvalidOperationException("Восстановление неполной копии потеряло доступные файлы или предупреждение о пропусках.");
        screenshot("files-partial-restored-compact");
        if (Environment.GetEnvironmentVariable("SPBACKUP_TEST_FORMER_UNC") is { Length: > 0 } formerUnc)
            await VerifyFormerUncAsync(window, job, catalog, formerUnc, screenshot, screenshotDialog);
        if (Environment.GetEnvironmentVariable("SPBACKUP_TEST_CREATE_RECOVERY") is { Length: > 0 } recoveryFixture)
            await VerifySplitRestoreAndExportAsync(window, catalog, recoveryFixture, screenshotDialog);
        window.Width = 1100; window.Height = 740;
        Click("JobsNavigation");
        var jobsGrid = Control<DataGrid>("Jobs");
        jobsGrid.SelectedItem = jobsGrid.Items.OfType<BackupJob>().Single(item => item.Id == job.Id);
        var ownerHandle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        var archiveAction = Control<MenuItem>("DeleteButton");
        var catalogBefore = JsonSerializer.Serialize(await catalog.ReadAsync());
        foreach (var choice in new[] { "cancel", "delete", "keep" })
        {
            RequireRecovery(archiveAction.IsEnabled, "Архивирование недоступно для локального задания.");
            window.DeleteJobDialogOpened = dialog => dialog.Loaded += (_, _) =>
            {
                if (choice == "cancel") dialog.DialogResult = false;
                else ((Button)dialog.FindName(choice == "keep" ? "KeepCopiesButton" : "DeleteCopiesButton"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            var answer = choice == "delete"
                ? AnswerRecoveryConfirmationAsync(ownerHandle, "Подтвердите удаление копий", false, job.Name, "без возможности восстановления")
                : Task.CompletedTask;
            try { archiveAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); }
            finally { window.DeleteJobDialogOpened = null; }
            await answer;
            await WaitUntil(() => window.SmokeReady, "Архивирование не завершилось.");
            RequireRecovery((await store.LoadAsync()).Any(item => item.Id == job.Id) == (choice != "keep"),
                "Отмена или подтверждение архивирования не отражены в активных заданиях.");
        }
        var archived = await new JobStore(Path.Combine(DesktopPaths.DataDirectory, "archive", "jobs.json")).LoadAsync();
        RequireRecovery(archived.Single(item => item.Id == job.Id).Enabled == false,
            "В архив попало включённое расписание.");
        Click("CopiesNavigation");
        await WaitUntil(() => window.SmokeReady, "Копии после архивирования не загрузились.");
        Click("ResetCopyFiltersButton");
        Control<ComboBox>("CopyJobFilter").SelectedValue = job.Id;
        var copiesGrid = Control<DataGrid>("Copies");
        var archivedPoint = copiesGrid.Items.OfType<BackupCopyRow>().Single(item => item.Record.Id == partial.Id);
        copiesGrid.SelectedItem = archivedPoint;
        window.UpdateLayout();
        RequireRecovery(archivedPoint.JobName.Contains("(архив)") && Control<Button>("RestoreFilesButton").IsEnabled
            && Control<ListBox>("CopyBrowser").SelectedItem == Control<ComboBox>("CopyJobFilter").SelectedItem,
            "Архив задания потерял привязку к копии или восстановление.");
        var archivedParent = Directory.CreateDirectory(Path.Combine(fixture, "archived-restores")).FullName;
        await window.RestoreSelectedFilesAsync(archivedParent);
        var archivedFolder = Directory.GetDirectories(archivedParent).Single();
        RequireRecovery(await File.ReadAllTextAsync(Path.Combine(archivedFolder, "stable.txt")) == "unchanged"
            && catalogBefore == JsonSerializer.Serialize(await catalog.ReadAsync()),
            "Архивирование изменило каталог или нарушило восстановление.");
        screenshot("files-archived-restored");
        Click("ResetCopyFiltersButton");

        Click("JobsNavigation");
        Click("NewJobButton");
        const string deleteJobName = "Документы — удаление копий";
        Control<TextBox>("JobName").Text = deleteJobName;
        Control<ComboBox>("Kind").SelectedItem = DatabaseKind.FilesAndFolders;
        Control<TextBox>("Source").Text = source;
        Click("NextStepButton");
        var deleteStorage = Directory.CreateDirectory(Path.Combine(fixture, "delete-job-copies")).FullName;
        Control<TextBox>("Destination").Text = deleteStorage;
        Click("NextStepButton");
        Control<ComboBox>("Schedule").SelectedValue = ScheduleKind.Manual;
        Click("NextStepButton");
        Click("SaveButton");
        await WaitUntil(() => window.SmokeReady && jobsGrid.SelectedItem is BackupJob saved && saved.Name == deleteJobName,
            "Тестовое задание для удаления не сохранено.");
        var deleteJob = (BackupJob)jobsGrid.SelectedItem;
        Click("RunButton");
        await WaitUntil(() => window.SmokeReady && Directory.GetFiles(deleteStorage, "*.zip").Length == 1,
            "Копия для проверки удаления не создана.");
        var deletedCopy = (await catalog.ReadAsync()).Single(record => record.JobId == deleteJob.Id);
        var unrelated = Path.Combine(deleteStorage, "unregistered.txt");
        await File.WriteAllTextAsync(unrelated, "keep");
        var runBefore = (await history.ReadAsync()).Single(run => run.JobId == deleteJob.Id);
        window.DeleteJobDialogOpened = dialog => dialog.Loaded += (_, _) =>
        {
            screenshotDialog("delete-job-choices", dialog);
            ((Button)dialog.FindName("DeleteCopiesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        var confirm = AnswerRecoveryConfirmationAsync(ownerHandle, "Подтвердите удаление копий", true,
            deleteJobName, "без возможности восстановления");
        try { archiveAction.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); }
        finally { window.DeleteJobDialogOpened = null; }
        await confirm;
        await WaitUntil(() => window.SmokeReady && !File.Exists(deletedCopy.Backup.Location), "Копия после подтверждения не удалена.");
        RequireRecovery((await store.LoadAsync()).All(item => item.Id != deleteJob.Id)
            && (await catalog.ReadAsync()).All(record => record.JobId != deleteJob.Id)
            && (await history.ReadAsync()).Any(run => run.RunId == runBefore.RunId)
            && File.Exists(partial.Backup.Location) && await File.ReadAllTextAsync(unrelated) == "keep",
            "Удаление задания затронуло историю, чужие копии или незарегистрированные файлы.");
        screenshot("delete-job-confirmed");
    }
}
