using System.Text.Json;
using FourOpen.Control.Contracts.V2;
using MessagePack;
using MessagePack.Resolvers;

namespace TControl.Host.Tests;

public sealed class SessionCompatibilityTests
{
    // Shape shipped with 4OpenAdmin 0.1.5 / TControl preview.7.
    public sealed record PreviousSession(Guid SessionId, long Generation,
        string[] Permissions, byte[] ResumeProof, Snapshot InitialState)
    {
        public Guid OperatorId { get; init; }
        public bool SupportsServicePlans { get; init; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AdditiveCapabilitiesWorkInBothDirections(bool binary)
    {
        var options = MessagePackSerializerOptions.Standard.WithResolver(ContractlessStandardResolver.Instance);
        TOut RoundTrip<TIn, TOut>(TIn value) => binary
            ? MessagePackSerializer.Deserialize<TOut>(MessagePackSerializer.Serialize(value, options), options)
            : JsonSerializer.Deserialize<TOut>(JsonSerializer.Serialize(value))!;
        var epoch = Guid.NewGuid();
        var original = new OpenedSession(Guid.NewGuid(), 3, ["services.read"], new byte[32],
            new(new(epoch, 1), new(false, 0), [], [], [], [], new(epoch, 0, [], [])))
        {
            OperatorId = Guid.NewGuid(), SupportsServicePlans = true, SupportsServiceHistory = true, SupportsAuditSearch = true,
            AllowedServiceGroups = [2, 4]
        };
        Assert.Equal(original.AllowedServiceGroups, RoundTrip<OpenedSession, OpenedSession>(original).AllowedServiceGroups);
        Assert.Empty(RoundTrip<OpenedSession, OpenedSession>(original with { AllowedServiceGroups = [] }).AllowedServiceGroups!);
        var older = RoundTrip<OpenedSession, PreviousSession>(original);
        Assert.True(older.SupportsServicePlans);
        Assert.Equal(original.OperatorId, older.OperatorId);
        Assert.Equal(epoch, older.InitialState.Cursor.ServerEpoch);
        var newer = RoundTrip<PreviousSession, OpenedSession>(older);
        Assert.True(newer.SupportsServicePlans);
        Assert.Null(newer.AllowedServiceGroups);
        Assert.False(newer.SupportsServiceHistory);
        Assert.False(newer.SupportsAuditSearch);
        Assert.Equal(original.SessionId, newer.SessionId);
        Assert.Equal(original.Permissions, newer.Permissions);
    }
}
