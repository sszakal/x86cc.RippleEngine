using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace x86cc.RippleEngine.Dashboard;

/// <summary>
/// The dashboard's optional access control: up to two of the <b>host's own</b> ASP.NET Core authorization policies.
/// Who the user is, and how they sign in, is entirely the host's authentication setup; nothing here knows about a
/// provider.
/// </summary>
/// <remarks>
/// Enforced inside each endpoint rather than by <c>UseAuthorization</c> metadata, for two reasons. The dashboard is
/// matched after the host's own pipeline, so the host's authorization middleware never sees its endpoints. And that
/// middleware answers a signed-out request with the scheme's challenge — for OpenID Connect a redirect to another
/// origin, which a browser's <c>fetch</c> cannot follow — where the API has to answer a plain 401.
/// </remarks>
internal sealed class DashboardAccess(string? viewPolicy, string? operatePolicy)
{
    public const string SessionPath = "/api/session";

    private enum Outcome { Allowed, SignedOut, Forbidden }

    /// <summary>Fails startup on a policy that doesn't exist, rather than failing every request later.</summary>
    public void Validate(IServiceProvider services)
    {
        if (services.GetService<IAuthorizationPolicyProvider>() is not { } policies
            || services.GetService<IPolicyEvaluator>() is null)
        {
            throw new InvalidOperationException(
                "The Ripple dashboard has an authorization policy, but the host has no authorization services: "
                + "call builder.Services.AddAuthorization(…) and define the policy there.");
        }

        foreach (var name in Policies(operate: true))
        {
            // Startup is synchronous here (a startup filter), and there is no synchronization context to deadlock on.
            if (policies.GetPolicyAsync(name).GetAwaiter().GetResult() is null)
            {
                throw new InvalidOperationException(
                    $"The Ripple dashboard requires the authorization policy '{name}', which is not defined. "
                    + "Add it in builder.Services.AddAuthorization(…).");
            }
        }
    }

    /// <summary>Guards every endpoint of the API group. Any method other than GET/HEAD needs the operate policy, so a
    /// write added later is covered without anyone having to remember it.</summary>
    public void Protect(IEndpointConventionBuilder api) => api.Add(endpoint =>
    {
        // Wrapping the delegate (not an endpoint filter) puts the check ahead of parameter binding: a signed-out
        // caller learns nothing about the body it sent.
        var inner = endpoint.RequestDelegate!;
        endpoint.RequestDelegate = async context =>
        {
            var operate = !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method);
            var (outcome, _) = await CheckAsync(context, operate);
            if (outcome != Outcome.Allowed)
            {
                context.Response.StatusCode = outcome == Outcome.SignedOut
                    ? StatusCodes.Status401Unauthorized
                    : StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = outcome == Outcome.SignedOut
                        ? "You are signed out. Sign in and try again."
                        : "You don't have permission to do this."
                });
                return;
            }

            await inner(context);

            if (operate)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(DashboardAccess).FullName!)
                    .LogInformation("Dashboard write by {User}: {Method} {Path} -> {StatusCode}",
                        UserName(context.User) ?? "anonymous", context.Request.Method, context.Request.Path.Value,
                        context.Response.StatusCode);
            }
        };
    });

    /// <summary>Guards the SPA's page. Returns false when it has already written the response: a sign-in redirect, or
    /// a refusal.</summary>
    public async Task<bool> AllowPageAsync(HttpContext context)
    {
        var (outcome, policy) = await CheckAsync(context, operate: false);
        switch (outcome)
        {
            case Outcome.Allowed:
                return true;
            case Outcome.SignedOut:
                await ChallengeAsync(context, policy!, context.Request.PathBase + context.Request.Path + context.Request.QueryString);
                return false;
            default:
                // Not ForbidAsync: a cookie scheme answers that with a redirect to its access-denied page, and where
                // the host has none the SPA fallback would catch it and refuse again, forever.
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.WriteAsync(
                    $"""
                     <!DOCTYPE html>
                     <html lang="en"><head><title>No access</title><meta name="viewport" content="width=device-width"></head>
                     <body style="font-family: system-ui, sans-serif; margin: 4rem auto; max-width: 32rem; padding: 0 1rem">
                     <h1>No access</h1>
                     <p>You are signed in as <strong>{WebUtility.HtmlEncode(UserName(context.User) ?? "an unnamed user")}</strong>,
                     but this account can't view the Ripple dashboard.</p>
                     <form method="post" action="{SessionPath}/sign-out"><button>Sign out</button></form>
                     </body></html>
                     """);
                return false;
        }
    }

    public async Task<bool> CanOperateAsync(HttpContext context)
        => (await CheckAsync(context, operate: true)).Outcome == Outcome.Allowed;

    /// <summary>The sign-in and sign-out endpoints. Both work on whatever schemes the host configured.</summary>
    public void MapSignInOut(IEndpointRouteBuilder endpoints)
    {
        // Where the SPA sends the browser when its session has expired, or when viewing is open and the user wants
        // to operate. Someone already signed in goes straight back, whatever they are allowed to do.
        endpoints.MapGet($"{SessionPath}/sign-in", async (HttpContext context, string? returnUrl) =>
        {
            // Only ever back into this site: an absolute URL here would make sign-in an open redirect.
            var target = returnUrl is not null && RedirectHttpResult.IsLocalUrl(returnUrl) ? returnUrl : "/";
            var (outcome, policy) = await CheckAsync(context, operate: true);
            if (outcome == Outcome.SignedOut)
            {
                await ChallengeAsync(context, policy!, target);
            }
            else
            {
                context.Response.Redirect(target);
            }
        });

        // POST, so a link or an image on another page can't sign anyone out.
        endpoints.MapPost($"{SessionPath}/sign-out", async (HttpContext context) =>
        {
            var schemes = new List<string>();
            // The local session first, then the provider's own: its redirect must be the one that wins.
            if (context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Ticket is { } ticket)
            {
                schemes.Add(ticket.AuthenticationScheme);
            }

            if (context.RequestServices.GetService<IAuthenticationSchemeProvider>() is { } provider)
            {
                // In the usual cookie + OpenID Connect setup the default sign-out scheme is the cookie again. The
                // provider is the challenge scheme, and leaving its session alive would sign the user straight back in.
                foreach (var scheme in new[] { await provider.GetDefaultSignOutSchemeAsync(), await provider.GetDefaultChallengeSchemeAsync() })
                {
                    if (scheme is not null)
                    {
                        schemes.Add(scheme.Name);
                    }
                }
            }

            context.Response.Redirect("/");
            var handlers = context.RequestServices.GetService<IAuthenticationHandlerProvider>();
            foreach (var scheme in schemes.Distinct())
            {
                // Bearer tokens and the like have no session to end.
                if (handlers is not null && await handlers.GetHandlerAsync(context, scheme) is IAuthenticationSignOutHandler)
                {
                    await context.SignOutAsync(scheme, new AuthenticationProperties { RedirectUri = "/" });
                }
            }
        });
    }

    /// <summary>A name to show and to log. Providers disagree on the claim, and <c>Identity.Name</c> is only set when
    /// the host mapped one.</summary>
    public static string? UserName(ClaimsPrincipal user)
        => user.Identity?.IsAuthenticated != true
            ? null
            : user.Identity.Name
              ?? user.FindFirstValue("preferred_username")
              ?? user.FindFirstValue("name")
              ?? user.FindFirstValue("email")
              ?? user.FindFirstValue("sub")
              ?? user.FindFirstValue(ClaimTypes.NameIdentifier);

    // Operating includes viewing: the operate policy is an addition to the view policy, never a way around it.
    private IEnumerable<string> Policies(bool operate)
    {
        if (viewPolicy is not null)
        {
            yield return viewPolicy;
        }

        if (operate && operatePolicy is not null)
        {
            yield return operatePolicy;
        }
    }

    private async Task<(Outcome Outcome, AuthorizationPolicy? Policy)> CheckAsync(HttpContext context, bool operate)
    {
        var services = context.RequestServices;
        var evaluator = services.GetRequiredService<IPolicyEvaluator>();
        foreach (var name in Policies(operate))
        {
            var policy = await services.GetRequiredService<IAuthorizationPolicyProvider>().GetPolicyAsync(name)
                ?? throw new InvalidOperationException($"The authorization policy '{name}' is not defined.");
            var authentication = await evaluator.AuthenticateAsync(policy, context);
            var result = await evaluator.AuthorizeAsync(policy, authentication, context, context);
            if (!result.Succeeded)
            {
                return (result.Challenged ? Outcome.SignedOut : Outcome.Forbidden, policy);
            }
        }

        return (Outcome.Allowed, null);
    }

    private static async Task ChallengeAsync(HttpContext context, AuthorizationPolicy policy, string returnUrl)
    {
        var properties = new AuthenticationProperties { RedirectUri = returnUrl };
        if (policy.AuthenticationSchemes.Count == 0)
        {
            await context.ChallengeAsync(properties);
            return;
        }

        foreach (var scheme in policy.AuthenticationSchemes)
        {
            await context.ChallengeAsync(scheme, properties);
        }
    }
}
