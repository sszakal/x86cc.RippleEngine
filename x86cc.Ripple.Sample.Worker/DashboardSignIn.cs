using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace x86cc.Ripple.Sample.Worker;

/// <summary>
/// The dashboard's optional sign-in: plain ASP.NET Core, and the same code for any OpenID Connect provider
/// (Keycloak, authentik, Entra ID, …). Only the <c>Oidc</c> configuration section differs between them. Without
/// <c>Oidc:Authority</c> the dashboard stays open.
/// </summary>
internal static class DashboardSignIn
{
    public const string ViewPolicy = "RippleViewer";
    public const string OperatePolicy = "RippleOperator";

    public static bool AddDashboardSignIn(this IHostApplicationBuilder builder)
    {
        var oidc = builder.Configuration.GetSection("Oidc");
        if (string.IsNullOrWhiteSpace(oidc["Authority"]))
        {
            return false;
        }

        builder.Services
            .AddAuthentication(o =>
            {
                o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(o => o.Cookie.Name = "ripple.dashboard")
            .AddOpenIdConnect(o =>
            {
                o.Authority = oidc["Authority"];
                o.ClientId = oidc["ClientId"];
                o.ClientSecret = oidc["ClientSecret"];
                // The demo Keycloak is plain http on localhost. Anywhere else the provider must be https.
                o.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
                o.ResponseType = OpenIdConnectResponseType.Code;
                // Lets sign-out tell the provider whose session to end.
                o.SaveTokens = true;
                // Keep the provider's own claim names ("groups", not a long schema URL).
                o.MapInboundClaims = false;
                o.TokenValidationParameters.NameClaimType = "preferred_username";
            });

        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(ViewPolicy, p => p.RequireAuthenticatedUser())
            // Entra ID: use app roles, i.e. RequireClaim("roles", …).
            .AddPolicy(OperatePolicy, p => p.RequireClaim("groups", oidc["OperatorGroup"] ?? "ripple-operators"));

        // The cookie is encrypted with these keys, and any replica may get the next request, so all of them need the
        // same ones. The replicas here share a machine and therefore the default key folder. Across machines, add
        // PersistKeysTo…(a shared store).
        builder.Services.AddDataProtection().SetApplicationName("ripple-dashboard");
        return true;
    }
}
