using System.Net.Sockets;
using System.Security.Authentication;

namespace FourOpen.Admin.Client;

public enum AdminErrorCode
{
    InvalidInput, AuthenticationFailed, AccessDenied, Unsupported, InvalidState,
    Cancelled, Disposed, Timeout, RemoteClosed, Transport, Protocol, Handler, Unexpected
}

/// <summary>Stable categories and safe text for applications. Never include exception details.</summary>
public static class AdminErrors
{
    public static AdminErrorCode Classify(Exception error) => error switch
    {
        null => throw new ArgumentNullException(nameof(error)),
        AuthenticationException => AdminErrorCode.AuthenticationFailed,
        UnauthorizedAccessException => AdminErrorCode.AccessDenied,
        OperationCanceledException => AdminErrorCode.Cancelled,
        TimeoutException => AdminErrorCode.Timeout,
        InvalidDataException => AdminErrorCode.Protocol,
        EndOfStreamException => AdminErrorCode.RemoteClosed,
        IOException or SocketException => AdminErrorCode.Transport,
        ObjectDisposedException => AdminErrorCode.Disposed,
        ArgumentException => AdminErrorCode.InvalidInput,
        NotSupportedException => AdminErrorCode.Unsupported,
        InvalidOperationException => AdminErrorCode.InvalidState,
        _ => AdminErrorCode.Unexpected
    };

    public static string Describe(AdminErrorCode code) => code switch
    {
        AdminErrorCode.InvalidInput => "Invalid input. Check endpoint, login fields and Latin-1 encoding.",
        AdminErrorCode.AuthenticationFailed => "Control refused login.",
        AdminErrorCode.AccessDenied => "Permission denied.",
        AdminErrorCode.Unsupported => "Unsupported operation.",
        AdminErrorCode.InvalidState => "Operation unavailable in the current state.",
        AdminErrorCode.Cancelled => "Operation cancelled.",
        AdminErrorCode.Disposed => "Session closed.",
        AdminErrorCode.Timeout => "Operation timed out.",
        AdminErrorCode.RemoteClosed => "Remote endpoint closed the connection.",
        AdminErrorCode.Transport => "Transport error.",
        AdminErrorCode.Protocol => "Invalid protocol data.",
        AdminErrorCode.Handler => "An event handler failed.",
        _ => "Unexpected client error."
    };

    internal static SessionEnd EndReason(Exception error) => Classify(error) switch
    {
        AdminErrorCode.Protocol => SessionEnd.ProtocolError,
        AdminErrorCode.Timeout => SessionEnd.Timeout,
        AdminErrorCode.RemoteClosed => SessionEnd.RemoteClosed,
        _ => SessionEnd.TransportError
    };
}
