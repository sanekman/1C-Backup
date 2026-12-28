using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SPBackup.Desktop;

internal static partial class DesktopSmoke
{
    private static async Task VerifyEditLockThemeAsync(MainWindow window, string output, string theme)
    {
        void Click(string name)
        {
            window.UpdateLayout();
            if (window.FindName(name) is not Button { IsEnabled: true, IsVisible: true } button)
                throw new InvalidOperationException($"Button unavailable: {name}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
        }

        Click("AgentNavigation");
        Click("GeneralSettingsButton");
        window.ThemePicker.SelectedValue = theme;
        if (DesktopTheme.Preference.ToString() != theme)
            throw new InvalidOperationException($"Theme unavailable: {theme}");
        await VerifyEditLockAsync(window, Click, (name, target) =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(CaptureWindow(target ?? window)));
            using var file = File.Create(Path.Combine(output, $"{theme.ToLowerInvariant()}-{name}.png"));
            encoder.Save(file);
        });
    }

    private static async Task VerifyEditLockAsync(MainWindow window, Action<string> click,
        Action<string, FrameworkElement?> screenshot)
    {
        var password = Guid.NewGuid().ToString("N");
        bool checkRejection = true;
        void Submit(string button, EditPasswordAction action)
        {
            Exception? failure = null;
            bool opened = false;
            _ = window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                var dialog = window.OwnedWindows.OfType<EditPasswordWindow>().SingleOrDefault();
                if (dialog == null) return;
                opened = true;
                try
                {
                    if (DesktopLanguage.Preference == "en")
                        CheckEnglishLabels(dialog.Title, dialog.Hint.Text, (string)dialog.Confirm.Content);
                    if (action == EditPasswordAction.Enable)
                        dialog.NewPassword.Password = dialog.Repeat.Password = password;
                    else
                    {
                        if (action == EditPasswordAction.Unlock && checkRejection)
                        {
                            checkRejection = false;
                            screenshot("edit-unlock", dialog);
                            dialog.Current.Password = "wrong";
                            dialog.Confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            await WaitUntil(() => !dialog.IsVisible || dialog.IsEnabled, "Неверный пароль");
                            if (!dialog.IsVisible || !dialog.Error.IsVisible ||
                                window.EditShackleRotation.Angle != 0)
                                throw new InvalidOperationException("Неверный пароль не отклонён.");
                            if (DesktopLanguage.Preference == "en") CheckEnglishLabels(dialog.Error.Text);
                        }
                        dialog.Current.Password = password;
                    }
                    dialog.Confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitUntil(() => !dialog.IsVisible || dialog.IsEnabled, "Ввод пароля");
                    if (dialog.IsVisible) throw new InvalidOperationException(dialog.Error.Text);
                }
                catch (Exception error)
                {
                    failure = error;
                    if (dialog.IsVisible) dialog.Close();
                }
            }));
            click(button);
            if (failure != null) throw failure;
            if (!opened) throw new InvalidOperationException("Не открылось окно пароля.");
        }

        Submit("EditLockButton", EditPasswordAction.Enable);
        window.LanguagePicker.BringIntoView();
        window.UpdateLayout();
        if (window.LanguagePicker.IsEnabled || window.ThemePicker.IsEnabled || window.NewJobButton.IsEnabled ||
            window.EditorCard.IsEnabled || !window.AgentNavigation.IsEnabled || !window.EditLockButton.IsEnabled ||
            window.EditShackleRotation.Angle != 0)
            throw new InvalidOperationException("Не включён режим просмотра.");
        screenshot("edit-locked", window);
        Point Center(FrameworkElement element) =>
            element.TranslatePoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2), window);
        if (window.NotifyLockedControlAt(window, Center(window.AgentNavigation)) ||
            !window.NotifyLockedControlAt(window, Center(window.LanguagePicker)) ||
            (SystemParameters.ClientAreaAnimation && (!window.EditLockTilt.HasAnimatedProperties ||
                !window.EditLockScale.HasAnimatedProperties)))
            throw new InvalidOperationException("Неверная реакция замка на нажатие.");
        Submit("EditLockButton", EditPasswordAction.Unlock);
        await WaitUntil(() => window.EditShackleRotation.Angle < -30, "Открытие замка");
        if (!window.LanguagePicker.IsEnabled || !window.EditorCard.IsEnabled ||
            window.NotifyLockedControlAt(window, Center(window.LanguagePicker)))
            throw new InvalidOperationException("Изменения недоступны после ввода пароля.");
        screenshot("edit-open", window);
        click("EditLockButton");
        if (window.LanguagePicker.IsEnabled || window.EditShackleRotation.Angle != 0)
            throw new InvalidOperationException("Замок не закрылся повторно.");
        Submit("EditLockButton", EditPasswordAction.Unlock);
        window.RemoveEditPassword.BringIntoView();
        Submit("RemoveEditPassword", EditPasswordAction.Remove);
        window.SettingsContentScroll.ScrollToTop();
        window.UpdateLayout();
        if (window.RemoveEditPassword.IsVisible || !window.ThemePicker.IsEnabled)
            throw new InvalidOperationException("Не удалось отключить пароль тестового профиля.");
    }
}
