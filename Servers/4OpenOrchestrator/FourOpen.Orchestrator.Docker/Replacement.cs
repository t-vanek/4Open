using FourOpen.Communication;

internal sealed partial class DeploymentEngine
{
    private async Task Delete(string id, CancellationToken token)
    {
        using var response = await docker.DeleteAsync(ContainerId(id) + "?v=false&force=false", token);
        response.EnsureSuccessStatusCode();
    }

    private Task Rename(string id, string name, CancellationToken token) =>
        Post(ContainerId(id) + "/rename?name=" + Escape(name), token);

    private async Task<Reading> ObserveStart(string id, CancellationToken token)
    {
        // Allow early process exits to surface even if the image has no HEALTHCHECK.
        await Task.Delay(TimeSpan.FromSeconds(2), token);
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var reading = await Inspect(id, token);
            if (reading is not { Managed: true }) throw new InvalidDataException("Ownership changed");
            if (!reading.Running || reading.Health != "starting" || started.Elapsed >= TimeSpan.FromSeconds(60))
                return reading;
            await Task.Delay(500, token);
        }
    }

    private async Task<StepResult> Replace(ActionStep step, Reading original, Package package, CancellationToken token)
    {
        var t = step.Target;
        var prefix = t.Container + "-" + step.StepId.ToString("N");
        StepResult Result(string outcome, Reading? reading, string? reason = null) =>
            new(step.OperationId, step.StepId, outcome, reading, Reason: reason);

        // Creating the stopped candidate catches invalid Docker settings before taking the old service down.
        string candidate;
        try { candidate = await Create(step, package, prefix + "-next", token); }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict)
        {
            return Result("Failed", original, "CandidateRejected");
        }

        var staged = await Inspect(candidate, token);
        var existing = await Inspect(original.Id, token);
        if (staged is not { Running: false } || staged.Digest != step.Digest || staged.Image != package.Image ||
            staged.Name != t.Name || existing is not { Managed: true } || existing.Generation != original.Generation)
        {
            await Delete(candidate, token);
            return Result("Failed", existing, "IdentityChanged");
        }

        // All operations after this point use immutable IDs, never a service name as the Docker target.
        if (original.Running) await Post(ContainerId(original.Id) + "/stop?t=30", token);
        await Rename(original.Id, prefix + "-previous", token);
        await Rename(candidate, t.Container, token);
        await Claim(t, candidate, token);

        Reading? current;
        if (t.State == "Running")
        {
            try
            {
                await Post(ContainerId(candidate) + "/start", token);
                current = await ObserveStart(candidate, token);
            }
            catch (HttpRequestException ex) when (ex.StatusCode.HasValue)
            {
                // A failed HTTP status alone does not establish whether the new process is running.
                current = await Inspect(candidate, token);
                if (current?.Running != false) return Result("Unknown", current, "InspectNode");
            }
        }
        else current = await Inspect(candidate, token);

        if (current is not { Managed: true } || current.Digest != step.Digest || current.Image != package.Image)
            return Result("Unknown", current, "IdentityChanged");
        if (current.Running == (t.State == "Running") && (!current.Running || current.Health is null or "healthy"))
        {
            await Delete(original.Id, token);
            return Result("Succeeded", current);
        }

        // Unknown transport outcomes are handled by Execute, never as a trigger to start another process.
        if (step.Restore == null || !catalog.CanRestore(t, step.Restore, original))
            return Result("Unknown", current, "ManualRecoveryRequired");
        if (current.Running) await Post(ContainerId(candidate) + "/stop?t=30", token);
        await Delete(candidate, token);
        await Rename(original.Id, t.Container, token);
        await Claim(t, original.Id, token);
        var old = await Inspect(original.Id, token);
        if (old is not { Managed: true, Running: false } || old.Image != original.Image || old.Digest != original.Digest)
            return Result("Unknown", old, "InspectNode");
        await Post(ContainerId(original.Id) + "/start", token);
        var recovered = await ObserveStart(original.Id, token);
        return recovered.Running && recovered.Health is null or "healthy" && recovered.Generation != original.Generation
            ? Result("RolledBack", recovered, "CandidateNotReady")
            : Result("Unknown", recovered, "RollbackNotReady");
    }
}
