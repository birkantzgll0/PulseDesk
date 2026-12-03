using MediatR;
using Omnichannel.Domain;

namespace Omnichannel.Application;

public sealed record QueueMessage(Guid ConversationId, ReadOnlyMemory<byte> Content) : IRequest<Guid>;
public sealed record RetryFailedMessage(Guid MessageId) : IRequest;
public sealed record ImportMessages(ChannelType Channel, InboundBatch Batch) : IRequest;
public sealed record UpdateConversation(Guid ConversationId, bool? IsFlagged = null, bool MarkRead = false) : IRequest;
public sealed record GetConversations(InboxFilter Filter) : IRequest<IReadOnlyList<ChatConversation>>;
public sealed record GetMessages(Guid ConversationId, int Limit = 100) : IRequest<IReadOnlyList<ChatMessage>>;
public sealed record SaveQuickTemplate(QuickTemplate Template) : IRequest;
public sealed record GetQuickTemplates : IRequest<IReadOnlyList<QuickTemplate>>;
public sealed record DeleteQuickTemplate(Guid Id) : IRequest;

public sealed class ChatRequestHandler(IChatRepository repository, IChannelQueueService queue, TimeProvider time) :
    IRequestHandler<QueueMessage, Guid>, IRequestHandler<RetryFailedMessage>, IRequestHandler<ImportMessages>,
    IRequestHandler<UpdateConversation>, IRequestHandler<GetConversations, IReadOnlyList<ChatConversation>>,
    IRequestHandler<GetMessages, IReadOnlyList<ChatMessage>>
{
    public async Task<Guid> Handle(QueueMessage request, CancellationToken ct)
    {
        var id = await repository.EnqueueAsync(request.ConversationId, request.Content, time.GetUtcNow(), ct)
            .ConfigureAwait(false);
        queue.Wake();
        return id;
    }

    public async Task Handle(RetryFailedMessage request, CancellationToken ct)
    {
        await repository.RequeueFailedAsync(request.MessageId, time.GetUtcNow(), ct).ConfigureAwait(false);
        queue.Wake();
    }

    public Task Handle(ImportMessages request, CancellationToken ct) =>
        repository.ImportAsync(request.Channel, request.Batch, ct);

    public Task Handle(UpdateConversation request, CancellationToken ct) =>
        repository.SetConversationStateAsync(request.ConversationId, request.IsFlagged, request.MarkRead, ct);

    public Task<IReadOnlyList<ChatConversation>> Handle(GetConversations request, CancellationToken ct) =>
        repository.ListConversationsAsync(request.Filter, ct);

    public Task<IReadOnlyList<ChatMessage>> Handle(GetMessages request, CancellationToken ct) =>
        repository.ListMessagesAsync(request.ConversationId, request.Limit, ct);
}

public sealed class TemplateRequestHandler(ITemplateRepository repository) :
    IRequestHandler<SaveQuickTemplate>, IRequestHandler<GetQuickTemplates, IReadOnlyList<QuickTemplate>>,
    IRequestHandler<DeleteQuickTemplate>
{
    public Task Handle(SaveQuickTemplate request, CancellationToken ct) => repository.SaveAsync(request.Template, ct);
    public Task<IReadOnlyList<QuickTemplate>> Handle(GetQuickTemplates request, CancellationToken ct) => repository.ListAsync(ct);
    public Task Handle(DeleteQuickTemplate request, CancellationToken ct) => repository.DeleteAsync(request.Id, ct);
}
