using System.IO;
using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class MainWindow
{
    private bool changingOneCBasePicker;
    private int oneCListGeneration, oneCPlatformGeneration;
    private readonly OneCUserBase manualOneCBase = new(DesktopLanguage.Text("UiCustomDatabase"), "", "");
    private OneCSettings ReadOneCSettings(int timeout) => new()
    {
        AutoSelectPlatform = AutoOneCPlatform.IsChecked == true,
        PlatformVersion = OneCPlatformVersion.Text.Trim(),
        ExecutablePath = OneCExecutable.Text.Trim(), TimeoutMinutes = timeout,
        Username = oneCUsername, CredentialKey = OneCCredentialForSource
    };
    private void ResetOneCBasePicker()
    {
        changingOneCBasePicker = true;
        try { OneCBasePicker.ItemsSource ??= new[] { manualOneCBase }; OneCBasePicker.SelectedItem = manualOneCBase; }
        finally { changingOneCBasePicker = false; }
    }
    private async void RefreshOneCBases_Click(object sender, RoutedEventArgs e) => await RefreshOneCBasesAsync();
    private async Task RefreshOneCBasesAsync()
    {
        var generation = ++oneCListGeneration;
        OneCBaseListStatus.Visibility = Visibility.Visible;
        OneCBaseListStatus.Text = DesktopLanguage.Text("UiLoadingDatabases");
        try
        {
            var list = await Task.Run(OneCUserBases.ReadCurrentUser);
            if (generation != oneCListGeneration) return;
            var selected = OneCBasePicker.SelectedItem as OneCUserBase;
            changingOneCBasePicker = true;
            try
            {
                OneCBasePicker.ItemsSource = new[] { manualOneCBase }.Concat(list.Bases).ToArray();
                OneCBasePicker.SelectedItem = list.Bases.FirstOrDefault(b => b.Directory == selected?.Directory) ?? manualOneCBase;
            }
            finally { changingOneCBasePicker = false; }
            OneCBaseListStatus.Text = list.Bases.Count == 0 ? DesktopLanguage.Text("UiNoDatabasesFoundEnterFolderManually")
                : "";
            if (list.ServerBases > 0) OneCBaseListStatus.Text += (" " + DesktopLanguage.Text("UiForServerDatabasesCreateASqlJob"));
            if (list.UnreadableLists > 0) OneCBaseListStatus.Text += (" " + DesktopLanguage.Text("UiSomeListsAreUnavailable"));
            OneCBaseListStatus.Visibility = OneCBaseListStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception ex)
        {
            if (generation != oneCListGeneration) return;
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Warning, ex);
            OneCBaseListStatus.Text = DesktopLanguage.Text("UiListUnavailableEnterFolderManually");
        }
    }
    private void OneCSource_Changed(object sender, TextChangedEventArgs e)
    {
        if (Source is null || JobName is null) return;
        UpdateOneCCredentialStatus();
        if (Kind?.SelectedItem is DatabaseKind.WebDav)
        {
            UpdateWebDavCredentialStatus();
            EditorFieldChanged(sender, e);
        }
        UpdateCopiedSourceName();
        if (changingOneCBasePicker || OneCPlatformVersion is null || OneCBasePicker?.SelectedItem is not OneCUserBase selected || selected.Directory.Length == 0) return;
        if (!Source.Text.Equals(selected.Directory, StringComparison.OrdinalIgnoreCase))
        { ResetOneCBasePicker(); OneCPlatformVersion.Clear(); }
    }
    private void OneCBase_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (changingOneCBasePicker || Source is null || OneCBasePicker.SelectedItem is not OneCUserBase selected) return;
        Source.Text = selected.Directory;
        OneCPlatformVersion.Text = selected.PlatformVersion;
        AutoOneCPlatform.IsChecked = true;
        if (selected.Directory.Length != 0) UpdateCopiedSourceName(selected.Name);
        if (selected.Directory.Length != 0 && string.IsNullOrWhiteSpace(JobName.Text)) JobName.Text = selected.Name;
        UpdateOneCPlatformControls();
    }
    private void AutoOneCPlatform_Changed(object sender, RoutedEventArgs e) => UpdateOneCPlatformControls();
    private void OneCPlatformVersion_Changed(object sender, TextChangedEventArgs e) => UpdateOneCPlatformControls();
    private void UpdateOneCPlatformControls()
    {
        if (AutoOneCPlatformPanel is null || ManualOneCPlatformPanel is null || OneCPlatformStatus is null || OneCExecutable is null) return;
        UpdateOneCCredentialStatus();
        var auto = AutoOneCPlatform.IsChecked == true;
        AutoOneCPlatformPanel.Visibility = auto ? Visibility.Visible : Visibility.Collapsed;
        ManualOneCPlatformPanel.Visibility = auto ? Visibility.Collapsed : Visibility.Visible;
        _ = RefreshOneCPlatformAsync();
    }
    private async Task RefreshOneCPlatformAsync()
    {
        var generation = ++oneCPlatformGeneration;
        if (OneCPanel.Visibility != Visibility.Visible) return;
        var settings = ReadOneCSettings(120);
        OneCPlatformStatus.Text = DesktopLanguage.Text("UiFindingPlatform");
        try
        {
            var executable = await Task.Run(() => OneCPlatformLocator.Resolve(settings));
            if (generation != oneCPlatformGeneration) return;
            OneCPlatformStatus.Text = (DesktopLanguage.Text("UiWillUse") + " ") + executable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (generation == oneCPlatformGeneration) OneCPlatformStatus.Text = ex.Message;
        }
    }
}
