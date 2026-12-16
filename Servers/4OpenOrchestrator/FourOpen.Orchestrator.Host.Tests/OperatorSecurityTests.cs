using FourOpen.Orchestrator.Contracts.V2;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OtpNet;
using System.Text.RegularExpressions;

namespace FourOpen.Orchestrator.Host.Tests;

public sealed class OperatorSecurityTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Value = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Value;
    }
    private sealed class Inbox(IConfiguration config, Microsoft.Extensions.Hosting.IHostEnvironment env,
        ILogger<OperatorMail> log) : OperatorMail(config,env,log)
    {
        public string Code = "";
        public override bool Notify(string address, string text)
        {
            Code = Regex.Match(text,@"\b[0-9]{8}\b").Value;
            return true;
        }
    }

    [Fact]
    public async Task LoginAcceptsFactorProtectedByPreviousControlHost()
    {
        var dir = Directory.CreateTempSubdirectory("orchestrator-upgrade-");
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Development", ApplicationName = typeof(ControlHost).Assembly.GetName().Name
            });
            builder.Configuration["Identity:KeyDirectory"] = dir.FullName;
            builder.Configuration["ConnectionStrings:ControlState"] = null;
            builder.Configuration["ConnectionStrings:LocalState"] =
                $"Data Source={Path.Combine(dir.FullName, "state.db")};Pooling=False";
            await using var app = ControlHost.Build(builder);
            await ControlHost.Prepare(app.Services, true);
            var accounts = app.Services.GetRequiredService<Accounts>();
            const string password = "test-passphrase for upgrade";
            var id = await accounts.Provision("upgrade", 7, password, default);

            // Reproduce preview.13 with an independent provider and the original purpose chain.
            var previous = DataProtectionProvider.Create(dir, keys => keys.SetApplicationName("4Open.TControl"));
            var protector = previous.CreateProtector("TControl.Operator.Totp.v1").CreateProtector(id.ToString());
            var key = KeyGeneration.GenerateRandomKey(20);
            await using (var db = await app.Services.GetRequiredService<IDbContextFactory<ControlDb>>().CreateDbContextAsync())
            {
                db.Factors.Add(new Factor { OperatorId = id, ProtectedKey = protector.Protect(Base32Encoding.ToString(key)) });
                await db.SaveChangesAsync();
            }
            Assert.Null(await accounts.Authenticate("upgrade", password, default));
            var code = new Totp(key).ComputeTotp();
            Assert.Equal(id, (await accounts.Authenticate("upgrade", password, default, code))?.Id);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task PersistentLocksRolesMailAndSingleUseFactors()
    {
        var path = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".db");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            { EnvironmentName="Development", ApplicationName=typeof(ControlHost).Assembly.GetName().Name });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>
            { ["ConnectionStrings:LocalState"]="Data Source="+path+";Pooling=False",["ConnectionStrings:ControlState"]="" });
        var clock = new Clock();
        builder.Configuration["ConnectionStrings:ControlState"] = null;
        try
        {
            await using var app = ControlHost.Build(builder);
            var di = app.Services;
            await ControlHost.Prepare(di,true);
            var factory = di.GetRequiredService<IDbContextFactory<ControlDb>>();
            var accounts = di.GetRequiredService<Accounts>();
            var mail = ActivatorUtilities.CreateInstance<Inbox>(di);
            var guard = new LoginProtection(factory,clock,mail);
            var service = ActivatorUtilities.CreateInstance<OperatorSecurity>(di,guard,mail);
            const string password="test-passphrase for operator";
            var id = await accounts.Provision("sample",7,password,default);
            var boss = await accounts.Provision("boss",1,password,default);
            await using var db = await factory.CreateDbContextAsync();
            var me = new Operator(id,7,(await db.Operators.FindAsync(id))!.Stamp);
            var admin = new Operator(boss,1,(await db.Operators.FindAsync(boss))!.Stamp);
            Task<Reply<SecurityPage>> Manage(Operator op,string action,string? value=null,Guid? target=null) =>
                service.Execute(op,new(Guid.NewGuid(),action,target,"Identity verified",password,null,value),default);
            Task<RecoveryReply> Request(string action,string? code=null,string? ticket=null,string? pass=null) =>
                service.Recover(new(action,"sample",code,pass,ticket),default);

            for (var n=0;n<3;n++) await guard.Record("sample",null,default);
            Assert.True((await guard.Check("SAMPLE",default)).Captcha);
            var puzzle = guard.Create("local")!;
            Assert.False(guard.Solve(puzzle,"local","invalid"));
            Assert.False(guard.Solve(puzzle,"local","invalid"));
            for (var n=0;n<2;n++) await guard.Record("sample",null,default);
            var restarted = new LoginProtection(factory,clock,mail);
            Assert.Equal(60,(await restarted.Check("SAMPLE",default)).Wait);
            Assert.Equal("Forbidden",(await Manage(me,"Unlock",null,id)).Error?.Code);
            Assert.Null((await Manage(admin,"Unlock",null,id)).Error);
            Assert.False((await guard.Check("sample",default)).Captcha);
            Assert.Single((await Manage(me,"List")).Result!.Operators);
            Assert.Null((await Manage(me,"Email","person@example.invalid")).Error);
            Assert.Equal(8,mail.Code.Length);
            Assert.Null((await Manage(me,"ConfirmEmail",mail.Code)).Error);
            Assert.Equal("Sent",(await Request("Send")).State);
            var expired=mail.Code;
            clock.Value=clock.Value.AddMinutes(16);
            Assert.Equal("Denied",(await Request("Verify",expired)).State);
            Assert.Equal("Sent",(await Request("Send")).State);
            var ticket=(await Request("Verify",mail.Code)).Ticket;
            Assert.NotNull(ticket);
            Assert.Equal("Denied",(await Request("Verify",mail.Code)).State);
            const string changed="replacement sample password";
            Assert.Equal("Done",(await Request("Password",ticket:ticket,pass:changed)).State);
            Assert.Equal("Denied",(await Request("Password",ticket:ticket,pass:password)).State);
            Assert.False(await accounts.IsCurrent(me,default));
            var account=await accounts.Authenticate("sample",changed,default);
            me = me with { Stamp = account!.Stamp };
            var setup=await service.Execute(me,new(Guid.NewGuid(),"Setup",Password:changed),default);
            var lines=setup.Result!.PrivateValue!.Split('\n');
            Assert.Equal(11,lines.Length);
            var otp=new Totp(Base32Encoding.ToBytes(lines[0])).ComputeTotp(clock.Value.UtcDateTime);
            Assert.Null((await Manage(me,"Activate",otp)).Error);
            Assert.False(await accounts.IsCurrent(me,default));
            var backup=await Request("Backup",lines[1],pass:changed);
            Assert.Equal("Enroll",backup.State);
            Assert.Equal("Denied",(await Request("Backup",lines[1],pass:changed)).State);
            Assert.Equal("Denied",(await Request("Password",ticket:backup.Ticket,pass:password)).State);
            var key=backup.PrivateValue!.Split('\n')[0];
            var second=new Totp(Base32Encoding.ToBytes(key)).ComputeTotp(clock.Value.UtcDateTime);
            Assert.Equal("Done",(await Request("Enroll",second,backup.Ticket)).State);
            Assert.Equal("Denied",(await Request("Enroll",second,backup.Ticket)).State);
            Assert.Null((await Manage(admin,"Block",null,id)).Error);
            Assert.Null((await Manage(admin,"Unlock",null,id)).Error);
            Assert.False((await db.Operators.AsNoTracking().SingleAsync(a=>a.Id==id)).Enabled);
            Assert.Equal("Sent",(await Request("Send")).State);
            Assert.Null((await Manage(admin,"Enable",null,id)).Error);
            Assert.True((await db.Operators.AsNoTracking().SingleAsync(a=>a.Id==id)).Enabled);
            Assert.DoesNotContain(await db.Audit.ToListAsync(),e=>e.Outcome.Contains(password)||e.Outcome.Contains(lines[1]));
        }
        finally { File.Delete(path); }
    }
}
