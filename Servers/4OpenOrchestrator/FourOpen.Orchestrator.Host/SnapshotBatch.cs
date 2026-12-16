namespace FourOpen.Orchestrator.Host;

// Sample sequence can skip. A missing topology cursor, including a deletion followed by
// re-addition of the same ID, must instead trigger a full v2 snapshot.
internal sealed record SnapshotBatch(Cursor Base, Snapshot State, ServiceChange[] Changes,
    AutoStartChange? AutoStart, bool TopologyChanged, long Interruptions)
{
    internal static SnapshotBatch Compare(Snapshot? previous, Snapshot sample, long interruptions)
    {
        var cursor = previous?.Cursor ?? sample.Cursor;
        var sequence = cursor.Sequence;
        Cursor Next() => new(cursor.ServerEpoch, ++sequence);
        var changes = new List<ServiceChange>();
        AutoStartChange? auto = null;
        bool reset = false;
        if (previous != null)
        {
            var old = previous.Services.ToDictionary(s => s.Id);
            reset = !previous.Machines.SequenceEqual(sample.Machines) || !previous.Groups.SequenceEqual(sample.Groups)
                || !previous.ServiceTypes.SequenceEqual(sample.ServiceTypes);
            foreach (var service in sample.Services)
            {
                if (reset) break;
                if (!old.Remove(service.Id, out var before) || before != service)
                    changes.Add(new(Next(), service));
            }
            if (reset || old.Count != 0)
            {
                reset = true;
                changes.Clear();
                sequence = cursor.Sequence + 1;
            }
            if (previous.AutoStart != sample.AutoStart) auto = new(Next(), sample.AutoStart);
        }
        var state = sample with { Cursor = new(cursor.ServerEpoch, sequence) };
        return new(cursor, state, changes.ToArray(), auto, reset, interruptions);
    }
}
