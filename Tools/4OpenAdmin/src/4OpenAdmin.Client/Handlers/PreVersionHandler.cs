using System.Collections.Immutable;
using FourOpen.Orchestrator.Protocol;

namespace FourOpen.Admin.Client;

internal sealed class PreVersionHandler : IRequestHandler<GetPreVersionsRequest, PreVersionListResponse>
{
    public ushort RequestId => Msg.CT_PREVERSIONTABLE_REQ;
    public ushort ResponseId => Msg.CT_PREVERSIONTABLE_ACK;
    public AdminRole RequiredRole => AdminRole.Control;
    public ReadOnlyMemory<byte> Encode(GetPreVersionsRequest request) => ReadOnlyMemory<byte>.Empty;

    public PreVersionListResponse Decode(ReadOnlySpan<byte> payload)
    {
        var reader = new Body(payload);
        var count = reader.UShort();
        // Each file needs two uints and two length prefixes at minimum.
        if (count > (payload.Length - 2) / 16)
            throw new InvalidDataException("Invalid preversion count.");
        var files = ImmutableArray.CreateBuilder<PreVersionFile>(count);
        for (int i = 0; i < count; i++)
            files.Add(new(reader.UInt(), reader.Text(), reader.Text(), reader.UInt()));
        reader.Finish();
        return new PreVersionListResponse(files.MoveToImmutable());
    }
}
