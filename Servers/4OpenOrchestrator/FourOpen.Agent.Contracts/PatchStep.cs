using System.Security.Cryptography;
using System.Text;

namespace FourOpen.Agent.Contracts;

// Only the read-only Patch probe is defined. The transport envelope changes on reconnect.
public sealed record PatchStep(Guid OperationId, Guid StepId, string EnvironmentId, Guid NodeId,
    long BindingRevision, Guid JournalId, uint ServiceId, long StartByUtcMs)
{
    public string Fingerprint()
    {
        var canonical = FormattableString.Invariant(
            $"ObservePatch/v1|{OperationId:N}|{StepId:N}|{EnvironmentId}|{NodeId:N}|{BindingRevision}|{JournalId:N}|{ServiceId}|{StartByUtcMs}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}

public sealed record StepRequest(Guid ServerEpoch, Guid SessionId, PatchStep Step);
public enum StepOutcome { Unknown, Observed, Unavailable, Missing, Conflict, Expired }
public sealed record StepReply(StepRequest Request, StepOutcome Outcome, ObservedState State = ObservedState.Unknown,
    Guid? InstanceIdentity = null);

public interface IPatchObserver
{
    Task<StepReply> ObservePatch(StepRequest request);
    Task<StepReply> ReadStep(StepRequest request);
}
