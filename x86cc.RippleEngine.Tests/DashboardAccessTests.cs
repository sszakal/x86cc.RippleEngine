using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using x86cc.RippleEngine.Dashboard;
using x86cc.RippleEngine.Hosting;

namespace x86cc.RippleEngine.Tests;

/// <summary>
/// The dashboard's optional access policies. Two schemes, like the usual cookie + OpenID Connect pair: one holds the
/// session, the other answers a challenge with a redirect to another origin and has a session of its own to end. No database: every request used is
/// answered before (or without) reaching one.
/// </summary>
public sealed class DashboardAccessTests
{
    // Passes the access check, then fails validation: a 400 proves the caller got through without needing Postgres.
    private const string WriteUrl = "/api/settings/types/not-a-type-key";

    [Fact]
    public async Task without_policies_everything_stays_open()
    {
        await using var app = await StartAsync(_ => { });
        using var http = app.GetTestClient();

        (await http.GetAsync("/api/settings/engine")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await WriteAsync(http)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var session = await SessionAsync(http);
        session.GetProperty("canOperate").GetBoolean().ShouldBeTrue();
        session.GetProperty("canSignIn").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task a_signed_out_api_call_is_a_401_not_a_redirect()
    {
        await using var app = await StartAsync(Both);
        using var http = app.GetTestClient();

        (await http.GetAsync("/api/settings/engine")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await http.GetAsync("/api/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await WriteAsync(http)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        // Refused before the body is even looked at.
        var malformed = await http.PostAsync("/api/triggers/x/fire", new StringContent("{", Encoding.UTF8, "application/json"));
        malformed.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>Every mapped endpoint, so one added outside the protected group shows up here.</summary>
    [Fact]
    public async Task every_api_endpoint_refuses_a_signed_out_caller()
    {
        await using var app = await StartAsync(Both);
        using var http = app.GetTestClient();
        (string Method, string Path)[] endpoints =
        [
            ("GET", "/api/session"), ("GET", "/api/waves"), ("GET", "/api/waves/activity"), ("GET", "/api/waves/histogram"),
            ("GET", $"/api/waves/{Guid.NewGuid()}"), ("GET", $"/api/waves/{Guid.NewGuid()}/report.csv"),
            ("POST", $"/api/waves/{Guid.NewGuid()}/reschedule"), ("GET", "/api/metrics/types"), ("GET", "/api/cluster"),
            ("GET", "/api/queue"), ("GET", "/api/triggers"), ("POST", "/api/triggers/x/fire"), ("GET", "/api/settings/types"),
            ("PUT", "/api/settings/types/a%7Cb"), ("DELETE", "/api/settings/types/a%7Cb"),
            ("POST", "/api/settings/types/a%7Cb/pause"), ("POST", "/api/settings/types/a%7Cb/resume"),
            ("GET", "/api/settings/engine")
        ];
        // DashboardApi's routes are not reachable through the app's own data sources (they live in the startup
        // filter's pass), so count them by mapping them once more onto a bare app.
        var builder = WebApplication.CreateBuilder();
        builder.AddRippleEngine(o => o.ConnectionString = "Host=localhost;Database=never_connected;Username=u;Password=p");
        await using var bare = builder.Build();
        bare.MapRippleDashboard();
        ((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)bare).DataSources.Sum(d => d.Endpoints.Count)
            .ShouldBe(endpoints.Length, "a new endpoint: add it to this list");

        foreach (var (method, path) in endpoints)
        {
            var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method is "POST" or "PUT")
            {
                // Without a JSON content type, the endpoints that take a body don't match at all (a 404).
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            var response = await http.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"{method} {path}");
        }
    }

    [Fact]
    public async Task a_viewer_reads_but_cannot_write()
    {
        await using var app = await StartAsync(Both);
        using var http = Client(app, "vera", "viewers");

        (await http.GetAsync("/api/settings/engine")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await WriteAsync(http)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var session = await SessionAsync(http);
        session.GetProperty("user").GetString().ShouldBe("vera");
        session.GetProperty("canOperate").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task an_operator_reads_and_writes()
    {
        await using var app = await StartAsync(Both);
        using var http = Client(app, "olga", "viewers,operators");

        (await http.GetAsync("/api/settings/engine")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await WriteAsync(http)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await SessionAsync(http)).GetProperty("canOperate").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task operating_requires_the_view_policy_too()
    {
        await using var app = await StartAsync(Both);
        using var http = Client(app, "otto", "operators");

        (await http.GetAsync("/api/settings/engine")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await WriteAsync(http)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task with_only_a_view_policy_every_viewer_can_operate()
    {
        await using var app = await StartAsync(o => o.DashboardViewPolicy = "View");

        using var viewer = Client(app, "vera", "viewers");
        (await WriteAsync(viewer)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var anonymous = app.GetTestClient();
        (await WriteAsync(anonymous)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task with_only_an_operate_policy_viewing_stays_open()
    {
        await using var app = await StartAsync(o => o.DashboardOperatePolicy = "Operate");
        using var http = app.GetTestClient();

        (await http.GetAsync("/api/settings/engine")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await WriteAsync(http)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var session = await SessionAsync(http);
        session.GetProperty("user").ValueKind.ShouldBe(JsonValueKind.Null);
        session.GetProperty("canOperate").GetBoolean().ShouldBeFalse();
        session.GetProperty("canSignIn").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task opening_a_page_signed_out_goes_through_sign_in_and_back()
    {
        await using var app = await StartAsync(Both);
        using var http = app.GetTestClient();

        var page = await http.GetAsync("/waves/2026?wave=1");
        page.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        page.Headers.Location!.OriginalString.ShouldBe(ProviderUrl("/waves/2026?wave=1"));
    }

    /// <summary>A 403 page of its own: the usual redirect to an access-denied page would land on the SPA fallback and
    /// be refused again, without end.</summary>
    [Fact]
    public async Task opening_a_page_without_access_is_refused_in_place()
    {
        await using var app = await StartAsync(Both);
        using var http = Client(app, "<b>nora</b>", "others");

        var page = await http.GetAsync("/waves");
        page.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var html = await page.Content.ReadAsStringAsync();
        html.ShouldContain("&lt;b&gt;nora&lt;/b&gt;");
        html.ShouldContain("/api/session/sign-out");
    }

    [Theory]
    [InlineData("/triggers/Migrations", "/triggers/Migrations")]
    [InlineData("https://evil.example/", "/")]
    [InlineData("//evil.example/", "/")]
    [InlineData("/\\evil.example/", "/")]
    public async Task sign_in_only_returns_into_this_site(string returnUrl, string expected)
    {
        await using var app = await StartAsync(Both);
        var url = "/api/session/sign-in?returnUrl=" + Uri.EscapeDataString(returnUrl);

        using var anonymous = app.GetTestClient();
        (await anonymous.GetAsync(url)).Headers.Location!.OriginalString.ShouldBe(ProviderUrl(expected));

        // Already signed in: straight back, even without the operate policy, or it would challenge forever.
        using var viewer = Client(app, "vera", "viewers");
        (await viewer.GetAsync(url)).Headers.Location!.OriginalString.ShouldBe(expected);
    }

    [Fact]
    public async Task sign_out_ends_both_sessions_and_needs_a_post()
    {
        await using var app = await StartAsync(Both);
        using var http = Client(app, "vera", "viewers");

        var response = await http.PostAsync("/api/session/sign-out", null);
        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.ShouldBe("https://idp.example/logout");
        response.Headers.Contains("X-Session-Ended").ShouldBeTrue();

        (await http.GetAsync("/api/session/sign-out")).Headers.Location.ShouldBeNull();
    }

    [Fact]
    public async Task a_policy_that_is_not_defined_fails_startup()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => StartAsync(o => o.DashboardViewPolicy = "Veiw"));
        ex.Message.ShouldContain("'Veiw'");
    }

    [Fact]
    public async Task a_policy_without_authorization_services_fails_startup()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => StartAsync(o => o.DashboardViewPolicy = "View", withAuth: false));
        ex.Message.ShouldContain("AddAuthorization");
    }

    /// <summary>A setting read from configuration that turns out empty must not quietly open the dashboard.</summary>
    [Fact]
    public async Task a_blank_policy_or_one_that_would_not_apply_is_rejected()
    {
        (await Should.ThrowAsync<InvalidOperationException>(() => StartAsync(o => o.DashboardOperatePolicy = " ")))
            .Message.ShouldContain("blank");
        (await Should.ThrowAsync<InvalidOperationException>(() => StartAsync(o =>
        {
            o.EnableDashboard = false;
            o.DashboardViewPolicy = "View";
        }))).Message.ShouldContain("RequireAuthorization");
    }

    [Theory]
    [InlineData("Production", false, true)]
    [InlineData("Production", true, false)]
    [InlineData("Development", false, false)]
    public async Task an_open_dashboard_is_warned_about_outside_development(string environment, bool secured, bool warned)
    {
        var logs = new LogCapture();
        await using var app = await StartAsync(o => { if (secured) Both(o); }, environment: environment, logs: logs);

        logs.Lines.Any(l => l.StartsWith("Warning") && l.Contains("no authorization policy")).ShouldBe(warned);
    }

    [Fact]
    public async Task writes_are_logged_with_the_user()
    {
        var logs = new LogCapture();
        await using var app = await StartAsync(Both, logs: logs);
        using var http = Client(app, "olga", "viewers,operators");

        await WriteAsync(http);

        logs.Lines.ShouldContain(l => l.Contains("Dashboard write by olga: DELETE") && l.EndsWith("400"));
    }

    // ---- setup ------------------------------------------------------------------------------------

    private static void Both(RippleSetupOptions o)
    {
        o.DashboardViewPolicy = "View";
        o.DashboardOperatePolicy = "Operate";
    }

    private static async Task<WebApplication> StartAsync(Action<RippleSetupOptions> configure, bool withAuth = true,
        string environment = "Production", LogCapture? logs = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        if (withAuth)
        {
            builder.Services.AddAuthentication(o =>
                {
                    o.DefaultScheme = "Session";
                    o.DefaultChallengeScheme = "Provider";
                })
                .AddScheme<AuthenticationSchemeOptions, FakeSession>("Session", null)
                .AddScheme<AuthenticationSchemeOptions, FakeProvider>("Provider", null);
            builder.Services.AddAuthorizationBuilder()
                .AddPolicy("View", p => p.RequireClaim("groups", "viewers"))
                .AddPolicy("Operate", p => p.RequireClaim("groups", "operators"));
        }

        builder.AddRippleEngine(o =>
        {
            o.ConnectionString = "Host=localhost;Database=never_connected;Username=u;Password=p";
            o.EnableWorkers = false;
            o.AutoMigrate = false;
            o.EnableDashboard = true;
            configure(o);
        });

        var app = builder.Build();
        await app.StartAsync();
        return app;
    }

    private static HttpClient Client(WebApplication app, string user, string groups)
    {
        var http = app.GetTestClient();
        http.DefaultRequestHeaders.Add("X-User", user);
        http.DefaultRequestHeaders.Add("X-Groups", groups);
        return http;
    }

    private static Task<HttpResponseMessage> WriteAsync(HttpClient http) => http.DeleteAsync(WriteUrl);

    private static Task<JsonElement> SessionAsync(HttpClient http) => http.GetFromJsonAsync<JsonElement>("/api/session");

    private static string ProviderUrl(string returnUrl) => "https://idp.example/login?back=" + Uri.EscapeDataString(returnUrl);

    private sealed class FakeSession(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : SignOutAuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["X-User"].ToString() is not { Length: > 0 } user)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = Request.Headers["X-Groups"].ToString().Split(',').Select(g => new Claim("groups", g))
                .Append(new Claim("preferred_username", user));
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }

        protected override Task HandleSignOutAsync(AuthenticationProperties? properties)
        {
            Response.Headers["X-Session-Ended"] = "1";
            Response.Redirect(properties!.RedirectUri!);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProvider(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : SignOutAuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.Redirect(ProviderUrl(properties.RedirectUri!));
            return Task.CompletedTask;
        }

        protected override Task HandleSignOutAsync(AuthenticationProperties? properties)
        {
            Response.Redirect("https://idp.example/logout");
            return Task.CompletedTask;
        }
    }

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => _lines;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _lines.Enqueue($"{logLevel}: {formatter(state, exception)}");

        public void Dispose() { }
    }
}
