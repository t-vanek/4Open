using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OtpNet;
using System.Security.Cryptography;
using System.Text.Json;
using static FourOpen.Orchestrator.Host.LoginProtection;

namespace FourOpen.Orchestrator.Host;

public sealed class OperatorSecurity(IDbContextFactory<ControlDb> factory, Accounts accounts,
    LoginProtection guard, OperatorMail mail, Sessions sessions, AccessPolicy access, IDataProtectionProvider protection)
{
    private readonly IDataProtector _keys = protection.CreateProtector("TControl.Operator.Totp.v1");
    private readonly IDataProtector _codes = protection.CreateProtector("TControl.Operator.Mail.v1");
    private long Now => guard.Now;
    private static string[] Codes(string? csv) => csv?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
    private static string NewCode() => RandomNumberGenerator.GetInt32(100_000_000).ToString("D8");
    private static string NewTicket(Account a, OperatorProfile p, long now)
    {
        var ticket = RandomCode();
        p.TicketHash = Digest(ticket);
        p.TicketStamp = a.Stamp;
        p.TicketUntil = now + 600;
        p.PendingFactor = p.PendingCodes = null;
        return ticket;
    }
    private bool Ticket(Account a, OperatorProfile p, string? ticket) =>
        p.TicketStamp == a.Stamp && p.TicketUntil > Now && Match(p.TicketHash, ticket);

    private string Setup(Account a, OperatorProfile p)
    {
        var secret = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));
        var codes = Enumerable.Range(0,10).Select(_ => RandomCode()[..24]).ToArray();
        p.PendingFactor = _keys.CreateProtector(a.Id.ToString()).Protect(secret);
        p.PendingCodes = string.Join(',', codes.Select(Digest));
        return secret + "\n" + string.Join("\n", codes);
    }

    private async Task<bool> Activate(ControlDb db, Account a, OperatorProfile p, string? code, CancellationToken ct)
    {
        if (p.PendingFactor == null || p.PendingCodes == null || code is not { Length: 6 }) return false;
        var secret = _keys.CreateProtector(a.Id.ToString()).Unprotect(p.PendingFactor);
        if (!new Totp(Base32Encoding.ToBytes(secret)).VerifyTotp(DateTimeOffset.FromUnixTimeSeconds(Now).UtcDateTime,
            code, out long step, new VerificationWindow(1,1)))
        {
            // Require a fresh ceremony after a failed proof. Do not leave an unlimited online OTP oracle.
            p.PendingFactor = p.PendingCodes = p.TicketHash = null;
            db.Audit.Add(new(a.Id,"Security.Activate","Denied"));
            await db.SaveChangesAsync(ct);
            return false;
        }
        var f = await db.Factors.FindAsync([a.Id], ct) ?? db.Factors.Add(new() { OperatorId = a.Id, ProtectedKey = p.PendingFactor }).Entity;
        f.ProtectedKey = p.PendingFactor;
        f.LastStep = step;
        p.FactorFingerprint = Digest(f.ProtectedKey);
        p.Backups = p.PendingCodes;
        p.NeedsHelp = false;
        p.PendingFactor = p.PendingCodes = p.TicketHash = p.HelpHash = null;
        a.Stamp = Guid.NewGuid();
        return true;
    }

    private bool VerifyMail(string? protectedHash, string? value)
    {
        if (protectedHash == null) return false;
        try { return Match(_codes.Unprotect(protectedHash), value); }
        catch (CryptographicException) { return false; }
    }

    private void SendCode(string address, string code, string purpose)
    {
        if (!mail.Notify(address, $"4OpenAdmin · {purpose}\n\nJednorázový kód {code}\nPlatnost 15 minut. Kód nikomu nesdělujte. Pokud jste o něj nežádali, kontaktujte správce."))
            throw new InvalidOperationException("Mail unavailable.");
    }

    public async Task<RecoveryReply> Recover(RecoveryRequest r, CancellationToken ct)
    {
        bool request = r.Action is "Send" or "Help";
        var denied = new RecoveryReply(request ? "Sent" : "Denied");
        if (r.Login is not { Length: >= 1 and <= 50 } || r.Password?.Length > 256 || r.Code?.Length > 64) return denied;
        var login = r.Login.ToUpperInvariant();
        using var lease = await guard.Serialize(login, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var a = await db.Operators.SingleOrDefaultAsync(x => x.Login == login && x.Enabled, ct);
        if (a == null || a.Login != login) return denied;
        var p = await Profile(db, a.Id, ct);
        RecoveryReply reply = denied;
        string? notify = null;
        switch (r.Action)
        {
            case "Help":
                if (p.NeedsHelp) return denied;
                p.NeedsHelp = true;
                mail.Alert("Operátor požádal o obnovu přístupu. Ověřte jeho totožnost v modulu Bezpečnost.");
                break;
            case "Send":
                if (p.Email == null || Now - p.ResetSent < 60) return denied;
                var code = NewCode();
                p.ResetHash = _codes.Protect(Digest(code));
                p.ResetStamp = a.Stamp;
                p.ResetAttempts = 0;
                p.ResetSent = Now;
                p.ResetUntil = Now + 900;
                try { SendCode(p.Email, code, "Obnova hesla"); }
                catch (InvalidOperationException) { return denied; }
                break;
            case "Verify":
                if (p.ResetStamp != a.Stamp || p.ResetUntil <= Now || p.ResetAttempts >= 5) return denied;
                p.ResetAttempts++;
                if (VerifyMail(p.ResetHash, r.Code))
                {
                    p.ResetHash = null;
                    reply = new("Password", NewTicket(a, p, Now));
                }
                break;
            case "Password":
                if (!Ticket(a,p,r.Ticket) || p.PendingFactor != null || r.Password is not { Length: >= 14 and <= 256 }) return denied;
                var hasher = new PasswordHasher<Account>(Options.Create(new PasswordHasherOptions { IterationCount = 210000 }));
                a.PasswordHash = hasher.HashPassword(a, r.Password);
                a.Stamp = Guid.NewGuid();
                p.TicketHash = null;
                var window = await db.Set<LoginWindowState>().FindAsync([Key(login)], ct);
                if (window != null) db.Remove(window);
                reply = new("Done");
                notify = "Heslo operátora bylo změněno. Předchozí relace byly zneplatněny.";
                break;
            case "Backup":
                // Check the high-entropy proof before testing the password. Never offer a second password oracle.
                var factor = await db.Factors.FindAsync([a.Id], ct);
                var backups = Codes(p.Backups);
                var match = factor != null && p.FactorFingerprint == Digest(factor.ProtectedKey)
                    ? backups.FirstOrDefault(x => Match(x, r.Code)) : null;
                bool assisted = p.HelpStamp == a.Stamp && p.HelpUntil > Now && Match(p.HelpHash,r.Code);
                if (!assisted && match == null) return denied;
                if (assisted) p.HelpHash = null;
                else p.Backups = string.Join(',',backups.Where(x => x != match));
                if (!await accounts.MatchesPassword(a,r.Password ?? "",ct)) break;
                reply = new("Enroll", NewTicket(a,p,Now), Setup(a,p));
                notify = "Byla zahájena obnova druhého faktoru.";
                break;
            case "Enroll":
                if (!Ticket(a,p,r.Ticket) || p.PendingFactor == null || !await Activate(db,a,p,r.Code,ct)) return denied;
                reply = new("Done");
                notify = "Druhý faktor a záložní kódy byly změněny.";
                break;
            default: return denied;
        }
        db.Audit.Add(new(a.Id, "Security." + r.Action, reply.State));
        await db.SaveChangesAsync(ct);
        if (notify != null && p.Email != null) mail.Notify(p.Email,notify);
        return reply;
    }

    public async Task<Reply<SecurityPage>> Execute(Operator op, SecurityQuery q, CancellationToken ct)
    {
        Reply<SecurityPage> Error(string error = "Forbidden") => new(q.RequestId, null, new(error));
        bool admin = op.Role == 1 && access.Can(op, AccessPolicy.Audit);
        bool personal = q.Action is "Email" or "ConfirmEmail" or "Setup" or "Activate";
        if (!personal && q.Action != "List" && !admin) return Error();
        await using var db = await factory.CreateDbContextAsync(ct);
        string? privateValue = null;
        var me = await db.Operators.SingleOrDefaultAsync(a => a.Id == op.Id && a.Enabled && a.Stamp == op.Stamp && a.Role == op.Role, ct);
        if (me == null) return Error();
        if (q.Action != "List")
        {
            var a = personal || q.Action == "Policy" ? me : await db.Operators.FindAsync([q.Target ?? Guid.Empty], ct);
            if (a == null || !personal && q.Action != "Policy" && a.Id == me.Id) return Error();
            string reason = q.Reason?.Trim() ?? "";
            if (!personal && (reason.Length is < 5 or > 160 || reason.Any(char.IsControl))) return Error("ReasonRequired");
            using var lease = await guard.Serialize(me.Login, ct);
            var p = await Profile(db,a.Id,ct);
            if (q.Action is not ("ConfirmEmail" or "Activate"))
            {
                if ((await guard.Check(me.Login,ct)).Wait > 0) return Error("RateLimited");
                var auth = await accounts.Authenticate(me.Login,q.Password ?? "",ct,q.Otp);
                if (auth == null || auth.Stamp != op.Stamp)
                {
                    await guard.Record(me.Login,null,ct);
                    return Error("InvalidCredentials");
                }
            }
            switch (q.Action)
            {
                case "Email":
                    if (!OperatorMail.Valid(q.Value) || Now - p.MailSent < 60) return Error("InvalidEmail");
                    var code = NewCode();
                    p.PendingEmail = q.Value;
                    p.MailStamp = a.Stamp;
                    p.MailHash = _codes.Protect(Digest(code));
                    p.MailAttempts = 0;
                    p.MailSent = Now;
                    p.MailUntil = Now + 900;
                    SendCode(q.Value!,code,"Potvrzení adresy");
                    break;
                case "ConfirmEmail":
                    if (p.MailStamp != a.Stamp || p.MailUntil <= Now || p.MailAttempts >= 5) return Error("Expired");
                    p.MailAttempts++;
                    if (!VerifyMail(p.MailHash,q.Value)) { await db.SaveChangesAsync(ct); return Error("InvalidCode"); }
                    if (p.Email != null) mail.Notify(p.Email,"Adresa pro obnovu účtu byla změněna.");
                    p.Email = p.PendingEmail;
                    p.PendingEmail = p.MailHash = p.ResetHash = p.TicketHash = null;
                    break;
                case "Setup":
                    NewTicket(a,p,Now);
                    // Only the authenticated operator can confirm this pending factor.
                    p.TicketHash = null;
                    privateValue = Setup(a,p);
                    break;
                case "Activate":
                    if (p.TicketHash != null || p.TicketStamp != a.Stamp || p.TicketUntil <= Now ||
                        !await Activate(db,a,p,q.Value,ct)) return Error("InvalidCode");
                    if (p.Email != null) mail.Notify(p.Email,"Druhý faktor byl změněn.");
                    break;
                case "Assist":
                    if (!a.Enabled || !p.NeedsHelp) return Error("InvalidRequest");
                    privateValue = RandomCode();
                    p.HelpHash = Digest(privateValue);
                    p.HelpStamp = a.Stamp;
                    p.HelpUntil = Now + 900;
                    p.NeedsHelp = false;
                    if (p.Email != null) mail.Notify(p.Email,"Správce schválil žádost o obnovu přístupu.");
                    break;
                case "Block": case "Enable": case "Revoke":
                    if (q.Action == "Enable") a.Enabled = true;
                    if (q.Action == "Block") a.Enabled = false;
                    a.Stamp = Guid.NewGuid();
                    break;
                case "Unlock":
                    var row = await db.Set<LoginWindowState>().FindAsync([Key(a.Login)],ct);
                    if (row != null) db.Remove(row);
                    break;
                case "Policy":
                    if (q.Policy is not { CaptchaAfter: >= 1 and <= 5, LockAfter: >= 2 and <= 10,
                        WindowMinutes: >= 5 and <= 60, FirstMinutes: >= 1, MaxMinutes: <= 60 } policy ||
                        policy.LockAfter <= policy.CaptchaAfter || policy.SecondMinutes < policy.FirstMinutes ||
                        policy.ThirdMinutes < policy.SecondMinutes || policy.MaxMinutes < policy.ThirdMinutes) return Error("InvalidPolicy");
                    var set = db.Set<LoginWindowState>();
                    var config = await set.FindAsync(["policy"],ct) ?? set.Add(new() { Id = "policy" }).Entity;
                    config.Policy = JsonSerializer.Serialize(policy);
                    config.Revision = Guid.NewGuid();
                    break;
                default: return Error("InvalidRequest");
            }
            db.Audit.Add(new(op.Id,"Security." + q.Action,personal ? "Applied" : $"{a.Login} · {reason}",q.RequestId));
            await db.SaveChangesAsync(ct);
        }
        var users = await db.Operators.Where(a => admin || a.Id == op.Id).OrderBy(a=>a.Login).ToListAsync(ct);
        var profiles = await db.Set<OperatorProfile>().Where(p=>admin || p.Id==op.Id).ToDictionaryAsync(p=>p.Id,ct);
        var factors = await db.Factors.Where(f=>admin || f.OperatorId==op.Id).ToDictionaryAsync(f=>f.OperatorId,ct);
        var names = users.Select(a => Key(a.Login)).ToArray();
        var windows = await db.Set<LoginWindowState>().Where(w=>names.Contains(w.Id)).ToDictionaryAsync(w=>w.Id,ct);
        var online = sessions.Online();
        var rows = users.Select(a =>
        {
            profiles.TryGetValue(a.Id,out var p);
            windows.TryGetValue(Key(a.Login),out var w);
            factors.TryGetValue(a.Id,out var f);
            return new OperatorInfo(a.Id,a.Login,a.Role,a.Enabled,online.Contains(a.Id),f!=null,p?.Email!=null,
                p?.LastLogin??0,w?.Until??0,w?.Failures??0,f!=null && p?.FactorFingerprint == Digest(f.ProtectedKey)
                ? Codes(p.Backups).Length : 0,p?.NeedsHelp==true);
        }).ToArray();
        var events = await db.Audit.Where(e=>(admin || e.OperatorId==op.Id) &&
            (e.Action.StartsWith("Security.") || e.Action=="Authentication")).OrderByDescending(e=>e.OccurredUtc)
            .Take(80).ToListAsync(ct);
        return new(q.RequestId,new(op.Id,admin,rows,events.Select(e=>new SecurityLog(
            new DateTimeOffset(DateTime.SpecifyKind(e.OccurredUtc,DateTimeKind.Utc)).ToUnixTimeSeconds(),
            e.Action,e.Outcome,e.OperatorId)).ToArray(),await Policy(db,ct),privateValue),null);
    }
}
