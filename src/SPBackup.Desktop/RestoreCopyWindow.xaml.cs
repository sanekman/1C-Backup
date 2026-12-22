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
    internal BackupCopyRow? RequestedPoint { get; private set; }

    internal void SetPlan(BackupCopyRow selected, IEnumerable<BackupCopyRow> choices,
        IReadOnlyList<BackupRecord> chain, long? size, long? workFree, bool files)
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
        static string Amount(long? size) => size is long value ? BackupDiskSpace.Format(value) : "нет данных";
        SpaceSummary.Text = "Размер файлов после восстановления — " + Amount(required)
            + (ParentDirectory is null ? "" : " · свободно " + Amount(outputFree))
            + (temporaryBytes == 0 ? "" : $"\nВременная папка — до {Amount(temporaryBytes)} · свободно {Amount(temporaryFree)}");
        insufficient = required > outputFree || temporaryBytes > temporaryFree;
        if (insufficient) SpaceSummary.Text += "\nНедостаточно места. Выберите другую папку или освободите место.";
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
            ? (requireOtherDestinations ? $"Для восстановления нужно прочитать архивы из других хранилищ задания. Архивов: {archives}, хранилищ: {storages}."
                : $"В каталоге найдены все архивы цепочки ({archives}). При восстановлении программа проверит каждый архив.")
                + (copy.Record.Backup.FileSnapshot?.IsIncomplete == true ? "\nКопия с пропусками. Могут восстановиться прежние версии файлов." : "")
            : "Из ZIP будет извлечён файл 1Cv8.1CD. Перед извлечением программа проверит архив.";
        FolderHint.Text = files ? "В выбранной папке будет создан новый подкаталог Restored-files-…"
            : "В выбранной папке будет создан новый подкаталог 1C-Restored-…";
        var encrypted = copy.Record.Backup.ArchivePasswordKey is not null;
        PasswordHint.Text = encrypted
            ? "Пароль архива из Windows будет использован автоматически."
            : "Пароль архива не требуется по данным каталога.";
        AlternatePassword.Visibility = encrypted ? Visibility.Visible : Visibility.Collapsed;
        FileSelection.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        mixedChain = requireOtherDestinations;
        AllowOtherDestinations.Visibility = mixedChain || canReadOtherDestinations ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.Content = files ? "Восстановить файлы" : "Извлечь файл базы";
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
        var dialog = new OpenFolderDialog { Title = "Выберите папку назначения для восстановления" };
        if (!(PickFolderOverride?.Invoke(dialog) ?? (dialog.ShowDialog(this) == true))) return;
        ParentDirectory = TargetFolder.Text = dialog.FolderName;
        outputFree = null;
        RefreshSpace();
        var folder = dialog.FolderName;
        var free = await Task.Run(() => BackupDiskSpace.AvailableBytes(folder));
        if (ParentDirectory != folder || !IsVisible || Review.IsVisible) return;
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
            UseOtherDestinations ? "Разрешено чтение из других хранилищ задания." : "",
            "", "Папка назначения", ParentDirectory, FolderHint.Text, "",
            AlternatePassword.IsExpanded ? "Будет использован введённый пароль." : PasswordHint.Text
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
        SelectionStatus.Text = "Загружается и проверяется индекс выбранной копии…";
        try
        {
            var report = await ReadContents(AlternatePassword.IsExpanded ? OverridePassword.Password : null,
                UseOtherDestinations, sender == CalculateSpace, cancellation.Token);
            var items = report.Items;
            if (cancellation.IsCancellationRequested) return;
            contents = items;
            var skipped = report.SkippedPaths;
            Inspection.Text = (sender == CalculateSpace ? "Архивы цепочки проверены." : "Индекс копии прочитан.")
                + (skipped.Count == 0 ? "" : $"\nПропущено при копировании: {skipped.Count}. Возможны прежние версии.\n"
                    + string.Join("\n", skipped.Take(100)) + (skipped.Count > 100 ? "\nПоказаны первые 100 путей." : ""));
            Inspection.Visibility = Visibility.Visible;
            if (sender == CalculateSpace) { RefreshSelection(); return; }
            var dialog = new RestoreSelectionWindow(items, SelectedPaths) { Owner = this };
            SelectionDialogOpened?.Invoke(dialog);
            if (dialog.ShowDialog() == true) SelectedPaths = dialog.SelectedPaths;
            RefreshSelection();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            Inspection.Visibility = Visibility.Collapsed;
            Inspection.Text = "";
            if (!cancellation.IsCancellationRequested)
                SelectionStatus.Text = SelectionLabel() + "\nНе удалось прочитать содержимое: " + error.Message;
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
        SelectedPaths = null;
        RefreshSelection();
    }

    private string SelectionLabel() => SelectedPaths is { } paths
        ? $"Выбрано файлов и папок: {paths.Count}." : "Будет восстановлена вся копия.";

    private void RefreshSelection()
    {
        RefreshSpace();
        SelectionStatus.Text = SelectionLabel();
        RestoreAllButton.Visibility = SelectedPaths is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
