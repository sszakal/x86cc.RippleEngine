using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using x86cc.RippleEngine.Core;
using x86cc.RippleEngine.Storage;

namespace x86cc.RippleEngine.Engine;

/// <summary>
/// A registered <see cref="IRippleTrigger{TRequest}"/>: what the dashboard needs to draw its form, and the code that
/// binds and validates a submitted input and runs it.
/// </summary>
public sealed partial class RippleTrigger
{
    private readonly Type _requestType;
    private readonly Func<object, object, IRippleTriggerContext, Task<Wave>> _execute;

    private RippleTrigger(Type triggerType, Type requestType)
    {
        var attribute = triggerType.GetCustomAttribute<RippleTriggerAttribute>();
        var stem = triggerType.Name.EndsWith("Trigger", StringComparison.Ordinal) && triggerType.Name.Length > 7
            ? triggerType.Name[..^7]
            : triggerType.Name;

        TriggerType = triggerType;
        _requestType = requestType;
        Name = attribute?.Name ?? JsonNamingPolicy.KebabCaseLower.ConvertName(stem);
        Title = attribute?.Title ?? Humanize(stem);
        Description = attribute?.Description;
        Group = string.IsNullOrWhiteSpace(attribute?.Group) ? RippleTriggerAttribute.DefaultGroup : attribute.Group.Trim();
        if (!ValidName().IsMatch(Name))
        {
            throw new InvalidOperationException(
                $"Trigger name '{Name}' on {triggerType.FullName} is invalid: use letters, digits, '-', '_' and '.' only.");
        }

        Fields = RippleTriggerField.For(requestType);
        _execute = (Func<object, object, IRippleTriggerContext, Task<Wave>>)typeof(RippleTrigger)
            .GetMethod(nameof(Invoker), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(requestType)
            .Invoke(null, null)!;
    }

    public string Name { get; }

    public string Title { get; }

    public string? Description { get; }

    /// <summary>The heading it is listed under; never blank.</summary>
    public string Group { get; }

    public IReadOnlyList<RippleTriggerField> Fields { get; }

    internal Type TriggerType { get; }

    /// <summary>
    /// Binds <paramref name="input"/> to the request type, validates it, and runs the trigger. A field left out keeps
    /// its default.
    /// </summary>
    /// <param name="services">A DI scope for this firing.</param>
    /// <param name="input">The request as a JSON object; null is the same as an empty one.</param>
    /// <param name="requestId">Identifies the submit; repeat it when retrying the same one.</param>
    /// <param name="ct">Handed to the trigger as its context's token.</param>
    /// <exception cref="TriggerInputException">The input was rejected, and nothing was created.</exception>
    public async Task<Wave> FireAsync(IServiceProvider services, JsonElement? input, string requestId,
        CancellationToken ct = default)
    {
        var request = Bind(input);
        await ValidateAsync(request, services, ct);

        var trigger = services.GetRequiredService(TriggerType);
        try
        {
            return await _execute(trigger, request, new Context(Name, $"trigger:{Name}:{requestId}", ct))
                   ?? throw new InvalidOperationException($"{TriggerType.FullName} returned no wave.");
        }
        catch (ValidationException ex)
        {
            throw new TriggerInputException(ErrorsFrom([ex.ValidationResult]));
        }
    }

    private object Bind(JsonElement? input)
    {
        if (input is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } json)
        {
            json = JsonSerializer.SerializeToElement(new { });
        }

        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new TriggerInputException("", "the input must be a JSON object");
        }

        // The serializer skips a property it doesn't know, so a misspelt field would fire with its default instead.
        var unknown = json.EnumerateObject().Select(p => p.Name)
            .FirstOrDefault(n => !Fields.Any(f => f.Name.Equals(n, StringComparison.OrdinalIgnoreCase)));
        if (unknown is not null)
        {
            throw new TriggerInputException("", $"'{unknown}' is not a field of this trigger");
        }

        try
        {
            return json.Deserialize(_requestType, RippleJson.Options)!;
        }
        catch (JsonException ex)
        {
            // Path is "$.batchSize" or "$.documentTypes[0]"; just "$" when a `required` member is missing altogether.
            var name = ex.Path?.TrimStart('$', '.').Split('[')[0];
            var field = Fields.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            throw field is null
                ? new TriggerInputException("", ex.Message)
                : new TriggerInputException(field.Name, $"{field.Label} is missing or not a valid value");
        }
    }

    private async Task ValidateAsync(object request, IServiceProvider services, CancellationToken ct)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request, services, items: null), results,
            validateAllProperties: true);

        foreach (var field in Fields)
        {
            var invalid = await field.InvalidChoicesAsync(request, services, ct);
            if (invalid.Count > 0)
            {
                results.Add(new ValidationResult($"{string.Join(", ", invalid)}: not an available option",
                    [field.ClrName]));
            }
        }

        if (results.Count > 0)
        {
            throw new TriggerInputException(ErrorsFrom(results));
        }
    }

    // Keyed by the JSON field name the form knows; "" holds the errors that belong to no single field.
    private Dictionary<string, string[]> ErrorsFrom(IEnumerable<ValidationResult> results)
        => results
            .SelectMany(r => r.MemberNames.DefaultIfEmpty(""), (r, member) => (
                Field: Fields.FirstOrDefault(f => f.ClrName == member)?.Name ?? "",
                Message: r.ErrorMessage ?? "invalid"))
            .GroupBy(e => e.Field)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray());

    internal static RippleTrigger For(Type triggerType)
    {
        var requestTypes = RequestTypesOf(triggerType).ToList();
        return requestTypes.Count == 1
            ? new RippleTrigger(triggerType, requestTypes[0])
            : throw new InvalidOperationException(
                $"{triggerType.FullName} must implement IRippleTrigger<TRequest> exactly once (found {requestTypes.Count}).");
    }

    internal static IEnumerable<Type> RequestTypesOf(Type type)
        => type.GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRippleTrigger<>))
            .Select(i => i.GetGenericArguments()[0]);

    /// <summary><c>DocumentTypes</c> ⇒ <c>Document types</c>.</summary>
    internal static string Humanize(string name)
    {
        var words = JsonNamingPolicy.SnakeCaseLower.ConvertName(name).Replace('_', ' ');
        return words.Length == 0 ? name : char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static Func<object, object, IRippleTriggerContext, Task<Wave>> Invoker<TRequest>() where TRequest : class
        => (trigger, request, context) => ((IRippleTrigger<TRequest>)trigger).Execute((TRequest)request, context);

    [GeneratedRegex(@"\A[A-Za-z0-9_-][A-Za-z0-9._-]*\z")]
    private static partial Regex ValidName();

    private sealed record Context(string TriggerName, string IdempotencyKey, CancellationToken CancellationToken)
        : IRippleTriggerContext;
}

/// <summary>A trigger's input was rejected before it created anything.</summary>
public sealed class TriggerInputException(IReadOnlyDictionary<string, string[]> errors)
    : Exception(string.Join("; ", errors.Values.SelectMany(e => e)))
{
    public TriggerInputException(string field, string message)
        : this(new Dictionary<string, string[]> { [field] = [message] })
    {
    }

    /// <summary>Messages by JSON field name; the key <c>""</c> holds those about the input as a whole.</summary>
    public IReadOnlyDictionary<string, string[]> Errors { get; } = errors;
}
