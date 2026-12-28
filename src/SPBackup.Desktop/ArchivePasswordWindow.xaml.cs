using System.Windows;
using SPBackup.Core;

namespace SPBackup.Desktop;

public partial class ArchivePasswordWindow : Window
{
    private readonly bool restoring;
    public string? NewKey { get; private set; }
    public string? PasswordOverride { get; private set; }
    public ArchivePasswordWindow(bool restoring = false, string? restoreAction = null)
    {
        this.restoring = restoring;
        InitializeComponent();
        Instructions.Text = restoring
            ? DesktopLanguage.Text("UiPasswordRestoreHint")
            : DesktopLanguage.Text("UiPasswordNewHint");
        if (restoring) { ConfirmationPanel.Visibility = Visibility.Collapsed; ApplyButton.Content = restoreAction ?? DesktopLanguage.Text("UiExtractBackup"); }
        Closed += (_, _) => { Password.Clear(); Confirmation.Clear(); };
    }
    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (restoring) PasswordOverride = Password.Password.Length == 0 ? null : Password.Password;
            else
            {
                if (Password.Password != Confirmation.Password) throw new ArgumentException(DesktopLanguage.Text("UiPasswordMismatch"));
                NewKey = new WindowsArchivePasswordStore().SaveNew(Password.Password);
            }
            Password.Clear(); Confirmation.Clear(); DialogResult = true;
        }
        catch (ArgumentException ex) { Status.Text = ex.Message; }
        catch (Exception) { Status.Text = DesktopLanguage.Text("UiPasswordFailed"); }
    }
}
