using System.IO;
using System.Windows;
using System.Windows.Controls;
using SPBackup.Core;

namespace SPBackup.Desktop;

internal enum EditPasswordAction { Enable, Unlock, Change, Remove }

public partial class EditPasswordWindow : Window
{
    private readonly DesktopEditLock access;
    private readonly EditPasswordAction action;
    private bool busy;

    internal EditPasswordWindow(DesktopEditLock access, EditPasswordAction action)
    {
        InitializeComponent();
        this.access = access;
        this.action = action;
        Title = DesktopLanguage.Text("UiEdit" + action);
        Confirm.Content = Title;
        Hint.Text = DesktopLanguage.Text(action switch
        {
            EditPasswordAction.Unlock => "UiEditUnlockHint",
            EditPasswordAction.Remove => "UiEditRemoveHint",
            _ => "UiEditSetupHint"
        });
        if (action == EditPasswordAction.Enable) CurrentPanel.Visibility = Visibility.Collapsed;
        if (action is EditPasswordAction.Remove or EditPasswordAction.Unlock) NewPanel.Visibility = Visibility.Collapsed;
        Loaded += (_, _) => (action == EditPasswordAction.Enable ? NewPassword : Current).Focus();
        Closing += (_, e) => e.Cancel = busy;
    }

    private void Fail(string key, PasswordBox field)
    {
        Error.Text = DesktopLanguage.Text(key);
        Error.Visibility = Visibility.Visible;
        field.Clear();
        field.Focus();
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var current = Current.Password;
        var next = NewPassword.Password;
        if (action is EditPasswordAction.Enable or EditPasswordAction.Change)
        {
            if (next.Length < DesktopEditLock.MinimumLength || string.IsNullOrWhiteSpace(next))
            { Fail("UiEditShort", NewPassword); return; }
            if (next != Repeat.Password) { Fail("UiEditMismatch", Repeat); return; }
        }
        busy = true;
        IsEnabled = false;
        bool accepted;
        try
        {
            accepted = await Task.Run(() => action == EditPasswordAction.Unlock
                ? access.Unlock(current) : access.Configure(current, action == EditPasswordAction.Remove ? null : next));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Error.Text = DesktopLanguage.Text("UiEditWriteError");
            Error.Visibility = Visibility.Visible;
            return;
        }
        finally { busy = false; IsEnabled = true; }
        if (!accepted) { Fail(access.Waiting ? "UiEditWait" : "UiEditWrong", Current); return; }
        Current.Clear();
        NewPassword.Clear();
        Repeat.Clear();
        DialogResult = true;
    }
}
