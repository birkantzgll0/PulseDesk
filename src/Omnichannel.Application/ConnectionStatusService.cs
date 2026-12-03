using Omnichannel.Domain;

namespace Omnichannel.Application;

public enum ChannelConnectionState { Unknown, NotConfigured, Reachable, Unavailable }

public readonly record struct ConnectionSnapshot(bool NetworkAvailable, bool IsSyncing,
    ChannelConnectionState Telegram, ChannelConnectionState Instagram);

public interface IConnectionStatusService
{
    event EventHandler? Changed;
    ConnectionSnapshot Snapshot { get; }
}

public sealed class ConnectionStatusService : IConnectionStatusService, IDisposable
{
    private readonly IConnectivityService _network;
    private readonly object _gate = new();
    private readonly Dictionary<ChannelType, ChannelConnectionState> _channels = [];
    private int _syncCount;

    public ConnectionStatusService(IConnectivityService network)
    {
        _network = network;
        _network.Changed += NetworkChanged;
    }

    public event EventHandler? Changed;

    public ConnectionSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return new ConnectionSnapshot(_network.IsAvailable, _syncCount > 0,
                    _channels.GetValueOrDefault(ChannelType.Telegram), _channels.GetValueOrDefault(ChannelType.Instagram));
            }
        }
    }

    internal void Report(ChannelType channel, ChannelConnectionState state)
    {
        lock (_gate)
        {
            if (_channels.GetValueOrDefault(channel) == state)
                return;
            _channels[channel] = state;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal IDisposable BeginWork()
    {
        AdjustWork(1);
        return new Work(this);
    }

    private void AdjustWork(int delta)
    {
        bool changed;
        lock (_gate)
        {
            var wasSyncing = _syncCount > 0;
            _syncCount += delta;
            changed = wasSyncing != (_syncCount > 0);
        }
        if (changed)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private void NetworkChanged(object? sender, EventArgs e)
    {
        lock (_gate)
            _channels.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _network.Changed -= NetworkChanged;

    private sealed class Work(ConnectionStatusService status) : IDisposable
    {
        private ConnectionStatusService? _status = status;

        public void Dispose() => Interlocked.Exchange(ref _status, null)?.AdjustWork(-1);
    }
}
