using System.Security.Cryptography;
using System.Text;

namespace FourOpen.Agent.Contracts;

// Only registered service addresses are accepted. No names, arguments or executable paths.
public enum ProcessAction { Start = 1, Stop, Restart }
public enum ProcessOutcome { Unknown, Applied, Rejected, Expired, Conflict, Missing, InProgress }

public sealed record ProcessStep(Guid OperationId, Guid StepId, string EnvironmentId, Guid NodeId,
    long BindingRevision, Guid JournalId, long InventoryRevision, Guid RegisteredId, uint Address,
    Guid ProcessIdentity, ProcessAction Action, long StartByUtcMs)
{
    public string Fingerprint()
    {
        var canonical = FormattableString.Invariant(
            $"Process/v1|{OperationId:N}|{StepId:N}|{EnvironmentId}|{NodeId:N}|{BindingRevision}|{JournalId:N}|{InventoryRevision}|{RegisteredId:N}|{Address}|{ProcessIdentity:N}|{(int)Action}|{StartByUtcMs}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}

public sealed record ProcessRequest(Guid ServerEpoch, Guid SessionId, ProcessStep Step);
public sealed record ProcessReply(ProcessRequest Request, ProcessOutcome Outcome, Guid? NewIdentity = null);

public interface IAgentProcessControl
{
    Task<ProcessReply> ExecuteProcess(ProcessRequest request);
    Task<ProcessReply> ReadProcessResult(ProcessRequest request);
}
