using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media;
using System.Windows.Threading;
using SPBackup.Core;

namespace SPBackup.Desktop;

// WPF combines CanExecute with the existing availability checks, even when a
// background refresh updates IsEnabled. The Click handlers still perform the work.
public sealed class EditPermission : ICommand
{
    private bool allowed;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => allowed;
    public void Execute(object? parameter) { }

    internal void Set(bool value)
    {
        if (allowed == value) return;
        allowed = value;
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}

public partial class MainWindow
{
    private readonly DesktopEditLock editAccess = new(DesktopPaths.DataDirectory);
    private readonly DispatcherTimer editTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private long lastEditActivity;
    private bool ChangesLocked => editAccess.Locked;
    private bool canStartBackground;

    private void InitializeEditLock()
    {
        try { editAccess.Load(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            DiagnosticLog.Current.Write(DiagnosticEvent.DesktopError, DiagnosticLevel.Warning, error);
        }
        PreviewKeyDown += (_, _) => lastEditActivity = Environment.TickCount64;
        PreviewMouseDown += ProtectedControl_MouseDown;
        PreviewMouseWheel += (_, _) => lastEditActivity = Environment.TickCount64;
        IsVisibleChanged += (_, _) => { if (!IsVisible) LockChanges(); };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) LockChanges(); };
        editTimer.Tick += (_, _) =>
        {
            if (OwnedWindows.Cast<Window>().Any(w => w.IsVisible)) return;
            if (Environment.TickCount64 - lastEditActivity >= TimeSpan.FromMinutes(5).TotalMilliseconds)
                LockChanges();
        };
        Closed += (_, _) => editTimer.Stop();
        RefreshEditLock();
    }

    private void ProtectedControl_MouseDown(object sender, MouseButtonEventArgs e)
    {
        lastEditActivity = Environment.TickCount64;
        if (!ChangesLocked || e.ChangedButton != MouseButton.Left) return;
        // The drop-down has its own presentation source and handles the point locally.
        if (sender == this && e.OriginalSource is Visual visual &&
            PresentationSource.FromVisual(visual) != PresentationSource.FromVisual(this)) return;
        var root = (UIElement)sender;
        if (NotifyLockedControlAt(root, e.GetPosition(root))) e.Handled = true;
    }

    // Disabled controls don't raise Click. Inspect the visual under the pointer
    // before WPF redirects input to its nearest enabled parent.
    internal bool NotifyLockedControlAt(UIElement root, Point point)
    {
        if (!ChangesLocked) return false;
        DependencyObject? hit = null;
        VisualTreeHelper.HitTest(root,
            node => node is UIElement { IsVisible: false } or UIElement { IsHitTestVisible: false }
                ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
            result => { hit = result.VisualHit; return HitTestResultBehavior.Stop; },
            new PointHitTestParameters(point));

        var input = false;
        for (var node = hit; node != null && node != root; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ButtonBase or TextBoxBase or PasswordBox or Selector or Slider or MenuItem)
                input = true;
            if (node is not ICommandSource { Command: EditPermission } &&
                !(input && (node == GeneralSettingsSection || node == BackgroundSettingsSection ||
                    node == ConnectionsSettingsSection || node == UpdatesSettingsSection || node == EditorCard)))
                continue;
            IndicateEditLock();
            return true;
        }
        return false;
    }

    private void IndicateEditLock()
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            EditLockButton.Focus();
            return;
        }
        static DoubleAnimationUsingKeyFrames Motion(params (int At, double Value)[] frames)
        {
            var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            foreach (var (at, value) in frames)
                animation.KeyFrames.Add(new SplineDoubleKeyFrame(value, TimeSpan.FromMilliseconds(at),
                    new KeySpline(0.35, 0, 0.65, 1)));
            return animation;
        }
        var pulse = Motion((0, 1), (110, 1.22), (290, 1.16), (440, 1));
        EditLockScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        EditLockScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
        EditLockTilt.BeginAnimation(RotateTransform.AngleProperty,
            Motion((0, 0), (80, -10), (165, 10), (245, -7), (320, 4), (405, 0)));
    }

    private void RefreshEditLock(bool opening = false)
    {
        var locked = ChangesLocked;
        var configured = editAccess.Configured;
        ((EditPermission)Resources["EditPermission"]).Set(!locked);
        EditorCard.IsEnabled = GeneralSettingsSection.IsEnabled = BackgroundSettingsSection.IsEnabled =
            ConnectionsSettingsSection.IsEnabled = UpdatesSettingsSection.IsEnabled = !locked;
        var stroke = locked ? "WarningBrush" : configured ? "SuccessBrush" : "TextBrush";
        EditLockBody.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, stroke);
        EditLockShackle.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, stroke);
        EditLockScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        EditLockScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        EditLockTilt.BeginAnimation(RotateTransform.AngleProperty, null);
        EditShackleRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        EditShackleRotation.Angle = locked ? 0 : -32;
        if (opening && !locked && SystemParameters.ClientAreaAnimation)
            EditShackleRotation.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, EditShackleRotation.Angle, TimeSpan.FromMilliseconds(280))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                });
        var hint = !editAccess.Available ? "UiEditReadError" : locked ? "UiEditLocked" :
            configured ? "UiEditOpen" : "UiEditNotSet";
        EditLockButton.SetResourceReference(ToolTipProperty, hint);
        EditLockButton.SetResourceReference(AutomationProperties.NameProperty, hint);
        EditLockStatus.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, hint);
        ManageEditPassword.SetResourceReference(System.Windows.Controls.ContentControl.ContentProperty,
            configured ? "UiEditChange" : "UiEditEnable");
        RemoveEditPassword.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        lastEditActivity = Environment.TickCount64;
        editTimer.IsEnabled = configured && !locked;
        if (ready) UpdateRunControls();
        UpdateTray();
    }

    private void LockChanges()
    {
        if (!editAccess.Configured || ChangesLocked) return;
        editAccess.Lock();
        RefreshEditLock();
        if (IsVisible) EditLockButton.Focus();
    }

    private void ShowEditPassword(EditPasswordAction action)
    {
        if (!editAccess.Available)
        {
            MessageBox.Show(this, DesktopLanguage.Text("UiEditReadError"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (new EditPasswordWindow(editAccess, action) { Owner = this }.ShowDialog() == true)
            RefreshEditLock(opening: action == EditPasswordAction.Unlock);
    }

    private void EditLock_Click(object sender, RoutedEventArgs e)
    {
        if (ChangesLocked) ShowEditPassword(EditPasswordAction.Unlock);
        else if (!editAccess.Configured) ShowEditPassword(EditPasswordAction.Enable);
        else LockChanges();
    }

    private void ManageEditPassword_Click(object sender, RoutedEventArgs e)
    {
        if (!ChangesLocked) ShowEditPassword(editAccess.Configured ? EditPasswordAction.Change : EditPasswordAction.Enable);
    }

    private void RemoveEditPassword_Click(object sender, RoutedEventArgs e)
    {
        if (!ChangesLocked && editAccess.Configured) ShowEditPassword(EditPasswordAction.Remove);
    }
}
