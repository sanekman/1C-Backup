namespace SPBackup.Core;

public enum StorageKind { LocalDirectory, NetworkShare, Ftp, GoogleDrive, RemoteGateway, WebDav }

// Credentials are supplied at runtime. The desktop binds this key to Windows Credential Manager.
public sealed record FtpSettings
{
    public string Host { get; init; } = "";
    public int Port { get; init; } = 21;
    public bool UseTls { get; init; } = true;
    public string CredentialKey { get; init; } = "";

    public IReadOnlyList<string> Validate() => Validate(false);
    internal IReadOnlyList<string> Validate(bool pendingRemoteAccess)
    {
        var errors = new List<string>();
        if (Uri.CheckHostName(Host) == UriHostNameType.Unknown)
            errors.Add(AgentText.Get("Укажите имя или IP-адрес FTP-сервера без схемы и пути."));
        if (Port is < 1 or > 65535) errors.Add(AgentText.Get("Порт FTP должен быть от 1 до 65535."));
        if (!pendingRemoteAccess && string.IsNullOrWhiteSpace(CredentialKey)) errors.Add(AgentText.Get("Укажите идентификатор учётных данных FTP."));
        return errors;
    }
}
