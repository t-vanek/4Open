#:project ../../Servers/FourOpen.Game/FourOpen.Game.csproj
#:property PublishAot=false

using System.Diagnostics;
using System.Text.Json;
using FourOpen.Game;
using FourOpen.Game.Runtime;

// Reproducible saturation profile. The blocked first input holds its normal quota until
// released. Every interval checks both accounting and actual execution after the drain.
const int AreaCount = 8, Capacity = 64, Bytes = 64, Excess = 4096;
const int Warmup = 12, Rounds = 128;
int workers = args.Length == 0 ? 1 : int.Parse(args.Single());
if (workers is < 1 or > AreaCount) throw new ArgumentOutOfRangeException(nameof(workers));
var limits = new RegionLimits
{
    Workers = workers, MaxRegions = AreaCount, MaxItems = Capacity, MaxBytes = Capacity * Bytes,
    HostItems = AreaCount * Capacity, HostBytes = AreaCount * Capacity * Bytes,
    MaxDisconnects = 1, MaxTimers = 1, MaxBatchItems = 8, MaxBatchBytes = 8 * Bytes
};
await using var runtime = new RegionRuntime(limits, automaticTimers: false);
var areas = Enumerable.Range(0, AreaCount)
    .Select(i => runtime.AddRegion(new RegionKey(new EntitySpace(1, 0), $"area-{i}"))).ToArray();
var timeout = TimeSpan.FromSeconds(15);
using var process = Process.GetCurrentProcess();
var heap = new List<long>();
var rss = new List<long>();
long rejectedBytesAllocated = 0;
var elapsed = new Stopwatch();
static ValueTask Empty(RegionTurn _) => ValueTask.CompletedTask;
static void Check(bool success)
{
    if (!success) throw new InvalidOperationException("Region load invariant failed.");
}

for (int round = -Warmup; round < Rounds; round++)
{
    if (round % 16 == 0)
    {
        heap.Add(GC.GetTotalMemory(forceFullCollection: true));
        process.Refresh();
        rss.Add(process.WorkingSet64);
    }
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int running = 0, remaining = AreaCount, timers = 0, closed = 0;
    if (round >= 0) elapsed.Start();
    try
    {
        foreach (var area in areas)
        {
            Check(area.TryPost(async _ =>
            {
                if (Interlocked.Increment(ref running) == workers) started.TrySetResult();
                await release.Task.WaitAsync(timeout);
            }, Bytes) == Admission.Accepted);
            for (int i = 1; i < Capacity; i++)
                Check(area.TryPost(Empty, Bytes, kind: RegionInput.Durable) == Admission.Accepted);
        }
        await started.Task.WaitAsync(timeout);
        Check(runtime.Stats.Items == limits.HostItems && runtime.Stats.Bytes == limits.HostBytes);
        var submit = (Func<RegionTurn, ValueTask>)Empty;
        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var area in areas)
            for (int i = 0; i < Excess; i++)
                Check(area.TryPost(submit, Bytes) == Admission.Full);
        if (round >= 0) rejectedBytesAllocated += GC.GetAllocatedBytesForCurrentThread() - before;

        foreach (var area in areas)
        {
            area.Schedule(TimeSpan.Zero, _ =>
            {
                Interlocked.Increment(ref timers);
                return ValueTask.CompletedTask;
            });
            Check(area.TryPost(_ =>
            {
                Interlocked.Increment(ref closed);
                return ValueTask.CompletedTask;
            }, kind: RegionInput.Disconnect) == Admission.Accepted);
        }
        runtime.Pulse();
    }
    finally { release.TrySetResult(); }

    foreach (var area in areas)
        Check(await area.PostAsync(_ =>
        {
            if (Interlocked.Decrement(ref remaining) == 0) drained.TrySetResult();
            return ValueTask.CompletedTask;
        }).AsTask().WaitAsync(timeout) == Admission.Accepted);
    await drained.Task.WaitAsync(timeout);
    Check(timers == AreaCount && closed == AreaCount);
    // The marker signals just before the worker releases its own slot.
    using var deadline = new CancellationTokenSource(timeout);
    while (runtime.Stats.Items != 0)
    {
        deadline.Token.ThrowIfCancellationRequested();
        await Task.Yield();
    }
    elapsed.Stop();
}

await runtime.StopAsync().WaitAsync(timeout);
heap.Add(GC.GetTotalMemory(forceFullCollection: true));
process.Refresh();
rss.Add(process.WorkingSet64);
foreach (var entry in areas.Select(area => area.Stats))
{
    Check(entry is { Items: 0, Bytes: 0, Timers: 0, Disconnects: 0, Reservations: 0, PeakConcurrency: 1 });
    Check(entry.PeakItems == Capacity && entry.PeakBytes == Capacity * Bytes);
    Check(entry.Processed == (Rounds + Warmup) * (Capacity + 3));
    Check(entry.Rejected == (Rounds + Warmup) * Excess);
}
Check(runtime.Stats.PeakConcurrency == workers);
Console.WriteLine(JsonSerializer.Serialize(new
{
    workers, regions = AreaCount, warmup = Warmup, rounds = Rounds, peakConcurrentRegions = runtime.Stats.PeakConcurrency,
    peakWritersPerRegion = areas.Max(x => x.Stats.PeakConcurrency), peakItems = limits.HostItems,
    peakPayloadBytes = limits.HostBytes, processed = Rounds * AreaCount * (Capacity + 3),
    rejected = Rounds * AreaCount * Excess, rejectedBytesAllocated, managedHeapBytes = heap,
    workingSetBytes = rss, elapsedMs = elapsed.ElapsedMilliseconds
}));
