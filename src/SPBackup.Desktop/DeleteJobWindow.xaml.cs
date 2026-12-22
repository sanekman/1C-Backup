using System.Windows;

namespace SPBackup.Desktop;

internal partial class DeleteJobWindow : Window
{
    internal bool DeleteCopies { get; private set; }

    internal DeleteJobWindow(string jobName)
    {
        InitializeComponent();
        Prompt.Text = $"Удалить задание «{jobName}»?";
    }

    private void Keep_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        DeleteCopies = true;
        DialogResult = true;
    }
}
