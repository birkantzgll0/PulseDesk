using System.Runtime.Versioning;
using Dapper;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

[SupportedOSPlatform("windows")]
internal sealed class CustomerNotesRepository(SqlCipherStore store) : ICustomerNotesRepository
{
    public Task<SensitiveBuffer?> ReadAsync(Guid conversationId, CancellationToken ct) =>
        store.RunAsync(connection =>
        {
            var bytes = connection.QuerySingleOrDefault<byte[]>(
                "SELECT Content FROM CustomerNotes WHERE ConversationId = @Id;",
                new { Id = conversationId.ToString() });
            return bytes is null ? null : SensitiveBuffer.TakeOwnership(bytes);
        }, ct);

    public async Task SaveAsync(Guid conversationId, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        using var copy = SensitiveBuffer.CopyFrom(content.Span);
        await store.RunAsync(connection => connection.Execute("""
            INSERT INTO CustomerNotes (ConversationId, Content) VALUES (@Id, @Content)
            ON CONFLICT(ConversationId) DO UPDATE SET Content = excluded.Content;
            """, new { Id = conversationId.ToString(), Content = Parameters.Bytes(copy.Bytes) }), ct)
            .ConfigureAwait(false);
    }
}
