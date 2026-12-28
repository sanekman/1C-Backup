#if SERVER_CONTRACTS
namespace SPBackup.Server;
#else
namespace SPBackup.Core;
#endif

// A requirement is public. Actual Windows Vault references are assigned only on the agent.
public sealed record ManagedSecretRequirements(bool ArchivePassword, IReadOnlyList<int> NetworkDestinations)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagedPostgreSqlSource? PostgreSql { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool WebDav { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RemoteFolders { get; init; }

    public static bool DriveFolder(string? path) => path is { Length: > 7 and <= 263 }
        && path.StartsWith("gdrive:", StringComparison.Ordinal)
        && path[7..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static Uri? FtpFolder(string? path)
    {
        if (path is not { Length: > 0 and <= 4096 } || path.Any(char.IsControl)
            || path.IndexOfAny(['?', '#', '\\', '@']) >= 0
            || !(path.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("ftps://", StringComparison.OrdinalIgnoreCase))
            || !Uri.TryCreate(path, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0
            || uri.Port == 0) return null;
        try
        {
            if (Uri.CheckHostName(uri.IdnHost) == UriHostNameType.Unknown) return null;
        }
        catch (UriFormatException) { return null; }
        var folder = Uri.UnescapeDataString(path[(path.IndexOf("://", StringComparison.Ordinal) + 3)..]);
        if (folder.Any(char.IsControl) || folder.Contains('\\') || folder.Split('/').Any(s => s is "." or "..")) return null;
        return uri;
    }

    public static bool WebDavFolder(string? path) => path is { Length: > 0 and <= 4096 }
        && path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        && !path.Any(char.IsControl) && !path.Contains('\\') && !path.Contains('?') && !path.Contains('#')
        && Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && uri.Host.Length > 0;

    public bool Valid(int destinations) => NetworkDestinations is { Count: <= 8 }
        && NetworkDestinations.All(i => i >= 0 && i < destinations) && NetworkDestinations.Distinct().Count() == NetworkDestinations.Count
        && (RemoteFolders || WebDav || ArchivePassword || NetworkDestinations.Count > 0 || PostgreSql != null)
        && (PostgreSql == null || PostgreSql.Valid());
}

public sealed record ManagedPostgreSqlSource(string Host, int Port, string Username)
{
    public bool Valid() => Host is { Length: > 0 and <= 255 }
        && Uri.CheckHostName(Host) != UriHostNameType.Unknown && !Host.Any(char.IsControl)
        && Port is >= 1 and <= 65535 && !string.IsNullOrWhiteSpace(Username)
        && Username.Length <= 63 && Username != "*" && !Username.Any(char.IsControl);

    public static bool ValidDatabase(string? name) => !string.IsNullOrWhiteSpace(name)
        && name.Length <= 63 && name != "*" && !name.Any(char.IsControl) && !name.Contains('=')
        && !name.TrimStart().StartsWith("postgres:", StringComparison.OrdinalIgnoreCase)
        && !name.TrimStart().StartsWith("postgresql:", StringComparison.OrdinalIgnoreCase);
}
