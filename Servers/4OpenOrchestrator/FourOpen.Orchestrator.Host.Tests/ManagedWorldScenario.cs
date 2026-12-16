using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FourOpen.Admin.Client;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.Extensions.DependencyInjection;
using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Control;
using FourOpen.Orchestrator.Core.Ops;

namespace FourOpen.Orchestrator.Host.Tests;

internal static class ManagedWorldScenario
{
    internal static bool SlowStop => Environment.GetEnvironmentVariable("TCONTROL_TEST_SLOW_STOP") == "1";

    internal static async Task Run(IServiceProvider services, AdminSessionV2 session, string root,
        CancellationToken token, [CallerFilePath] string source = "")
    {
        var mailbox = services.GetRequiredService<ControlMailbox>();
        var processes = services.GetRequiredService<IServiceController>();
        string runtime = Path.GetFullPath(OperatingSystem.IsWindows() ? "../../../dotnet.exe" : "../../../dotnet",
            RuntimeEnvironment.GetRuntimeDirectory());
        var configuration = typeof(ManagedWorldScenario).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        string child = Path.GetFullPath($"../FourOpen.Orchestrator.TestProcess/bin/{configuration}/net10.0/FourOpen.Orchestrator.TestProcess.dll",
            Path.GetDirectoryName(source)!);
        string marker = Path.Combine(root, "world-marker");
        ServiceInstance Managed(byte type) => new()
        {
            Id = Proto.MakeSvrId(8, type, 1), Group = new() { GroupId = 8 }, SvrType = new() { Type = type },
            Name = $"managed-{type}", Process = new() { FileName = runtime, Arguments = { child, "--Marker", marker } },
            RestartAfterTick = long.MaxValue, ManagerControl = true
        };
        var world = Managed(Proto.SVRGRP_WORLDSVR);
        if (SlowStop)
        {
            world.Process!.StopTimeoutSeconds = 300;
            world.Process.Arguments.AddRange(["--ShutdownDelay", "240000"]);
        }
        var map = Managed(Proto.SVRGRP_MAPSVR);
        // An existing directory in place of Map's record forces the real atomic file replacement to fail.
        string blocked = Path.Combine(root, "processes", $"{map.Id:X8}.json");
        Directory.CreateDirectory(blocked);
        await mailbox.ExecuteAsync(worker =>
        {
            worker.State.Services.Add(world.Id, world);
            worker.State.Services.Add(map.Id, map);
            return true;
        }, token);

        async Task<ServiceActionReport> Execute(uint target, string action, bool? enabled = null)
        {
            while (session.ReadMonitoring() is not { Source: MonitoringSource.Live } frame || !frame.Services.ContainsKey(target)) await Task.Delay(50, token);
            var plan = await session.PreviewServiceActionAsync(new(Guid.NewGuid(), target, action, enabled), token);
            var id = Guid.NewGuid();
            var receipt = await session.ExecuteServiceActionAsync(new(Guid.NewGuid(), id, plan.PlanId), token);
            Assert.Equal("Accepted", receipt.State);
            while ((await session.GetOperationAsync(id, token)).State == "Accepted") await Task.Delay(SlowStop ? 1000 : 100, token);
            return await session.GetServiceActionReportAsync(id, token);
        }

        try
        {
            Assert.Equal("Applied", (await Execute(world.Id, "Start")).Result.State);
            while (!File.Exists(marker)) await Task.Delay(50, token);
            Guid run = processes.GetProcessIdentity(world)!.Value;
            Assert.False(await processes.StopOwnedAsync(world, Guid.NewGuid(), token));
            Assert.Equal(run, processes.GetProcessIdentity(world));
            var start = System.Diagnostics.Stopwatch.StartNew();
            var stopped = await Execute(world.Id, "Stop");
            if (SlowStop) Assert.InRange(start.Elapsed.TotalSeconds, 240, 300);
            Assert.Equal("Partial", stopped.Result.State);
            Assert.Equal("RestartNotPersisted", stopped.Result.ReasonCode);
            Assert.Equal(map.Id, Assert.Single(stopped.Steps, s => s.Persisted == false).ServiceId);
            Assert.True(stopped.Plan.WholeGroup);
            Assert.Equal(3, stopped.Plan.PlannedSteps.Length);
            Assert.Equal(3, stopped.Steps.Select(s => s.StepId).Distinct().Count());
            Assert.All(stopped.Steps, step => Assert.Contains(stopped.Plan.PlannedSteps,
                p => p.StepId == step.StepId && p.ServiceId == step.ServiceId && p.Effect == step.Effect));
            Assert.Equal(SlowStop ? "started|stopping|stopped" : "started|stopped", File.ReadAllText(marker));
            Directory.Delete(blocked);
            var repair = await Execute(map.Id, "RestartPolicy", false);
            Assert.Equal("Applied", repair.Result.State);
            Assert.True(Assert.Single(repair.Steps).Persisted);
            Assert.False(processes.GetRestartIntent(map));
            Assert.Equal(SlowStop ? "started|stopping|stopped" : "started|stopped", File.ReadAllText(marker));
        }
        finally
        {
            await mailbox.ExecuteAsync(worker =>
            {
                worker.State.Services.Remove(world.Id);
                worker.State.Services.Remove(map.Id);
                return true;
            }, CancellationToken.None);
            if (processes.GetProcessIdentity(world) != null) await processes.StopAsync(world);
        }
    }
}
