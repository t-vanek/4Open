using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using OtpNet;
using System.Data;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;

namespace FourOpen.Orchestrator.Host;

public sealed class Accounts(IDbContextFactory<ControlDb> factory, IDataProtectionProvider protection,
    IConfiguration config, TimeProvider clock, AuditLog audit, IHostEnvironment environment)
{
    private readonly IDataProtector _keys = protection.CreateProtector("TControl.Operator.Totp.v1");
    private bool RequireMfa => config.GetValue("Identity:RequireMfa", !environment.IsDevelopment());
    public const string Procedure = """
        CREATE OR ALTER PROCEDURE dbo.TOPLoginV2 @Login nvarchar(50)
        AS
        BEGIN
            SET NOCOUNT ON;
            SELECT [Id], [Login], [PasswordHash], [Role], [Enabled], [Stamp]
            FROM dbo.Operators
            WHERE [Login] = @Login AND [Enabled] = 1 AND [Role] BETWEEN 1 AND 7;
        END
        """;

    private readonly PasswordHasher<Account> _hasher = new(Options.Create(
        new PasswordHasherOptions { IterationCount = 210000 }));
    private static readonly Account Dummy = new() { Login = "" };
    private static readonly string DummyHash = new PasswordHasher<Account>(Options.Create(
        new PasswordHasherOptions { IterationCount = 210000 })).HashPassword(Dummy, Guid.NewGuid().ToString());

    private static string Normalize(string login)
    {
        if (!Regex.IsMatch(login, @"\A[a-zA-Z0-9._@-]{1,50}\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Login must be 1–50 ASCII letters, digits or ._@-.");
        return login.ToUpperInvariant();
    }

    public async Task<Guid> Provision(string login, int role, string password, CancellationToken token)
    {
        if (role is < 1 or > 7 || password.Length is < 14 or > 256)
            throw new ArgumentException("Use role 1–7 and a password of 14–256 characters.");
        var account = new Account { Login = Normalize(login), Role = role };
        account.PasswordHash = _hasher.HashPassword(account, password);
        await using var db = await factory.CreateDbContextAsync(token);
        db.Operators.Add(account);
        db.Audit.Add(new(account.Id, "Operator.Create", $"Role/{role}"));
        await db.SaveChangesAsync(token);
        return account.Id;
    }

    public async Task Disable(string login, CancellationToken token)
    {
        var normalized = Normalize(login);
        await using var db = await factory.CreateDbContextAsync(token);
        var account = await db.Operators.SingleAsync(a => a.Login == normalized, token);
        account.Enabled = false;
        db.Audit.Add(new(account.Id, "Operator.Disable", "Applied"));
        account.Stamp = Guid.NewGuid();
        await db.SaveChangesAsync(token);
    }

    internal static IQueryable<Account> Lookup(ControlDb db, string login) =>
        db.Database.IsSqlServer()
            ? db.Operators.FromSqlRaw("EXEC dbo.TOPLoginV2 @Login",
                new SqlParameter("@Login", SqlDbType.NVarChar, 50) { Value = login }).AsNoTracking()
            : db.Operators.AsNoTracking().Where(a => a.Login == login && a.Enabled);

    public async Task<string> Enroll(string login, CancellationToken token)
    {
        var normalized = Normalize(login);
        await using var db = await factory.CreateDbContextAsync(token);
        var account = await db.Operators.SingleAsync(a => a.Login == normalized && a.Enabled, token);
        var secret = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));
        var factor = await db.Factors.FindAsync([account.Id], token);
        string wrapped = _keys.CreateProtector(account.Id.ToString()).Protect(secret);
        if (factor == null) db.Factors.Add(new Factor { OperatorId = account.Id, ProtectedKey = wrapped });
        else { factor.ProtectedKey = wrapped; factor.LastStep = -1; }
        account.Stamp = Guid.NewGuid();
        db.Audit.Add(new(account.Id, "Operator.EnrollMfa", "Applied"));
        await db.SaveChangesAsync(token);
        return $"otpauth://totp/4OpenAdmin:{Uri.EscapeDataString(normalized)}?secret={secret}&issuer=4OpenAdmin";
    }

    public async Task<Account?> Authenticate(string login, string password, CancellationToken token, string? code = null)
    {
        var result = await BeginAuthentication(login, password, token, code);
        return result.Account;
    }

    private sealed record Pending(Guid Id, Guid Stamp, int Role, string Binding, DateTimeOffset Expires, string Login);
    public string? PendingLogin(string challenge, string binding)
    {
        lock (_pending) return _pending.TryGetValue(challenge, out var item) && item.Binding == binding
            && item.Expires > clock.GetUtcNow() ? item.Login : null;
    }

    public async Task<bool> MatchesPassword(Account account, string password, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var verified = await VerifyPassword(db, account.Login, password, token);
        return verified != null && verified.Id == account.Id && verified.Stamp == account.Stamp;
    }
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    // A continuation is issued only after password verification. Never store the password,
    // a TOTP key or a tracked entity in the challenge table.
    public async Task<(Account? Account, string? Challenge)> BeginAuthentication(string login, string password,
        CancellationToken token, string? code = null, string? binding = null)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var account = await VerifyPassword(db, login, password, token);
        if (account != null)
        {
            var factor = await db.Factors.FindAsync([account.Id], token);
            if (factor != null && binding != null)
            {
                var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                await audit.Write(new(account.Id, "Authentication", "MfaRequired"), token);
                lock (_pending)
                {
                    var now = clock.GetUtcNow();
                    foreach (var key in _pending.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
                        _pending.Remove(key);
                    if (_pending.Count >= 512) throw new InvalidOperationException("MFA capacity reached.");
                    _pending.Add(challenge, new(account.Id, account.Stamp, account.Role, binding, now.AddSeconds(90), account.Login));
                }
                return (null, challenge);
            }
            if (factor == null ? RequireMfa : !await VerifyFactor(db, factor, code, token)) account = null;
        }
        return (await Record(account, token), null);
    }

    public async Task<Account?> CompleteAuthentication(string challenge, string binding, string code, CancellationToken token)
    {
        Pending? attempt;
        lock (_pending) _pending.Remove(challenge, out attempt);
        if (attempt == null || attempt.Expires <= clock.GetUtcNow() || attempt.Binding != binding)
            return await Record(null, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var account = await db.Operators.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attempt.Id &&
            a.Enabled && a.Stamp == attempt.Stamp && a.Role == attempt.Role, token);
        if (account == null || await db.Factors.FindAsync([attempt.Id], token) is not { } factor ||
            !await VerifyFactor(db, factor, code, token)) account = null;
        return await Record(account, token);
    }

    private async Task<Account?> Record(Account? account, CancellationToken token)
    {
        await audit.Write(new(account?.Id, "Authentication", account == null ? "Denied" : "Verified"), token);
        return account;
    }

    private async Task<Account?> VerifyPassword(ControlDb db, string login, string password, CancellationToken token)
    {
        if (password.Length is 0 or > 256) return null;
        string normalized;
        try { normalized = Normalize(login); }
        catch (ArgumentException) { return null; }
        var account = (await Lookup(db, normalized).ToListAsync(token)).SingleOrDefault();
        var result = _hasher.VerifyHashedPassword(account ?? Dummy, account?.PasswordHash ?? DummyHash, password);
        if (result == PasswordVerificationResult.Failed || account is not { Enabled: true, Role: >= 1 and <= 7 }
            || account.Login != normalized) return null;
        return account;
    }

    private async Task<bool> VerifyFactor(ControlDb db, Factor factor, string? code, CancellationToken token)
    {
        if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit)) return false;
        var key = _keys.CreateProtector(factor.OperatorId.ToString()).Unprotect(factor.ProtectedKey);
        var totp = new Totp(Base32Encoding.ToBytes(key));
        if (!totp.VerifyTotp(clock.GetUtcNow().UtcDateTime, code, out long step, new VerificationWindow(1, 1))
            || step <= factor.LastStep) return false;
        factor.LastStep = step;
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateConcurrencyException) { return false; }
        return true;
    }

    public static Operator? Validate(ClaimsPrincipal? user, bool checkExpiration = true)
    {
        if (user == null || checkExpiration && user.Identity?.IsAuthenticated != true || !user.HasScope("control") ||
            !Guid.TryParse(user.GetClaim("sub"), out var id) || !Guid.TryParse(user.GetClaim("stamp"), out var stamp) ||
            !int.TryParse(user.GetClaim("control_role"), out var role) || role is < 1 or > 7 ||
            checkExpiration && (user.GetExpirationDate() is not { } exp || exp <= DateTimeOffset.UtcNow))
            return null;
        return new(id, role, stamp);
    }

    public async Task<bool> IsCurrent(Operator op, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return (!RequireMfa || await db.Factors.AnyAsync(f => f.OperatorId == op.Id, token)) &&
            await db.Operators.AnyAsync(a => a.Id == op.Id && a.Enabled && a.Stamp == op.Stamp && a.Role == op.Role, token);
    }
}
