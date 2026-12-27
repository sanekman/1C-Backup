using System.Runtime.InteropServices;
using System.Text;

namespace SPBackup.Core;

public sealed record RestoreSpace(long OutputPeak, long TemporaryPeak, long SharedPeak)
{
    public static RestoreSpace Estimate(IEnumerable<(long Archive, long Output)> stages)
    {
        long previous = 0, output = 0, temporary = 0, shared = 0;
        foreach (var (archive, next) in stages)
        {
            // A new ZIP arrives before the prior stage's files are removed.
            var peak = Math.Max(previous, next);
            output = Math.Max(output, peak);
            temporary = Math.Max(temporary, archive);
            shared = Math.Max(shared, checked(peak + archive));
            previous = next;
        }
        return new(output, temporary, shared);
    }

    public static bool? SameVolume(string first, string second)
    {
        if (!OperatingSystem.IsWindows()) return null;
        static string? Identity(string path)
        {
            var mount = new StringBuilder(32768);
            var volume = new StringBuilder(128);
            if (!GetVolumePathName(Path.GetFullPath(path), mount, mount.Capacity)) return null;
            if (GetVolumeNameForVolumeMountPoint(mount.ToString(), volume, volume.Capacity)) return volume.ToString();
            return null;
        }
        var a = Identity(first);
        var b = Identity(second);
        return a is null || b is null ? null : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetVolumePathName(string path, StringBuilder mount, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount, StringBuilder volume, int length);
}
