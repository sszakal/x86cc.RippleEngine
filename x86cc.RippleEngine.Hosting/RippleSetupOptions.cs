using Microsoft.Extensions.DependencyInjection;
using x86cc.RippleEngine.Core;
using x86cc.RippleEngine.Engine;
using x86cc.RippleEngine.Storage;

namespace x86cc.RippleEngine.Hosting;

/// <summary>
/// Everything <c>AddRippleEngine</c> needs, in one object: the engine tunables it inherits from
/// <see cref="RippleEngineOptions"/> plus the process-level decisions that used to be separate registration
/// calls — where the database is, whether this process migrates it, whether it runs the pollers, and whether it
/// exports metrics or serves the dashboard.
/// </summary>
/// <remarks>
/// This is a <b>composition-time</b> object, not the registered <c>IOptions&lt;RippleEngineOptions&gt;</c>: the
/// engine values are copied onto that instance (see
/// <c>RippleEngineOptions.CopyEngineOptionsTo</c>) once the lambda has run, and everything else here decides
/// what gets registered at all. Changing it after <c>AddRippleEngine</c> returns has no effect.
/// </remarks>
public sealed class RippleSetupOptions : RippleEngineOptions, IRippleFeatures
{
    private readonly List<Action<IServiceCollection>> _features = [];
    private readonly Dictionary<string, TimeSpan?> _retentionByWaveType = [];

    /// <summary>
    /// The Postgres connection Ripple coordinates on. Defaults to the <c>ripple</c> connection string from
    /// configuration (<c>ConnectionStrings:ripple</c>), which is what the Aspire/`AddNpgsqlDataSource`
    /// convention hands a worker — set this only to point somewhere else.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// Applies the <c>ripple</c> schema migrations during startup, before anything reads the schema. On by
    /// default and safe on every replica (a Postgres advisory lock serializes concurrent first runs). Turn it
    /// off when migrations are a separate release step, and run <c>IServiceProvider.MigrateRipple()</c> there.
    /// </summary>
    public bool AutoMigrate { get; set; } = true;

    /// <summary>
    /// Runs the engine in this process: the dispatcher (heartbeat + claim), execution pipeline, recovery, stats
    /// refresh, compaction and pause reconciliation. Setting it to <c>false</c> makes this a <b>creation-side</b>
    /// host — it can create waves, fan them out and serve the dashboard, but never claims or executes a ripple
    /// (and does not seed <c>type_schedule</c> from <c>AddHandler</c>, since it registers no working handlers).
    /// </summary>
    public bool EnableWorkers { get; set; } = true;

    /// <summary>
    /// Serves the monitoring dashboard from this process: the read API under <c>/api</c> and the Angular SPA at
    /// the root. Requires an ASP.NET Core host. The SPA is mapped as a route <i>fallback</i>, so it never
    /// shadows the app's own endpoints — but an app that maps its own SPA fallback should leave this off and
    /// call <c>MapRippleDashboard()</c> where it wants the API.
    /// </summary>
    public bool EnableDashboard { get; set; }

    /// <summary>
    /// The name of the host's authorization policy a user must meet to <b>see</b> the dashboard. Null (the default)
    /// leaves viewing open. The host defines the policy (<c>AddAuthorization</c>) and how users sign in
    /// (<c>AddAuthentication</c>, with any provider): someone signed out is sent to the host's default challenge
    /// scheme. Applies to the dashboard <see cref="EnableDashboard"/> serves; a host that maps it itself uses
    /// <c>RequireAuthorization</c> instead. A policy that isn't defined fails startup.
    /// </summary>
    public string? DashboardViewPolicy { get; set; }

    /// <summary>
    /// The policy a user must meet, on top of <see cref="DashboardViewPolicy"/>, to <b>change</b> anything: fire a
    /// trigger, reschedule a wave, edit or reset a type's config, pause or resume it. Null (the default) lets everyone
    /// who can see the dashboard do so.
    /// </summary>
    public string? DashboardOperatePolicy { get; set; }

    /// <summary>
    /// Publishes the engine's metrics — <c>ripple.claimed</c> / <c>succeeded</c> / <c>failed</c> /
    /// <c>duration</c> (tagged with <c>type_key</c>), the per-instance <c>ripple.executing</c> gauge, the
    /// intervention counters (<c>recovered</c>, <c>abandoned</c>, <c>released</c>, <c>settlement.*</c>) and the
    /// cluster-wide <c>ripple.queue.depth</c> gauge — by
    /// adding <see cref="RippleMetrics.MeterName"/> to OpenTelemetry, and exporting over OTLP when
    /// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is configured. Without that endpoint it only registers the meter, so
    /// a standalone run stays quiet and a host with its own exporter keeps it.
    /// </summary>
    public bool EnableMetrics { get; set; }

    /// <summary>
    /// Publishes the engine's traces — wave creation, in-flight expansion, and one span per ripple execution
    /// linked back to the trace that created its wave (see <see cref="RippleDiagnostics"/>) — by adding
    /// <see cref="RippleDiagnostics.ActivitySourceName"/> to OpenTelemetry, exported over OTLP under the same
    /// rule as <see cref="EnableMetrics"/>. Set it on the creating host as well as the workers: the link exists
    /// only if the wave was created under a trace. Executions are numerous — sample them.
    /// </summary>
    public bool EnableTracing { get; set; }

    /// <summary>
    /// The host's shutdown budget (<c>HostOptions.ShutdownTimeout</c>). Leave it null and it is derived from
    /// <see cref="RippleEngineOptions.ShutdownDrainGrace"/> — the drain, plus
    /// <see cref="RippleEngineOptions.HandlerCancellationGrace"/>, plus a margin — because the framework
    /// default (5s) is shorter than the default drain and would hard-kill the process mid-drain, stranding
    /// in-flight ripples as <c>Running</c> until recovery times out. A value that does not leave room for the
    /// drain is rejected at startup rather than silently truncating it.
    /// </summary>
    public TimeSpan? ShutdownTimeout { get; set; }

    /// <summary>Margin added to <see cref="RippleEngineOptions.ShutdownDrainGrace"/> when
    /// <see cref="ShutdownTimeout"/> is left null: the room the host keeps for settling the drained outcomes and
    /// stopping the remaining hosted services.</summary>
    public TimeSpan ShutdownTimeoutMargin { get; set; } = TimeSpan.FromSeconds(10);

    /// <inheritdoc cref="RippleOptions.DefaultRetention"/>
    public TimeSpan? DefaultRetention { get; set; }

    /// <summary>
    /// How long a finished <typeparamref name="TWave"/> wave (its <c>wave</c> row + report chunks) is kept
    /// after completion, overriding <see cref="DefaultRetention"/> for this wave type. Stamped as
    /// <c>expire_at</c> when the wave compacts; the retention purge deletes it from then on.
    /// </summary>
    /// <typeparam name="TWave">The wave payload type — the same type argument passed to the generator's
    /// <c>Create</c>. Every generator stamps the wave's <c>type</c> as its <see cref="RippleTypeName"/> name, so this is
    /// exactly the key compaction looks the retention up by.</typeparam>
    public RippleSetupOptions Retention<TWave>(TimeSpan retention) where TWave : notnull
    {
        if (retention <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retention), retention,
                $"Retention for {RippleTypeName.Of<TWave>()} must be positive — a wave would otherwise expire the "
                + $"moment it compacts. Use {nameof(RetentionForever)}<{typeof(TWave).Name}>() to keep it forever.");
        }

        return Retention(RippleTypeName.Of<TWave>(), retention);
    }

    /// <summary>
    /// Keeps finished <typeparamref name="TWave"/> waves forever — the way to exempt one wave type from a
    /// <see cref="DefaultRetention"/> that would otherwise purge it.
    /// </summary>
    public RippleSetupOptions RetentionForever<TWave>() where TWave : notnull
        => Retention(RippleTypeName.Of<TWave>(), retention: null);

    /// <summary>
    /// Sets the retention for a wave <c>type</c> by name (<c>null</c> ⇒ keep forever). The escape hatch for
    /// waves whose <c>type</c> is NOT a payload type name — one created straight through
    /// <see cref="IEngineStore"/> can carry any string. Prefer <see cref="Retention{TWave}"/>, which cannot
    /// drift from the type it names.
    /// </summary>
    public RippleSetupOptions Retention(string waveType, TimeSpan? retention)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(waveType);
        _retentionByWaveType[waveType] = retention;
        return this;
    }

    internal IReadOnlyDictionary<string, TimeSpan?> RetentionByWaveType => _retentionByWaveType;

    /// <summary>Registrations contributed by the optional packages (<c>o.UseMartenFanOut()</c>,
    /// <c>o.UseEntityFrameworkFanOut()</c>), applied in order after the storage services.</summary>
    void IRippleFeatures.AddFeature(Action<IServiceCollection> register) => _features.Add(register);

    internal IReadOnlyList<Action<IServiceCollection>> Features => _features;
}
