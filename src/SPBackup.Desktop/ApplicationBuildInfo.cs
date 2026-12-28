using System.Reflection;
using System.Runtime.InteropServices;

namespace SPBackup.Desktop;

internal static class ApplicationBuildInfo
{
    private static readonly string InformationalVersion = typeof(ApplicationBuildInfo).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? DesktopLanguage.Text("UiUnknown");
    public static string Version => InformationalVersion.Split('+', 2)[0];
    public static string Revision => InformationalVersion.Contains('+') ? InformationalVersion.Split('+', 2)[1] : DesktopLanguage.Text("UiUnspecified");
    public static string Details => string.Format(DesktopLanguage.Text("UiBuildNet"), Revision, Environment.Version, RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSDescription);
    // Deliberately excludes profile paths, user names, jobs and credentials.
    public static string SupportText => string.Format(DesktopLanguage.Text("UiSpBackupVersion"), Version, Details);
}
