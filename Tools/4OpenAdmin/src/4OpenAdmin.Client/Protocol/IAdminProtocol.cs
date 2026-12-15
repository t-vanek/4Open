namespace FourOpen.Admin.Client;

/// <summary>A fresh codec per connection. The receive loop owns framing and
/// decoding. Request encoding must be independent of receive state.</summary>
public interface IAdminProtocol
{
    // The returned array belongs to the caller, which clears it after sending.
    byte[] EncodeLogin(string user, ReadOnlySpan<char> password, LoginMode mode);
    ReadOnlyMemory<byte> EncodeServiceRequest();

    // Consume complete frames before appending more data. Reject malformed
    // input with InvalidDataException. Never retain the caller's span.
    void Append(ReadOnlySpan<byte> bytes);
    bool TryReadFrame(out byte[] frame);
    bool HasBufferedData { get; }

    SessionInfo DecodeLogin(byte[] frame, LoginMode mode);
    // Return null for incomplete topology and unrelated broadcasts.
    AdminUpdate? DecodeUpdate(byte[] frame);

    // Default bridge for 0.1.1 monitoring adapters. Adapters only opt in to
    // immutable, idempotent queries. Validation must be synchronous and stateless.
    void ValidateRequest(IRequest request, SessionInfo session)
    {
        if (request is not GetServicesRequest)
            throw new NotSupportedException($"Unsupported request: {request.GetType().Name}");
    }

    ReadOnlyMemory<byte> EncodeRequest(IRequest request) => request is GetServicesRequest
        ? EncodeServiceRequest()
        : throw new NotSupportedException($"Unsupported request: {request.GetType().Name}");

    IAdminMessage? DecodeMessage(byte[] frame) => DecodeUpdate(frame)?.ToMessage();
}

/// <summary>Only a service-list reply may complete a pending refresh.</summary>
public sealed record AdminUpdate(ClusterSnapshot Snapshot, bool IsServiceList)
{
    internal IAdminMessage ToMessage() =>
        IsServiceList ? new ServiceListResponse(Snapshot) : new SnapshotChanged(Snapshot);
}
