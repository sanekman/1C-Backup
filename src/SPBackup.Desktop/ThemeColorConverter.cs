using System.Globalization;
using System.Windows;
using System.Windows.Data;
namespace SPBackup.Desktop;
public enum StatusTone { Neutral, Success, Warning, Error, Active }

public sealed class ObservationLocalTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not SPBackup.Core.ExternalBackupObservation observation) return "";
        var time = Equals(parameter, "Start") ? observation.StartedAt : observation.FinishedAt;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(observation.TimeZoneId);
        time = DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
        // Old source evidence retains its original zone; only presentation changes.
        if (zone.IsInvalidTime(time)) return DesktopLanguage.Text("UiInvalidSourceTime");
        return TimeZoneInfo.ConvertTime(time, zone, TimeZoneInfo.Local).ToString("dd.MM.yyyy HH:mm:ss", culture);
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
