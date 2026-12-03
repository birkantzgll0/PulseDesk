using System.Security.Cryptography;

namespace Omnichannel.Domain;

public sealed class SensitiveBuffer : IDisposable
{
    private byte[]? _bytes;

    private SensitiveBuffer(byte[] bytes) => _bytes = bytes;

    public static SensitiveBuffer CopyFrom(ReadOnlySpan<byte> bytes) => new(bytes.ToArray());

    // The caller transfers ownership of the array and must not retain or reuse it.
    public static SensitiveBuffer TakeOwnership(byte[] bytes) => new(bytes);

    public ReadOnlyMemory<byte> Bytes => _bytes ?? throw new ObjectDisposedException(nameof(SensitiveBuffer));

    public void Dispose()
    {
        var bytes = Interlocked.Exchange(ref _bytes, null);
        if (bytes is not null)
            CryptographicOperations.ZeroMemory(bytes);
    }
}
