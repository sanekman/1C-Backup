using System.Text.Json;

namespace SPBackup.Core;

/// <summary>Only translates product-owned message templates. Arguments and persisted records are never searched or rewritten.</summary>
public static class AgentText
{
    private static readonly Lazy<Dictionary<string, string>> English = new(() =>
    {
        using var stream = typeof(AgentText).Assembly.GetManifestResourceStream("SPBackup.Core.AgentText.en.json")
            ?? throw new InvalidOperationException("Missing agent language resource.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    });

    private static volatile bool english;
    public static void Select(string language) => english = language == "en";

    internal static string Get(string template) =>
        english && English.Value.TryGetValue(template, out var result) ? result : template;

    internal static string Format(string template, params object?[] values) => string.Format(Get(template), values);

    internal static void ReadPreference(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var file = new FileInfo(Path.Combine(directory, "desktop-language.txt"));
            if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Length == 2)
            {
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Span<byte> bytes = stackalloc byte[2];
                stream.ReadExactly(bytes);
                english = bytes.SequenceEqual("en"u8);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
