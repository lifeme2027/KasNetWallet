using System.Security.Cryptography;
using System.Text;

namespace KasNetWallet.Core.Keystore;

/// <summary>
/// Short-lived unlocked receive key for this Windows user.
/// The keystore file stays Argon2id. This file only skips that cost between commands.
/// </summary>
public static class UnlockSession
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    static readonly byte[] Magic = "KNWS"u8.ToArray();
    static readonly byte[] Entropy = "KasNetWallet session v1"u8.ToArray();

    public static bool IsOpen(string path, DateTimeOffset now)
    {
        if (!TryHeader(path, out var until))
            return false;
        if (until > now)
            return true;
        Delete(path);
        return false;
    }

    public static void Write(string path, string address, byte[] secret, DateTimeOffset until)
    {
        if (secret is null || secret.Length != 32)
            throw new ArgumentException("Session key must be 32 bytes.", nameof(secret));
        var addressBytes = Encoding.UTF8.GetBytes(address);
        if (addressBytes.Length == 0 || addressBytes.Length > 200)
            throw new ArgumentException("Session address is invalid.", nameof(address));
        var plain = new byte[8 + 2 + addressBytes.Length + secret.Length];
        try
        {
            BitConverter.TryWriteBytes(plain.AsSpan(0, 8), until.ToUnixTimeSeconds());
            BitConverter.TryWriteBytes(plain.AsSpan(8, 2), (ushort)addressBytes.Length);
            addressBytes.CopyTo(plain, 10);
            secret.CopyTo(plain, 10 + addressBytes.Length);
            var blob = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var body = new byte[13 + blob.Length];
            Magic.CopyTo(body, 0);
            body[4] = 1;
            BitConverter.TryWriteBytes(body.AsSpan(5, 8), until.ToUnixTimeSeconds());
            blob.CopyTo(body, 13);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, body);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static bool TryRead(string path, DateTimeOffset now, out byte[] secret, out string address, out DateTimeOffset until)
    {
        secret = [];
        address = "";
        until = default;
        if (!TryHeader(path, out var headerUntil))
            return false;
        if (headerUntil <= now)
        {
            Delete(path);
            return false;
        }

        byte[] file;
        try { file = File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        if (file.Length < 14)
        {
            Delete(path);
            return false;
        }

        byte[] plain;
        try { plain = ProtectedData.Unprotect(file.AsSpan(13).ToArray(), Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException)
        {
            Delete(path);
            return false;
        }

        try
        {
            if (plain.Length < 8 + 2 + 32)
            {
                Delete(path);
                return false;
            }
            var inner = BitConverter.ToInt64(plain, 0);
            if (inner != headerUntil.ToUnixTimeSeconds())
            {
                Delete(path);
                return false;
            }
            var length = BitConverter.ToUInt16(plain, 8);
            if (plain.Length != 10 + length + 32)
            {
                Delete(path);
                return false;
            }
            address = Encoding.UTF8.GetString(plain, 10, length);
            secret = new byte[32];
            plain.AsSpan(10 + length, 32).CopyTo(secret);
            until = DateTimeOffset.FromUnixTimeSeconds(inner);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static bool TryHeader(string path, out DateTimeOffset until)
    {
        until = default;
        if (!File.Exists(path))
            return false;
        try
        {
            using var stream = File.OpenRead(path);
            var header = new byte[13];
            if (stream.Read(header, 0, header.Length) != header.Length)
                return false;
            if (!header.AsSpan(0, 4).SequenceEqual(Magic) || header[4] != 1)
                return false;
            until = DateTimeOffset.FromUnixTimeSeconds(BitConverter.ToInt64(header, 5));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
