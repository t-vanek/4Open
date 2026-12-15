namespace FourOpen.Admin.Client;

public sealed class AdminClient : IAdminClient
{
    /// <summary>Optional shared diagnostic log. Its lifetime belongs to the caller.</summary>
    public AdminLog? Log { get; init; }

    /// <summary>Optional check of an idle session using a normal service query.</summary>
    public TimeSpan? ProbeInterval
    {
        get;
        init
        {
            if (value is { } interval && (interval.TotalMilliseconds < 1 || interval.TotalMilliseconds > int.MaxValue))
                throw new ArgumentOutOfRangeException(nameof(ProbeInterval));
            field = value;
        }
    }

    private static readonly OperatorSessions TcpSessions = new();
    private readonly OperatorSessions _operators = new();
    private readonly TimeSpan _timeout;
    private readonly Func<ControlEndpoint, ITransport> _transportFactory;
    private readonly Func<IAdminProtocol> _protocolFactory;

    public AdminClient(TimeSpan? timeout = null)
        : this(endpoint => new TcpTransport(endpoint), () => new ControlProtocol(), timeout) => _operators = TcpSessions;

    /// <summary>Both factories must create a new instance for every connection.
    /// Ownership of the transport transfers to the client and then to the session.</summary>
    public AdminClient(Func<ControlEndpoint, ITransport> transportFactory,
        Func<IAdminProtocol> protocolFactory, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(transportFactory);
        ArgumentNullException.ThrowIfNull(protocolFactory);
        _transportFactory = transportFactory;
        _protocolFactory = protocolFactory;
        _timeout = timeout ?? TimeSpan.FromSeconds(15);
        if (_timeout <= TimeSpan.Zero || _timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public Task<IAdminSession> ConnectAsync(ControlEndpoint endpoint, string userName, ReadOnlyMemory<char> password,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(endpoint, userName, password, LoginMode.Operator, cancellationToken);

    public async Task<IAdminSession> ConnectAsync(ControlEndpoint endpoint, string userName,
        ReadOnlyMemory<char> password, LoginMode mode,
        CancellationToken cancellationToken = default)
    {
        var diagnostics = new DiagnosticsState(Log);
        diagnostics.Emit(AdminLogLevel.Information, AdminLogEvent.Connecting);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ITransport? transport = null;
        Action? release = null;
        try
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.Host);
            if (endpoint.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(endpoint));
            if (mode != LoginMode.Operator) throw new ArgumentOutOfRangeException(nameof(mode));
            ArgumentException.ThrowIfNullOrWhiteSpace(userName);
            cancellationToken.ThrowIfCancellationRequested();
            release = _operators.Reserve(endpoint, userName);
            deadline.CancelAfter(_timeout);
            var ct = deadline.Token;
            transport = _transportFactory(endpoint) ?? throw new InvalidOperationException("Missing transport.");
            var protocol = _protocolFactory() ?? throw new InvalidOperationException("Missing protocol.");
            var wire = new Wire(transport, protocol, diagnostics);
            var info = await wire.LoginAsync(userName, password, mode, ct).ConfigureAwait(false);
            if (info.Mode != LoginMode.Operator) throw new InvalidDataException("Expected an operator session.");
            diagnostics.Emit(AdminLogLevel.Debug, AdminLogEvent.Authenticated, duration: diagnostics.Elapsed);
            var services = new GetServicesRequest();
            wire.ValidateRequest(services, info);
            await wire.SendAsync(services, ct).ConfigureAwait(false);
            // The final topology component can arrive after the initial service list.
            IAdminMessage message;
            do { message = await wire.ReadMessageAsync(ct).ConfigureAwait(false); }
            while (message is IAdminEvent and not SnapshotChanged);
            var initial = message switch
            {
                ServiceListResponse list => list.Snapshot,
                SnapshotChanged update => update.Snapshot,
                RequestDenied => throw new UnauthorizedAccessException("Control denied the service list."),
                _ => throw new InvalidDataException("Expected initial topology.")
            };
            ct.ThrowIfCancellationRequested();
            return new AdminSession(transport, wire, info, initial, _timeout, ProbeInterval, release);
        }
        catch (Exception error)
        {
            var timedOut = error is OperationCanceledException && !cancellationToken.IsCancellationRequested
                && deadline.IsCancellationRequested;
            var code = timedOut ? AdminErrorCode.Timeout : AdminErrors.Classify(error);
            var level = code == AdminErrorCode.Cancelled ? AdminLogLevel.Information : AdminLogLevel.Error;
            diagnostics.Emit(level, AdminLogEvent.ConnectionFailed, code, duration: diagnostics.Elapsed);
            if (transport is not null)
            {
                try { await transport.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup)
                {
                    // Preserve the original login or connection error.
                    diagnostics.Emit(AdminLogLevel.Error, AdminLogEvent.CleanupFailed, AdminErrors.Classify(cleanup));
                }
            }
            release?.Invoke();
            if (timedOut) throw new TimeoutException("Connection or initialization timed out.", error);
            throw;
        }
    }
}
