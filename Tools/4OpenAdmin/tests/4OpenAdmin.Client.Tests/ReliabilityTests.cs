using FourOpen.Orchestrator.Contracts.V2;

namespace FourOpen.Admin.Client.Tests;

public sealed class ReliabilityTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1800000000);

    private static MonitoringFrame Frame(int age = 0, long link = 7)
    {
        var epoch = Guid.NewGuid();
        var service = new Service(10, 1, 4, 2, 1, "Map", 4, "Connected")
            { LinkGeneration = 7, ControlMode = "Managed", ConnectedAtUtc = Now.AddMinutes(-2) };
        var sample = new FourOpen.Orchestrator.Contracts.V2.ServiceSample(10, Now.AddSeconds(-age), 0, 27, 0, 100,
            null, 0, 0, null) { LinkGeneration = link };
        return MonitoringFrame.Create(new(new(epoch, 1), new(true, 1), [], [], [], [service],
            new(epoch, 1, [sample], [])), 1, Now) with { Source = MonitoringSource.Live };
    }

    private static ServiceActionTarget Target(int age) => new(10, "Map", 1, 4, true, true, true, true,
        7, Guid.NewGuid(), Guid.NewGuid(), 0, Now.AddSeconds(-age));

    [Theory]
    [InlineData(0, 0, 7, 27)]
    [InlineData(5, 6, 7, 27)]
    [InlineData(6, 6, 7, null)]
    [InlineData(1, 0, 7, 0)]
    [InlineData(0, 5, 6, 0)]
    [InlineData(0, 6, 6, null)]
    [InlineData(-1, 6, 7, null)]
    [InlineData(-1, 5, 7, 0)]
    [InlineData(4, 5, 7, 27)]
    public void OnlyFreshSameLinkReadingsCanUpdateImpact(int sampleAge, int planAge, long link, int? expected)
    {
        var target = Target(planAge);
        var latest = OperationImpactEvaluator.Latest(Frame(sampleAge, link), target);
        Assert.Equal((uint?)expected, latest.Users);
        Assert.Equal(expected.HasValue, latest.MeasuredAtUtc.HasValue);
        Assert.Equal(target, latest with { Users = target.Users, MeasuredAtUtc = target.MeasuredAtUtc });
    }

    [Theory]
    [InlineData(MonitoringSource.Synchronizing)]
    [InlineData(MonitoringSource.Delayed)]
    [InlineData(MonitoringSource.Offline)]
    public void OldSnapshotsCannotSupplyCurrentCountsOrRaiseProblems(MonitoringSource source)
    {
        var f = Frame() with { Source = source };
        var service = f.Services[10] with { RestartPersisted = false, LinkState = "Disconnected" };
        Assert.Null(OperationImpactEvaluator.Latest(f, Target(1)).Users);
        Assert.False(SessionContext.From(f).DataIsFresh);
        Assert.Empty(ServiceIssueEvaluator.Evaluate(f, service, ServiceHealthEvaluator.Evaluate(f, service)));
    }

    [Theory]
    [InlineData(DependencyKind.Requires, CheckState.Unmet, ServiceIssueCode.Dependency)]
    [InlineData(DependencyKind.RequiresHealthy, CheckState.Cycle, ServiceIssueCode.Dependency)]
    [InlineData(DependencyKind.RequiresRegistration, CheckState.Missing, ServiceIssueCode.MissingDependency)]
    [InlineData(DependencyKind.ConflictsWith, CheckState.Unmet, ServiceIssueCode.Conflict)]
    [InlineData(DependencyKind.Wants, CheckState.Missing, ServiceIssueCode.OptionalDependency)]
    [InlineData(DependencyKind.Wants, CheckState.Unmet, ServiceIssueCode.OptionalDependency)]
    [InlineData(DependencyKind.After, CheckState.Unknown, null)]
    [InlineData(DependencyKind.Before, CheckState.Informational, null)]
    [InlineData(DependencyKind.StopWith, CheckState.Missing, null)]
    [InlineData(DependencyKind.WorldRestart, CheckState.Unmet, null)]
    [InlineData(DependencyKind.RequiresHealthy, CheckState.Satisfied, null)]
    public void PreserveDependencyIdentityAndRankConnectivityFirst(DependencyKind kind, CheckState state, ServiceIssueCode? code)
    {
        var f = Frame(61);
        var service = f.Services[10] with { RestartPersisted = false };
        f = f with { Advice = f.Advice.Add(10, new(10, Recommendation.Blocked, PolicyReason.Dependency, [new(20, kind, state)])) };
        var issues = ServiceIssueEvaluator.Evaluate(f, service, ServiceHealthEvaluator.Evaluate(f, service))
            .OrderBy(x => x.Priority).ToArray();
        Assert.Equal(ServiceIssueCode.Timeout, issues.First().Code);
        Assert.Contains(new ServiceProblem(ServiceIssueCode.RestartNotSaved), issues);
        Assert.Equal(code.HasValue ? 3 : 2, issues.Length);
        if (code.HasValue) Assert.Contains(new ServiceProblem(code.Value, 20), issues);
    }

    [Theory]
    [InlineData(PolicyReason.InProgress, Recommendation.CheckService, true, null)]
    [InlineData(PolicyReason.Cooldown, Recommendation.Wait, true, null)]
    [InlineData(PolicyReason.Maintenance, Recommendation.Maintenance, true, null)]
    [InlineData(PolicyReason.RestartOff, Recommendation.Observe, false, null)]
    [InlineData(PolicyReason.None, Recommendation.WouldStart, true, null)]
    [InlineData(PolicyReason.WorldRestartDisabled, Recommendation.Blocked, false, ServiceIssueCode.WorldRestartDisabled)]
    [InlineData(PolicyReason.AutoStartOff, Recommendation.Observe, true, ServiceIssueCode.ProcessStopped)]
    public void StoppedProcessRespectsIntentAndKeepsPersistenceWarning(PolicyReason reason, Recommendation recommendation,
        bool restart, ServiceIssueCode? expected)
    {
        var f = Frame();
        var service = f.Services[10] with
            { StatusCode = 1, LinkState = "Disconnected", RestartPersisted = false, RestartEnabled = restart };
        f = f with { Advice = f.Advice.Add(10, new(10, recommendation, reason, [])) };
        var issues = ServiceIssueEvaluator.Evaluate(f, service, ServiceHealthEvaluator.Evaluate(f, service)).ToList();
        Assert.Contains(new ServiceProblem(ServiceIssueCode.RestartNotSaved), issues);
        Assert.Equal(expected.HasValue ? 2 : 1, issues.Count);
        if (expected.HasValue) Assert.Contains(new ServiceProblem(expected.Value), issues);
    }
}
