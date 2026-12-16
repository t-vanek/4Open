using FourOpen.Orchestrator.Protocol;
using FourOpen.Orchestrator.Core.Net;

namespace FourOpen.Orchestrator.Core.Control;

/// <summary>
/// Per-connection state for an outbound game-server peer — the ported C++ <c>CTServer</c>. Links back to
/// the <see cref="ServiceInstance"/> it belongs to.
/// </summary>
public sealed class ServerSession
{
    public ServerSession(PacketConnection conn) => Conn = conn;

    public PacketConnection Conn { get; }
    public ServiceInstance? Service { get; set; }

    public void Send(byte[] packet)
    {
        if (Service?.MonitorChannel == true && PacketHeader.ReadId(packet) is not
            (Msg.CT_CTRLSVR_REQ or Msg.CT_SERVICEMONITOR_ACK or Msg.CT_SERVICEDATACLEAR_ACK)) return;
        Conn.Send(packet);
    }
    public void Send(PacketWriter w) => Send(w.ToArray());
}
