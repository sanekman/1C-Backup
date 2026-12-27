using System.Windows;
using Microsoft.Win32;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class RestoreCopyWindow : Window
{
    private CancellationTokenSource? readingContents;
    private readonly bool mixedChain;
    private sealed record Point(BackupCopyRow Row)
    {
        public string Label => $"{Row.CompletedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss} · {Row.Record.StorageIdentity} · {Row.SizeDescription}";
    }
    private IReadOnlyList<FileRestoreItem>? contents;
    private long? outputBytes;
    private long temporaryBytes;
    private long? temporaryFree;
    private long? outputFree;
    private string? temporaryDirectory;
    private bool? sharedVolume;
    private RestoreSpace? estimatedSpace, measuredSpace;
    private bool multipleStages;
    private bool checkingVolume;
    internal bool CheckingVolume => checkingVolume;
    internal BackupCopyRow? RequestedPoint { get; private set; }

    internal void SetPlan(BackupCopyRow selected, IEnumerable<BackupCopyRow> choices,
        IReadOnlyList<BackupRecord> chain, long? size, long? workFree, bool files, string? workDirectory = null)
    {
        var points = choices.Select(row => new Point(row)).ToArray();
        PointPicker.ItemsSource = points;
        PointPicker.SelectedItem = points.FirstOrDefault(p => p.Row == selected);
        var initial = PointPicker.SelectedItem;
        SwitchPoint.IsEnabled = false;
        PointPicker.SelectionChanged += (_, _) =>
        {
            SwitchPoint.IsEnabled = PointPicker.SelectedItem != initial;
            UpdateRestoreAvailability();
        };
        PointOptions.Visibility = points.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        ArchiveList.Visibility = Visibility.Visible;
        ArchivePaths.Text = string.Join(Environment.NewLine, chain.Select((record, index) =>
            $"{index + 1}. {record.Backup.Location} · {BackupDiskSpace.Format(record.Backup.Length)}"));
        outputBytes = size;
        temporaryBytes = files ? chain.Max(record => record.Backup.Length) : 0;
        temporaryFree = workFree;
        temporaryDirectory = files ? workDirectory : null;
        multipleStages = chain.Count > 1;
        if (files && chain.All(record => record.Backup.RestoredBytes.HasValue))
            estimatedSpace = RestoreSpace.Estimate(chain.Select(record => (record.Backup.Length, record.Backup.RestoredBytes!.Value)));
        CalculateSpace.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        RefreshSpace();
    }

    private void SwitchPoint_Click(object sender, RoutedEventArgs e)
    {
        if (PointPicker.SelectedItem is not Point point || readingContents is not null) return;
        RequestedPoint = point.Row;
        DialogResult = false;
    }

    private void RefreshSpace()
    {
        long? required = outputBytes;
        if (contents is not null)
        {
            var selected = SelectedPaths?.ToHashSet(StringComparer.Ordinal);
            bool Included(string path)
            {
                if (selected is null || selected.Contains(path)) return true;
                for (var i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1))
                    if (selected.Contains(path[..i])) return true;
                return false;
            }
            required = contents.Where(item => !item.IsDirectory && Included(item.Path)).Sum(item => item.Length);
        }
        static string Amount(long? size) => size is long value ? DesktopLanguage.Preference == "en"
            ? value >= 1L << 30 ? $"{value / (double)(1L << 30):N2} GiB ({value:N0} bytes)" : $"{value / (double)(1L << 20):N2} MiB ({value:N0} bytes)"
            : BackupDiskSpace.Format(value) : DesktopLanguage.Text("UiWizardUnknown");
        SpaceSummary.Text = DesktopLanguage.Text("UiWizardOutputSize") + Amount(required)
            + (ParentDirectory is null ? "" : DesktopLanguage.Text("UiWizardSpaceFree") + Amount(outputFree))
            + (temporaryBytes == 0 ? "" : string.Format(DesktopLanguage.Text("UiWizardTempSpace"), Amount(temporaryBytes), Amount(temporaryFree)));
        var estimate = measuredSpace ?? (SelectedPaths is null ? estimatedSpace : null);
        if (estimate is null && required is long bytes)
            estimate = RestoreSpace.Estimate([(temporaryBytes, bytes)]);
        var shared = sharedVolume == true && temporaryBytes > 0;
        if (shared)
            SpaceSummary.Text += string.Format(DesktopLanguage.Text("UiWizardSharedSpace"), Amount(estimate?.SharedPeak));
        else if (estimate?.OutputPeak > required)
            SpaceSummary.Text += string.Format(DesktopLanguage.Text("UiWizardPeakSpace"), Amount(estimate.OutputPeak));
        if (temporaryBytes > 0 && (sharedVolume is null && ParentDirectory is not null ||
            multipleStages && measuredSpace is null && (SelectedPaths is not null || estimatedSpace is null)))
            SpaceSummary.Text += DesktopLanguage.Text("UiWizardIncompleteSpace");
        insufficient = checkingVolume || estimate?.OutputPeak > outputFree || temporaryBytes > temporaryFree ||
            shared && (estimate?.SharedPeak > outputFree || estimate?.SharedPeak > temporaryFree);
        if (insufficient && !checkingVolume) SpaceSummary.Text += DesktopLanguage.Text("UiWizardLowSpace");
        UpdateRestoreAvailability();
    }
    private bool insufficient;
    internal RestoreCopyWindow(BackupCopyRow copy, bool files, int archives, int storages = 0,
        bool canReadOtherDestinations = false, bool requireOtherDestinations = false)
    {
        InitializeComponent();
        CopyName.Text = $"{copy.JobName} · {copy.CompletedUtc.ToLocalTime():dd.MM.yyyy HH:mm}";
        CopySource.Text = copy.DisplayLocation;
        ChainStatus.Text = files
            ? (requireOtherDestinations ? string.Format(DesktopLanguage.Text("UiWizardMixed"), archives, storages)
                : string.Format(DesktopLanguage.Text("UiWizardChain"), archives))
                + (copy.Record.Backup.FileSnapshot?.IsIncomplete == true ? DesktopLanguage.Text("UiWizardPartial") : "")
            : DesktopLanguage.Text("UiWizardExtractHint");
        FolderHint.Text = files ? DesktopLanguage.Text("UiWizardFileFolder")
            : DesktopLanguage.Text("UiWizardBaseFolder");
        var encrypted = copy.Record.Backup.ArchivePasswordKey is not null;
        PasswordHint.Text = encrypted
            ? DesktopLanguage.Text("UiWizardSavedSecret")
            : DesktopLanguage.Text("UiWizardNoSecret");
        AlternatePassword.Visibility = encrypted ? Visibility.Visible : Visibility.Collapsed;
        FileSelection.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        mixedChain = requireOtherDestinations;
        AllowOtherDestinations.Visibility = mixedChain || canReadOtherDestinations ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.Content = files ? DesktopLanguage.Text("UiWizardRestore") : DesktopLanguage.Text("UiWizardExtract");
        UpdateRestoreAvailability();
        Closed += (_, _) => { readingContents?.Cancel(); OverridePassword.Clear(); };
    }

    internal string? ParentDirectory { get; private set; }
    internal string? PasswordOverride { get; private set; }
    internal Func<OpenFolderDialog, bool>? PickFolderOverride { get; set; }
    internal Func<string?, bool, bool, CancellationToken, Task<FileRestoreInspection>>? ReadContents { get; set; }
    internal Action<RestoreSelectionWindow>? SelectionDialogOpened { get; set; }
    internal IReadOnlyCollection<string>? SelectedPaths { get; private set; }
    internal bool UseOtherDestinations => AllowOtherDestinations.Visibility == Visibility.Visible && AllowOtherDestinations.IsChecked == true;

    private async void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = DesktopLanguage.Text("UiWizardChooseTarget") };
        if (!(PickFolderOverride?.Invoke(dialog) ?? (dialog.ShowDialog(this) == true))) return;
        ParentDirectory = TargetFolder.Text = dialog.FolderName;
        outputFree = null;
        sharedVolume = null;
        checkingVolume = true;
        RefreshSpace();
        var folder = dialog.FolderName;
        var (free, shared) = await Task.Run(() => (BackupDiskSpace.AvailableBytes(folder),
            temporaryDirectory is null ? null : RestoreSpace.SameVolume(folder, temporaryDirectory)));
        if (ParentDirectory != folder || !IsVisible || Review.IsVisible) return;
        checkingVolume = false;
        sharedVolume = shared;
        outputFree = free;
        RefreshSpace();
    }

    private void AlternatePassword_Expanded(object sender, RoutedEventArgs e) => OverridePassword.Focus();

    private void AlternatePassword_Collapsed(object sender, RoutedEventArgs e)
    {
        OverridePassword.Clear();
        PasswordError.Text = "";
    }

    private void Review_Click(object sender, RoutedEventArgs e)
    {
        if (!ReviewButton.IsEnabled || ParentDirectory is null) return;
        if (AlternatePassword.IsExpanded)
        {
            try { ArchivePasswords.Validate(OverridePassword.Password); }
            catch (ArgumentException error)
            {
                PasswordError.Text = error.Message;
                OverridePassword.Focus();
                return;
            }
        }
        var lines = new List<string>
        {
            CopyName.Text, CopySource.Text, "", ChainStatus.Text, SpaceSummary.Text, ArchivePaths.Text, Inspection.Text,
            UseOtherDestinations ? DesktopLanguage.Text("UiRecoveryCrossStorage") : "",
            "", DesktopLanguage.Text("UiRecoveryTarget"), ParentDirectory, FolderHint.Text, "",
            AlternatePassword.IsExpanded ? DesktopLanguage.Text("UiRecoveryTypedPassword") : PasswordHint.Text
        };
        if (FileSelection.Visibility == Visibility.Visible)
        {
            lines.Add(SelectionLabel());
            if (SelectedPaths is not null) lines.AddRange(SelectedPaths);
        }
        ReviewDetails.Text = string.Join(Environment.NewLine, lines);
        ReviewDetails.ScrollToHome();
        ReviewButton.IsDefault = false;
        Options.Visibility = ReviewButton.Visibility = Visibility.Collapsed;
        Review.Visibility = RestoreButton.Visibility = BackButton.Visibility = Visibility.Visible;
        RestoreButton.IsEnabled = true;
        ReviewDetails.Focus();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        RestoreButton.IsEnabled = false;
        Review.Visibility = BackButton.Visibility = RestoreButton.Visibility = Visibility.Collapsed;
        Options.Visibility = ReviewButton.Visibility = Visibility.Visible;
        ReviewButton.IsDefault = true;
        ReviewButton.Focus();
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (Review.Visibility != Visibility.Visible || !ReviewButton.IsEnabled || ParentDirectory is null) return;
        PasswordOverride = AlternatePassword.IsExpanded ? OverridePassword.Password : null;
        DialogResult = true;
    }

    private async void ChooseFiles_Click(object sender, RoutedEventArgs e)
    {
        if (ReadContents is null || readingContents is not null) return;
        using var cancellation = new CancellationTokenSource();
        readingContents = cancellation;
        PointPicker.IsEnabled = CalculateSpace.IsEnabled = false;
        ChooseFilesButton.IsEnabled = ReviewButton.IsEnabled = RestoreAllButton.IsEnabled = false;
        SelectionStatus.Text = DesktopLanguage.Text("UiWizardInspecting");
        try
        {
            var report = await ReadContents(AlternatePassword.IsExpanded ? OverridePassword.Password : null,
                UseOtherDestinations, sender == CalculateSpace, cancellation.Token);
            var items = report.Items;
            if (cancellation.IsCancellationRequested) return;
            contents = items;
            measuredSpace = report.Space;
            var skipped = report.SkippedPaths;
            Inspection.Text = (sender == CalculateSpace ? DesktopLanguage.Text("UiWizardVerified") : DesktopLanguage.Text("UiWizardIndexRead"))
                + (skipped.Count == 0 ? "" : string.Format(DesktopLanguage.Text("UiRecoverySkipped"), skipped.Count)
                    + string.Join("\n", skipped.Take(100)) + (skipped.Count > 100 ? DesktopLanguage.Text("UiRecoveryFirstPaths") : ""));
            Inspection.Visibility = Visibility.Visible;
            if (sender == CalculateSpace) { RefreshSelection(); return; }
            var dialog = new RestoreSelectionWindow(items, SelectedPaths) { Owner = this };
            SelectionDialogOpened?.Invoke(dialog);
            if (dialog.ShowDialog() == true) { SelectedPaths = dialog.SelectedPaths; measuredSpace = null; }
            RefreshSelection();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            Inspection.Visibility = Visibility.Collapsed;
            Inspection.Text = "";
            if (!cancellation.IsCancellationRequested)
                SelectionStatus.Text = SelectionLabel() + DesktopLanguage.Text("UiRecoveryReadFailure") + error.Message;
        }
        finally
        {
            readingContents = null;
            if (!cancellation.IsCancellationRequested)
            {
                PointPicker.IsEnabled = RestoreAllButton.IsEnabled = true;
                RefreshSpace();
                UpdateRestoreAvailability();
            }
        }
    }

    private void RestoreAvailability_Changed(object sender, RoutedEventArgs e) => UpdateRestoreAvailability();

    private void UpdateRestoreAvailability()
    {
        var canRead = readingContents is null && (!mixedChain || UseOtherDestinations) && !(PointOptions.Visibility == Visibility.Visible && SwitchPoint.IsEnabled);
        ChooseFilesButton.IsEnabled = canRead;
        CalculateSpace.IsEnabled = canRead;
        ReviewButton.IsEnabled = canRead && !insufficient && ParentDirectory is not null;
    }

    private void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        measuredSpace = null;
        SelectedPaths = null;
        RefreshSelection();
    }

    private string SelectionLabel() => SelectedPaths is { } paths
        ? string.Format(DesktopLanguage.Text("UiRecoverySelectedItems"), paths.Count) : DesktopLanguage.Text("UiRecoveryEntire");

    private void RefreshSelection()
    {
        RefreshSpace();
        SelectionStatus.Text = SelectionLabel();
        RestoreAllButton.Visibility = SelectedPaths is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
