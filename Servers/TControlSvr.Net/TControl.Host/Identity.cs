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

namespace TControl.Host;

internal static class Identity
{
    const string Scheme = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;
    const string ClientId = "4openadmin";

    public static void Register(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var services = builder.Services;
        services.AddSingleton<Accounts>();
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
                if (builder.Environment.IsDevelopment())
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
                o.AddAudiences("tcontrol");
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

    private static async Task<IResult> Authorize(HttpContext http, IAntiforgery csrf, Accounts accounts)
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
            return Results.Content($"""
                <!doctype html><html lang="cs"><meta charset="utf-8"><title>4OpenAdmin</title>
                <h1>4OpenAdmin</h1><form action="/connect/authorize" method="post">
                {fields}{Field(tokens.FormFieldName, tokens.RequestToken)}
                <label>Operátor <input required name="operator" maxlength="50" autocomplete="username"></label>
                <label>Heslo <input required name="password" maxlength="256" type="password" autocomplete="current-password"></label>
                <label>Kód aplikace MFA <input name="otp" inputmode="numeric" autocomplete="one-time-code" maxlength="6"></label>
                <button>Přihlásit</button></form></html>
                """, "text/html; charset=utf-8");
        }

        if (!await csrf.IsRequestValidAsync(http)) return Results.BadRequest();
        var form = await http.Request.ReadFormAsync();
        var login = form["operator"].ToString();
        var password = form["password"].ToString();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        Account? account;
        try
        {
            if (http.Request.Headers["X-4OpenAdmin-Native"] == "2")
            {
                var context = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[]
                {
                    request.ClientId, request.CodeChallenge, request.State, request.RedirectUri, request.Scope,
                    form["__RequestVerificationToken"].ToString()
                });
                var binding = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(context));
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
        if (account == null) return Results.Unauthorized();
        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, account.Id.ToString());
        identity.SetClaim("control_role", account.Role.ToString());
        identity.SetClaim("stamp", account.Stamp.ToString());
        var principal = new ClaimsPrincipal(identity);
        principal.SetScopes(request.GetScopes().Intersect(["openid", "control", "offline_access"]));
        principal.SetResources("tcontrol");
        principal.SetDestinations(_ => [Destinations.AccessToken]);
        return Results.SignIn(principal, authenticationScheme: Scheme);
    }
}
