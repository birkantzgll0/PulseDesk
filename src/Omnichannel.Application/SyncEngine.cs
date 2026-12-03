using System.Threading.Channels;
using MediatR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Omnichannel.Domain;

namespace Omnichannel.Application;

public sealed class SyncEngine(IChatRepository repository, TimeProvider time, ILogger<SyncEngine> logger,
    ConnectionStatusService? status = null)
{
    public async Task<bool> DispatchNextAsync(IChannelClient client, CancellationToken ct)
    {
        var message = await repository.ClaimNextAsync(client.Channel, time.GetUtcNow(), ct).ConfigureAwait(false);
        if (message is null)
            return false;

        using var work = status?.BeginWork();
        SendResult result;
        try
        {
            result = await client.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (LocalStorageException)
        {
            // Credential loading failed before the request was started.
            logger.LogWarning("Channel credentials could not be loaded from the vault.");
            result = new SendResult(DeliveryOutcome.Deferred, RetryAfter: TimeSpan.FromSeconds(30));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = new SendResult(DeliveryOutcome.Failed);
        }
        finally
        {
            message.Dispose();
        }

        // Complete a known outcome even when shutdown was requested after the response.
        var completedAt = time.GetUtcNow();
        while (true)
        {
            try
            {
                await repository.FinishDispatchAsync(message.Id, result, completedAt, CancellationToken.None)
                    .ConfigureAwait(false);
                return true;
            }
            catch (LocalStorageException)
            {
                logger.LogWarning("The delivery outcome could not be saved to encrypted storage.");
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
        }
    }
}

public sealed class ChannelQueueService : BackgroundService, IChannelQueueService
{
    private readonly IChannelClient[] _clients;
    private readonly SyncEngine _engine;
    private readonly IConnectivityService _connectivity;
    private readonly ILogger<ChannelQueueService> _logger;
    private readonly Dictionary<ChannelType, Channel<bool>> _signals;

    public ChannelQueueService(
        IEnumerable<IChannelClient> clients, SyncEngine engine, IConnectivityService connectivity,
        ILogger<ChannelQueueService> logger)
    {
        _clients = clients.ToArray();
        _engine = engine;
        _connectivity = connectivity;
        _logger = logger;
        _signals = _clients.ToDictionary(client => client.Channel, _ => Channel.CreateBounded<bool>(1));
    }

    public void Wake()
    {
        foreach (var signal in _signals.Values)
            signal.Writer.TryWrite(true);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _connectivity.Changed += OnConnectivityChanged;
        try
        {
            await Task.WhenAll(_clients.Select(client => RunAsync(client, ct))).ConfigureAwait(false);
        }
        finally
        {
            _connectivity.Changed -= OnConnectivityChanged;
        }
    }

    private void OnConnectivityChanged(object? sender, EventArgs args) => Wake();

    private async Task RunAsync(IChannelClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                while (_connectivity.IsAvailable && await _engine.DispatchNextAsync(client, ct).ConfigureAwait(false))
                    ct.ThrowIfCancellationRequested();
            }
            catch (LocalStorageException)
            {
                _logger.LogWarning("The outgoing queue could not access encrypted storage.");
            }

            using var interval = CancellationTokenSource.CreateLinkedTokenSource(ct);
            interval.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await _signals[client.Channel].Reader.ReadAsync(interval.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Check for due retries and connectivity changes missed by the OS notification.
            }
        }
    }
}

public sealed class ChannelInboxWorker(
    IEnumerable<IChannelClient> clients, IChatRepository repository, ISender sender,
    IConnectivityService connectivity, ILogger<ChannelInboxWorker> logger, ConnectionStatusService status) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(clients.Select(client => RunAsync(client, ct)));

    private async Task RunAsync(IChannelClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(2);
            try
            {
                if (connectivity.IsAvailable)
                {
                    var checkpoint = await repository.CheckpointAsync(client.Channel, ct).ConfigureAwait(false);
                    using var batch = await client.ReceiveAsync(checkpoint, ct).ConfigureAwait(false);
                    status.Report(client.Channel, batch.IsConfigured
                        ? ChannelConnectionState.Reachable : ChannelConnectionState.NotConfigured);
                    if (batch.Messages.Count > 0 || batch.NextCheckpoint != checkpoint)
                    {
                        using var work = status.BeginWork();
                        await sender.Send(new ImportMessages(client.Channel, batch), ct).ConfigureAwait(false);
                    }
                }
            }
            catch (ChannelUnavailableException ex)
            {
                status.Report(client.Channel, ChannelConnectionState.Unavailable);
                logger.LogWarning("Incoming synchronization is temporarily unavailable for {Channel}.", client.Channel);
                delay = ex.RetryAfter ?? TimeSpan.FromSeconds(15);
            }
            catch (LocalStorageException)
            {
                status.Report(client.Channel, ChannelConnectionState.Unavailable);
                logger.LogWarning("Incoming synchronization could not access encrypted storage.");
                delay = TimeSpan.FromSeconds(15);
            }

            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }
}
