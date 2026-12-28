using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private int wizardStep;
    private bool editorOpen;
    private BackupJob? selectionBeforeEdit;
    private string? copiedSourceName;

    private void EditorFieldChanged(object sender, RoutedEventArgs e)
    {
        if (!editorOpen || persisting || WizardError.Visibility != Visibility.Visible) return;
        WizardError.Visibility = Visibility.Collapsed;
        Status.Text = DesktopLanguage.Text("UiJobUnsaved");
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !e.Handled)
        {
            var search = JobSearch.IsVisible ? JobSearch : CopySearch.IsVisible ? CopySearch : HistorySearch.IsVisible ? HistorySearch : null;
            if (search is not null) { search.Focus(); search.SelectAll(); e.Handled = true; }
            return;
        }
        if (e.Key != Key.Escape || persisting || e.Handled) return;
        if (ChangesLocked && editorOpen && EditorCard.IsVisible)
        {
            IndicateEditLock();
            e.Handled = true;
            return;
        }
        if (Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
        if (DeliveryDetails.IsKeyboardFocusWithin)
        {
            ToggleDeliveryDetails(false);
            e.Handled = true;
            return;
        }
        if (editorOpen && EditorCard.IsVisible)
        { CancelEditor_Click(sender, e); e.Handled = true; }
        else if (CopiesView.IsVisible) { ShowPage("jobs"); Jobs.Focus(); e.Handled = true; }
    }

    private Button? editorReturnButton;

    private void OpenEditor(Button returnButton)
    {
        if (ChangesLocked) return;
        editorReturnButton = returnButton;
        editorOpen = true;
        EditorTitle.Text = editingId is null ? DesktopLanguage.Text("UiWizardNew") : DesktopLanguage.Text("UiWizardEdit");
        JobListCard.Visibility = Visibility.Collapsed;
        EditorCard.Visibility = Visibility.Visible;
        SetWizardStep(0);
        RememberEditorDraft();
        UpdateRunControls();
        JobName.Focus();
    }

    private void CloseEditor()
    {
        ++postgresToolSearchGeneration;
        editorOpen = false;
        editorBaseline = null;
        editorContainsImportedDraft = false;
        copiedSourceName = null;
        EditorCard.Visibility = Visibility.Collapsed;
        JobListCard.Visibility = Visibility.Visible;
        WizardError.Visibility = Visibility.Collapsed;
        UpdateRunControls();
    }

    private void EditJob_Click(object sender, RoutedEventArgs e)
    {
        if (!EditJobButton.IsEnabled) return;
        if (Jobs.SelectedItem is ExternalBackupTask task) { _ = OpenObservationTaskAsync(task.Id); return; }
        if (Jobs.SelectedItem is not BackupJob job) return;
        selectionBeforeEdit = job;
        LoadJobEditor(job);
        OpenEditor(EditJobButton);
    }

    private void DuplicateJob_Click(object sender, RoutedEventArgs e)
    {
        if (!DuplicateJobButton.IsEnabled || Jobs.SelectedItem is not BackupJob job) return;
        selectionBeforeEdit = job;
        LoadJobEditor(job);
        editingId = null;
        var name = job.Name + (" " + DesktopLanguage.Text("UiCopy"));
        var suffix = 2;
        while (jobs.Any(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)))
            name = job.Name + (" " + DesktopLanguage.Text("UiCopy") + " ") + suffix++;
        JobName.Text = name;
        copiedSourceName = name;
        Enabled.IsChecked = false;
        OpenEditor(EditJobButton);
        WizardHint.Text = DesktopLanguage.Text("UiSettingsCopiedFrom") + job.Name + DesktopLanguage.Text("UiSelectADifferentSourceToFillIn");
        JobName.SelectAll();
    }

    private void UpdateCopiedSourceName(string? baseName = null)
    {
        if (!editorOpen || copiedSourceName is null || JobName.Text != copiedSourceName
            || Kind.SelectedItem is not (DatabaseKind.OneCFile or DatabaseKind.FilesAndFolders)) return;
        try
        {
            var source = Source.Text.Trim();
            if (!Path.IsPathFullyQualified(source)) return;
            var path = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Kind.SelectedItem is DatabaseKind.OneCFile
                && Path.GetFileName(path).Equals("1Cv8.1CD", StringComparison.OrdinalIgnoreCase))
                path = Path.GetDirectoryName(path) ?? "";
            var name = string.IsNullOrWhiteSpace(baseName) ? Path.GetFileName(path) : baseName;
            if (string.IsNullOrWhiteSpace(name)) return;
            JobName.Text = copiedSourceName = name;
        }
        catch (ArgumentException) { /* Incomplete manually entered paths are not a name suggestion. */ }
    }

    private void Jobs_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Jobs, e.OriginalSource as DependencyObject) is not DataGridRow row) return;
        Jobs.SelectedItem = row.Item;
        if (row.Item is BackupJob) ShowLatestCopy_Click(sender, e);
        else if (ChangesLocked) IndicateEditLock();
        else EditJob_Click(sender, e);
    }

    private async void ToggleJobSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (!JobScheduleButton.IsEnabled) return;
        if (Jobs.SelectedItem is ExternalBackupTask task) { await ToggleObservationTaskAsync(task); return; }
        if (!canSave || persisting || Jobs.SelectedItem is not BackupJob selected) return;
        var job = jobs.FirstOrDefault(candidate => candidate.Id == selected.Id);
        if (job is null || job.ScheduleKind == ScheduleKind.Manual) return;
        var updated = job with { Enabled = !job.Enabled };
        if (!await PersistAsync(jobs.Select(candidate => candidate.Id == job.Id ? updated : candidate).ToList())) return;
        Jobs.SelectedItem = updated;
        Status.Text = updated.Enabled
            ? backgroundBusy || schedulingTask is not null
                ? DesktopLanguage.Text("UiScheduleEnabledChangesTakeEffectWhenThe")
                : DesktopLanguage.Text("UiScheduleEnabledTurnOnAutomaticBackupsTo")
            : DesktopLanguage.Text("UiScheduleDisabledManualBackupsRemainAvailableAlready");
    }

    private async void CancelEditor_Click(object sender, RoutedEventArgs e)
    {
        if (persisting || !await ConfirmLeavingEditorAsync()) return;
        // Saving from the confirmation has already closed the editor.
        if (!editorOpen) return;
        CloseEditor();
        // Reload the saved model; draft fields are never used by a manual run.
        if (selectionBeforeEdit is not null) Jobs.SelectedItem = jobs.FirstOrDefault(job => job.Id == selectionBeforeEdit.Id);
        if (Jobs.SelectedItem is BackupJob saved) LoadJobEditor(saved);
        Status.Text = DesktopLanguage.Text("UiChangesNotSaved");
        if (editorReturnButton is { IsVisible: true, IsEnabled: true }) editorReturnButton.Focus();
        else JobsNavigation.Focus();
    }

    private void PreviousStep_Click(object sender, RoutedEventArgs e)
    { if (wizardStep > 0 && !persisting) SetWizardStep(wizardStep - 1); }

    private void NextStep_Click(object sender, RoutedEventArgs e)
    {
        if (!editorOpen || persisting || !ValidateWizardStep(wizardStep)) return;
        SetWizardStep(Math.Min(3, wizardStep + 1));
    }

    private void UpdateEditorSpacing()
    {
        if (JobEditor is null || WizardHint is null) return;
        var compact = ActualHeight < 650;
        JobEditor.Margin = compact || wizardStep == 3 ? new Thickness(20, 8, 20, 8) : new Thickness(20, 16, 20, 16);
        WizardHint.Margin = new Thickness(0, 6, 0, compact ? 6 : wizardStep == 3 ? 8 : 16);
    }

    private void SetWizardStep(int step, bool keepError = false)
    {
        wizardStep = step;
        BaseStep.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        StorageStep.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        ScheduleStep.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        ReviewStep.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        PreviousStepButton.IsEnabled = step > 0;
        NextStepButton.Visibility = step < 3 ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        UpdateEditorSpacing();
        var labels = new[] { DesktopLanguage.Text("UiSource"), DesktopLanguage.Text("UiStorage"), DesktopLanguage.Text("UiSchedule"), DesktopLanguage.Text("UiReview") };
        WizardProgress.Inlines.Clear();
        WizardProgress.Inlines.Add(new Run((string.Format(DesktopLanguage.Text("UiStepOf"), step + 1, labels.Length) + "   ")));
        for (var i = 0; i < labels.Length; i++)
        {
            if (i > 0) WizardProgress.Inlines.Add(new Run("   →   "));
            var label = new Run(labels[i]);
            if (i == step)
            {
                label.FontWeight = FontWeights.Bold;
                label.SetResourceReference(ForegroundProperty, "LinkBrush");
            }
            WizardProgress.Inlines.Add(label);
        }
        (WizardHeading.Text, WizardHint.Text) = step switch
        {
            0 => (DesktopLanguage.Text("UiSourceQuestion"), BackupSetupGuidance.SourceExample(Kind.SelectedItem is DatabaseKind kind ? kind : DatabaseKind.OneCFile)),
            1 => (DesktopLanguage.Text("UiStorageQuestion"), DesktopLanguage.Text("UiStorageAdvice")),
            2 => (DesktopLanguage.Text("UiScheduleQuestion"), DesktopLanguage.Text("UiScheduleAdvice")),
            _ => (DesktopLanguage.Text("UiReviewQuestion"), DesktopLanguage.Text("UiReviewAdvice"))
        };
        UpdateFileBackupControls();
        if (!keepError)
        {
            WizardError.Visibility = Visibility.Collapsed;
            Status.Text = DesktopLanguage.Text("UiJobUnsaved");
        }
        if (step is 2 or 3) UpdateSchedulePreview();
        if (step == 3)
        {
            var type = Kind.SelectedItem switch { DatabaseKind.SqlServer => "MS SQL", DatabaseKind.PostgreSql => "PostgreSQL", DatabaseKind.FilesAndFolders => DesktopLanguage.Text("UiWizardFiles"), DatabaseKind.WebDav => DesktopLanguage.Text("UiWizardWebDav"), _ => DesktopLanguage.Text("UiWizardOneC") };
            var method = Kind.SelectedItem is DatabaseKind.OneCFile
                ? OneCMethodPicker.SelectedValue is OneCBackupMethod.FileArchive ? DesktopLanguage.Text("UiWizardOneCZip") : DesktopLanguage.Text("UiWizardPlatformDump")
                : Kind.SelectedItem is DatabaseKind.FilesAndFolders or DatabaseKind.WebDav
                    ? FileBackupModePicker.SelectedValue is FileBackupMode.Incremental ? DesktopLanguage.Text("UiWizardIncrement") : DesktopLanguage.Text("UiWizardFull")
                    : Kind.SelectedItem is DatabaseKind.SqlServer ? DesktopLanguage.Text("UiWizardBak") : DesktopLanguage.Text("UiWizardPg");
            var schedule = Schedule.SelectedValue is ScheduleKind.Manual ? DesktopLanguage.Text("UiWizardManual")
                : Enabled.IsChecked != true ? DesktopLanguage.Text("UiWizardDisabled")
                : Schedule.SelectedValue is ScheduleKind.SystemStartup ? DesktopLanguage.Text("UiWizardOnBoot")
                : (Schedule.SelectedValue is ScheduleKind.Weekly ? DesktopLanguage.Text("UiWizardDays") + string.Join(", ", DayControls.Where(day => day.Box.IsChecked == true).Select(day => day.Box.Content)) : DesktopLanguage.Text("UiWizardDaily")) + " · " + DailyAt.Text.Trim();
            if (Enabled.IsChecked == true && Schedule.SelectedValue is ScheduleKind kind && ReadCatchUpWindow(kind) is > 0 and var minutes)
                schedule += string.Format(DesktopLanguage.Text("UiWizardCatchUp"), minutes);
            var format = EncryptArchive.IsChecked == true ? DesktopLanguage.Text("UiWizardEncrypted")
                : ArchiveCopies.IsChecked == true || OneCMethodPicker.SelectedValue is OneCBackupMethod.FileArchive && Kind.SelectedItem is DatabaseKind.OneCFile
                    ? DesktopLanguage.Text("UiWizardZip") : DesktopLanguage.Text("UiWizardNative");
            var connection = Kind.SelectedItem is DatabaseKind.SqlServer ? DesktopLanguage.Text("UiWizardServer") + SqlBackupServer.Text.Trim()
                : Kind.SelectedItem is DatabaseKind.PostgreSql ? DesktopLanguage.Text("UiWizardServer") + PgHost.Text.Trim() + ":" + PgPort.Text.Trim() : "";
            var ftpAddress = Storage.SelectedValue is StorageKind.Ftp ? DesktopLanguage.Text("UiWizardFtpServer") + FtpHost.Text.Trim() + ":" + FtpPort.Text.Trim()
                + (FtpTls.IsChecked == true ? " (FTPS)" : DesktopLanguage.Text("UiWizardPlain")) : "";
            var platformDescription = Kind.SelectedItem is DatabaseKind.OneCFile && OneCMethodPicker.SelectedValue is OneCBackupMethod.PlatformDump
                ? DesktopLanguage.Text("UiWizardPlatform") + (AutoOneCPlatform.IsChecked == true
                    ? string.IsNullOrWhiteSpace(OneCPlatformVersion.Text) ? DesktopLanguage.Text("UiWizardLatest") : DesktopLanguage.Text("UiWizardVersion") + OneCPlatformVersion.Text.Trim()
                    : OneCExecutable.Text.Trim()) : "";
            var zoneDescription = "";
            var extraDestinations = additionalDestinations.Count == 0 ? "" : DesktopLanguage.Text("UiWizardExtra") + string.Join("\n", additionalDestinations.Select(destination => "• " + destination.Description
                + (destination.KeepLast is null ? " (" + KeepLast.Text.Trim() + ")" : "")));
            var temporary = string.IsNullOrWhiteSpace(TemporaryFolder.Text)
                ? Path.Combine(DesktopPaths.DataDirectory, "work") + DesktopLanguage.Text("UiWizardDefault") : TemporaryFolder.Text.Trim();
            WizardSummary.Text = string.Format(DesktopLanguage.Text("UiWizardSummary"),
                JobName.Text.Trim(),
                type,
                Source.Text.Trim(),
                connection,
                method,
                platformDescription,
                (Storage.SelectedItem as KeyValuePair<StorageKind, string>?)?.Value,
                ftpAddress,
                (Storage.SelectedValue is StorageKind.GoogleDrive ? googleDriveSettings?.FolderName : Destination.Text.Trim()),
                extraDestinations,
                temporary,
                format,
                schedule,
                zoneDescription,
                KeepLast.Text.Trim());
            WizardSummary.Text += "\n\n" + NextRun.Text;
            if (Kind.SelectedItem is DatabaseKind.SqlServer)
                WizardSummary.Text += DesktopLanguage.Text("UiWizardSqlLogin") + (SelectedSqlAuthentication == SqlServerAuthentication.Windows
                    ? DesktopLanguage.Text("UiWizardWinUser") : DesktopLanguage.Text("UiWizardSqlUser"))
                    + DesktopLanguage.Text("UiWizardSqlCert") + (SqlTrustServerCertificate.IsChecked == true ? DesktopLanguage.Text("UiWizardOff") : DesktopLanguage.Text("UiWizardOn"))
                    + DesktopLanguage.Text("UiWizardSqlEncryption") + (SqlAllowUnencrypted.IsChecked == true ? DesktopLanguage.Text("UiWizardOptional") : DesktopLanguage.Text("UiWizardRequired"))
                    + DesktopLanguage.Text("UiWizardSqlDir") + SqlServerDirectory.Text.Trim()
                    + DesktopLanguage.Text("UiWizardAgentDir") + SqlAgentDirectory.Text.Trim();
            if (Kind.SelectedItem is DatabaseKind.PostgreSql)
                WizardSummary.Text += DesktopLanguage.Text("UiWizardPgLogin") + (UseSavedPostgreSqlPassword ? DesktopLanguage.Text("UiWizardPgPassword") : DesktopLanguage.Text("UiWizardPgSettings"));
            if (Storage.SelectedValue is StorageKind.NetworkShare)
                WizardSummary.Text += DesktopLanguage.Text("UiWizardNetwork") + (NetworkUseCredentials.IsChecked == true ? DesktopLanguage.Text("UiWizardNas") : DesktopLanguage.Text("UiWizardService"));
            if (Kind.SelectedItem is DatabaseKind.PostgreSql)
                WizardSummary.Text += DesktopLanguage.Text("UiWizardSecurity") + (PgTlsRequired.IsChecked == true ? DesktopLanguage.Text("UiWizardTls") : DesktopLanguage.Text("UiWizardPgPrevious"));
            if (Kind.SelectedItem is DatabaseKind.FilesAndFolders or DatabaseKind.WebDav && FileBackupModePicker.SelectedValue is FileBackupMode.Incremental)
                WizardSummary.Text += "\n" + FullBackupPlanDescription + DesktopLanguage.Text("UiWizardDependencies");
            ReviewTechnicalDetails.IsExpanded = false;
            ReviewJobName.Text = JobName.Text.Trim();
            ReviewJobName.ToolTip = ReviewJobName.Text;
            var sourceLabel = Source.Text.Trim();
            if (Kind.SelectedItem is DatabaseKind.OneCFile or DatabaseKind.FilesAndFolders)
            {
                sourceLabel = Path.GetFileName(Path.TrimEndingDirectorySeparator(sourceLabel));
                if (string.IsNullOrEmpty(sourceLabel)) sourceLabel = Source.Text.Trim();
            }
            ReviewDatabase.Text = type + " · " + sourceLabel;
            ReviewDatabase.ToolTip = Source.Text.Trim() + connection;
            var shortMethod = Kind.SelectedItem switch
            {
                DatabaseKind.SqlServer => "SQL .bak", DatabaseKind.PostgreSql => "PG .dump",
                DatabaseKind.FilesAndFolders or DatabaseKind.WebDav => FileBackupModePicker.SelectedValue is FileBackupMode.Incremental ? DesktopLanguage.Text("UiWizardShortIncrement") : DesktopLanguage.Text("UiWizardShortFull"),
                _ => OneCMethodPicker.SelectedValue is OneCBackupMethod.FileArchive ? DesktopLanguage.Text("UiWizardDirect") : DesktopLanguage.Text("UiWizardShortDump")
            };
            if (Kind.SelectedItem is DatabaseKind.OneCFile && OneCMethodPicker.SelectedValue is OneCBackupMethod.FileArchive)
            {
                shortMethod += AllowOpenOneCDatabase.IsChecked == true ? DesktopLanguage.Text("UiWizardRisk") : DesktopLanguage.Text("UiWizardClosed");
                if (AllowOpenOneCDatabase.IsChecked == true) WizardSummary.Text += "\n\n" + DesktopLanguage.Text("UiWizardOpenRisk");
            }
            ReviewFormat.Text = format + " · " + shortMethod;
            ReviewFormat.ToolTip = ReviewFormat.Text + platformDescription;
            static string StorageLabel(StorageKind kind, bool tls) => kind switch
            { StorageKind.WebDav => "WebDAV", StorageKind.GoogleDrive => "Google Drive", StorageKind.RemoteGateway => DesktopLanguage.Text("UiWizardGatewayShort"), StorageKind.Ftp => tls ? "FTPS" : "FTP", StorageKind.NetworkShare => DesktopLanguage.Text("UiWizardNetworkShort"), _ => DesktopLanguage.Text("UiWizardDriveShort") };
            var storageSummaries = new[] { StorageLabel((StorageKind)Storage.SelectedValue, FtpTls.IsChecked == true) + " — " + KeepLast.Text.Trim() }
                .Concat(additionalDestinations.Select(destination => StorageLabel(destination.StorageKind, destination.Ftp?.UseTls == true)
                    + " — " + (destination.KeepLast?.ToString(CultureInfo.InvariantCulture) ?? KeepLast.Text.Trim())));
            ReviewStorages.Text = string.Join("; ", storageSummaries) + DesktopLanguage.Text("UiWizardCopies");
            ReviewStorages.ToolTip = (Storage.SelectedValue is StorageKind.GoogleDrive ? googleDriveSettings?.FolderName : Destination.Text.Trim()) + ftpAddress + extraDestinations;
            ReviewSchedule.Text = schedule;
            ReviewSchedule.ToolTip = schedule + zoneDescription + "\n" + NextRun.Text;
            ReviewTemporary.Text = temporary;
            ReviewTemporary.ToolTip = temporary;
        }
        // Realize the scroll content before focusing a field on a newly opened step.
        UpdateLayout();
        EditorScroll.ScrollToTop();
    }

    private bool RejectWizard(string message, int step, FrameworkElement field)
    {
        SetWizardStep(step, keepError: true);
        WizardError.Text = message;
        WizardError.Visibility = Visibility.Visible;
        Status.Text = DesktopLanguage.Text("UiWizardUnsaved") + message;
        for (DependencyObject? parent = field; parent is not null; parent = LogicalTreeHelper.GetParent(parent))
            if (parent is Expander expander) expander.IsExpanded = true;
        field.BringIntoView(); field.Focus();
        return false;
    }

    private bool ValidateWizardStep(int step) => ValidateWizardStep(step, out _);

    private bool ValidateWizardStep(int step, out BackupJob? storageProbe)
    {
        storageProbe = null;
        if (step == 0)
        {
            if (Kind.SelectedItem is DatabaseKind databaseKind
                && BackupSetupGuidance.DatabaseServerError(databaseKind, databaseKind == DatabaseKind.SqlServer ? SqlBackupServer.Text : PgHost.Text) is { } serverError)
                return RejectWizard(serverError, 0, databaseKind == DatabaseKind.SqlServer ? SqlBackupServer : PgHost);
            if (Kind.SelectedItem is DatabaseKind selectedKind && BackupSetupGuidance.DatabaseNameError(selectedKind, Source.Text) is { } sourceError)
                return RejectWizard(sourceError, 0, Source);
            if (string.IsNullOrWhiteSpace(JobName.Text)) return RejectWizard(DesktopLanguage.Text("UiEnterANameSuchAsAccounting"), 0, JobName);
            if (string.IsNullOrWhiteSpace(Source.Text)) return RejectWizard(Kind.SelectedItem is DatabaseKind.FilesAndFolders
                ? DesktopLanguage.Text("UiSelectASourceFileOrFolder") : Kind.SelectedItem is DatabaseKind.WebDav ? DesktopLanguage.Text("UiEnterTheWebdavFolderHttpsUrl") : DesktopLanguage.Text("UiSelectA1CDatabaseFolderOrEnter"), 0, Source);
            if (Kind.SelectedItem is DatabaseKind.FilesAndFolders)
            {
                if (!Path.IsPathFullyQualified(Source.Text.Trim())) return RejectWizard(DesktopLanguage.Text("UiSelectAFileOrFolderOrEnter"), 0, Source);
                if (FileBackupModePicker.SelectedValue is FileBackupMode.Incremental && SelectedFullBackupDay is null
                    && (!int.TryParse(FullBackupEvery.Text, out var every) || every is < 1 or > 365))
                    return RejectWizard(DesktopLanguage.Text("UiEnter1365ArchivesPerIncrementalChain"), 0, FullBackupEvery);
            }
            if (Kind.SelectedItem is DatabaseKind.WebDav)
            {
                var errors = WebDavSettings.ValidateSource(Source.Text.Trim());
                if (errors.Count != 0) return RejectWizard(string.Join(" ", errors), 0, Source);
                if (WebDavKeyForSource is null) return RejectWizard(DesktopLanguage.Text("UiClickUsernameAndPasswordToSaveThe"), 0, WebDavCredentialsButton);
                if (!int.TryParse(WebDavTimeout.Text, out var timeout) || timeout is < 1 or > 1440)
                    return RejectWizard(DesktopLanguage.Text("UiWebdavTimeoutMustBe11440Minutes"), 0, WebDavTimeout);
                if (FileBackupModePicker.SelectedValue is FileBackupMode.Incremental && SelectedFullBackupDay is null
                    && (!int.TryParse(FullBackupEvery.Text, out var every) || every is < 1 or > 365))
                    return RejectWizard(DesktopLanguage.Text("UiEnter1365ArchivesPerChain"), 0, FullBackupEvery);
            }
            if (Kind.SelectedItem is DatabaseKind.OneCFile && OneCMethodPicker.SelectedValue is OneCBackupMethod.PlatformDump)
            {
                if (!Path.IsPathFullyQualified(Source.Text.Trim()))
                    return RejectWizard(DesktopLanguage.Text("UiEnterTheFull1CDatabasePath"), 0, Source);
                if (oneCUsername is not null && OneCCredentialForSource is null)
                    return RejectWizard(DesktopLanguage.Text("UiReEnterCredentialsForThis1CDatabase"), 0, OneCCredentialsButton);
                if (AutoOneCPlatform.IsChecked != true && string.IsNullOrWhiteSpace(OneCExecutable.Text)) return RejectWizard(DesktopLanguage.Text("UiSelect1Cv8ExeForDtExportDatabase"), 0, OneCExecutable);
                if (!int.TryParse(OneCTimeout.Text, out var timeout)) return RejectWizard(DesktopLanguage.Text("UiEnterAWholeNumberOfMinutesFor"), 0, OneCTimeout);
                var errors = ReadOneCSettings(timeout).Validate();
                if (errors.Count != 0) return RejectWizard(string.Join(" ", errors), 0, OneCExecutable);
            }
            if (Kind.SelectedItem is DatabaseKind.OneCFile && !Path.IsPathFullyQualified(Source.Text.Trim()))
                return RejectWizard(DesktopLanguage.Text("UiEnterAFullPathSuchAsD2"), 0, Source);
            if (Kind.SelectedItem is DatabaseKind.SqlServer)
            {
                if (string.IsNullOrWhiteSpace(SqlBackupServer.Text))
                    return RejectWizard(DesktopLanguage.Text("UiEnterTheSqlServerHostOrInstance"), 0, SqlBackupServer);
                if (!int.TryParse(SqlBackupTimeout.Text, out var timeout)) return RejectWizard(DesktopLanguage.Text("UiEnterAWholeNumberOfMinutesFor"), 0, SqlBackupTimeout);
                if (SelectedSqlAuthentication == SqlServerAuthentication.SqlServer && string.IsNullOrWhiteSpace(SqlCredentialForServer))
                    return RejectWizard(DesktopLanguage.Text("UiClickSetSqlServerCredentialsAndSave"), 0, SqlCredentialsButton);
                var errors = ReadSqlSettings(timeout).Validate();
                if (errors.Count != 0) return RejectWizard(string.Join(" ", errors), 0, SqlBackupServer);
            }
            if (Kind.SelectedItem is DatabaseKind.PostgreSql)
            {
                if (string.IsNullOrWhiteSpace(PgHost.Text))
                    return RejectWizard(DesktopLanguage.Text("UiEnterThePostgresqlHost"), 0, PgHost);
                if (!int.TryParse(PgPort.Text, out var port) || port is < 1 or > 65535)
                    return RejectWizard(DesktopLanguage.Text("UiPostgresqlPortMustBe165535"), 0, PgPort);
                if (string.IsNullOrWhiteSpace(PgUsername.Text))
                    return RejectWizard(DesktopLanguage.Text("UiEnterThePostgresqlUser"), 0, PgUsername);
                if (UseSavedPostgreSqlPassword && PostgreSqlKeyFor(port) is null)
                    return RejectWizard(DesktopLanguage.Text("UiClickSetPostgresqlPasswordAndSaveThis"), 0, PgCredentialsButton);
                if (string.IsNullOrWhiteSpace(PgDumpPath.Text) || string.IsNullOrWhiteSpace(PgRestorePath.Text))
                    return RejectWizard(DesktopLanguage.Text("UiClickFindPostgresqlOnThisPcOr"), 0, FindPostgreSqlToolsButton);
                if (!Path.IsPathFullyQualified(PgDumpPath.Text.Trim()))
                    return RejectWizard(DesktopLanguage.Text("UiSelectPgDumpExeOrEnterIts"), 0, PgDumpPath);
                if (!Path.IsPathFullyQualified(PgRestorePath.Text.Trim()))
                    return RejectWizard(DesktopLanguage.Text("UiSelectPgRestoreExeOrEnterIts"), 0, PgRestorePath);
                if (!int.TryParse(PgTimeout.Text, out var timeout)) return RejectWizard(DesktopLanguage.Text("UiEnterAWholeNumberOfMinutesFor"), 0, PgTimeout);
                var settings = ReadPostgreSqlSettings(port, timeout);
                var errors = (new BackupJob { Name = JobName.Text.Trim(), Source = Source.Text.Trim(), Kind = DatabaseKind.PostgreSql,
                    DestinationDirectory = Path.GetTempPath(), PostgreSql = settings }).Validate();
                if (errors.Count != 0) return RejectWizard(string.Join(" ", errors), 0, PgHost);
            }
        }
        if (step == 1)
        {
            var temporary = string.IsNullOrWhiteSpace(TemporaryFolder.Text) ? null : TemporaryFolder.Text.Trim();
            if (temporary is not null && (!Path.IsPathFullyQualified(temporary) || temporary.Any(char.IsControl)))
                return RejectWizard(DesktopLanguage.Text("UiFullTempPath"), 1, TemporaryFolder);
            if (string.IsNullOrWhiteSpace(Destination.Text)) return RejectWizard(DesktopLanguage.Text("UiChooseBackupFolder"), 1, Destination);
            if (Storage.SelectedValue is StorageKind.LocalDirectory or StorageKind.NetworkShare && !Path.IsPathFullyQualified(Destination.Text.Trim()))
                return RejectWizard(DesktopLanguage.Text("UiFullFolderPath"), 1, Destination);
            var ftpPort = 21;
            if (Storage.SelectedValue is StorageKind.Ftp)
            {
                var addressError = FtpAccessDraft.ValidateAddress(FtpHost.Text, FtpPort.Text, out ftpPort);
                if (addressError is not null)
                    return RejectWizard(addressError, 1, ftpPort is < 1 or > 65535 ? FtpPort : FtpHost);
                if (FtpKeyFor(ftpPort) is null)
                    return RejectWizard(DesktopLanguage.Text("UiEnterFtpAccess"), 1, FtpCredentialsButton);
            }
            var job = new BackupJob { Name = "check", Source = "check", DestinationDirectory = Destination.Text.Trim(), StorageKind = (StorageKind)Storage.SelectedValue,
                TemporaryDirectory = temporary,
                GoogleDrive = Storage.SelectedValue is StorageKind.GoogleDrive ? googleDriveSettings : null,
                NetworkShare = ReadNetworkShareSettings(),
                RemoteGateway = Storage.SelectedValue is StorageKind.RemoteGateway ? remoteGatewaySettings : null,
                ArchiveCopies = EncryptArchive.IsChecked == true, ArchivePasswordKey = EncryptArchive.IsChecked == true ? archivePasswordKey : null,
                AdditionalDestinations = additionalDestinations.Count == 0 ? null : additionalDestinations.ToArray(),
                Ftp = Storage.SelectedValue is StorageKind.Ftp ? new FtpSettings { Host = FtpHost.Text.Trim(), Port = ftpPort, UseTls = FtpTls.IsChecked == true,
                    CredentialKey = FtpKeyFor(ftpPort) ?? "" } : null };
            var errors = job.Validate();
            if (errors.Count != 0) return RejectWizard(string.Join(" ", errors), 1, Destination);
            if (EncryptArchive.IsChecked == true && archivePasswordKey is null) return RejectWizard(DesktopLanguage.Text("UiClickSetZipPasswordAndEnterThe"), 1, ArchivePasswordButton);
            if (EncryptArchive.IsChecked == true && ArchiveCopies.IsChecked != true && !(Kind.SelectedItem is DatabaseKind.OneCFile && OneCMethodPicker.SelectedValue is OneCBackupMethod.FileArchive))
                return RejectWizard(DesktopLanguage.Text("UiEnableZipCompressionToUseAPassword"), 1, ArchiveCopies);
            storageProbe = job;
        }
        if (step == 2)
        {
            if (!int.TryParse(KeepLast.Text, out var keep) || keep < 1) return RejectWizard(DesktopLanguage.Text("UiKeepAtLeastOneBackup"), 2, KeepLast);
            TimeOnly[] times = [new(23, 0)];
            if (Schedule.SelectedValue is ScheduleKind.Daily or ScheduleKind.Weekly && !TryParseRunTimes(DailyAt.Text, out times)) return RejectWizard(DesktopLanguage.Text("UiEnterUniqueTimesIn24HourFormat"), 2, DailyAt);
            var job = new BackupJob { ScheduleKind = (ScheduleKind)Schedule.SelectedValue, DaysOfWeek = SelectedDays(), TimeZoneId = BackupSchedule.LocalTimeZone,
                DailyAt = times[0], AdditionalDailyTimes = times.Skip(1).ToArray(),
                CatchUpWithinMinutes = ReadCatchUpWindow((ScheduleKind)Schedule.SelectedValue) };
            if (job.CatchUpWithinMinutes is < 1 or > 1440)
            {
                CatchUpOptions.IsExpanded = true;
                return RejectWizard(DesktopLanguage.Text("UiEnterADelayOf11440Minutes"), 2, CatchUpMinutes);
            }
            var errors = job.ValidateSchedule();
            if (errors.Count != 0) return RejectWizard(string.Join(" ", errors), 2, DailyAt);
        }
        return true;
    }


    private (Guid JobId, Guid? RunId, BackupRunStatus? Status) shownJobSummary;

    private void UpdateSelectedJobSummary()
    {
        if (SelectedJobSummary is null) return;
        SelectedJobSummary.ToolTip = null;
        SelectedJobSummary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        JobProgress.Visibility = Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(JobProgress, checkingLatestCopies ? DesktopLanguage.Text("UiVerifyLatestBackups") : checkingSource ? DesktopLanguage.Text("UiSourceCheck") : checkingStorages ? DesktopLanguage.Text("UiStorageCheck") : DesktopLanguage.Text("UiCreatingBackup"));
        if (checkingStorages)
        {
            JobProgress.Visibility = Visibility.Visible;
            SelectedJobSummary.Text = checkingSource
                ? DesktopLanguage.Text("UiCheckingTheSourceFromTheAppWithout")
                : checkingLatestCopies
                ? DesktopLanguage.Text("UiCheckingLatestBackupsInAllLocationsWithout")
                : DesktopLanguage.Text("UiCheckingTemporaryFolderAndStorageWaitOr");
            return;
        }
        if (Jobs.SelectedItem is ExternalBackupTask task) { SelectedJobSummary.Text = task.ResultDetails + (task.Enabled ? ("\n" + DesktopLanguage.Text("UiAutomaticPollingEnabledKeepTheAgentOr")) : ("\n" + DesktopLanguage.Text("UiAutomaticPollingDisabled"))); return; }
        if (Jobs.SelectedItem is not BackupJob job) { SelectedJobSummary.Text = DesktopLanguage.Text("UiSelectAJobToCreateABackup"); return; }
        var latest = LatestJobRuns.Runs?.GetValueOrDefault(job.Id);
        var summaryKey = (job.Id, latest?.RunId, latest?.Status);
        if (summaryKey != shownJobSummary)
        {
            shownJobSummary = summaryKey;
            JobActionsScroll.ScrollToTop();
        }
        var running = activeJobId == job.Id || latest?.Status == BackupRunStatus.Running;
        JobProgress.Visibility = running && BackupProgressPanel.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        DateTimeOffset? next;
        try { next = BackupSchedule.NextRun(job, DateTimeOffset.UtcNow); }
        catch (ArgumentException) { SelectedJobSummary.Text = DesktopLanguage.Text("UiCheckTheJobSchedule"); return; }
        catch (InvalidOperationException) { SelectedJobSummary.Text = DesktopLanguage.Text("UiCheckTheJobSchedule"); return; }
        var scheduleExecution = CurrentScheduleExecution();
        var scheduleRunning = scheduleExecution is AutomationExecution.Service or AutomationExecution.Background or AutomationExecution.Window;
        var executorHint = scheduleRunning ? "" : scheduleExecution == AutomationExecution.Off
            ? (" " + DesktopLanguage.Text("UiEnableAutomaticBackups")) : (" " + DesktopLanguage.Text("UiCheckWhetherTheAgentIsRunning"));
        var nextText = job.ScheduleKind == ScheduleKind.Manual ? DesktopLanguage.Text("UiManualOnlyCreateBackupIsAvailableRegardless")
            : !job.Enabled ? DesktopLanguage.Text("UiScheduleDisabledManualRunsAvailable")
            : job.ScheduleKind == ScheduleKind.SystemStartup ? DesktopLanguage.Text("UiAtSystemStartupOneAttemptAfterThe")
                + executorHint
            : next is null ? DesktopLanguage.Text("UiNextRunUnknownCheckSchedule")
            : (DesktopLanguage.Text("UiScheduled3") + " ") + next.Value.ToLocalTime().ToString("dd.MM HH:mm", CultureInfo.InvariantCulture)
                + executorHint;
        var resultText = running ? DesktopLanguage.Text("UiBackupInProgressWaitForTheResult")
            : LatestJobRuns.IsLoading ? DesktopLanguage.Text("UiLoadingRunHistory")
            : LatestJobRuns.Runs is null ? DesktopLanguage.Text("UiHistoryUnavailableOpenRunHistoryAndClick")
            : latest is null ? DesktopLanguage.Text("UiNoBackupYetClickCreateBackupTo")
            : latest.Status switch
            {
                BackupRunStatus.Succeeded when latest.HasWarnings => DesktopLanguage.Text("UiBackupCreatedWithWarningsOpenDetails"),
                BackupRunStatus.Succeeded when latest.Destinations is not null => string.Format(DesktopLanguage.Text("UiBackupDeliveredToAllLocationsOpenDetails"), latest.Destinations.Count),
                BackupRunStatus.Succeeded => DesktopLanguage.Text("UiBackupCreatedClickOpenBackupToVerify"),
                BackupRunStatus.PartiallySucceeded => string.Format(DesktopLanguage.Text("UiBackupDeliveredToOfLocationsOpenDetails"), latest.Destinations?.Count(destination => destination.Record is not null), latest.Destinations?.Count),
                BackupRunStatus.Cancelled => DesktopLanguage.Text("UiLastRunCanceledCheckDetailsBeforeRetrying"),
                BackupRunStatus.Interrupted => DesktopLanguage.Text("UiLastRunInterruptedCheckDetailsBeforeRetrying"),
                _ => DesktopLanguage.Text("UiBackupFailedOpenDetailsForTheReason")
            };
        if (!running && latest is not null)
        {
            resultText += " · " + (latest.FinishedUtc ?? latest.StartedUtc).ToLocalTime().ToString("dd.MM HH:mm");
            var brush = latest.Status == BackupRunStatus.Succeeded
                ? latest.HasWarnings ? "WarningBrush" : "SuccessBrush" : "ErrorBrush";
            SelectedJobSummary.SetResourceReference(TextBlock.ForegroundProperty, brush);
        }
        var filePlan = !job.IsFileSnapshot ? "" : job.FileBackupMode == FileBackupMode.Full ? DesktopLanguage.Text("UiFullBackupEveryRun")
            : job.FullBackupDayOfWeek is { } day
                ? (DesktopLanguage.Text("UiIncrementalFull") + " ") + CultureInfo.GetCultureInfo(DesktopLanguage.Preference == "en" ? "en-US" : "ru-RU").DateTimeFormat.GetDayName(day)
                    + DesktopLanguage.Text("UiOrOnTheNextRunIfMissed")
                : string.Format(DesktopLanguage.Text("UiIncrementalUpToArchivesPerChain"), job.FullBackupEvery);
        var accessHint = job.ManagedSecrets is not null && !ManagedJobBindings.Ready(job) ? (DesktopLanguage.Text("UiLocalAccessRequired") + "\n") : "";
        var deliveredCopy = LatestJobRuns.Delivered.GetValueOrDefault(job.Id);
        var availability = deliveredCopy is null ? "" : ("\n" + DesktopLanguage.Text("UiLastDelivery") + " ")
            + deliveredCopy.FinishedUtc!.Value.ToLocalTime().ToString("dd.MM HH:mm", CultureInfo.InvariantCulture) + " · "
            + (deliveredCopy.Destinations is { } deliveredTargets
                ? string.Join(" · ", deliveredTargets.Select(DescribeDestination))
                : deliveredCopy.Backup!.Location);
        var failedDelivery = latest?.RunId != deliveredCopy?.RunId && latest?.Destinations is { Count: > 0 } latestTargets
            ? ("\n" + DesktopLanguage.Text("UiLastRun2") + " ") + string.Join(" · ", latestTargets.Select(DescribeDestination)) : "";
        var result = !running && latest is { Status: BackupRunStatus.PartiallySucceeded, Destinations: { } targets }
            && latest.RunId == deliveredCopy?.RunId
            ? (string.Format(DesktopLanguage.Text("UiLastDeliveryOfLocations"), (latest.FinishedUtc ?? latest.StartedUtc).ToLocalTime(), targets.Count(target => target.Record is not null), targets.Count) + "\n")
                + string.Join(" · ", targets.Select(DescribeDestination))
            : resultText + availability + failedDelivery;
        var summary = accessHint + result + "\n" + nextText + (filePlan.Length == 0 ? "" : "\n" + filePlan);
        if (!running && latest is not null && GuidanceFor(latest) is { Length: > 0 } diagnosis)
            summary = diagnosis + "\n" + summary;
        SelectedJobSummary.Text = summary;
        SelectedJobSummary.ToolTip = summary;
    }

    private static string DescribeDestination(DestinationResult result) =>
        ShortDestination(result.Destination) + " — " + (result.Record is not null ? DesktopLanguage.Text("UiDelivered2") : DesktopLanguage.Text("UiDeliveryUnconfirmed2"));

    private static string ShortDestination(string destination)
    {
        destination = StorageDelivery.WithoutRetention(destination);
        if (destination.Length <= 28) return destination;
        var end = destination.TrimEnd('/', '\\').Split('/', '\\').Last();
        return end.Length is > 0 and <= 24 ? "…/" + end : destination[..12] + "…" + destination[^12..];
    }

    private async void ShowLatestCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!ready || copiesRefreshing || Jobs.SelectedItem is not BackupJob job) return;
        try
        {
            ShowPage("copies");
            if (!await RefreshCopiesAsync() || !CopiesView.IsVisible) return;
            SelectCopiesForJob(job.Id);
            var point = LatestBackupAudit.CurrentPoints(job, copyCatalogOrder).FirstOrDefault();
            var latest = Copies.Items.OfType<BackupCopyRow>().FirstOrDefault(row => row.Record.Id == point?.Id);
            Copies.SelectedItem = latest;
            if (latest is not null)
            {
                Copies.ScrollIntoView(latest);
                CopyVerificationStatus.Text = DesktopLanguage.Text("UiLatestBackupSelectedClickVerifyIntegrityTo");
            }
            else CopyVerificationStatus.Text = DesktopLanguage.Text("UiNoConfirmedPointForThisSourceAnd");
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotOpenBackup") + " ") + ex.Message; }
    }

    private async void ShowLatestRun_Click(object sender, RoutedEventArgs e)
    {
        if (!ready || historyRefreshing) return;
        if (Jobs.SelectedItem is ExternalBackupTask task) { await OpenObservationTaskAsync(task.Id); return; }
        if (Jobs.SelectedItem is not BackupJob job) return;
        try
        {
            ShowPage("history");
            HistorySearch.Clear();
            HistoryStatusFilter.SelectedIndex = 0;
            HistoryPeriod.SelectedIndex = 0;
            await RefreshHistoryAsync();
            var latest = historyRuns.FirstOrDefault(run => run.JobId == job.Id);
            RunHistory.SelectedItem = latest;
            if (latest is not null) RunHistory.ScrollIntoView(latest);
        }
        catch (Exception ex) { DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Error, ex); Status.Text = (DesktopLanguage.Text("UiCouldNotOpenResult") + " ") + ex.Message; }
    }
}

public sealed class LocalTimeConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DateTimeOffset time ? time.ToLocalTime().ToString(parameter is "Seconds" ? "dd.MM.yyyy HH:mm:ss" : "dd.MM.yyyy HH:mm", culture) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
