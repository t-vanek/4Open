using FourOpen.Communication.GameHost;
using FourOpen.Orchestrator.Host.Infrastructure;

namespace FourOpen.Game.Lab;

/// <summary>One restart per disposable console session. Consume fresh inventories while
/// the operator reviews the plan, even when no request is currently outstanding.</summary>
internal sealed class ConsoleAgent : IGameAgent
{
    private readonly PeerChannel _channel;
    private GameEnvelope? _request;
    private sealed record Estimate(Guid CorrelationId, TaskCompletionSource<GameEnvelope> Result);
    private Estimate? _estimate;
    public AgentSession Link { get; }
    internal Task<GameEnvelope> Completion { get; }

    internal ConsoleAgent(GameDirectory directory, AgentSession session, PeerChannel channel, CancellationToken token)
    {
        if (session.Agent != channel.AuthenticatedPeer)
            throw new InvalidDataException("Agent certificate does not match the session.");
        Link = session;
        _channel = channel;
        Completion = ReceiveAsync(directory, token);
    }

    public async Task<GameEnvelope> ExchangeAsync(GameEnvelope frame, CancellationToken token)
    {
        if (frame.Kind == "population.query" && Link.Agent == LabPeers.Agent("c"))
        {
            var pending = new Estimate(frame.CorrelationId, new(TaskCreationOptions.RunContinuationsAsynchronously));
            if (Interlocked.CompareExchange(ref _estimate, pending, null) != null)
                throw new IOException("Population Agent is busy.");
            try
            {
                if (Completion.IsCompleted) throw new IOException("Population Agent is offline.");
                await _channel.WriteAsync(frame, token);
                return await pending.Result.Task.WaitAsync(token);
            }
            finally { Interlocked.CompareExchange(ref _estimate, null, pending); }
        }
        if (frame.Kind != "host.restart" || Interlocked.CompareExchange(ref _request, frame, null) != null)
            throw new InvalidDataException("Expected a single console restart.");
        await _channel.WriteAsync(frame, token);
        return await Completion.WaitAsync(token);
    }

    private async Task<GameEnvelope> ReceiveAsync(GameDirectory directory, CancellationToken token)
    {
        try
        {
            int renewals = 0;
            while (true)
            {
                var frame = await _channel.ReadAsync(token);
                if (frame.Kind == "directory.snapshot")
                {
                    if (directory.Apply(Link, frame) != DirectoryUpdate.Accepted)
                        throw new InvalidDataException("Invalid renewed inventory.");
                    renewals++;
                    continue;
                }
                if (frame.Kind == "population.result" && Link.Agent == LabPeers.Agent("c"))
                {
                    var pending = Volatile.Read(ref _estimate);
                    // The client may have left or a new read may already be pending.
                    if (pending?.CorrelationId == frame.CorrelationId) pending.Result.TrySetResult(frame);
                    continue;
                }
                var request = Volatile.Read(ref _request);
                if (request == null || frame.Kind != "host.result" || frame.OperationId != request.OperationId ||
                    frame.CorrelationId != request.CorrelationId)
                    throw new InvalidDataException("Unexpected Agent response.");
                if (GameWire.ReadPayload<HostResult>(frame).Outcome != HostOutcome.Succeeded)
                    return frame;

                var previous = GameWire.ReadPayload<HostRestart>(request).Target;
                var snapshot = await _channel.ReadAsync(token);
                if (snapshot.Kind != "directory.snapshot" || directory.Apply(Link, snapshot) != DirectoryUpdate.Accepted ||
                    !directory.Discover(Capability.Restart).Any(r => r.Service == previous.Service &&
                        r.Link == Link && r.ContainerId == previous.ContainerId && r.ProcessId != previous.ProcessId &&
                        r.Generation > previous.Generation))
                    throw new InvalidDataException("Unverified Game Host replacement.");
                Console.WriteLine($"{Link.NodeId} verified the replacement after {renewals} inventory renewals.");
                return frame;
            }
        }
        finally
        {
            directory.Close(Link);
            Volatile.Read(ref _estimate)?.Result.TrySetException(new IOException("Population Agent disconnected."));
        }
    }
}
