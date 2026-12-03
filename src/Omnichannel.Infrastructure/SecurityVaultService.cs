using System.Security.Cryptography;
using System.Runtime.Versioning;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

[SupportedOSPlatform("windows")]
public sealed class SecurityVaultService : ISecurityVaultService
{
    private readonly string _directory;

    internal SecurityVaultService(string directory) => _directory = directory;

    public async Task StoreAsync(ChannelSecret secret, ReadOnlyMemory<byte> value, CancellationToken ct = default)
    {
        if (value.IsEmpty || value.Length > 8192)
            throw new ArgumentException("The secret length is invalid.", nameof(value));
        await StoreProtectedAsync(SecretPath(secret), value, true, ct).ConfigureAwait(false);
    }

    public Task<SensitiveBuffer?> ReadAsync(ChannelSecret secret, CancellationToken ct = default) =>
        ReadProtectedAsync(SecretPath(secret), ct);

    internal async Task<SensitiveBuffer> ReadDatabaseKeyAsync(string databasePath, CancellationToken ct)
    {
        var path = Path.Combine(_directory, "database-key.dpapi");
        var existing = await ReadProtectedAsync(path, ct).ConfigureAwait(false);
        if (existing is not null)
            return existing;

        if (await Task.Run(() => File.Exists(databasePath), ct).ConfigureAwait(false))
            throw new LocalStorageException();

        using var generated = SensitiveBuffer.TakeOwnership(RandomNumberGenerator.GetBytes(32));
        await StoreProtectedAsync(path, generated.Bytes, false, ct).ConfigureAwait(false);
        return SensitiveBuffer.CopyFrom(generated.Bytes.Span);
    }

    private string SecretPath(ChannelSecret secret) => Path.Combine(_directory, secret switch
    {
        ChannelSecret.TelegramBotToken => "telegram-token.dpapi",
        ChannelSecret.InstagramAccessToken => "instagram-token.dpapi",
        ChannelSecret.InstagramRelayToken => "instagram-relay-token.dpapi",
        ChannelSecret.BusinessIban => "business-iban.dpapi",
        _ => throw new ArgumentOutOfRangeException(nameof(secret))
    });

    private static async Task<SensitiveBuffer?> ReadProtectedAsync(string path, CancellationToken ct)
    {
        try
        {
            var ciphertext = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            return await Task.Run(() => Unprotect(ciphertext), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new LocalStorageException();
        }
    }

    private async Task StoreProtectedAsync(string path, ReadOnlyMemory<byte> value, bool overwrite, CancellationToken ct)
    {
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var ciphertext = await Task.Run(() => Protect(value), ct).ConfigureAwait(false);
            await Task.Run(() => Directory.CreateDirectory(_directory), ct).ConfigureAwait(false);
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(ciphertext, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            await Task.Run(() => File.Move(temporaryPath, path, overwrite), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new LocalStorageException();
        }
        finally
        {
            await Task.Run(() => DeleteTemporaryFile(temporaryPath), CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static byte[] Protect(ReadOnlyMemory<byte> value)
    {
        var plaintext = value.ToArray();
        try
        {
            return ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            throw new LocalStorageException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal static SensitiveBuffer Unprotect(byte[] ciphertext)
    {
        try
        {
            return SensitiveBuffer.TakeOwnership(ProtectedData.Unprotect(ciphertext, null, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            throw new LocalStorageException();
        }
    }

    private static void DeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The temporary file contains only DPAPI ciphertext.
        }
    }
}
