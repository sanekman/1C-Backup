using System.IO;
using System.Windows;

namespace SPBackup.Desktop;

internal static class DesktopLanguage
{
    private static ResourceDictionary? current;
    private static string SettingsPath => Path.Combine(DesktopPaths.DataDirectory, "desktop-language.txt");
    public static string Preference { get; private set; } = "ru";

    public static string Text(string key) => (string)Application.Current.FindResource(key);

    public static void Initialize()
    {
        string? saved = null;
        try { saved = File.ReadAllText(SettingsPath).Trim(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        Apply(saved == "en" ? "en" : "ru");
    }

    public static void Select(string language)
    {
        if (language is not ("en" or "ru")) throw new ArgumentOutOfRangeException(nameof(language));
        if (language == Preference) return;
        Directory.CreateDirectory(DesktopPaths.DataDirectory);
        var temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, language);
        File.Move(temporary, SettingsPath, overwrite: true);
        Apply(language);
    }

    private static void Apply(string language)
    {
        var next = new ResourceDictionary { Source = new Uri($"UiStrings.{language}.xaml", UriKind.Relative) };
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        if (current is null) dictionaries.Add(next);
        else dictionaries[dictionaries.IndexOf(current)] = next;
        current = next;
        Preference = language;
        ((ColumnLabels)Application.Current.Resources["ColumnLabels"]).Refresh();
    }
}

public sealed class ColumnLabels : System.ComponentModel.INotifyPropertyChanged
{
    public string this[string key] => (string)Application.Current.FindResource(key);
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    internal void Refresh() => PropertyChanged?.Invoke(this, new("Item[]"));
}
