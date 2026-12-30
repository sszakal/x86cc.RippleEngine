using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using x86cc.RippleEngine.Core;

namespace x86cc.RippleEngine.Engine;

/// <summary>Fluent registration for the engine's ripple handlers.</summary>
public interface IRippleEngineBuilder
{
    IServiceCollection Services { get; }

    /// <summary>
    /// Registers a developer handler for a <c>(wave, ripple)</c> pair, keyed by the composite
    /// <c>type_key</c> (<c>"{waveType}|{rippleType}"</c>, each part from <see cref="RippleTypeName"/>) stamped on the ripple at
    /// fan-out time. The type is left <b>unconfigured</b> — the fan-out uses the engine's default batch size
    /// and gap for it (see the overload to set them).
    /// </summary>
    IRippleEngineBuilder AddHandler<TWave, TRipple, THandler>()
        where THandler : class, IRippleHandler<TWave, TRipple>
        where TRipple : IRippleTarget;

    /// <summary>
    /// Registers a handler and seeds this <c>(wave, ripple)</c> type's config into <c>ripple.type_schedule</c>
    /// at startup: <paramref name="batchSize"/> is how many consecutive ripples of a job share one
    /// <c>schedule_order</c> slot, <paramref name="gapSeconds"/> is the spacing between a job's batches, and
    /// <paramref name="maxAttempts"/> (optional) is this type's retry ceiling before a failure becomes terminal
    /// — null keeps the engine default. A job's steady-state share of the global schedule is
    /// ~ <c>batchSize / gapSeconds</c>; smaller batches / larger gaps spread a job more evenly so competing
    /// jobs interleave sooner.
    /// </summary>
    IRippleEngineBuilder AddHandler<TWave, TRipple, THandler>(int batchSize, double gapSeconds = 1,
        int? maxAttempts = null)
        where THandler : class, IRippleHandler<TWave, TRipple>
        where TRipple : IRippleTarget;

    /// <summary>
    /// Registers one <see cref="IRippleTrigger{TRequest}"/>, listed on the dashboard's Triggers page with a form
    /// built from its request type. Register it on the process that serves the dashboard: that is where it runs.
    /// </summary>
    IRippleEngineBuilder AddTrigger<TTrigger>() where TTrigger : class;

    /// <summary>Registers every <see cref="IRippleTrigger{TRequest}"/> in <paramref name="assembly"/>
    /// (see <see cref="AddTrigger{TTrigger}"/>).</summary>
    IRippleEngineBuilder AddTriggersFromAssembly(Assembly assembly);
}

public static class RippleEngineExtensions
{
    /// <summary>
    /// Registers the in-process engine: the execution pipeline plus the schedule seeder, dispatcher
    /// (heartbeat + schedule_order claim), recovery, and stats-refresh hosted services. Requires
    /// <c>AddRippleStorage</c>. Chain <c>AddHandler</c> to register the developer handlers and their per-type
    /// scheduling config.
    /// </summary>
    /// <param name="enableWorkers">
    /// <c>false</c> registers the handler registry alone — no pollers. That is a creation-side host: it fans
    /// waves out and (optionally) serves the dashboard, but never claims or executes a ripple.
    /// </param>
    /// <remarks>
    /// Internal: the one supported entry point is <c>IHostApplicationBuilder.AddRippleEngine</c> in
    /// <c>x86cc.RippleEngine.Hosting</c>, which owns the pieces this registration depends on but cannot see
    /// from here — the connection string, the schema migration running before <see cref="ScheduleSeeder"/>,
    /// and the <c>HostOptions.ShutdownTimeout</c> that has to outlast
    /// <see cref="RippleEngineOptions.ShutdownDrainGrace"/>.
    /// </remarks>
    internal static IRippleEngineBuilder AddRippleEngine(this IServiceCollection services,
        Action<RippleEngineOptions>? configure = null, bool enableWorkers = true)
    {
        var optionsBuilder = services.AddOptions<RippleEngineOptions>();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        // Fail at startup, not silently forever. Several of these feed raw SQL or loop arithmetic where a
        // nonsense value degrades into an invisible, permanent outage rather than an error — most sharply
        // ReportChunkSize, which is the divisor in compact_wave's chunking: at 0 every compaction raises
        // "division by zero", CompactionLoop just logs and retries on its interval, and ripple/splash rows are
        // never reclaimed, so a single config typo turns into unbounded table growth.
        optionsBuilder.Validate(o => o.MaxConcurrency > 0, $"{nameof(RippleEngineOptions.MaxConcurrency)} must be > 0");
        optionsBuilder.Validate(o => o.PrefetchFactor > 0, $"{nameof(RippleEngineOptions.PrefetchFactor)} must be > 0");
        optionsBuilder.Validate(o => o.ClaimBatchSize > 0, $"{nameof(RippleEngineOptions.ClaimBatchSize)} must be > 0");
        optionsBuilder.Validate(o => o.ReportChunkSize > 0, $"{nameof(RippleEngineOptions.ReportChunkSize)} must be > 0");
        optionsBuilder.Validate(o => o.SucceededBatchSize > 0, $"{nameof(RippleEngineOptions.SucceededBatchSize)} must be > 0");
        optionsBuilder.Validate(o => o.FailedBatchSize > 0, $"{nameof(RippleEngineOptions.FailedBatchSize)} must be > 0");
        optionsBuilder.Validate(o => o.CompactionMaxWavesPerPass > 0,
            $"{nameof(RippleEngineOptions.CompactionMaxWavesPerPass)} must be > 0");
        optionsBuilder.Validate(o => o.PauseReconcileChunkSize > 0,
            $"{nameof(RippleEngineOptions.PauseReconcileChunkSize)} must be > 0");
        optionsBuilder.Validate(o => o.PauseReconcileMaxRowsPerPass > 0,
            $"{nameof(RippleEngineOptions.PauseReconcileMaxRowsPerPass)} must be > 0");
        optionsBuilder.Validate(o => o.ExecutionTimeout > TimeSpan.Zero,
            $"{nameof(RippleEngineOptions.ExecutionTimeout)} must be positive");
        optionsBuilder.Validate(o => o.QueueMetricsInterval > TimeSpan.Zero,
            $"{nameof(RippleEngineOptions.QueueMetricsInterval)} must be positive");
        optionsBuilder.Validate(o => o.HandlerCancellationGrace >= TimeSpan.Zero,
            $"{nameof(RippleEngineOptions.HandlerCancellationGrace)} must not be negative");
        optionsBuilder.Validate(o => o.DispatchErrorDelay > TimeSpan.Zero,
            $"{nameof(RippleEngineOptions.DispatchErrorDelay)} must be positive");
        optionsBuilder.Validate(o => o.ShutdownDrainGrace > TimeSpan.Zero,
            $"{nameof(RippleEngineOptions.ShutdownDrainGrace)} must be positive");
        optionsBuilder.Validate(o => o.HeartbeatTimeout > o.HeartbeatInterval,
            $"{nameof(RippleEngineOptions.HeartbeatTimeout)} must exceed {nameof(RippleEngineOptions.HeartbeatInterval)}, "
            + "or live instances are continually mistaken for dead and have their work recovered from under them");
        optionsBuilder.ValidateOnStart();

        // Registered even on a creation-side host: the dashboard's /api/settings/types reads it to list the
        // types this process knows about, and an empty registry is simply an empty list.
        var registry = new RippleHandlerRegistry();
        services.AddSingleton(registry);
        var triggers = new RippleTriggerRegistry();
        services.AddSingleton(triggers);

        if (enableWorkers)
        {
            services.AddSingleton<RippleMetrics>();
            // The execution stage and the three parts it delegates to: attempt ownership (also read by recovery),
            // the retry decision, and batched settlement.
            services.AddSingleton<InFlightTracker>();
            services.AddSingleton<IRetryPolicy, ExponentialRetryPolicy>();
            services.AddSingleton<SettlementWriter>();
            services.AddSingleton<ExecutionPipeline>();

            // Seed each registered type's batch/gap before the dispatcher starts claiming.
            services.AddHostedService<ScheduleSeeder>();
            // The dispatcher owns the heartbeat (it rides on the poll, each round trip deadline-bounded, and
            // carries on through the shutdown drain), so there is no separate beat loop.
            services.AddHostedService<Dispatcher>();
            services.AddHostedService<RecoveryLoop>();
            // The only writer of the wave's live numbers / decider of wave completion.
            services.AddHostedService<WaveStatsRefreshLoop>();
            // Rolls finished waves into the aggregated report and reclaims their ripple/splash rows.
            services.AddHostedService<CompactionLoop>();
            // Reconciles ripple states toward each type's desired pause_state (async, chunked pause/resume).
            services.AddHostedService<PauseTransitionLoop>();
            // Samples the queue for the ripple.queue.* gauges (a no-op while nothing listens to them).
            services.AddHostedService<QueueMetricsLoop>();
        }

        return new RippleEngineBuilder(services, registry, triggers);
    }

    private sealed class RippleEngineBuilder(IServiceCollection services, RippleHandlerRegistry registry,
        RippleTriggerRegistry triggers)
        : IRippleEngineBuilder
    {
        public IServiceCollection Services { get; } = services;

        public IRippleEngineBuilder AddHandler<TWave, TRipple, THandler>()
            where THandler : class, IRippleHandler<TWave, TRipple>
            where TRipple : IRippleTarget
        {
            Services.AddScoped<THandler>();
            registry.Register<THandler, TWave, TRipple>(batchSize: null, gapSeconds: 1, maxAttempts: null);
            return this;
        }

        public IRippleEngineBuilder AddHandler<TWave, TRipple, THandler>(int batchSize, double gapSeconds = 1,
            int? maxAttempts = null)
            where THandler : class, IRippleHandler<TWave, TRipple>
            where TRipple : IRippleTarget
        {
            Services.AddScoped<THandler>();
            registry.Register<THandler, TWave, TRipple>(batchSize, gapSeconds, maxAttempts);
            return this;
        }

        public IRippleEngineBuilder AddTrigger<TTrigger>() where TTrigger : class => AddTrigger(typeof(TTrigger));

        public IRippleEngineBuilder AddTriggersFromAssembly(Assembly assembly)
        {
            foreach (var trigger in RippleTriggerRegistry.Discover(assembly))
            {
                AddTrigger(trigger);
            }

            return this;
        }

        private RippleEngineBuilder AddTrigger(Type triggerType)
        {
            triggers.Register(triggerType);
            Services.TryAddScoped(triggerType);
            return this;
        }
    }
}
