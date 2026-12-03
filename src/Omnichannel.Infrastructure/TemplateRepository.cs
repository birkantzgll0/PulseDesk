using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Dapper;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

[SupportedOSPlatform("windows")]
internal sealed class TemplateRepository(SqlCipherStore store) : ITemplateRepository
{
    public Task SaveAsync(QuickTemplate template, CancellationToken ct) =>
        store.RunAsync(connection => connection.Execute("""
            INSERT INTO QuickTemplates (Id, Title, Content, Category) VALUES (@Id, @Title, @Content, @Category)
            ON CONFLICT(Id) DO UPDATE SET Title = excluded.Title, Content = excluded.Content, Category = excluded.Category;
            """, new
        {
            Id = template.Id.ToString(), template.Title, Content = Parameters.Bytes(template.Content.Bytes), template.Category
        }), ct);

    public Task<IReadOnlyList<QuickTemplate>> ListAsync(CancellationToken ct) =>
        store.RunAsync<IReadOnlyList<QuickTemplate>>(connection => connection.Query<TemplateRow>("""
            SELECT Id, Title, Content, Category FROM QuickTemplates ORDER BY Category, Title, Id;
            """).Select(row => new QuickTemplate(Guid.Parse(row.Id), row.Title,
                SensitiveBuffer.TakeOwnership(row.Content), row.Category)).ToArray(), ct);

    public Task DeleteAsync(Guid id, CancellationToken ct) =>
        store.RunAsync(connection => connection.Execute("DELETE FROM QuickTemplates WHERE Id = @Id;",
            new { Id = id.ToString() }), ct);

    private sealed class TemplateRow
    {
        public string Id { get; set; } = null!;
        public string Title { get; set; } = null!;
        public byte[] Content { get; set; } = null!;
        public string Category { get; set; } = null!;
    }
}

internal static class Parameters
{
    // SQLite receives the owned byte array directly so the caller can clear it after execution.
    public static byte[] Bytes(ReadOnlyMemory<byte> value)
    {
        if (MemoryMarshal.TryGetArray(value, out var segment)
            && segment.Array is not null && segment.Offset == 0 && segment.Count == segment.Array.Length)
            return segment.Array;

        throw new InvalidOperationException("The parameter requires an owned buffer.");
    }
}
