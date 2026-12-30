using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using x86cc.RippleEngine.Dashboard;

namespace x86cc.RippleEngine.Hosting;

/// <summary>
/// The web-host half of <c>AddRippleEngine</c>: migrates before the server listens, and appends the dashboard
/// to the request pipeline — the two things that used to be hand-written after <c>builder.Build()</c>.
/// </summary>
/// <remarks>
/// The dashboard is mapped in a routing pass placed <b>after</b> the application's own pipeline, so the app
/// always wins: its endpoints match first, and only what it left unmatched reaches the dashboard's <c>/api</c>
/// group and the SPA fallback. Mapping ahead of the app would invert that — the SPA fallback matches every
/// path, so it would swallow the host's own routes. The flip side is that middleware the app installs (auth,
/// CORS) runs before the dashboard's endpoints are matched, so their endpoint metadata is not visible to it —
/// which is why <see cref="DashboardAccess"/> enforces the dashboard's policies inside the endpoints.
/// </remarks>
internal sealed class RippleStartupFilter(bool autoMigrate, bool enableDashboard, DashboardAccess? access) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        // Runs while the pipeline is being built — i.e. before Kestrel accepts the first request.
        if (autoMigrate)
        {
            app.ApplicationServices.GetRequiredService<RippleMigrator>().EnsureMigrated();
        }

        next(app);

        if (!enableDashboard)
        {
            return;
        }

        var services = app.ApplicationServices;
        if (access is not null)
        {
            access.Validate(services);
            // A WebApplication already runs this for a host that registered authentication; other hosts may not, and
            // without it nobody is ever signed in (and the provider's sign-in callback goes unanswered).
            if (services.GetService<IAuthenticationSchemeProvider>() is not null)
            {
                app.UseAuthentication();
            }
        }
        else if (!services.GetRequiredService<IHostEnvironment>().IsDevelopment())
        {
            services.GetRequiredService<ILogger<RippleStartupFilter>>().LogWarning(
                "The Ripple dashboard has no authorization policy: anyone who can reach this host can view it, fire "
                + "triggers and pause work. Set DashboardViewPolicy and DashboardOperatePolicy, or make sure something "
                + "in front of it controls access");
        }

        app.UseRouting();
        app.UseEndpoints(endpoints =>
        {
            endpoints.MapApi(access);
            endpoints.MapSpa(access);
        });
    };
}
