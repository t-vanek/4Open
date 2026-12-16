using System.Text.Json;
using FourOpen.Agent.Contracts;
using Microsoft.EntityFrameworkCore;

namespace FourOpen.Orchestrator.Host;

public sealed partial class AgentControls
{
    private static void Record(AgentVerification row, ServiceVerificationResult result)
    {
        row.Readiness = result.Readiness;
        row.Pending = result.Readiness == ServiceReadiness.Pending;
        row.Evidence = JsonSerializer.Serialize(result);
    }

    // Independent of the dispatch loop. Waiting for telemetry never holds a command reservation
    // and waiting for another process command must not hide a successful recovery.
    private async Task VerifyPending(AgentRuntime node, ILogger log, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(token))
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(token);
                await VerifyPending(db, node, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                log.LogWarning("Cannot observe service readiness on {NodeId} ({Reason})", node.Options.NodeId, ex.GetType().Name);
            }
        }
    }

    internal async Task VerifyPending(ControlDb db, AgentRuntime node, CancellationToken token)
    {
        var pending = await (from v in db.AgentVerifications
                             join o in db.AgentOperations on v.OperationId equals o.OperationId
                             where v.Pending && v.NodeId == node.Options.NodeId && o.NodeId == v.NodeId &&
                                   o.State == OperationStates.Applied
                             select new { Check = v, Command = o }).ToArrayAsync(token);
        if (pending.Length == 0) return;
        var view = node.Current;
        var now = clock.GetUtcNow();
        var services = view?.Services.ToDictionary(s => s.Id);
        var samples = view?.Latest.Services.ToDictionary(s => s.ServiceId);
        foreach (var item in pending)
        {
            var row = item.Check;
            var command = item.Command;
            var plan = Plan(command);
            var step = JsonSerializer.Deserialize<ProcessStep>(command.Step)!;
            var deadline = DateTimeOffset.FromUnixTimeMilliseconds(command.FinishedMs!.Value) + ServiceVerificationPolicy.Timeout;
            if (view == null && now < deadline) continue;
            if (view == null || plan.Agent != node.Choice.Target || view.Cursor.ServerEpoch != plan.ServerEpoch ||
                await CheckBinding(db, node, step, token) == null)
            {
                Record(row, new(command.OperationId, plan.ServiceId, ServiceReadiness.Unverified,
                    [new(VerificationKind.Identity, VerificationState.Changed, plan.ServiceId, plan.Targets[0].Name)], now));
                continue;
            }
            var result = ServiceVerificationPolicy.Evaluate(command.OperationId, plan,
                JsonSerializer.Deserialize<ServiceVerificationScope>(row.Scope)!,
                DateTimeOffset.FromUnixTimeMilliseconds(command.IssuedMs!.Value), deadline, row.ResultIdentity,
                view.Cursor.ServerEpoch, services!, samples!,
                view.Latest.AgentServices?.FirstOrDefault(s => s.ServiceId == plan.ServiceId), now);
            if (row.Evidence != null && result.Readiness == ServiceReadiness.Pending &&
                JsonSerializer.Deserialize<ServiceVerificationResult>(row.Evidence)!.Checks.SequenceEqual(result.Checks)) continue;
            Record(row, result);
        }
        await db.SaveChangesAsync(token);
    }
}
