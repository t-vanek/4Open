using System.Diagnostics.Metrics;
using System.Security.Claims;
using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class RequestDiagnosticsTests
{
    private sealed class Caller : HubCallerContext
    {
        public override string ConnectionId => "test";
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        private readonly CancellationTokenSource _disconnect = new();
        public override CancellationToken ConnectionAborted => _disconnect.Token;
        public override void Abort() => _disconnect.Cancel();
    }

    private sealed class TestHub : Hub { }

    private sealed class FailedAudit : IDbContextFactory<ControlDb>
    {
        public ControlDb CreateDbContext() => throw new IOException();
        public async Task<ControlDb> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(30, cancellationToken);
            return CreateDbContext();
        }
    }

    [Fact]
    public async Task LostConnectionAndSupplementaryAuditFailurePreserveCommittedReceiptAndTiming()
    {
        var filter = new AuditFilter(new(new FailedAudit()), NullLogger<AuditFilter>.Instance);
        var caller = new Caller();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var hub = new TestHub();
        var command = new ConfirmServiceAction(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var receipt = new Reply<Operation>(command.RequestId, new(command.OperationId, OperationStates.Applied, null, null), null);
        var call = new HubInvocationContext(caller, services, hub,
            typeof(ControlHub).GetMethod(nameof(ControlHub.ExecuteServiceAction))!, [command]);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument == ControlTelemetry.Duration) l.EnableMeasurementEvents(instrument);
        };
        var current = new AsyncLocal<bool> { Value = true };
        double elapsed = 0;
        listener.SetMeasurementEventCallback<double>((_, value, _, _) =>
        {
            if (current.Value) elapsed = value;
        });
        listener.Start();
        var result = await filter.InvokeMethodAsync(call, context =>
        {
            context.Context.Abort();
            return ValueTask.FromResult<object?>(receipt);
        });
        Assert.Same(receipt, result);
        Assert.True(elapsed >= 20);
        var original = new TimeoutException();
        Assert.Same(original, await Assert.ThrowsAsync<TimeoutException>(() =>
            filter.InvokeMethodAsync(call, _ => throw original).AsTask()));
        var read = new HubInvocationContext(caller, services, hub, typeof(ControlHub).GetMethod(nameof(ControlHub.Probe))!, []);
        await Assert.ThrowsAsync<IOException>(() => filter.InvokeMethodAsync(read, _ =>
            ValueTask.FromResult<object?>(new Reply<Health>(Guid.NewGuid(), null, new Failure("Forbidden")))).AsTask());
    }

    [Fact]
    public void FailureCategoriesDoNotExposeArgumentsOrExceptionDetails()
    {
        var error = new OperationCanceledException("private");
        Assert.Equal("Disconnected", ControlTelemetry.Failure(error, true, true));
        Assert.Equal("Timeout", ControlTelemetry.Failure(error, false, true));
        Assert.Equal("Cancelled", ControlTelemetry.Failure(error));
        Assert.Equal("Database", ControlTelemetry.Failure(new DbUpdateException("private")));
        Assert.Equal("Transport", ControlTelemetry.Failure(new IOException("private")));
    }
}
