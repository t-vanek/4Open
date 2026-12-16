namespace FourOpen.Orchestrator.Contracts.V2;

public sealed record SecurityPolicy(int CaptchaAfter = 3, int LockAfter = 5, int WindowMinutes = 15,
    int FirstMinutes = 1, int SecondMinutes = 5, int ThirdMinutes = 15, int MaxMinutes = 60);
public sealed record SecurityQuery(Guid RequestId, string Action = "List", Guid? Target = null,
    string? Reason = null, string? Password = null, string? Otp = null, string? Value = null,
    SecurityPolicy? Policy = null)
{
    public override string ToString() => $"SecurityQuery {RequestId}";
}
public sealed record OperatorInfo(Guid Id, string Login, int Role, bool Enabled, bool Online, bool Mfa,
    bool EmailVerified, long LastLogin, long BlockedUntil, int Failures, int CodesLeft, bool NeedsHelp);
public sealed record SecurityLog(long Time, string Action, string Result, Guid? Actor);
public sealed record SecurityPage(Guid Self, bool Admin, OperatorInfo[] Operators, SecurityLog[] Events,
    SecurityPolicy Policy, string? PrivateValue = null)
{
    public override string ToString() => "Operator security";
}
public sealed record RecoveryRequest(string Action, string Login, string? Code = null, string? Password = null,
    string? Ticket = null)
{
    public override string ToString() => "Recovery";
}
public sealed record RecoveryReply(string State, string? Ticket = null, string? PrivateValue = null)
{
    public override string ToString() => State;
}
