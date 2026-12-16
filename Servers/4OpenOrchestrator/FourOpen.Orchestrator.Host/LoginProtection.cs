using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FourOpen.Orchestrator.Host;

public sealed class LoginProtection(IDbContextFactory<ControlDb> factory, TimeProvider time, OperatorMail mail)
{
    public long Now => time.GetUtcNow().ToUnixTimeSeconds();
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    public static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Key(string login) => Digest(login.ToUpperInvariant());
    public static string RandomCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    public static bool Match(string? digest, string? value) => digest != null && !string.IsNullOrEmpty(value)
        && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(digest), Convert.FromHexString(Digest(value)));

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }

    public async Task<IDisposable> Serialize(string login, CancellationToken ct)
    {
        var gate = _locks[StringComparer.OrdinalIgnoreCase.GetHashCode(login) & 63];
        await gate.WaitAsync(ct);
        return new Lease(gate);
    }

    internal static async Task<SecurityPolicy> Policy(ControlDb db, CancellationToken ct) =>
        (await db.Set<LoginWindowState>().FindAsync(["policy"], ct))?.Policy is { } json
            ? JsonSerializer.Deserialize<SecurityPolicy>(json)! : new();

    internal static async Task<OperatorProfile> Profile(ControlDb db, Guid id, CancellationToken ct)
    {
        var set = db.Set<OperatorProfile>();
        var profile = await set.FindAsync([id], ct) ?? set.Add(new() { Id = id }).Entity;
        profile.Revision = Guid.NewGuid();
        return profile;
    }

    internal sealed record Decision(long Wait, bool Captcha);
    internal async Task<Decision> Check(string login, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.Set<LoginWindowState>().FindAsync([Key(login)], ct);
        if (row == null) return new(0, false);
        var p = await Policy(db, ct);
        return new(Math.Max(0, row.Until - Now), row.Failures >= p.CaptchaAfter && Now - row.Start < p.WindowMinutes * 60);
    }

    internal async Task Record(string login, Guid? success, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var set = db.Set<LoginWindowState>();
        var key = Key(login);
        var row = await set.FindAsync([key], ct);
        if (success is Guid id)
        {
            if (row != null) set.Remove(row);
            (await Profile(db, id, ct)).LastLogin = Now;
        }
        else
        {
            var p = await Policy(db, ct);
            row ??= set.Add(new() { Id = key, Start = Now }).Entity;
            row.Revision = Guid.NewGuid();
            if (Now - row.LastFailure >= 86400) row.Strikes = 0;
            if (Now - row.Start >= p.WindowMinutes * 60) { row.Start = Now; row.Failures = 0; }
            row.LastFailure = Now;
            row.Failures++;
            int n = row.Failures - p.LockAfter;
            if (n >= 0)
            {
                int duration = n < 3 ? p.FirstMinutes : n < 5 ? p.SecondMinutes : p.ThirdMinutes;
                if (n == 0 || n == 3 || n == 5) row.Strikes++;
                if (row.Strikes > 3 || n > 5) duration = Math.Min(p.MaxMinutes, p.ThirdMinutes * (1 << Math.Clamp(row.Strikes - 3 + Math.Max(0,n - 5), 1, 6)));
                row.Until = Now + duration * 60;
                var target = await db.Operators.SingleOrDefaultAsync(a => a.Login == login.ToUpper(), ct);
                db.Audit.Add(new(target?.Id, "Security.Lock", $"Minutes/{duration}"));
                if (duration >= p.ThirdMinutes)
                {
                    if (target != null && await db.Set<OperatorProfile>().FindAsync([target.Id], ct) is { Email: {} address })
                        mail.Notify(address, "Opakované neúspěšné přihlášení. Pokud jste se nepřihlašovali, kontaktujte správce.");
                    mail.Alert("Opakované neúspěšné přihlášení. Zkontrolujte bezpečnostní události v 4OpenAdmin.");
                }
            }
            if (RandomNumberGenerator.GetInt32(32) == 0)
            {
                var cutoff = Now - 86400;
                await set.Where(r => r.Id != "policy" && r.LastFailure < cutoff && r.Until < cutoff).ExecuteDeleteAsync(ct);
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private sealed record Puzzle(string Peer, string Answer, long Expires);
    private readonly Dictionary<string, Puzzle> _puzzles = [];
    internal string? Create(string peer)
    {
        lock (_puzzles)
        {
            foreach (var k in _puzzles.Where(x => x.Value.Expires <= Now).Select(x => x.Key).ToArray()) _puzzles.Remove(k);
            if (_puzzles.Count >= 512) return null;
            var id = RandomCode();
            _puzzles[id] = new(peer, RandomNumberGenerator.GetInt32(1000000).ToString("D6"), Now + 120);
            return id;
        }
    }

    internal bool Solve(string id, string peer, string answer)
    {
        lock (_puzzles)
            return _puzzles.Remove(id, out var item) && item.Expires > Now && item.Peer == peer && item.Answer == answer;
    }

    // Only vector strokes leave the host. A challenge is single-use, including incorrect answers.
    internal IResult Picture(HttpContext http, string id)
    {
        Puzzle? p;
        lock (_puzzles) _puzzles.TryGetValue(id, out p);
        if (p == null || p.Expires <= Now || p.Peer != Peer(http)) return Results.NotFound();
        string[] paths = ["M2 2H18V32H2Z","M4 10L12 2V32M4 32H19","M2 2H18V16H2V32H18",
            "M2 2H18V32H2M6 17H18","M2 2V18H18M16 2V32","M18 2H2V16H18V32H2","M18 2H2V32H18V16H2",
            "M2 2H18L6 32","M2 2H18V32H2ZM2 17H18","M2 32H18V2H2V17H18"];
        int R(int max) => RandomNumberGenerator.GetInt32(max);
        var svg = new StringBuilder("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 234 76' width='468' height='152'><rect width='100%' height='100%' fill='#132337'/>");
        for (int i = 0; i < 6; i++)
            svg.Append($"<path d='{paths[p.Answer[i]-'0']}' transform='translate({13+36*i+R(6)} {14+R(12)}) rotate({R(29)-14} 10 16)' stroke='#ffdc99' fill='none' stroke-linejoin='round' stroke-width='3'/>");
        for (int i = 0; i < 6; i++) svg.Append($"<path d='M0 {R(76)} Q120 {R(76)} 234 {R(76)}' stroke='#70d8bc' opacity='.45' fill='none'/>");
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.Content(svg.Append("</svg>").ToString(), "image/svg+xml");
    }
    internal static string Peer(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "local";
}
