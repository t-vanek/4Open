using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client;

/// <summary>A trusted Control query codec. Payloads exclude the frame header.
/// Encoding and decoding can run concurrently. Decode on the receive loop only.</summary>
public interface IRequestHandler<in TRequest, out TResponse>
    where TRequest : IRequest<TResponse> where TResponse : class, IAdminMessage
{
    ushort RequestId { get; }
    ushort ResponseId { get; }
    AdminRole RequiredRole { get; }
    ReadOnlyMemory<byte> Encode(TRequest request);
    TResponse? Decode(ReadOnlySpan<byte> payload);
}

/// <summary>Configuration for one ControlProtocol instance. Registration ends
/// when its constructor returns. Existing routes cannot be replaced.</summary>
public sealed class ControlHandlers
{
    private sealed record Route(ushort Id, AdminRole Role, Func<IRequest, ReadOnlyMemory<byte>> Encode);
    private readonly Dictionary<Type, Route> _requests = [];
    private readonly Dictionary<ushort, Func<ReadOnlySpan<byte>, IAdminMessage?>> _decoders = [];
    private readonly HashSet<ushort> _ids = [Msg.CT_OPLOGIN_REQ, Msg.CT_STLOGIN_REQ, Msg.CT_SERVICEAUTOSTART_REQ];
    private bool _sealed;

    internal ControlHandlers()
    {
        AddDecoder(Msg.CT_OPLOGIN_ACK, UnexpectedLogin);
        AddDecoder(Msg.CT_STLOGIN_ACK, UnexpectedLogin);
        AddDecoder(Msg.CT_AUTHORITY_ACK, payload =>
        {
            new Body(payload).Finish();
            return new RequestDenied();
        });
        _requests.Add(typeof(SetAutoStartRequest), new(Msg.CT_SERVICEAUTOSTART_REQ, AdminRole.Service,
            request => new byte[] { ((SetAutoStartRequest)request).Enabled ? (byte)1 : (byte)0 }));
        new ClusterState().Register(this);
        RegisterQuery(new PreVersionHandler());
    }

    private static IAdminMessage UnexpectedLogin(ReadOnlySpan<byte> _) =>
        throw new InvalidDataException("Unexpected login response.");

    public void RegisterQuery<TRequest, TResponse>(IRequestHandler<TRequest, TResponse> handler)
        where TRequest : IRequest<TResponse> where TResponse : class, IAdminMessage
    {
        ArgumentNullException.ThrowIfNull(handler);
        EnsureMutable();
        var id = handler.RequestId;
        var reply = handler.ResponseId;
        var role = handler.RequiredRole;
        if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(handler));
        if (typeof(IAdminEvent).IsAssignableFrom(typeof(TResponse)))
            throw new ArgumentException("An event cannot be a query reply.", nameof(handler));
        if (_requests.ContainsKey(typeof(TRequest)) || _ids.Contains(id) || id == reply)
            throw new InvalidOperationException("Duplicate Control request type or message ID.");

        AddDecoder(reply, payload => handler.Decode(payload));
        _ids.Add(id);
        _requests.Add(typeof(TRequest), new(id, role, request => handler.Encode((TRequest)request)));
    }

    public void RegisterEvent(ushort messageId, Func<ReadOnlySpan<byte>, IAdminEvent?> decode)
    {
        ArgumentNullException.ThrowIfNull(decode);
        AddDecoder(messageId, payload => decode(payload));
    }

    private void AddDecoder(ushort id, Func<ReadOnlySpan<byte>, IAdminMessage?> decode)
    {
        EnsureMutable();
        if (!_ids.Add(id)) throw new InvalidOperationException($"Duplicate Control message ID 0x{id:X4}.");
        _decoders.Add(id, decode);
    }

    internal void Seal() => _sealed = true;
    private void EnsureMutable()
    {
        if (_sealed) throw new InvalidOperationException("Handler registration has finished.");
    }

    private Route Resolve(IRequest request) =>
        _requests.TryGetValue(request.GetType(), out var route) ? route :
            throw new NotSupportedException($"Unsupported request: {request.GetType().Name}");

    internal void Validate(IRequest request, SessionInfo session)
    {
        var route = Resolve(request);
        if (session.Mode != LoginMode.Operator ||
            !Enum.IsDefined(session.Role) || session.Role > route.Role)
            throw new UnauthorizedAccessException(request is GetPreVersionsRequest
                ? "Preversions require an All or Control operator."
                : $"{request.GetType().Name} requires operator role {route.Role} or higher.");
    }

    internal ReadOnlyMemory<byte> Encode(IRequest request)
    {
        var route = Resolve(request);
        var payload = route.Encode(request);
        if (payload.Length >= PacketHeader.MaxPacketSize - PacketHeader.Size)
            throw new InvalidDataException("Control request too large.");
        return new PacketWriter(route.Id).WriteRaw(payload.Span).ToArray();
    }

    internal IAdminMessage? Decode(byte[] frame) =>
        _decoders.TryGetValue(PacketHeader.ReadId(frame), out var decode)
            ? decode(frame.AsSpan(PacketHeader.Size)) : null;
}
