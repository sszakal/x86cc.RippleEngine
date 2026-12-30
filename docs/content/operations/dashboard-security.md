---
title: Securing the dashboard
sidebar_position: 2
---

# Securing the dashboard

The dashboard is open unless you say otherwise. To protect it, name one or two **ASP.NET Core authorization
policies**. RippleEngine checks them; your app defines them and decides how users sign in. Any provider ASP.NET Core
can authenticate against works, including Entra ID, authentik and Keycloak.

```csharp
builder.AddRippleEngine(o =>
{
    o.EnableDashboard = true;
    o.DashboardViewPolicy = "RippleViewer";       // see waves, metrics and settings
    o.DashboardOperatePolicy = "RippleOperator";  // fire triggers, reschedule, edit settings, pause and resume
});
```

| Set | Result |
|---|---|
| neither | Open to everyone. Outside `Development`, startup logs a warning. |
| view only | Signing in is required, and everyone who can view can also operate. |
| operate only | Anyone can view. Operating requires signing in. |
| both | Viewers read. Operators, who must meet **both** policies, also write. |

A policy that isn't defined fails startup.

## Sign-in with OpenID Connect

Add the `Microsoft.AspNetCore.Authentication.OpenIdConnect` package to the host that serves the dashboard. The code
is the same for every provider:

```csharp
var oidc = builder.Configuration.GetSection("Oidc");

builder.Services
    .AddAuthentication(o =>
    {
        o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        o.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
    })
    .AddCookie()
    .AddOpenIdConnect(o =>
    {
        o.Authority = oidc["Authority"];
        o.ClientId = oidc["ClientId"];
        o.ClientSecret = oidc["ClientSecret"];
        o.ResponseType = OpenIdConnectResponseType.Code;
        o.SaveTokens = true;          // sign-out needs the ID token
        o.MapInboundClaims = false;   // keep the provider's claim names
        o.TokenValidationParameters.NameClaimType = "preferred_username";
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("RippleViewer", p => p.RequireAuthenticatedUser())
    .AddPolicy("RippleOperator", p => p.RequireClaim("groups", "ripple-operators"));
```

`RequireAuthenticatedUser()` admits everyone your provider lets sign in to this client. Require a claim there too if
that is too many people.

Register these URLs with the provider, using your dashboard's address:

- redirect URI: `https://ripple.example.com/signin-oidc`
- post-logout redirect URI: `https://ripple.example.com/signout-callback-oidc`

### Provider differences

| | `Oidc:Authority` | Claim for operators |
|---|---|---|
| **Keycloak** | `https://<host>/realms/<realm>` | `groups`, after adding a *Group Membership* mapper to the client (turn *Full group path* off) |
| **authentik** | `https://<host>/application/o/<application-slug>/` | `groups`, included by the default `profile` scope |
| **Entra ID** | `https://login.microsoftonline.com/<tenant-id>/v2.0` | `roles`, from an app role: `RequireClaim("roles", "Ripple.Operator")` |

On Entra ID prefer app roles to groups: its `groups` claim holds object ids rather than names, and is left out of the
token for users in more than 200 groups.

Only Keycloak is tested end to end in this repository.

## Several replicas

The sign-in cookie is encrypted with ASP.NET Core's Data Protection keys. When several instances share one address,
they must share those keys, or a sign-in handled by one is rejected by the next. Set the same application name
everywhere and persist the keys somewhere all of them can reach:

```csharp
builder.Services.AddDataProtection()
    .SetApplicationName("ripple-dashboard")
    .PersistKeysToFileSystem(new DirectoryInfo("/shared/ripple-keys"));
```

The keys can decrypt every session, so protect that location.

## Behind a reverse proxy

If TLS ends at a proxy, the app sees plain `http` and sends the provider an `http://` redirect URI, which it rejects.
Configure [forwarded headers](https://learn.microsoft.com/aspnet/core/host-and-deploy/proxy-load-balancer) so the app
knows its public address.

## What users see

- Opening a page while signed out goes to the provider and comes back to that page. The API answers `401`, or `403`
  when the user is signed in but not allowed.
- Viewers see everything, with the actions hidden or disabled and trigger forms read-only. The server checks every request either way.
- If the session ends while a form is filled in, a banner offers to sign in in another tab, so the input isn't lost.
- Signing out also ends the session at the provider.

The static assets (scripts and styles) are served without a check. They are the same for everyone and hold no data.

## Audit log

With a policy set, every write is logged at `Information` with the user, the method, the path and the status code. Firing a
[trigger](/guides/triggers) also logs the user along with the wave it created.

## Other options

- **Map it yourself** with [`RequireAuthorization`](/operations/dashboard#mapping-it-yourself): one policy for
  everything, and no sign-in handling in the UI. The two options above don't apply to a dashboard you map yourself.
- **A login proxy** such as oauth2-proxy. It needs no code, but nothing may reach the host except through the proxy.

## Try it with the sample

```bash
RIPPLE_SAMPLE_AUTH=true dotnet run --project x86cc.Ripple.Sample.AppHost
```

This adds a throwaway Keycloak. Open http://localhost:5200 and sign in as `viewer` / `viewer` or `operator` /
`operator`. The sign-in code is in the Worker's `DashboardSignIn.cs`.
