namespace FourOpen.Orchestrator.Contracts.V2;

// These describe the installation, never an operator's permissions or the current process state.
public enum ProcessSource { None, Local, Docker, Agent }
public enum ServiceDriver { None, Local, Docker, Agent }
[Flags]
public enum ServiceActions
{
    None = 0, Start = 1, Stop = 2, Restart = 4, RestartPolicy = 8, Reconnect = 16, Recovery = 32, Maintenance = 64
}

public sealed record ServiceBinding(ProcessSource Source, ServiceDriver Driver, ServiceActions Actions, Guid? NodeId = null)
{
    public Guid? RegisteredId { get; init; }
    public Guid? ProcessIdentity { get; init; }
    public static ServiceBinding Remote(Guid node, Guid registered, Guid process) =>
        new(ProcessSource.Agent, ServiceDriver.Agent, ServiceActions.Start | ServiceActions.Stop | ServiceActions.Restart, node)
            { RegisteredId = registered, ProcessIdentity = process };
    public static readonly ServiceBinding Monitor = new(ProcessSource.None, ServiceDriver.None, ServiceActions.Reconnect);
    public static readonly ServiceBinding Local = new(ProcessSource.Local, ServiceDriver.Local,
        ServiceActions.Start | ServiceActions.Stop | ServiceActions.RestartPolicy | ServiceActions.Reconnect);
    public static readonly ServiceBinding Docker = new(ProcessSource.Docker, ServiceDriver.Docker,
        ServiceActions.Start | ServiceActions.Stop | ServiceActions.Restart | ServiceActions.Reconnect);
    public static ServiceBinding Observer(Guid? nodeId) =>
        new(ProcessSource.Agent, ServiceDriver.None, ServiceActions.None, nodeId);

    public bool Supports(string action)
    {
        if (Source == ProcessSource.Agent || Driver == ServiceDriver.Agent)
            return Source == ProcessSource.Agent && Driver == ServiceDriver.Agent &&
                NodeId.GetValueOrDefault() != Guid.Empty && RegisteredId.GetValueOrDefault() != Guid.Empty &&
                ProcessIdentity.GetValueOrDefault() != Guid.Empty && action switch
                {
                    "Start" => Actions.HasFlag(ServiceActions.Start),
                    "Stop" => Actions.HasFlag(ServiceActions.Stop),
                    "Restart" => Actions.HasFlag(ServiceActions.Restart),
                    "Recovery" => Actions.HasFlag(ServiceActions.Recovery),
                    "Maintenance" => Actions.HasFlag(ServiceActions.Maintenance),
                    _ => false
                };
        var flag = action switch
        {
            "Reconnect" => ServiceActions.Reconnect,
            "Start" when Driver is ServiceDriver.Local or ServiceDriver.Docker => ServiceActions.Start,
            "Stop" when Driver is ServiceDriver.Local or ServiceDriver.Docker => ServiceActions.Stop,
            "RestartPolicy" when Driver == ServiceDriver.Local => ServiceActions.RestartPolicy,
            "Restart" when Driver == ServiceDriver.Docker => ServiceActions.Restart,
            _ => ServiceActions.None
        };
        return (Actions & flag) != 0;
    }

    // Hosts through 0.3.1 only supplied ControlMode and AgentObserved.
    public static ServiceBinding Resolve(Service service) => service.Binding ??
        (service.AgentObserved ? Observer(null) : service.ControlMode switch
        {
            "Managed" => Local,
            "Docker" => Docker,
            _ => Monitor
        });
}
