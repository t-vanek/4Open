using System.Security.Cryptography;
using System.Text;

namespace FourOpen.Orchestrator.Host.Infrastructure;

// Fleet serializes refreshes and reads under its gate. One snapshot serves the entire
// inventory, including dependency and maintenance checks. No timer or file watcher.
internal sealed class RevokedPins
{
    private static ReadOnlySpan<byte> Header => "4open-revoked-v1\n"u8;
    private const int Record = 65;
    private readonly string _path;
    private readonly HashSet<string> _remaining;
    private readonly byte[] _buffer = new byte[Header.Length + 4096 * Record + 1];
    private byte[]? _lastVerified;
    private bool _valid;

    internal RevokedPins(string path, IEnumerable<string> approved)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("Expected an absolute revocation file path");
        _path = path;
        _remaining = new(approved, StringComparer.Ordinal);
        Refresh();
    }

    internal bool Allows(string pin) => _valid && _remaining.Contains(pin);
    internal int Remaining => _remaining.Count;

    internal void Refresh()
    {
        _valid = false;
        try
        {
            var file = new FileInfo(_path);
            if (file.LinkTarget != null || file.Length < Header.Length || file.Length >= _buffer.Length) return;
            for (var dir = file.Directory; dir != null; dir = dir.Parent)
                if (dir.LinkTarget != null) return;

            // The writer replaces the whole file. Reopen by name even if size and mtime match.
            using var input = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            int count = input.ReadAtLeast(_buffer, _buffer.Length, throwOnEndOfStream: false);
            var bytes = _buffer.AsSpan(0, count);
            if (count == _buffer.Length || !bytes.StartsWith(Header) || (count - Header.Length) % Record != 0) return;
            byte[] fingerprint = SHA256.HashData(bytes);
            if (!fingerprint.AsSpan().SequenceEqual(_lastVerified))
            {
                var revoked = new HashSet<string>(StringComparer.Ordinal);
                for (int i = Header.Length; i < count; i += Record)
                {
                    if (bytes[i + 64] != (byte)'\n') return;
                    var pin = Encoding.ASCII.GetString(bytes.Slice(i, 64));
                    if (!pin.All(char.IsAsciiHexDigitUpper) || !revoked.Add(pin)) return;
                }
                // A rollback must never restore a pin already revoked in this Fleet.
                _remaining.ExceptWith(revoked);
                _lastVerified = fingerprint;
            }
            _valid = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            // A missing or unreadable list is not an empty list. The next check retries.
        }
    }
}
