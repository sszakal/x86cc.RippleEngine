namespace x86cc.RippleEngine.Core;

/// <summary>
/// <b>A named, operator-fired way to start a wave</b> — a command handler the dashboard discovers and draws a form
/// for. <typeparamref name="TRequest"/> declares the inputs; <see cref="Execute"/> turns them into a wave with any
/// of the wave generators. A trigger only <i>creates</i> work: the ripples it fans out are still executed by an
/// ordinary <see cref="IRippleHandler{TWave,TRipple}"/>.
/// </summary>
/// <typeparam name="TRequest">
/// The request message: a class with a parameterless constructor whose settable properties are the form's fields.
/// Supported types are <c>string</c>, the numeric types, <c>bool</c>, enums (a dropdown), and an array/list of
/// strings or enums (checkboxes). Property initializers are the form's defaults.
/// <c>System.ComponentModel.DataAnnotations</c> attributes label and validate them (<c>[Display]</c>,
/// <c>[Required]</c>, <c>[Range]</c>, …); <see cref="TriggerOptionsAttribute"/> restricts a string field to a list.
/// </typeparam>
/// <remarks>
/// Pass <see cref="IRippleTriggerContext.IdempotencyKey"/> to the builder's <c>WithIdempotencyKey</c>, so a
/// submit repeated after a timeout returns the wave the first one created instead of fanning out twice. To reject
/// an input only the trigger can judge, throw <c>System.ComponentModel.DataAnnotations.ValidationException</c>.
/// </remarks>
public interface IRippleTrigger<in TRequest>
    where TRequest : class
{
    /// <summary>Creates and dispatches the wave, and returns it.</summary>
    Task<Wave> Execute(TRequest request, IRippleTriggerContext context);
}

/// <summary>The per-firing handle passed to an <see cref="IRippleTrigger{TRequest}"/>.</summary>
public interface IRippleTriggerContext
{
    /// <summary>The name the trigger was fired by.</summary>
    string TriggerName { get; }

    /// <summary>Identifies this submit: the same when the same submit is retried, different for a new one. Hand it
    /// to the wave builder's <c>WithIdempotencyKey</c>.</summary>
    string IdempotencyKey { get; }

    /// <summary>Cancels when the host is shutting down — not when the operator closes the page.</summary>
    CancellationToken CancellationToken { get; }
}

/// <summary>
/// Optional metadata for a trigger. Without it the name is the class name minus a <c>Trigger</c> suffix, in
/// kebab-case (<c>MigrateDocumentsTrigger</c> ⇒ <c>migrate-documents</c>), and the title is the same words.
/// </summary>
/// <param name="name">The trigger's name in the API route; letters, digits, <c>-</c>, <c>_</c> and <c>.</c> only.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RippleTriggerAttribute(string? name = null) : Attribute
{
    /// <summary>The group of a trigger that doesn't set one.</summary>
    public const string DefaultGroup = "General";

    public string? Name { get; } = name;

    /// <summary>The group it is listed under (e.g. <c>"Migrations"</c>): the dashboard shows one group at a time.
    /// Triggers naming the same group, exactly, share it. <see cref="DefaultGroup"/> when not set.</summary>
    public string? Group { get; set; }

    /// <summary>The heading shown on the dashboard.</summary>
    public string? Title { get; set; }

    /// <summary>What firing it does, shown under the heading.</summary>
    public string? Description { get; set; }
}

/// <summary>
/// Restricts a <c>string</c> (dropdown) or string-collection (checkboxes) field of a trigger request to a list:
/// either fixed values, or an <see cref="ITriggerOptionsProvider"/> that computes them. Enforced on submit too.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class TriggerOptionsAttribute : Attribute
{
    public TriggerOptionsAttribute(params string[] values) => Values = values;

    public TriggerOptionsAttribute(Type provider) => Provider = provider;

    public IReadOnlyList<string> Values { get; } = [];

    /// <summary>An <see cref="ITriggerOptionsProvider"/>, created from DI, or null for fixed values.</summary>
    public Type? Provider { get; }
}

/// <summary>Computes a trigger field's options at the time the form is shown (e.g. the registered document types).
/// Its constructor dependencies come from DI; it needs no registration of its own.</summary>
public interface ITriggerOptionsProvider
{
    ValueTask<IReadOnlyList<string>> GetOptionsAsync(CancellationToken ct);
}
