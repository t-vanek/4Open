using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FourOpen.Containers;
using Microsoft.Extensions.Hosting;
using TControl.Protocol;
using TControl.Server.Control;

namespace TControl.Host;

// Only enabled by the local Compose profile. No Docker socket, shell or engine API in TControl.
public sealed class DockerControl : BackgroundService
{
    public sealed record Observation(string Name, uint Status, Guid? Identity);
    private sealed record Reading(ContainerState State, long At);
    private readonly ConcurrentDictionary<string, Reading> _readings = new();
    private readonly HttpClient _client;
    private readonly TimeProvider _clock;

    public DockerControl(TimeProvider clock) : this(clock, ContainerWire.Connect(ContainerWire.SocketPath)) { }
    internal DockerControl(TimeProvider clock, HttpClient client) => (_clock, _client) = (clock, client);

    public Observation? Read(ServiceInstance service)
    {
        if (service.Process != null || service.Group.GroupId != 1 || service.ServerId != 1) return null;
        var name = (service.SvrType.Type, service.Machine.Name, service.Name) switch
        {
            (Proto.SVRGRP_WORLDSVR, "worldsvr", "TWORLD_GSP") => "worldsvr",
            (Proto.SVRGRP_MAPSVR, "mapsvr", "TMAP_GSP") => "mapsvr",
            _ => null
        };
        if (name == null) return null;
        if (!_readings.TryGetValue(name, out var item) || _clock.GetElapsedTime(item.At) >= TimeSpan.FromSeconds(5))
            return new(name, Proto.SvcCannotControl, null);
        return new(name, item.State.Running ? Proto.SvcRunning : Proto.SvcStopped, item.State.Identity);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.WhenAll(Poll("worldsvr", stoppingToken), Poll("mapsvr", stoppingToken));
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    internal async Task Poll(string name, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var state = await _client.GetFromJsonAsync<ContainerState>(name, limit.Token);
            if (state != null && state.Identity != Guid.Empty)
            {
                _readings[name] = new(state, _clock.GetTimestamp());
                return;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or OperationCanceledException) { }
        _readings.TryRemove(name, out _);
    }

    internal async Task<ServiceActionStep[]> Apply(ServiceActionPlan plan, CancellationToken token)
    {
        var target = plan.Targets.Single();
        if (target.Container is not ("worldsvr" or "mapsvr") || target.ProcessIdentity is not Guid identity ||
            plan.Action is not ("Start" or "Stop" or "Restart")) throw new InvalidOperationException();
        using var result = await _client.PostAsync($"{target.Container}/{plan.Action}/{identity:D}", null, token);
        if (result.StatusCode != HttpStatusCode.Conflict) result.EnsureSuccessStatusCode();
        await Poll(target.Container, token);
        return [new(target.ServiceId, plan.Action, result.StatusCode == HttpStatusCode.NoContent, null)];
    }

    public override void Dispose()
    {
        base.Dispose();
        _client.Dispose();
    }
}
