namespace FourOpen.Admin.Client;

/// <summary>Identity and freshness of the connection that supplied a workspace snapshot.</summary>
public readonly record struct SessionContext(long Generation, Guid ServerEpoch, MonitoringSource Source)
{
    public bool DataIsFresh => Source == MonitoringSource.Live;

    public static SessionContext From(MonitoringFrame frame) =>
        new(frame.Generation, frame.Cursor.ServerEpoch, frame.Source);

    public bool IsCurrent(IDesktopAdminSession session) =>
        DataIsFresh && !session.Completion.IsCompleted && session.LiveSnapshot != null &&
        session.Generation == Generation && this == From(session.ReadMonitoring());
}
