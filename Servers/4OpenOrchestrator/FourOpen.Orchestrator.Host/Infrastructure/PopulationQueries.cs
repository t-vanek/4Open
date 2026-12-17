using FourOpen.Communication.GameHost;
using FourOpen.Game.Configuration;

namespace FourOpen.Orchestrator.Host.Infrastructure;

/// <summary>One world-scoped Population replica. Missing or ambiguous service,
/// expired observation and a failed Agent link all mean an unknown estimate.</summary>
internal sealed class PopulationQueries(GameDirectory directory, Func<PeerIdentity, IGameAgent?> connect,
    TimeProvider clock)
{
    internal async Task<PopulationView> ReadAsync(GameWorldManifest world, byte channel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var controller = directory.Controller;
        var scope = controller.Scope;
        var spec = world.Spec;
        if (scope != new GameScope(world.Metadata.Environment, world.Metadata.Name) ||
            !spec.Channels.Contains(channel))
            throw new InvalidDataException("This channel does not belong to the installed world.");

        var unknown = PopulationView.Unknown(scope, channel);
        if (spec.Services is not [{ Name: "population", Replicas: 1 } service]) return unknown;
        ServiceRoute? Route() => directory.Discover(Capability.Population) is [var current] &&
            current.Service.Id == service.Name ? current : null;

        try
        {
            var route = Route();
            if (route == null || connect(route.Link.Agent) is not { } link || link.Link != route.Link ||
                route != Route()) return unknown;
            var start = clock.GetTimestamp();
            var deadline = clock.GetUtcNow().AddSeconds(3);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            var query = new PopulationQuery(route, channel);
            var request = query.Request(controller, route.Link.Agent, Guid.NewGuid(), deadline);
            var response = await link.ExchangeAsync(request, limit.Token).WaitAsync(limit.Token);
            token.ThrowIfCancellationRequested();
            var view = query.Receive(request, response, clock.GetUtcNow());
            if (route != Route() || link.Link != route.Link) return unknown;
            // Include the full round-trip as a conservative bound on sample age.
            var elapsed = clock.GetElapsedTime(start);
            if (elapsed >= TimeSpan.FromSeconds(3)) return unknown;
            if (view.OldestAgeMs is not long age) return view;
            var transit = (long)Math.Ceiling(elapsed.TotalMilliseconds);
            return age < service.Settings.MaxSampleAgeSeconds * 1000L - transit
                ? view with { OldestAgeMs = age + transit } : unknown;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return unknown; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or
            ObjectDisposedException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException)
        {
            return unknown;
        }
    }
}
