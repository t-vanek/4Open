using System.Security.Cryptography;
using System.Text;

namespace FourOpen.Admin.Client;

// One empty file per unconfirmed request. Never serialize a grant, proof, operator name or plan.
public sealed class ServiceJournal(string root, IServiceManagement session)
{
    private readonly string _directory = Path.Combine(root, Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{session.Server.AbsoluteUri}|{session.OperatorId:D}" +
            (session.ControlTarget is { } target ? $"|{target.EnvironmentId}|{target.NodeId:D}|{target.ServiceId}" : "")))));

    private string Entry(Guid id) => Path.Combine(_directory, $"{id:N}.pending");

    public Guid[] Read() => !Directory.Exists(_directory) ? [] :
        Directory.EnumerateFiles(_directory, "*.pending")
            .Select(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f), "N", out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToArray();

    public void Add(Guid id)
    {
        Directory.CreateDirectory(_directory);
        using var entry = new FileStream(Entry(id), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        entry.Flush(true);
    }

    public void Remove(Guid id) => File.Delete(Entry(id));
}
