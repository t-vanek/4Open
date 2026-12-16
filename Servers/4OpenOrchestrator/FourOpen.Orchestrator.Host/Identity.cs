using Microsoft.AspNetCore;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace FourOpen.Orchestrator.Host;

internal static class Identity
{
    // Deployed tokens and clients use this resource identifier independently of the product name.
    private const string Audience = "tcontrol";

    const string Scheme = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;
    const string ClientId = "4openadmin";

    public static void Register(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var services = builder.Services;
        services.AddSingleton<Accounts>();
        services.AddSingleton<OperatorMail>();
        services.AddHostedService(sp => sp.GetRequiredService<OperatorMail>());
        services.AddSingleton<LoginProtection>();
        services.AddSingleton<OperatorSecurity>();
        services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.Always);
        services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        services.AddAuthorization();
        services.AddOpenIddict()
            .AddCore(o => o.UseEntityFrameworkCore().UseDbContext<ControlDb>())
            .AddServer(o =>
            {
                if (config["Identity:Issuer"] is { } issuer)
                {
                    if (!Uri.TryCreate(issuer, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                        throw new InvalidOperationException("HTTPS issuer required.");
                    o.SetIssuer(uri);
                }
                else if (!builder.Environment.IsDevelopment()) throw new InvalidOperationException("Configure Identity:Issuer.");
                o.SetAuthorizationEndpointUris("connect/authorize").SetTokenEndpointUris("connect/token");
                o.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow().RequireProofKeyForCodeExchange();
                o.RegisterScopes("control");
                o.SetAccessTokenLifetime(TimeSpan.FromMinutes(15));
                o.SetRefreshTokenLifetime(TimeSpan.FromHours(8));
                o.DisableSlidingRefreshTokenExpiration();
                o.SetRefreshTokenReuseLeeway(null);
                // Local Docker may opt into stable keys. A partial configuration must fail at startup.
                if (builder.Environment.IsDevelopment() && config["Identity:SigningFile"] == null &&
                    config["Identity:EncryptionFile"] == null)
                    o.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
                else
                {
                    X509Certificate2 Certificate(string name) => X509CertificateLoader.LoadPkcs12FromFile(
                        config[$"Identity:{name}File"] ?? throw new InvalidOperationException($"Configure {name}File."),
                        config[$"Identity:{name}Password"], X509KeyStorageFlags.EphemeralKeySet);
                    o.AddEncryptionCertificate(Certificate("Encryption"));
                    o.AddSigningCertificate(Certificate("Signing"));
                }
                o.UseAspNetCore().EnableAuthorizationEndpointPassthrough().EnableTokenEndpointPassthrough();
            })
            .AddValidation(o =>
            {
                o.UseLocalServer();
                o.AddAudiences(Audience);
                o.UseAspNetCore();
            });
    }

    public static async Task RegisterClient(IOpenIddictApplicationManager apps)
    {
        var existing = await apps.FindByClientIdAsync(ClientId);
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = ClientId, ClientType = ClientTypes.Public,
            RedirectUris = { new Uri("http://127.0.0.1:49174/callback/") },
            Permissions =
            {
                Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code, Permissions.Prefixes.Scope + "control"
            },
            Requirements = { Requirements.Features.ProofKeyForCodeExchange }
        };
        if (existing == null) await apps.CreateAsync(descriptor);
        else await apps.UpdateAsync(existing, descriptor);
    }

    public static void Map(WebApplication app)
    {
        app.MapMethods("/connect/authorize", ["GET", "POST"], Authorize).RequireRateLimiting("login");
        app.MapGet("/account/picture/{id}", (HttpContext http, LoginProtection guard, string id) =>
            guard.Picture(http, id)).RequireRateLimiting("login");
        app.MapPost("/account/recovery", async (HttpContext http, RecoveryRequest request, OperatorSecurity security) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (http.Request.Headers["X-4OpenAdmin-Native"] != "2") return Results.BadRequest();
            var floor = request.Action is "Send" or "Help"
                ? Task.Delay(350, http.RequestAborted) : Task.CompletedTask;
            var reply = await security.Recover(request, http.RequestAborted);
            await floor;
            return Results.Json(reply);
        }).RequireRateLimiting("recovery");
        app.MapPost("/connect/token", async (HttpContext http, Accounts accounts, AccessPolicy policy, AuditLog audit) =>
        {
            var result = await http.AuthenticateAsync(Scheme);
            var principal = result.Principal;
            var op = Accounts.Validate(principal, checkExpiration: false);
            var grant = http.GetOpenIddictServerRequest()!.IsRefreshTokenGrantType() ? "RefreshToken" : "ExchangeCode";
            if (op == null || !policy.Can(op, AccessPolicy.Read) || !await accounts.IsCurrent(op, http.RequestAborted))
            {
                await audit.Write(new(op?.Id, grant, "Denied"));
                return Results.Forbid(authenticationSchemes: [Scheme]);
            }
            await audit.Write(new(op.Id, grant, "Granted"));
            return Results.SignIn(principal!, authenticationScheme: Scheme);
        });
    }

    private static async Task<IResult> Authorize(HttpContext http, IAntiforgery csrf, Accounts accounts, LoginProtection guard)
    {
        var request = http.GetOpenIddictServerRequest()!;
        if (request.ClientId != ClientId || request.CodeChallengeMethod != "S256" || !request.HasScope("control"))
            return Results.BadRequest();
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        http.Response.Headers.CacheControl = "no-cache, no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (HttpMethods.IsGet(http.Request.Method))
        {
            var tokens = csrf.GetAndStoreTokens(http);
            // The desktop handles the authorization response in memory. Keep the same
            // CSRF cookie, client, PKCE checks, rate limiter and MFA verification as the web flow.
            if (http.Request.Headers["X-4OpenAdmin-Native"] == "2")
                return Results.Json(new { version = 2, csrf = tokens.RequestToken });
            if (http.Request.Headers["X-4OpenAdmin-Native"] == "1")
                return Results.Json(new { version = 1, csrf = tokens.RequestToken });
            static string Field(string key, string? value) =>
                $"<input type=\"hidden\" name=\"{WebUtility.HtmlEncode(key)}\" value=\"{WebUtility.HtmlEncode(value)}\">";
            var fields = string.Concat(http.Request.Query
                .Where(pair => pair.Key is "client_id" or "response_type" or "redirect_uri" or "scope"
                    or "state" or "code_challenge" or "code_challenge_method" or "nonce")
                .Select(pair => Field(pair.Key, pair.Value.ToString())));
            var image = guard.Create(LoginProtection.Peer(http));
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            return Results.Content($"""
                <!doctype html><html lang="cs"><meta charset="utf-8"><title>4OpenAdmin</title>
                <h1>4OpenAdmin</h1><form action="/connect/authorize" method="post">
                {fields}{Field(tokens.FormFieldName, tokens.RequestToken)}
                <label>Operátor <input required name="operator" maxlength="50" autocomplete="username"></label>
                <label>Heslo <input required name="password" maxlength="256" type="password" autocomplete="current-password"></label>
                <label>Kód aplikace MFA <input name="otp" inputmode="numeric" autocomplete="one-time-code" maxlength="6"></label>
                {Field("picture", image)}
                <details><summary>Bezpečnostní kontrola po opakovaných pokusech</summary>
                <img src="/account/picture/{image}" alt="Kontrolní obrázek"><label>Číslice z obrázku <input name="answer" maxlength="6"></label></details>
                <button>Přihlásit</button></form></html>
                """, "text/html; charset=utf-8");
        }

        if (!await csrf.IsRequestValidAsync(http)) return Results.BadRequest();
        var form = await http.Request.ReadFormAsync();
        var login = form["operator"].ToString();
        var password = form["password"].ToString();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var continuation = form.ContainsKey("mfa_challenge") && http.Request.Headers["X-4OpenAdmin-Native"] == "2";
        var bindingData = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            request.ClientId, request.CodeChallenge, request.State, request.RedirectUri, request.Scope,
            form["__RequestVerificationToken"].ToString()
        });
        var contextKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bindingData));
        if (continuation)
        {
            var pendingLogin = accounts.PendingLogin(form["mfa_challenge"].ToString(), contextKey);
            if (pendingLogin == null) return Results.Unauthorized();
            login = pendingLogin;
        }
        if (login.Length is 0 or > 50) return Results.Unauthorized();
        using var lease = await guard.Serialize(login, timeout.Token);
        var decision = await guard.Check(login, timeout.Token);
        var peer = LoginProtection.Peer(http);
        IResult Wait(long seconds)
        {
            http.Response.Headers.RetryAfter = seconds.ToString();
            return Results.StatusCode(429);
        }
        IResult Challenge()
        {
            if (http.Request.Headers["X-4OpenAdmin-Native"] != "2")
                return Results.Text("Zopakujte přihlášení s kontrolním obrázkem.", statusCode: 428);
            return guard.Create(peer) is { } id ? Results.Json(new { picture = id }, statusCode: 428) : Wait(30);
        }
        if (decision.Wait > 0) return Wait(decision.Wait);
        if (!continuation && decision.Captcha && !guard.Solve(form["picture"].ToString(), peer, form["answer"].ToString()))
            return Challenge();
        if (decision.Captcha) await Task.Delay(500, timeout.Token);
        Account? account;
        try
        {
            if (http.Request.Headers["X-4OpenAdmin-Native"] == "2")
            {
                var binding = contextKey;
                if (form.ContainsKey("mfa_challenge"))
                {
                    account = await accounts.CompleteAuthentication(form["mfa_challenge"].ToString(), binding,
                        form["otp"].ToString(), timeout.Token);
                }
                else
                {
                    var result = await accounts.BeginAuthentication(login, password, timeout.Token, binding: binding);
                    if (result.Challenge != null)
                        return Results.Json(new { challenge = result.Challenge }, statusCode: StatusCodes.Status202Accepted);
                    account = result.Account;
                }
            }
            else account = await accounts.Authenticate(login, password, timeout.Token, form["otp"].ToString());
        }
        catch (Exception) { return Results.StatusCode(503); }
        await guard.Record(login, account?.Id, timeout.Token);
        if (account == null)
        {
            var next = await guard.Check(login, timeout.Token);
            if (next.Wait > 0) return Wait(next.Wait);
            return next.Captcha ? Challenge() : Results.Unauthorized();
        }
        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, account.Id.ToString());
        identity.SetClaim("control_role", account.Role.ToString());
        identity.SetClaim("stamp", account.Stamp.ToString());
        var principal = new ClaimsPrincipal(identity);
        principal.SetScopes(request.GetScopes().Intersect(["openid", "control", "offline_access"]));
        principal.SetResources(Audience);
        principal.SetDestinations(_ => [Destinations.AccessToken]);
        return Results.SignIn(principal, authenticationScheme: Scheme);
    }
}
