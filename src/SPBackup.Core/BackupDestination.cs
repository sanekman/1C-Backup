using System.Text.Json.Serialization;

namespace SPBackup.Core;

/// <summary>A second delivery destination; the database and archive settings belong to the job.</summary>
public sealed record BackupDestination
{
    public StorageKind StorageKind { get; init; }
    public string DestinationDirectory { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WebDavStorageKey { get; init; }
    public FtpSettings? Ftp { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NetworkShareSettings? NetworkShare { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GoogleDriveSettings? GoogleDrive { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteGatewaySettings? RemoteGateway { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? KeepLast { get; init; }

    [JsonIgnore]
    public string Description => (StorageKind switch
    {
        StorageKind.LocalDirectory => AgentText.Get("Локальный диск"),
        StorageKind.NetworkShare => AgentText.Get("Сетевая папка") + (NetworkShare is not null ? AgentText.Get(" · отдельный сетевой вход") : ""),
        StorageKind.WebDav => "WebDAV",
        StorageKind.Ftp => (Ftp?.UseTls == true ? "FTPS" : "FTP") + " · " + Ftp?.Host + ":" + Ftp?.Port,
        StorageKind.GoogleDrive => "Google Drive · " + GoogleDrive?.FolderName,
        StorageKind.RemoteGateway => AgentText.Get("Удалённый шлюз · ") + RemoteGateway?.GatewayId.ToString("N")[..8],
        _ => AgentText.Get("Неизвестное хранилище")
    }) + (StorageKind == StorageKind.GoogleDrive ? "" : " · " + DestinationDirectory) + (KeepLast is { } count ? AgentText.Get(" · копий: ") + count : AgentText.Get(" · как в основном хранилище"));

    public BackupJob ApplyTo(BackupJob job) => job with
    {
        StorageKind = StorageKind, DestinationDirectory = DestinationDirectory, WebDavStorageKey = WebDavStorageKey, Ftp = Ftp, NetworkShare = NetworkShare, GoogleDrive = GoogleDrive, RemoteGateway = RemoteGateway,
        KeepLast = KeepLast ?? job.KeepLast,
        AdditionalDestinations = null, ManagedSecrets = null
    };
}
