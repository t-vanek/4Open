using FourOpen.Communication.GameHost;

namespace FourOpen.Agent.Worker;

/// <summary>Read through an authenticated local binding. Neither a URL nor
/// an inventory supplied by the requester can select the service connection.</summary>
internal sealed class PopulationControl(PeerIdentity controller, ServiceRoute local,
    Func<CancellationToken, Task<ServiceObservation>> observe,
    Func<CancellationToken, Task<PeerChannel>> open, TimeProvider clock)
{
    internal async Task<GameEnvelope> ReadAsync(PeerIdentity authenticated, GameEnvelope request,
        CancellationToken token)
    {
        var agent = local.Link.Agent;
        GameWire.Validate(request, authenticated, agent, clock.GetUtcNow());
        if (authenticated != controller) throw new InvalidDataException("Unexpected controller.");
        var query = PopulationQuery.Read(request, local);
        var unknown = PopulationView.Unknown(agent.Scope, query.Channel);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        var remaining = request.Deadline - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) throw new InvalidDataException("Expired Population query.");
        // Keep time to relay an explicit unknown result over the Agent link.
        var reserve = TimeSpan.FromMilliseconds(250);
        if (remaining <= reserve) return query.Respond(request, unknown);
        limit.CancelAfter(remaining - reserve);
        var expected = new ServiceObservation(local.Service.Id, local.ContainerId, local.Digest,
            local.Generation, local.ProcessId, true, true, null);
        try
        {
            if (await observe(limit.Token) != expected) return query.Respond(request, unknown);
            await using var channel = await open(limit.Token);
            if (channel.AuthenticatedPeer != local.Service) return query.Respond(request, unknown);
            var read = query.Request(agent, local.Service, request.CorrelationId, request.Deadline);
            await channel.WriteAsync(read, limit.Token);
            var result = await channel.ReadAsync(limit.Token);
            if (await observe(limit.Token) != expected) return query.Respond(request, unknown);
            return query.Respond(request, query.Receive(read, result, clock.GetUtcNow()));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return query.Respond(request, unknown);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or
            System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException)
        {
            return query.Respond(request, unknown);
        }
    }
}
