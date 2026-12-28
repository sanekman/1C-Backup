using System.Runtime.InteropServices;

namespace SPBackup.Core;

/// <summary>Best-effort capacity visible to the executing account, including Windows share quotas.</summary>
public static class BackupDiskSpace
{
    public static long? AvailableBytes(string directory)
    {
        try
        {
            var existing = Path.GetFullPath(directory);
            while (!Directory.Exists(existing))
            {
                if (File.Exists(existing)) return null;
                var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(existing));
                if (parent is null || parent == existing) return null;
                existing = parent;
            }
            if (OperatingSystem.IsWindows())
            {
                // DriveInfo uses a drive root on Windows and cannot account for UNC or mounted-volume quotas.
                var path = Path.EndsInDirectorySeparator(existing) ? existing : existing + Path.DirectorySeparatorChar;
                return GetDiskFreeSpaceEx(path, out var available, out _, out _) ? (long)Math.Min(available, long.MaxValue) : null;
            }
            return new DriveInfo(existing).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        { return null; }
    }

    internal static async Task CheckWorkAsync(string work, BackupJob job, BackupCatalog catalog,
        List<string> warnings, CancellationToken token)
    {
        if (AvailableBytes(work) is not { } available) return;
        if (available == 0)
        {
            var error = new IOException(AgentText.Format("Во временной папке нет свободного места: {0}. Освободите место перед запуском.", work));
            error.Data[typeof(BackupDiskSpace)] = true;
            throw error;
        }
        // Previous archive size is only an estimate. Compression and incrementals may change it.
        if (job.Kind == DatabaseKind.SqlServer && !job.ShouldArchiveCopy) return;
        var previous = (await catalog.ReadAsync(token)).Where(r => r.JobId == job.Id && r.Backup.FileSnapshot?.IsIncomplete != true)
            .MaxBy(r => r.CompletedUtc);
        if (previous is not null && previous.Backup.Length > available)
            warnings.Add(AgentText.Format("Во временной папке доступно {0}. Размер предыдущей копии — {1}.", Format(available), Format(previous.Backup.Length)));
    }

    internal static void RequireAvailable(string directory, long required, Func<string, long?> query, string purpose = "Для готового архива нужно")
    {
        var available = query(directory);
        if (available is >= 0 && available < required)
        {
            var error = new IOException(AgentText.Format("Недостаточно места в хранилище: {0}. {1} {2}, доступно {3}. Освободите место или выберите другое хранилище. Прежние копии не удаляются для освобождения места.", directory, AgentText.Get(purpose), Format(required), Format(available.Value)));
            error.Data[typeof(BackupDiskSpace)] = true;
            throw error;
        }
    }

    public static string Format(long bytes) => bytes >= 1024L * 1024 * 1024
        ? AgentText.Format("{0:N2} ГиБ ({1:N0} байт)", bytes / (1024d * 1024 * 1024), bytes)
        : AgentText.Format("{0:N2} МиБ ({1:N0} байт)", bytes / (1024d * 1024), bytes);

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong totalFree);
}
