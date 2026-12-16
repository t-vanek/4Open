using System.Buffers.Binary;
using System.Security.Authentication;
using System.Text;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client;

/// <summary>Service states shared by admin clients. Unknown numeric codes are preserved.</summary>
public enum ServiceStatus : uint
{
    Stopped = Proto.SvcStopped,
    Starting = Proto.SvcStartPending,
    Stopping = Proto.SvcStopPending,
    Running = Proto.SvcRunning,
    Resuming = Proto.SvcContinuePending,
    Pausing = Proto.SvcPausePending,
    Paused = Proto.SvcPaused,
    Unmanaged = Proto.SvcCannotControl
}

/// <summary>4Open manager packet layout and per-connection topology.</summary>
public sealed class ControlProtocol : IAdminProtocol
{
    private readonly PacketFramer _framer = new();
    private readonly ControlHandlers _handlers = new();

    public ControlProtocol() : this(null) { }

    public ControlProtocol(Action<ControlHandlers>? configure)
    {
        configure?.Invoke(_handlers);
        _handlers.Seal();
    }

    public bool HasBufferedData => _framer.Buffered != 0;
    public void Append(ReadOnlySpan<byte> bytes) => _framer.Append(bytes);
    public bool TryReadFrame(out byte[] frame) => _framer.TryReadPacket(out frame);

    public ReadOnlyMemory<byte> EncodeServiceRequest() => EncodeRequest(new GetServicesRequest());

    public void ValidateRequest(IRequest request, SessionInfo session) => _handlers.Validate(request, session);
    public ReadOnlyMemory<byte> EncodeRequest(IRequest request) => _handlers.Encode(request);

    public IAdminMessage? DecodeMessage(byte[] frame)
    {
        ValidateFrame(frame);
        return _handlers.Decode(frame);
    }

    public AdminUpdate? DecodeUpdate(byte[] frame) => DecodeMessage(frame) switch
    {
        ServiceListResponse list => new(list.Snapshot, true),
        SnapshotChanged changed => new(changed.Snapshot, false),
        RequestDenied => throw new InvalidDataException("Unexpected session response."),
        _ => null
    };

    private static void ValidateFrame(byte[] frame)
    {
        if (frame.Length is < PacketHeader.Size or >= PacketHeader.MaxPacketSize ||
            PacketHeader.ReadSize(frame) != frame.Length)
            throw new InvalidDataException("Invalid Control frame length.");
    }

    private static readonly Encoding Latin1 = Encoding.GetEncoding(28591,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    // Keep credentials out of the session and avoid materializing a password string.
    public byte[] EncodeLogin(string user, ReadOnlySpan<char> password, LoginMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (string.IsNullOrWhiteSpace(user) || user.Length > 50 || user.Contains('\0'))
            throw new ArgumentException("Invalid operator name.", nameof(user));
        if (password.Length is 0 or > 50 || password.Contains('\0'))
            throw new ArgumentException("Invalid password length or character.", nameof(password));

        var packet = new byte[PacketHeader.Size + 8 + user.Length + password.Length];
        PacketHeader.WriteId(packet, Msg.CT_OPLOGIN_REQ);
        PacketHeader.WriteSize(packet, (ushort)packet.Length);
        var body = packet.AsSpan(PacketHeader.Size);
        BinaryPrimitives.WriteInt32LittleEndian(body, user.Length);
        try
        {
            Latin1.GetBytes(user.AsSpan(), body[4..]);
            body = body[(4 + user.Length)..];
            BinaryPrimitives.WriteInt32LittleEndian(body, password.Length);
            Latin1.GetBytes(password, body[4..]);
            return packet;
        }
        catch (EncoderFallbackException)
        {
            Array.Clear(packet);
            throw new ArgumentException("Credentials must use Latin-1.");
        }
    }

    public SessionInfo DecodeLogin(byte[] packet, LoginMode mode)
    {
        ValidateFrame(packet);
        if (mode != LoginMode.Operator) throw new ArgumentOutOfRangeException(nameof(mode));
        if (PacketHeader.ReadId(packet) != Msg.CT_OPLOGIN_ACK)
            throw new InvalidDataException("Unexpected login response.");
        var reader = new Body(packet.AsSpan(PacketHeader.Size));
        var result = reader.Byte();
        var role = (AdminRole)reader.Byte();
        var manager = reader.UInt();
        reader.Finish();
        if (result != Proto.AckSuccess) throw new AuthenticationException("Control refused login.");
        if (!Enum.IsDefined(role) || manager == 0) throw new InvalidDataException("Invalid session.");
        return new SessionInfo(mode, role, manager);
    }
}

// PacketReader in the legacy protocol zero-fills missing values. A truncated
// response must never be published as a successful login or a valid sample.
internal ref struct Body(ReadOnlySpan<byte> payload)
{
    private ReadOnlySpan<byte> _rest = payload;

    private ReadOnlySpan<byte> Take(int length)
    {
        if ((uint)length > (uint)_rest.Length) throw new InvalidDataException("Invalid field length.");
        var value = _rest[..length];
        _rest = _rest[length..];
        return value;
    }

    public byte Byte() => Take(1)[0];
    public ushort UShort() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public uint UInt() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public string Text()
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        return Encoding.Latin1.GetString(Take(length));
    }
    public float Network()
    {
        var value = BinaryPrimitives.ReadSingleLittleEndian(Take(4));
        return float.IsFinite(value) ? value : throw new InvalidDataException("Invalid measurement.");
    }

    public DateTimeOffset? Time()
    {
        long seconds = BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        if (seconds == 0) return null;
        if (seconds is < -62135596800 or > 253402300799) throw new InvalidDataException("Invalid timestamp.");
        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    public void Finish()
    {
        if (!_rest.IsEmpty) throw new InvalidDataException("Unexpected trailing data.");
    }
}
