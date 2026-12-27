using System.Diagnostics.Tracing;

namespace AgentTeamForge.Tests.Support;

/// <summary>
/// The peak of the memory that one thread has rented from the shared array pools, from the events of the runtime.
/// <c>JsonDocument</c> keeps its token table in such a buffer.
/// </summary>
internal sealed class PooledBytes : EventListener
{
    readonly int _thread = Environment.CurrentManagedThreadId;
    readonly Dictionary<int, int> _rented = [];
    long _live;

    public long Peak { get; private set; }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "System.Buffers.ArrayPoolEventSource") { EnableEvents(source, EventLevel.Verbose); }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        // The field initializers run after the base constructor, which can already report a source.
        if (_rented is null || Environment.CurrentManagedThreadId != _thread || e.Payload is not [int buffer, int size, ..]) { return; }
        if (e.EventName == "BufferRented" && _rented.TryAdd(buffer, size))
        {
            _live += size;
            Peak = Math.Max(Peak, _live);
        }
        else if (e.EventName == "BufferReturned" && _rented.Remove(buffer, out var returned)) { _live -= returned; }
    }
}
