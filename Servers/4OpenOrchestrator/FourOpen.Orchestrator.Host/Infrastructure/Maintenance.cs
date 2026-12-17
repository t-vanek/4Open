using FourOpen.Communication;

namespace FourOpen.Orchestrator.Host.Infrastructure;

internal sealed partial class Fleet
{
    // Maintenance is an overlay on the approved YAML. Never rewrite a deliberately stopped service to Running.
    private string Maintenance => _head?.Maintenance ?? "Off";

    private Target[] EffectiveTargets(Manifest manifest, string? transition)
    {
        var targets = manifest.Resolve(_catalog);
        var phase = transition ?? Maintenance;
        if (transition != null)
        {
            if (_head == null || manifest.Spec.Reconciliation.Mode == "Observe" ||
                Maintenance == "Off" && !targets.Any(t => t.Type is "Login" or "World" or "Map"))
                throw new InvalidDataException("Maintenance requires a managed game instance");
            if (transition switch
            {
                "On" => false,
                "Warmup" => Maintenance == "Off" || Maintenance == "On" && _head.Status != "Succeeded",
                "Off" => Maintenance != "Warmup" || _head.Status != "Succeeded" && !_head.OpeningLogin,
                _ => true
            }) throw new InvalidDataException("Use maintenance on, then warmup, then off");
        }
        else if (Maintenance == "Warmup" || _head?.Closing == true)
            throw new InvalidDataException("Complete maintenance on before editing this deployment");
        if (phase != "Off" && manifest.Spec.Reconciliation.Mode == "Observe")
            throw new InvalidDataException("Maintenance cannot switch to Observe");
        return targets.Select(t => (phase, t.Type) switch
        {
            ("On", "Map" or "World" or "Login") or ("Warmup", "Login") => t with { State = "Stopped" },
            _ => t
        }).ToArray();
    }

    private void CheckTransition(string phase, Target[] desired, List<Change> changes)
    {
        foreach (var c in changes)
        {
            bool allowed = phase switch
            {
                "On" => c.Action == "Drain" || c.Action == "Stop" && c.Target.Type is "Login" or "World",
                "Warmup" => c.Action == "Start" && c.Target.Type is "Map" or "World",
                "Off" => c.Action == "Start" && c.Target.Type == "Login",
                _ => false
            };
            if (!allowed) throw new InvalidDataException("Reconcile drift before maintenance: " + c.Target.Name);
        }
        foreach (var t in desired.Where(t => t.Type == "Map"))
        {
            var reading = Require(t.Node).Frame!.Services.Single(r => r.Name == t.Name);
            if (reading.MapShutdown is not ("Ready" or "Saved" or "Idle"))
                throw new InvalidDataException("Map requires a verified save-queue-v1 image and shutdown: " + t.Name);
        }
        if (phase == "Off" && !ReadyToOpen(desired))
            throw new InvalidDataException("Check World, Map monitors and registered channels before opening Login");
    }

    private bool ReadyToOpen(Target[] desired)
    {
        foreach (var target in desired.Where(t => t.State == "Running" && t.Type is "World" or "Map"))
        {
            var v = Verify(target);
            if (v.Container is not ("Running" or "healthy") || v.Monitor != "Responding" ||
                target.Type == "Map" && v.Registration != "ChannelsReported") return false;
        }
        return true;
    }

    private bool MaintenanceReady(Deployment job, Change next)
    {
        if (job.OpeningLogin) return ReadyToOpen(job.Desired);
        if (!job.Closing && job.Maintenance != "Warmup") return true;
        // A previous step's receipt is insufficient. Check a fresh post-operation frame from its node.
        foreach (var t in job.Desired)
        {
            bool prerequisite = t.Type == "Login" && next.Target.Type is "Map" or "World" ||
                t.Type == "Map" && next.Target.Type == "World" && job.Maintenance == "On";
            if (!prerequisite) continue;
            if (!_peers.TryGetValue(t.Node, out var peer) || !Fresh(peer)) return false;
            var observed = peer.Frame!.Services.SingleOrDefault(r => r.Name == t.Name);
            var package = _catalog.Resolve(t);
            if (observed is not { Managed: true, Running: false } ||
                observed.Digest != t.Digest(package) || observed.Image != package.Image ||
                t.Type == "Map" && observed.MapShutdown is not ("Saved" or "Idle")) return false;
        }
        return true;
    }
}
