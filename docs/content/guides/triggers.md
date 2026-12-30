---
title: Triggers
sidebar_position: 7
---

# Triggers

A **trigger** is a named way to start a wave by hand: run a migration over every document, generate test data,
re-send a batch. You write a request class and a handler that creates the wave. The
[dashboard](/operations/dashboard) finds it and draws the form, with no UI code.

## Write one

```csharp
public sealed class MigrateCompaniesRequest
{
    [Display(Description = "Companies per ripple.")]
    [Range(1, 5000)]
    public int BatchSize { get; set; } = 200;             // the initializer is the form's default

    [Required]
    public string? Country { get; set; }
}

[RippleTrigger(Description = "Rewrites a country's companies in the current shape.")]
public sealed class MigrateCompaniesTrigger(IDocumentStore store, IMartenWaveGenerator generator)
    : IRippleTrigger<MigrateCompaniesRequest>
{
    public async Task<Wave> Execute(MigrateCompaniesRequest request, IRippleTriggerContext context)
    {
        await using var session = store.QuerySession();
        return await generator
            .Create(session, $"Migrate {request.Country}", new CompanyMigration())
            .AddRipplesBatched<Company, MigrateCompanyBatch, Guid>(
                c => c.Country == request.Country, c => c.Id, b => b.CompanyIds, request.BatchSize)
            .WithIdempotencyKey(context.IdempotencyKey)
            .DispatchAsync(context.CancellationToken);
    }
}
```

The trigger only creates the wave. Its ripples need a [handler](/guides/handlers), like any others.

Pass `context.IdempotencyKey` on, as above. If a submit is retried after a timeout, it then returns the wave the
first one created instead of fanning out twice.

## Register

```csharp
builder.AddRippleEngine(o =>
    {
        o.EnableDashboard = true;
        o.UseMartenFanOut();                              // whatever generators the triggers use
    })
    .AddHandler<CompanyMigration, MigrateCompanyBatch, MigrateCompanyHandler>()
    .AddTriggersFromAssembly(typeof(MigrateCompaniesTrigger).Assembly);   // or .AddTrigger<T>()
```

A trigger runs **in the process that serves the dashboard**, so register it there, along with the fan-out
provider and services it needs. If several replicas serve the dashboard, register the same triggers on all of them.

A request type that can't be drawn, or two triggers with one name, fails at this call.

## Fields

Every settable public property of the request is a field. The request needs a parameterless constructor.

| Property type | Control |
|---|---|
| `string` | text |
| integers, `decimal`, `double`, `float` | number |
| `bool` | checkbox |
| an enum | dropdown |
| `string` with `[TriggerOptions]` | dropdown |
| a list or array of enums, or of strings with `[TriggerOptions]` | checkboxes |

`[JsonIgnore]` hides a property. Any other type is rejected at registration.

`System.ComponentModel.DataAnnotations` attributes describe and validate the fields:

- `[Display(Name, Description)]` sets the label and help text. The default label is the property name, in words.
- `[Required]`, `[Range]`, `[MinLength]` and other validation attributes are checked on the server, and the messages
  appear under the field. Non-nullable numbers and enums are always required.
- For a rule only the trigger can judge, throw `ValidationException` from `Execute`.

### Options

`[TriggerOptions("A", "B")]` offers fixed values. To compute them each time the page loads, name a provider. Its
constructor dependencies come from DI:

```csharp
[TriggerOptions(typeof(DocumentTypeOptions))]
public List<string> DocumentTypes { get; set; } = [];

public sealed class DocumentTypeOptions(IDocumentStore store) : ITriggerOptionsProvider
{
    public ValueTask<IReadOnlyList<string>> GetOptionsAsync(CancellationToken ct)
        => new(store.Options.AllKnownDocumentTypes().Select(d => d.DocumentType.Name).ToList());
}
```

A submitted value that isn't in the list is rejected.

## Groups

Set `Group` to keep a long list manageable:

```csharp
[RippleTrigger(Group = "Migrations", Description = "…")]
public sealed class MigrateCompaniesTrigger …
```

Opening **Triggers** expands the groups under it in the sidebar, and the page shows one group at a time. Each group
has its own URL (`/triggers/Migrations`). Triggers without a group are listed under **General**. With only one
group in total, the sidebar stays flat.

Triggers share a group when the names match exactly, including case. A `const` for each name avoids near-duplicates.

## Naming

Without attributes, `MigrateCompaniesTrigger` is named `migrate-companies` and titled "Migrate companies".
`[RippleTrigger("name", Title = "…", Description = "…")]` overrides them.

:::danger Anyone who can reach the dashboard can fire a trigger
The dashboard has no authentication of its own. Before registering triggers on a host that others can reach, map
the dashboard [behind authorization](/operations/dashboard#mapping-it-yourself).
:::

The sample's Worker has two complete triggers: `MigrateDocuments.cs` and `GenerateCompaniesTrigger.cs`.
