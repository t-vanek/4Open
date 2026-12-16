using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace FourOpen.Orchestrator.Host;

public class OperatorMail(IConfiguration config, IHostEnvironment environment, ILogger<OperatorMail> log) : BackgroundService
{
    private readonly Channel<(string Address, string Text)> _queue = Channel.CreateBounded<(string,string)>(128);
    public static bool Valid(string? address) => address is { Length: > 3 and <= 254 }
        && !address.Any(char.IsControl) && MailboxAddress.TryParse(address, out var mailbox) && mailbox.Address == address;
    public virtual bool Notify(string address, string text) => config["OperatorMail:Host"] is { Length: > 0 } &&
        Valid(address) && _queue.Writer.TryWrite((address, text));
    public void Alert(string text)
    {
        if (config["OperatorMail:Alert"] is { } address) Notify(address, text);
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var ct = timeout.Token;
                using var client = new SmtpClient();
                if (environment.IsDevelopment() && config["OperatorMail:DevCertificate"] is { } path)
                {
                    using var cert = X509Certificate2.CreateFromPem(File.ReadAllText(path));
                    var pinned = cert.RawData;
                    client.ServerCertificateValidationCallback = (_, peer, _, _) =>
                        peer != null && peer.GetRawCertData().SequenceEqual(pinned);
                }
                using var msg = new MimeMessage();
                msg.From.Add(MailboxAddress.Parse(config["OperatorMail:From"] ?? "4OpenAdmin <admin@4open.invalid>"));
                msg.To.Add(MailboxAddress.Parse(item.Address));
                msg.Subject = "4OpenAdmin · Bezpečnost účtu";
                msg.Body = new TextPart("plain") { Text = item.Text };
                var tls = config.GetValue<bool>("OperatorMail:ImplicitTls")
                    ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
                var host = config["OperatorMail:Host"] ?? throw new InvalidOperationException("Missing SMTP host.");
                await client.ConnectAsync(host, config.GetValue("OperatorMail:Port",587), tls, ct);
                if (config["OperatorMail:User"] is { Length: > 0 } user)
                    await client.AuthenticateAsync(user, config["OperatorMail:Password"] ??
                        throw new InvalidOperationException("Missing SMTP password."), ct);
                await client.SendAsync(msg, ct);
                await client.DisconnectAsync(true, ct);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Operator notification failed ({Error}).", ex.GetType().Name);
            }
        }
    }
}
