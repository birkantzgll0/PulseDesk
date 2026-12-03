using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Omnichannel.Domain;

namespace Omnichannel.Application;

public sealed class InboxChanges : IInboxChanges
{
    private readonly ConcurrentDictionary<Guid, Channel<bool>> _observers = new();

    public void Publish()
    {
        foreach (var observer in _observers.Values)
            observer.Writer.TryWrite(true);
    }

    public async IAsyncEnumerable<bool> ObserveAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var updates = Channel.CreateBounded<bool>(1);
        _observers.TryAdd(id, updates);
        try
        {
            yield return true;
            await foreach (var update in updates.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return update;
        }
        finally
        {
            _observers.TryRemove(id, out _);
        }
    }
}

public sealed class UnifiedInboxService(IChatRepository repository, IInboxChanges changes) : IUnifiedInboxService
{
    public async IAsyncEnumerable<InboxSnapshot> ObserveAsync(
        InboxFilter filter, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var _ in changes.ObserveAsync(ct).ConfigureAwait(false))
            yield return new InboxSnapshot(await repository.ListConversationsAsync(filter, ct).ConfigureAwait(false));
    }

    public async IAsyncEnumerable<InboxMessageSnapshot> ObserveMessagesAsync(
        InboxFilter filter, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var _ in changes.ObserveAsync(ct).ConfigureAwait(false))
            yield return new InboxMessageSnapshot(await repository.ListInboxMessagesAsync(filter, ct).ConfigureAwait(false));
    }
}
