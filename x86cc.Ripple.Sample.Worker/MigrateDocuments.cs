using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Marten;
using x86cc.Ripple.Sample.Domain;
using x86cc.RippleEngine.Core;
using x86cc.RippleEngine.MartenDb;

namespace x86cc.Ripple.Sample.Worker;

/// <summary>The migration form's inputs — the dashboard draws it from this class.</summary>
public sealed class MigrateDocumentsRequest
{
    [Display(Description = "Which stored documents to rewrite.")]
    [MinLength(1, ErrorMessage = "Choose at least one document type.")]
    [TriggerOptions(typeof(DocumentTypeOptions))]
    public List<string> DocumentTypes { get; set; } = [];

    [Display(Description = "Documents per ripple.")]
    [Range(1, 5_000)]
    public int BatchSize { get; set; } = 200;
}

/// <summary>The document types Marten knows, so a newly mapped one is offered without touching the trigger.</summary>
public sealed class DocumentTypeOptions(IDocumentStore store) : ITriggerOptionsProvider
{
    public ValueTask<IReadOnlyList<string>> GetOptionsAsync(CancellationToken ct)
        => new(store.Options.AllKnownDocumentTypes()
            .Where(d => d.IdType == typeof(Guid))
            .Select(d => d.DocumentType.Name)
            .Order()
            .ToList());
}

/// <summary>Fans out one ripple per batch of document ids, server-side, for every chosen type.</summary>
[RippleTrigger(Group = "Migrations",
    Description = "Re-saves every document of the chosen types, so they are stored in the current shape.")]
public sealed class MigrateDocumentsTrigger(IDocumentStore store, IMartenWaveGenerator generator)
    : IRippleTrigger<MigrateDocumentsRequest>
{
    public async Task<Wave> Execute(MigrateDocumentsRequest request, IRippleTriggerContext context)
    {
        await using var session = store.QuerySession();
        var builder = generator
            .Create(session, $"Migrate {string.Join(", ", request.DocumentTypes)}",
                new DocumentMigration { DocumentTypes = request.DocumentTypes })
            .WithIdempotencyKey(context.IdempotencyKey);

        foreach (var name in request.DocumentTypes.Distinct())
        {
            var document = store.Options.AllKnownDocumentTypes().Single(d => d.DocumentType.Name == name);
            // Marten creates tables lazily; the raw SQL below would fail on one nothing has been stored in yet.
            await store.Storage.Database.EnsureStorageExistsAsync(document.DocumentType, context.CancellationToken);

            // The type is only known at run time, so there is no LINQ source for AddRipplesBatched. `name` is a CLR
            // type name that passed the options check, never free text.
            builder.AddRipplesRaw<MigrateDocumentBatch>(
                $"""
                 select jsonb_build_object('documentType', '{name}', 'ids', jsonb_agg(d.id))
                 from (select id, (row_number() over (order by id) - 1) / {request.BatchSize} as batch
                       from {document.TableName.QualifiedName}) d
                 group by d.batch
                 """);
        }

        return await builder.DispatchAsync(context.CancellationToken);
    }
}

/// <summary>
/// Loads a batch and stores it back: reading applies whatever the current classes and serializer make of the old
/// JSON, writing persists that. Idempotent. A demo-grade migration: a document changed by someone else between the
/// load and the save is overwritten, so a real one would use Marten's optimistic concurrency.
/// </summary>
public sealed class MigrateDocumentsHandler(IDocumentStore store) : IRippleHandler<DocumentMigration, MigrateDocumentBatch>
{
    private static readonly MethodInfo Resave =
        typeof(MigrateDocumentsHandler).GetMethod(nameof(ResaveAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;

    public async Task<SplashReport?> Execute(DocumentMigration wave, MigrateDocumentBatch ripple, IRippleContext context)
    {
        var type = store.Options.AllKnownDocumentTypes()
            .Single(d => d.DocumentType.Name == ripple.DocumentType).DocumentType;
        await (Task)Resave.MakeGenericMethod(type).Invoke(this, [ripple.Ids, context.CancellationToken])!;
        return null;
    }

    private async Task ResaveAsync<T>(Guid[] ids, CancellationToken ct) where T : notnull
    {
        await using var session = store.LightweightSession();
        session.Store<T>(await session.LoadManyAsync<T>(ct, ids));
        await session.SaveChangesAsync(ct);
    }
}
