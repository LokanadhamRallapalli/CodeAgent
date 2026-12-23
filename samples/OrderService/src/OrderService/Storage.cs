namespace OrderService;

public sealed record OutboxEntry(long Number, DateTimeOffset AddedAt, Contracts.Order Item);

public interface IStore
{
    /// <summary>
    /// Saves the item and, if asked, its outgoing message as one unit. Returns false if the ID already exists.
    /// With a database, write both in the same transaction, so a saved item can never lose its message.
    /// </summary>
    Task<bool> TryAddAsync(Contracts.Order item, bool publish, CancellationToken ct);
    Task<Contracts.Order?> GetAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<Contracts.Order>> ListAsync(int skip, int take, CancellationToken ct);

    /// <summary>The oldest messages not sent yet, in order.</summary>
    Task<IReadOnlyList<OutboxEntry>> PendingAsync(int max, CancellationToken ct);
    Task MarkSentAsync(long number, CancellationToken ct);
}

/// <summary>For development and tests. Everything is lost when the service stops.</summary>
public sealed class InMemoryStore(TimeProvider? time = null) : IStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Contracts.Order> _items = [];
    private readonly List<Contracts.Order> _order = [];
    private readonly SortedDictionary<long, OutboxEntry> _outbox = [];
    private long _next;

    public Task<bool> TryAddAsync(Contracts.Order item, bool publish, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_items.TryAdd(item.Id, item)) return Task.FromResult(false);
            _order.Add(item);
            if (publish) _outbox.Add(++_next, new OutboxEntry(_next, _time.GetUtcNow(), item));
            return Task.FromResult(true);
        }
    }

    public Task<Contracts.Order?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_lock) return Task.FromResult(_items.GetValueOrDefault(id));
    }

    public Task<IReadOnlyList<Contracts.Order>> ListAsync(int skip, int take, CancellationToken ct)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<Contracts.Order>>(_order.Skip(skip).Take(take).ToList());
    }

    public Task<IReadOnlyList<OutboxEntry>> PendingAsync(int max, CancellationToken ct)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<OutboxEntry>>(_outbox.Values.Take(max).ToList());
    }

    public Task MarkSentAsync(long number, CancellationToken ct)
    {
        lock (_lock) _outbox.Remove(number);
        return Task.CompletedTask;
    }
}
