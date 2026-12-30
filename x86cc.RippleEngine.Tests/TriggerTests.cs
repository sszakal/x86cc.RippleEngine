using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using x86cc.RippleEngine.Core;
using x86cc.RippleEngine.Engine;
using x86cc.RippleEngine.Hosting;

namespace x86cc.RippleEngine.Tests;

public enum MigrationMode { DryRun, Apply }

public sealed class MigrateRequest
{
    [Display(Name = "Reason", Description = "Shown on the wave.")]
    [Required]
    public string? Reason { get; set; }

    [Range(1, 100)]
    public int BatchSize { get; set; } = 10;

    public decimal? Ratio { get; set; }

    public bool Force { get; set; }

    public MigrationMode Mode { get; set; } = MigrationMode.Apply;

    [TriggerOptions(typeof(AggregateOptions))]
    public List<string> DocumentTypes { get; set; } = ["Company"];

    public string Computed => "not a field";
}

public sealed class AggregateNames
{
    public List<string> Names { get; } = ["Company", "Invoice"];
}

/// <summary>Resolved with a DI dependency, without being registered itself.</summary>
public sealed class AggregateOptions(AggregateNames names) : ITriggerOptionsProvider
{
    public ValueTask<IReadOnlyList<string>> GetOptionsAsync(CancellationToken ct)
        => names.Names.Count == 0 ? throw new InvalidOperationException("no aggregates") : new(names.Names);
}

[RippleTrigger("migrate", Group = "Migrations", Title = "Migrate documents", Description = "Rewrites documents.")]
public sealed class MigrateTrigger(ICollectionWaveGenerator generator) : IRippleTrigger<MigrateRequest>
{
    public Task<Wave> Execute(MigrateRequest request, IRippleTriggerContext context)
        => request.Reason switch
        {
            "refuse" => throw new ValidationException("not on a Friday"),
            "explode" => throw new InvalidOperationException("boom"),
            _ => generator.Create($"{request.Reason} {request.Mode}", new RecalcContext())
                .AddRipples(Enumerable.Range(0, request.BatchSize).Select(_ => new RecalcCompany { CompanyId = Guid.NewGuid() }))
                .WithIdempotencyKey(context.IdempotencyKey)
                .DispatchAsync(context.CancellationToken)
        };
}

public sealed class EmptyRequest;

public sealed class SendInvoiceRemindersTrigger : IRippleTrigger<EmptyRequest>
{
    public Task<Wave> Execute(EmptyRequest request, IRippleTriggerContext context) => throw new NotSupportedException();
}

/// <summary>Discovery and form derivation: no host, no database.</summary>
public sealed class TriggerRegistryTests
{
    // Generic, so the assembly scan in the API tests doesn't pick these deliberately broken ones up.
    [RippleTrigger("bad")]
    private sealed class BadTrigger<T> : IRippleTrigger<T> where T : class
    {
        public Task<Wave> Execute(T request, IRippleTriggerContext context) => throw new NotSupportedException();
    }

    [RippleTrigger("migrate")]
    private sealed class NameThief<T> : IRippleTrigger<T> where T : class
    {
        public Task<Wave> Execute(T request, IRippleTriggerContext context) => throw new NotSupportedException();
    }

    private sealed class UnsupportedField { public Dictionary<string, string> Map { get; set; } = []; }

    private sealed class FreeStringList { public string[] Names { get; set; } = []; }

    private sealed class NoDefaultConstructor(int x) { public int X { get; set; } = x; }

    [Fact]
    public void the_assembly_scan_finds_the_triggers_and_a_repeat_registration_is_harmless()
    {
        var found = RippleTriggerRegistry.Discover(typeof(MigrateTrigger).Assembly).ToList();
        found.ShouldBe([typeof(MigrateTrigger), typeof(SendInvoiceRemindersTrigger)], ignoreOrder: true);

        var registry = new RippleTriggerRegistry();
        found.ForEach(registry.Register);
        registry.Register(typeof(MigrateTrigger));
        // Ordered by group ("General" when none is set), then title.
        registry.Triggers.Select(t => (t.Group, t.Name))
            .ShouldBe([("General", "send-invoice-reminders"), ("Migrations", "migrate")]);
    }

    [Fact]
    public void an_unannotated_trigger_is_named_after_its_class()
    {
        var trigger = RippleTrigger.For(typeof(SendInvoiceRemindersTrigger));
        trigger.Name.ShouldBe("send-invoice-reminders");
        trigger.Title.ShouldBe("Send invoice reminders");
        trigger.Fields.ShouldBeEmpty();
    }

    [Fact]
    public void unusable_triggers_fail_at_registration()
    {
        Fails(typeof(BadTrigger<UnsupportedField>), "Map");
        Fails(typeof(BadTrigger<FreeStringList>), "[TriggerOptions(");
        Fails(typeof(BadTrigger<NoDefaultConstructor>), "parameterless constructor");
        Fails(typeof(NameThief<EmptyRequest>), "is used by both");

        static void Fails(Type trigger, string message)
        {
            var registry = new RippleTriggerRegistry();
            registry.Register(typeof(MigrateTrigger));
            Should.Throw<InvalidOperationException>(() => registry.Register(trigger)).Message.ShouldContain(message);
        }
    }
}

/// <summary>The trigger endpoints as the SPA uses them.</summary>
public sealed class TriggerApiTests : RippleTestBase
{
    private WebApplication _app = default!;
    private HttpClient _http = default!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.SetMinimumLevel(LogLevel.Critical);
        builder.Services.AddSingleton<AggregateNames>();
        builder.AddRippleEngine(o =>
            {
                o.ConnectionString = ConnectionString;
                o.EnableWorkers = false;
                o.AutoMigrate = false;
                o.EnableDashboard = true;
            })
            .AddTriggersFromAssembly(typeof(MigrateTrigger).Assembly);
        _app = builder.Build();
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    public override async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task the_list_describes_every_field_of_the_request()
    {
        var trigger = await DescribeAsync("migrate");
        trigger.GetProperty("title").GetString().ShouldBe("Migrate documents");
        trigger.GetProperty("group").GetString().ShouldBe("Migrations");
        trigger.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString())
            .ShouldBe(["reason", "batchSize", "ratio", "force", "mode", "documentTypes"]);

        var reason = Field(trigger, "reason");
        reason.GetProperty("kind").GetString().ShouldBe("text");
        reason.GetProperty("required").GetBoolean().ShouldBeTrue();
        reason.GetProperty("description").GetString().ShouldBe("Shown on the wave.");

        var batch = Field(trigger, "batchSize");
        batch.GetProperty("label").GetString().ShouldBe("Batch size");
        batch.GetProperty("kind").GetString().ShouldBe("number");
        batch.GetProperty("integer").GetBoolean().ShouldBeTrue();
        batch.GetProperty("default").GetInt32().ShouldBe(10);
        batch.GetProperty("max").GetDouble().ShouldBe(100);

        Field(trigger, "ratio").GetProperty("required").GetBoolean().ShouldBeFalse();
        Field(trigger, "ratio").GetProperty("integer").GetBoolean().ShouldBeFalse();
        Field(trigger, "force").GetProperty("kind").GetString().ShouldBe("boolean");

        var mode = Field(trigger, "mode");
        mode.GetProperty("kind").GetString().ShouldBe("select");
        mode.GetProperty("default").GetString().ShouldBe("Apply");
        Options(mode).ShouldBe(["DryRun", "Apply"]);

        var types = Field(trigger, "documentTypes");
        types.GetProperty("kind").GetString().ShouldBe("multiSelect");
        Options(types).ShouldBe(["Company", "Invoice"]);
    }

    [Fact]
    public async Task a_failing_options_provider_is_reported_on_its_field_only()
    {
        _app.Services.GetRequiredService<AggregateNames>().Names.Clear();

        Field(await DescribeAsync("migrate"), "documentTypes").GetProperty("optionsError").GetString().ShouldBe("no aggregates");
        (await DescribeAsync("send-invoice-reminders")).GetProperty("fields").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task firing_creates_the_wave_and_a_repeated_request_id_returns_the_same_one()
    {
        // Numbers as text, the way the SPA sends them.
        var body = new { requestId = "r1", input = new { reason = "Upgrade", batchSize = "3", mode = "DryRun" } };

        var first = await FiredAsync(body);
        first.GetProperty("name").GetString().ShouldBe("Upgrade DryRun");
        first.GetProperty("rippleCount").GetInt64().ShouldBe(3);
        (await FiredAsync(body)).GetProperty("waveId").GetGuid().ShouldBe(first.GetProperty("waveId").GetGuid());
        (await FiredAsync(body with { requestId = "r2" })).GetProperty("waveId").GetGuid()
            .ShouldNotBe(first.GetProperty("waveId").GetGuid());

        (await ScalarAsync("select count(*) from ripple.wave")).ShouldBe(2);
        (await ScalarAsync("select count(*) from ripple.ripple")).ShouldBe(6);
    }

    [Theory]
    [InlineData("""{}""", "reason")]
    [InlineData("""{"reason":"x","batchSize":0}""", "batchSize")]
    [InlineData("""{"reason":"x","batchSize":"many"}""", "batchSize")]
    [InlineData("""{"reason":"x","batchSize":null}""", "batchSize")]
    [InlineData("""{"reason":"x","mode":"Sideways"}""", "mode")]
    [InlineData("""{"reason":"x","mode":7}""", "mode")]
    [InlineData("""{"reason":"x","documentTypes":["Company","Nope"]}""", "documentTypes")]
    [InlineData("""{"reason":"x","batchSizes":5}""", "")]
    [InlineData("""{"reason":"refuse"}""", "")]
    [InlineData("""[1]""", "")]
    public async Task a_rejected_input_is_a_400_on_the_offending_field_and_creates_nothing(string input, string field)
    {
        var response = await FireAsync(new { input = JsonSerializer.Deserialize<JsonElement>(input) });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        errors.EnumerateObject().Select(e => e.Name).ShouldBe([field]);
        (await ScalarAsync("select count(*) from ripple.wave")).ShouldBe(0);
    }

    [Fact]
    public async Task a_throwing_trigger_reports_its_message_and_an_unknown_one_is_a_404()
    {
        var response = await FireAsync(new { input = new { reason = "explode" } });
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().ShouldBe("boom");

        (await _http.PostAsJsonAsync("/api/triggers/nope/fire", new { })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private Task<HttpResponseMessage> FireAsync(object body) => _http.PostAsJsonAsync("/api/triggers/migrate/fire", body);

    private async Task<JsonElement> FiredAsync(object body)
    {
        var response = await FireAsync(body);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<JsonElement> DescribeAsync(string name)
        => (await _http.GetFromJsonAsync<JsonElement>("/api/triggers")).GetProperty("triggers").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == name);

    private static JsonElement Field(JsonElement trigger, string name)
        => trigger.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == name);

    private static IEnumerable<string?> Options(JsonElement field)
        => field.GetProperty("options").EnumerateArray().Select(o => o.GetString());
}
