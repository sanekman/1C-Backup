using System.Security.Cryptography;

namespace SPBackup.Core;

/// <summary>Per-profile WPF editing permission. Background execution does not depend on this session.</summary>
public sealed class DesktopEditLock(string directory, TimeProvider? time = null)
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly string path = Path.Combine(directory, "desktop-edit-lock.dat");
    private const int SaltSize = 16, HashSize = 32, Iterations = 600_000;
    public const int MinimumLength = 8;
    private byte[]? verifier;
    private long? lastFailure;
    private int failures;
    public bool Configured => verifier is not null;
    public bool Locked { get; private set; } = true;
    public bool Available { get; private set; }
    public bool Waiting => lastFailure is long stamp && clock.GetElapsedTime(stamp) < TimeSpan.FromSeconds(30);

    public void Load()
    {
        Locked = true;
        Available = false;
        verifier = null;
        try
        {
            using var stream = File.OpenRead(path);
            var bytes = new byte[1 + SaltSize + HashSize];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1 || bytes[0] != 1)
                throw new InvalidDataException("Invalid desktop lock record.");
            verifier = bytes;
        }
        catch (FileNotFoundException) { Locked = false; }
        Available = true;
    }

    public void Lock() => Locked = Configured || !Available;

    private static void Derive(string password, byte[] record, Span<byte> result) =>
        Rfc2898DeriveBytes.Pbkdf2(password.AsSpan(), record.AsSpan(1, SaltSize), result, Iterations, HashAlgorithmName.SHA256);

    private bool Verify(string password)
    {
        if (!Available || verifier is null || Waiting || password.Length == 0) return false;
        Span<byte> actual = stackalloc byte[HashSize];
        Derive(password, verifier, actual);
        var ok = CryptographicOperations.FixedTimeEquals(actual, verifier.AsSpan(1 + SaltSize));
        CryptographicOperations.ZeroMemory(actual);
        if (ok) { failures = 0; lastFailure = null; }
        else if (++failures >= 5) { lastFailure = clock.GetTimestamp(); failures = 0; }
        return ok;
    }

    public bool Unlock(string password)
    {
        if (!Verify(password)) return false;
        Locked = false;
        return true;
    }

    // Removal and replacement always require fresh authentication, even in an open session.
    public bool Configure(string current, string? replacement)
    {
        if (Locked || !Available || (Configured && !Verify(current))) return false;
        if (replacement is null)
        {
            if (!Configured) return false;
            File.Delete(path);
            verifier = null;
            return true;
        }
        if (replacement.Length < MinimumLength || string.IsNullOrWhiteSpace(replacement))
            throw new ArgumentException("Invalid password length.");
        var bytes = new byte[1 + SaltSize + HashSize];
        bytes[0] = 1;
        RandomNumberGenerator.Fill(bytes.AsSpan(1, SaltSize));
        Derive(replacement, bytes, bytes.AsSpan(1 + SaltSize));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            if (Configured) AtomicProfileFile.Publish(temporary, path);
            else File.Move(temporary, path);
            verifier = bytes;
            Locked = true;
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
