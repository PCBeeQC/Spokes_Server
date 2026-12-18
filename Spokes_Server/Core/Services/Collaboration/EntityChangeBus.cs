using System;
using System.Threading;
using Spokes_Server.Core.Data;

namespace Spokes_Server.Core.Services.Collaboration;

public enum EntityChangeKind
{
    Saved,
    Deleted
}

public sealed record EntityChangeEvent(
    Type EntityType,
    string EntityId,
    long Revision,
    EntityChangeKind Kind,
    string? ActorEmployeeId = null,
    string? OriginCircuitId = null);

public sealed record EntityMutationScope(
    string? OriginCircuitId,
    string? ActorEmployeeId);

/// <summary>
/// Ambient async-local scope allowing services or repositories invoked from a Blazor circuit
/// to tag outgoing <see cref="EntityChangeEvent"/> notifications with the originating circuit
/// and actor without threading extra parameters through every intermediate layer.
/// </summary>
public static class EntityMutationContext
{
    private static readonly AsyncLocal<EntityMutationScope?> _current = new();

    public static EntityMutationScope? Current => _current.Value;

    public static IDisposable Push(string? originCircuitId, string? actorEmployeeId = null)
    {
        var previous = _current.Value;
        _current.Value = new EntityMutationScope(originCircuitId, actorEmployeeId);
        return new PopScope(previous);
    }

    private sealed class PopScope(EntityMutationScope? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _current.Value = previous;
        }
    }
}

/// <summary>
/// Singleton in-process pub/sub event bus broadcasting repository mutations across all active
/// Blazor Server circuits. Isolates subscriber exceptions so one disposed or failing circuit
/// never disrupts sibling circuits.
/// </summary>
public sealed class EntityChangeBus
{
    public event Action<EntityChangeEvent>? OnChanged;

    public void Publish(EntityChangeEvent changeEvent)
    {
        ArgumentNullException.ThrowIfNull(changeEvent);

        var handlers = OnChanged;
        if (handlers == null) return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<EntityChangeEvent>)handler)(changeEvent);
            }
            catch
            {
                // Isolate failing or disposed circuit subscribers.
            }
        }
    }

    public IDisposable Subscribe<T>(Action<EntityChangeEvent> handler, string? entityId = null)
        where T : class, IDataEntity =>
        Subscribe(typeof(T), handler, entityId);

    public IDisposable Subscribe(Type entityType, Action<EntityChangeEvent> handler, string? entityId = null)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        ArgumentNullException.ThrowIfNull(handler);

        void Wrapper(EntityChangeEvent evt)
        {
            if (evt.EntityType != entityType) return;
            if (!string.IsNullOrEmpty(entityId) && !string.Equals(evt.EntityId, entityId, StringComparison.Ordinal))
            {
                return;
            }
            handler(evt);
        }

        OnChanged += Wrapper;
        return new Subscription(() => OnChanged -= Wrapper);
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        private Action? _unsubscribe = unsubscribe;

        public void Dispose()
        {
            Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
        }
    }
}
