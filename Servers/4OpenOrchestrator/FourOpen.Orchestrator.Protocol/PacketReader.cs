using System.Buffers.Binary;
using System.Text;

namespace FourOpen.Orchestrator.Protocol;

/// <summary>
/// Reads an incoming packet body, mirroring the C++ <c>CPacket::operator&gt;&gt;</c> overloads.
/// Reads past the end return zero / empty (matching the C++ zero-fill behaviour). Server traffic is
/// plaintext, so packets arrive ready to read without decryption.
/// </summary>
public sealed class PacketReader
{
    private static readonly Encoding DefaultEncoding = Encoding.Latin1;

    private readonly byte[] _buf;
    private readonly Encoding _encoding;
    private readonly int _end;
    private int _pos;

    public PacketReader(byte[] packet, Encoding? encoding = null)
    {
        _buf = packet;
        _encoding = encoding ?? DefaultEncoding;
        int size = packet.Length >= PacketHeader.Size ? PacketHeader.ReadSize(packet) : packet.Length;
        _end = Math.Min(size, packet.Length);
        _pos = PacketHeader.Size;
    }

    public ushort Id => PacketHeader.ReadId(_buf);
    public int Remaining => Math.Max(0, _end - _pos);

    // Subtraction preserves the zero-fill contract even when a declared length would overflow the offset.
    private bool CanRead(int length) => length >= 0 && length <= _end - _pos;

    public byte ReadByte()
    {
        if (!CanRead(1)) return 0;
        return _buf[_pos++];
    }

    public bool ReadBool() => ReadByte() != 0;

    public ushort ReadUInt16()
    {
        if (!CanRead(2)) return 0;
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(_buf.AsSpan(_pos));
        _pos += 2;
        return v;
    }

    public short ReadInt16() => unchecked((short)ReadUInt16());

    public uint ReadUInt32()
    {
        if (!CanRead(4)) return 0;
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_buf.AsSpan(_pos));
        _pos += 4;
        return v;
    }

    public int ReadInt32() => unchecked((int)ReadUInt32());

    public long ReadInt64()
    {
        if (!CanRead(8)) return 0;
        long v = BinaryPrimitives.ReadInt64LittleEndian(_buf.AsSpan(_pos));
        _pos += 8;
        return v;
    }

    public float ReadFloat()
    {
        if (!CanRead(4)) return 0;
        float v = BinaryPrimitives.ReadSingleLittleEndian(_buf.AsSpan(_pos));
        _pos += 4;
        return v;
    }

    public string ReadString() => TryReadString(out var value) ? value : string.Empty;

    // A valid zero-length field and a truncated field both look empty to legacy callers.
    public bool TryReadString(out string value)
    {
        value = string.Empty;
        if (!CanRead(4)) return false;
        int len = ReadInt32();
        if (!CanRead(len)) return false;
        value = _encoding.GetString(_buf, _pos, len);
        _pos += len;
        return true;
    }

    /// <summary>Returns the unread remainder of the packet (used to forward trailing blobs verbatim).</summary>
    public ReadOnlySpan<byte> ReadRemaining()
    {
        var span = _buf.AsSpan(_pos, Math.Max(0, _end - _pos));
        _pos = _end;
        return span;
    }
}
