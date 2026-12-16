using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using FourOpen.Orchestrator.Contracts.V2;
using OpenIddict.Abstractions;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class SessionTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ClaimsPrincipal Principal()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity("test"));
        user.SetClaim("sub", Guid.NewGuid().ToString());
        user.SetClaim("stamp", Guid.NewGuid().ToString());
        user.SetClaim("control_role", "4");
        user.SetScopes("control");
        user.SetExpirationDate(DateTimeOffset.UtcNow.AddMinutes(5));
        return user;
    }

    [Fact]
    public void ResumeProofCannotMoveBetweenAgentWindows()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var sessions = new Sessions(new Clock(), new AccessPolicy(config));
        var user = Principal();
        var state = new Snapshot(new(Guid.NewGuid(),0), new(false,0), [],[],[],[],new(Guid.NewGuid(),0,[],[]));
        var a = new AgentChoice(new("lab", Guid.NewGuid(), 1281), "A");
        var b = new AgentChoice(new("lab", Guid.NewGuid(), 1282), "B");
        var request = new OpenSessionRequest(Guid.NewGuid(), 2, null, null) { Target = a.Target };
        var first = sessions.Open("first", user, request, state, a).Result!;
        var second = sessions.Open("second", user, request with { Target = b.Target }, state, b).Result!;
        Assert.Single(sessions.Online());
        sessions.Disconnect("first", false);
        sessions.Disconnect("second", false);
        var resume = request with { PreviousSessionId = first.SessionId, ResumeProof = first.ResumeProof };
        Assert.Equal("AlreadyLoggedIn", sessions.Open("wrong", user, resume with { Target = b.Target }, state, b).Error?.Code);
        Assert.Equal("Forbidden", sessions.Open("different", user, resume, state, b).Error?.Code);
        Assert.Equal(first.SessionId, sessions.Open("a", user, resume, state, a).Result!.SessionId);
        Assert.Equal(second.SessionId, sessions.Open("b", user, resume with { Target = b.Target,
            PreviousSessionId = second.SessionId, ResumeProof = second.ResumeProof }, state, b).Result!.SessionId);
        config["AgentAccess:Roles:4"] = a.Target.NodeId.ToString();
        Assert.Null(sessions.Authorize("b"));
        Assert.NotNull(sessions.Authorize("a"));
    }

    [Fact]
    public void ChangedStampInvalidatesDisconnectedReservationAndProof()
    {
        var sessions = new Sessions(new Clock(), new AccessPolicy(new ConfigurationBuilder().Build()));
        var before = Principal();
        var after = Principal();
        after.SetClaim("sub", before.GetClaim("sub"));
        var state = new Snapshot(new(Guid.NewGuid(),0), new(false,0), [],[],[],[],new(Guid.NewGuid(),0,[],[]));
        var request = new OpenSessionRequest(Guid.NewGuid(),2,null,null);
        var original = sessions.Open("old",before,request,state).Result!;
        sessions.Disconnect("old",false);
        var resume = request with { PreviousSessionId = original.SessionId, ResumeProof = original.ResumeProof };
        Assert.Equal("SessionExpired",sessions.Open("resume",after,resume,state).Error?.Code);
        var fresh = sessions.Open("fresh",after,request,state).Result!;
        Assert.NotEqual(original.SessionId,fresh.SessionId);
        Assert.Equal("AlreadyLoggedIn",sessions.Open("duplicate",after,request,state).Error?.Code);
        sessions.Disconnect("fresh",false);
        Assert.NotNull(sessions.Open("new",PrincipalWithSameId(),request,state).Result);

        ClaimsPrincipal PrincipalWithSameId()
        {
            var next = Principal();
            next.SetClaim("sub",before.GetClaim("sub"));
            return next;
        }
    }

    [Fact]
    public void ResumeRequiresSamePrincipalRotatesProofAndFencesLateDisconnect()
    {
        var clock = new Clock();
        var sessions = new Sessions(clock, new AccessPolicy(new ConfigurationBuilder().Build()));
        var user = Principal();
        var state = new Snapshot(new(Guid.NewGuid(), 0), new(false, 0), [], [], [], [], new(Guid.NewGuid(), 0, [], []));
        var request = new OpenSessionRequest(Guid.NewGuid(), 2, null, null);
        var original = sessions.Open("a", user, request, state).Result!;
        var resume = request with { PreviousSessionId = original.SessionId, ResumeProof = original.ResumeProof };
        Assert.Equal("AlreadyLoggedIn", sessions.Open("b", user, resume, state).Error?.Code);
        sessions.Disconnect("a", false);
        Assert.Equal("SessionExpired", sessions.Open("b", Principal(), resume, state).Error?.Code);
        Assert.Equal("AlreadyLoggedIn", sessions.Open("b", user, request, state).Error?.Code);
        var second = sessions.Open("b", user, resume, state).Result!;
        Assert.Equal(2, second.Generation);
        Assert.NotEqual(original.ResumeProof, second.ResumeProof);
        Assert.Null(sessions.Disconnect("a", false));
        Assert.NotNull(sessions.Authorize("b"));
        sessions.Disconnect("b", false);
        Assert.Equal("AlreadyLoggedIn", sessions.Open("c", user, resume, state).Error?.Code);
        clock.Now = clock.Now.AddSeconds(31);
        Assert.Equal("SessionExpired", sessions.Open("c", user, resume with { ResumeProof = second.ResumeProof }, state).Error?.Code);
        Assert.NotEqual(original.SessionId, sessions.Open("c", user, request, state).Result!.SessionId);
        sessions.Disconnect("c", true);
        Assert.NotNull(sessions.Open("d", user, request, state).Result);
    }
}
