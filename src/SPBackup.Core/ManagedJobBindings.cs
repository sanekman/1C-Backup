using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SPBackup.Core;

public sealed record ManagedJobAccess(Guid JobId, string Scope, string? ArchivePasswordKey, IReadOnlyDictionary<int, string> NetworkKeys)
{
    public IReadOnlyDictionary<int, string>? WebDavKeys { get; init; }
    public IReadOnlyDictionary<int, string>? RemoteKeys { get; init; }
    public string? PostgreSqlRootCertificatePath { get; init; }
    public string? PostgreSqlKey { get; init; }
}

/// <summary>Local enrollment-specific references, never part of server configurations or exports.</summary>
public sealed class ManagedJobBindings(string directory, Func<PostgreSqlToolInstallation?>? findPostgreSql = null)
{
    private string PathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".json");
    public static string Scope(BackupJob job)
    {
        if (job.ManagedSecrets?.RemoteFolders == true) job = BindRemoteFolders(job, null);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            job.Id, job.Kind,
            Source = job.Kind == DatabaseKind.SqlServer ? JsonSerializer.Serialize(new { job.Source, job.SqlServer }) : job.Source,
            job.ManagedSecrets,
            Destinations = job.StorageJobs.Select(j => new
            {
                j.StorageKind,
                DestinationDirectory = job.ManagedSecrets?.RemoteFolders == true && j.StorageKind == StorageKind.Ftp && j.Ftp != null
                    ? JsonSerializer.Serialize(new { j.Ftp.Host, j.Ftp.Port, j.Ftp.UseTls, j.DestinationDirectory })
                    : j.DestinationDirectory
            }).ToArray()
        }))));
    }

    public static BackupJob BindRemoteFolders(BackupJob job, IReadOnlyDictionary<int, string>? keys)
    {
        BackupDestination Bind(BackupDestination target, int index)
        {
            var key = keys?.GetValueOrDefault(index) ?? "";
            if (target.StorageKind == StorageKind.GoogleDrive)
            {
                var id = target.DestinationDirectory;
                if (ManagedSecretRequirements.DriveFolder(id)) id = id[7..];
                return target with { DestinationDirectory = id, GoogleDrive = new() { CredentialKey = key, FolderName = id } };
            }
            if (target.StorageKind != StorageKind.Ftp) return target;
            if (ManagedSecretRequirements.FtpFolder(target.DestinationDirectory) is { } uri)
            {
                var path = Uri.UnescapeDataString(uri.AbsolutePath);
                return target with
                {
                    DestinationDirectory = path.Length == 0 ? "/" : path,
                    Ftp = new() { Host = uri.IdnHost, Port = uri.Port < 0 ? 21 : uri.Port, UseTls = uri.Scheme == "ftps", CredentialKey = key }
                };
            }
            return target.Ftp == null ? target : target with { Ftp = target.Ftp with { CredentialKey = key } };
        }
        var primary = Bind(new() { StorageKind = job.StorageKind, DestinationDirectory = job.DestinationDirectory,
            Ftp = job.Ftp, GoogleDrive = job.GoogleDrive }, 0);
        return job with { DestinationDirectory = primary.DestinationDirectory, Ftp = primary.Ftp, GoogleDrive = primary.GoogleDrive,
            AdditionalDestinations = job.AdditionalDestinations?.Select((target, i) => Bind(target, i + 1)).ToArray() };
    }
    private static bool Key(string? value) => value is { Length: > 0 and <= 512 } && !value.Any(char.IsControl);
    private static bool ValidStorageKeys(BackupJob job, ManagedJobAccess access)
    {
        var remote = job.StorageJobs.Select((target, index) => (target, index))
            .Where(pair => pair.target.StorageKind is StorageKind.Ftp or StorageKind.GoogleDrive).ToArray();
        return (job.ManagedSecrets?.RemoteFolders == true) == (remote.Length > 0)
            && remote.Length == (access.RemoteKeys?.Count ?? 0)
            && remote.All(pair => access.RemoteKeys!.TryGetValue(pair.index, out var key) && Key(key))
            && ValidWebDavKeys(job, access);
    }

    private static bool ValidWebDavKeys(BackupJob job, ManagedJobAccess access)
    {
        var indices = job.StorageJobs.Select((target, index) => (target, index))
            .Where(pair => pair.target.StorageKind == StorageKind.WebDav).Select(pair => pair.index).ToArray();
        return (job.ManagedSecrets?.WebDav == true) == (indices.Length > 0)
            && indices.Length == (access.WebDavKeys?.Count ?? 0)
            && indices.All(i => access.WebDavKeys!.TryGetValue(i, out var key) && Key(key));
    }

    private static bool ValidCertificate(string? path) => path is null ||
        (path.Length <= 1024 && Path.IsPathFullyQualified(path) && !path.Any(char.IsControl));

    public async Task SaveAsync(BackupJob job, ManagedJobAccess access, CancellationToken token = default)
    {
        var requirements = job.ManagedSecrets ?? throw new InvalidDataException(AgentText.Get("Задание не запрашивает защищённый доступ."));
        if (!ValidStorageKeys(job, access) || access.JobId != job.Id || access.Scope != Scope(job) || requirements.ArchivePassword != (access.ArchivePasswordKey is not null)
            || (requirements.PostgreSql != null ? !Key(access.PostgreSqlKey) : access.PostgreSqlKey != null)
            || !ValidCertificate(access.PostgreSqlRootCertificatePath)
            || (requirements.PostgreSql == null && access.PostgreSqlRootCertificatePath != null)
            || access.ArchivePasswordKey is not null && !Key(access.ArchivePasswordKey)
            || access.NetworkKeys is null || access.NetworkKeys.Count != requirements.NetworkDestinations.Count
            || requirements.NetworkDestinations.Any(i => !access.NetworkKeys.TryGetValue(i, out var key) || !Key(key)))
            throw new InvalidDataException(AgentText.Get("Защищённый доступ не соответствует источнику и хранилищам задания."));
        await new AgentJsonFile<ManagedJobAccess>(PathFor(job.Id)).WriteAsync(access, token);
    }
    public async Task<BackupJob> ResolveAsync(BackupJob job, CancellationToken token = default)
    {
        if (job.ManagedSecrets is not { } requirements) return job;
        if (requirements.RemoteFolders) job = BindRemoteFolders(job, null);
        // Fail closed even if a caller supplies an already resolved snapshot after changing its address.
        job = job with { PostgreSql = requirements.PostgreSql == null ? job.PostgreSql : null,
            ArchivePasswordKey = null, WebDavStorageKey = null, NetworkShare = null,
            AdditionalDestinations = job.AdditionalDestinations?.Select(d => d with { NetworkShare = null, WebDavStorageKey = null }).ToArray() };
        ManagedJobAccess? access;
        try { access = await new AgentJsonFile<ManagedJobAccess>(PathFor(job.Id)).ReadBoundedAsync(16384, token); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return job; }
        if (access is null || !ValidStorageKeys(job, access) || access.Scope != Scope(job) || access.JobId != job.Id) return job;
        if (requirements.ArchivePassword && !Key(access.ArchivePasswordKey) || access.NetworkKeys is null
            || requirements.NetworkDestinations.Any(i => !access.NetworkKeys.TryGetValue(i, out var key) || !Key(key))) return job;
        var resolved = job with { ArchivePasswordKey = requirements.ArchivePassword ? access.ArchivePasswordKey : null };
        if (requirements.RemoteFolders) resolved = BindRemoteFolders(resolved, access.RemoteKeys);
        if (requirements.PostgreSql is { } pg)
        {
            if (!Key(access.PostgreSqlKey) || !ValidCertificate(access.PostgreSqlRootCertificatePath)) return job;
            var tools = findPostgreSql != null ? findPostgreSql() : PostgreSqlToolDiscovery.DefaultInstallation();
            if (tools == null) return job;
            resolved = resolved with { PostgreSql = new()
            {
                Host = pg.Host, Port = pg.Port, Username = pg.Username, CredentialKey = access.PostgreSqlKey,
                PgDumpPath = tools.PgDumpPath, PgRestorePath = tools.PgRestorePath, Tls = new() { RootCertificatePath = access.PostgreSqlRootCertificatePath }
            } };
        }
        NetworkShareSettings? Settings(int index, string path) => requirements.NetworkDestinations.Contains(index)
            ? new() { ShareRoot = NetworkShareSettings.Root(path), CredentialKey = access.NetworkKeys[index] } : null;
        return resolved with { WebDavStorageKey = access.WebDavKeys?.GetValueOrDefault(0), NetworkShare = Settings(0, resolved.DestinationDirectory), AdditionalDestinations = resolved.AdditionalDestinations?
            .Select((d, index) => d with { WebDavStorageKey = access.WebDavKeys?.GetValueOrDefault(index + 1), NetworkShare = Settings(index + 1, d.DestinationDirectory) }).ToArray() };
    }
    public static bool Ready(BackupJob job) => job.ManagedSecrets is not { } required
        || (!required.RemoteFolders || job.StorageJobs.All(target => target.StorageKind switch
            {
                StorageKind.Ftp => Key(target.Ftp?.CredentialKey),
                StorageKind.GoogleDrive => Key(target.GoogleDrive?.CredentialKey),
                _ => true
            }))
            && (!required.WebDav || job.StorageJobs.Where(target => target.StorageKind == StorageKind.WebDav).All(target => Key(target.WebDavStorageKey)))
            && (required.PostgreSql == null || Key(job.PostgreSql?.CredentialKey))
            && (!required.ArchivePassword || Key(job.ArchivePasswordKey))
            && required.NetworkDestinations.All(i => job.StorageJobs.ElementAtOrDefault(i)?.NetworkShare is { } network && Key(network.CredentialKey));
}
