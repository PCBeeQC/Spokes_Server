namespace Spokes_Server.Core.Helpers;

/// <summary>
/// An <see cref="IProgress{T}"/> implementation that invokes its handler synchronously on the
/// reporting thread instead of posting asynchronously to the ThreadPool like <see cref="Progress{T}"/>
/// does when <see cref="SynchronizationContext.Current"/> is null. This guarantees progress callbacks
/// complete strictly in order before the awaited operation advances to subsequent or terminal stages.
/// </summary>
public sealed class SynchronousProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;

    public SynchronousProgress(Action<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
    }

    public void Report(T value) => _handler(value);
}
