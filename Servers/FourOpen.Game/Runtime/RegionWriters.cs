namespace FourOpen.Game.Runtime;

public sealed partial class RegionRuntime
{
    private sealed record Writer(RegionLoop Region, Func<RegionTurn, ValueTask> Run,
        int Bytes, Guid Resource, RegionInput Kind)
    {
        internal readonly TaskCompletionSource<Admission> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly LinkedList<Writer> _writers = new();
    private readonly HashSet<RegionLoop> _waitingRegions = new();
    private bool _waitingForHost;
    private long _waitingBytes;

    // Do not let a stream of small inputs starve the oldest large one. Only reserve host
    // capacity once that writer fits its region. A full region cannot block its neighbours.
    internal bool OlderWriterWaiting(RegionLoop loop) => _waitingForHost || _waitingRegions.Contains(loop);

    private void MarkWaiting(Writer writer)
    {
        if (writer.Kind != RegionInput.Disconnect && _waitingRegions.Add(writer.Region) &&
            writer.Region.HasRoom(writer.Bytes)) _waitingForHost = true;
    }

    internal bool TryWait(RegionLoop loop, Func<RegionTurn, ValueTask> run, int bytes, Guid resource,
        RegionInput kind, CancellationToken token, out ValueTask<Admission> result)
    {
        result = default;
        if (_writers.Count >= Limits.MaxWriters || bytes > Limits.WriterBytes - _waitingBytes) return false;
        var node = _writers.AddLast(new Writer(loop, run, bytes, resource, kind));
        _waitingBytes += bytes;
        MarkWaiting(node.Value);
        result = token.CanBeCanceled ? AwaitWriter(node, token) : new(node.Value.Result.Task);
        return true;
    }

    private async ValueTask<Admission> AwaitWriter(LinkedListNode<Writer> node, CancellationToken token)
    {
        using var registration = token.Register(() =>
        {
            lock (Gate)
            {
                if (node.List == null) return;
                _writers.Remove(node);
                _waitingBytes -= node.Value.Bytes;
                node.Value.Result.TrySetCanceled(token);
                ResumeWriters();
            }
        });
        return await node.Value.Result.Task.ConfigureAwait(false);
    }

    internal void ResumeWriters()
    {
        if (_writers.Count == 0 && _waitingRegions.Count == 0) return;
        _waitingRegions.Clear();
        _waitingForHost = false;
        for (var node = _writers.First; node != null;)
        {
            var next = node.Next;
            var w = node.Value;
            var admission = w.Region.Admit(w.Run, w.Bytes, w.Resource, w.Kind, null);
            if (admission == Admission.Full) MarkWaiting(w);
            else
            {
                _writers.Remove(node);
                _waitingBytes -= w.Bytes;
                w.Result.TrySetResult(admission);
            }
            node = next;
        }
    }
}
