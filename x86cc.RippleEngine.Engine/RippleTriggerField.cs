using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using x86cc.RippleEngine.Core;
using x86cc.RippleEngine.Storage;

namespace x86cc.RippleEngine.Engine;

/// <summary>The input control a trigger field is drawn as.</summary>
public enum TriggerFieldKind
{
    Text,
    Number,
    Boolean,
    /// <summary>One of a list.</summary>
    Select,
    /// <summary>Any number of a list.</summary>
    MultiSelect
}

/// <summary>
/// One input of a trigger's form, derived from a property of its request type. Read off the serializer's own
/// metadata (<see cref="RippleJson.Options"/>), so <see cref="Name"/> is by construction the name the submitted
/// JSON binds to.
/// </summary>
public sealed class RippleTriggerField
{
    private static readonly HashSet<Type> Integers =
        [typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong)];

    private static readonly HashSet<Type> Fractions = [typeof(float), typeof(double), typeof(decimal)];

    private readonly Func<object, object?> _get;
    private readonly Type _type;
    private readonly IReadOnlyList<string>? _options;
    private readonly Type? _optionsProvider;

    private RippleTriggerField(Type requestType, JsonPropertyInfo property, object defaults)
    {
        var member = property.AttributeProvider as MemberInfo;
        var where = $"{requestType.FullName}.{member?.Name ?? property.Name}";
        var display = member?.GetCustomAttribute<DisplayAttribute>();
        var choice = member?.GetCustomAttribute<TriggerOptionsAttribute>();

        _get = property.Get ?? throw new InvalidOperationException($"{where} needs a getter to be a trigger field.");
        _type = property.PropertyType;
        Name = property.Name;
        ClrName = member?.Name ?? property.Name;
        Label = display?.GetName() ?? RippleTrigger.Humanize(ClrName);
        Description = display?.GetDescription();

        var scalar = Nullable.GetUnderlyingType(_type) ?? _type;
        var element = ElementType(scalar);
        if (scalar == typeof(string))
        {
            Kind = choice is null ? TriggerFieldKind.Text : TriggerFieldKind.Select;
        }
        else if (Integers.Contains(scalar) || Fractions.Contains(scalar))
        {
            Kind = TriggerFieldKind.Number;
            Integer = Integers.Contains(scalar);
        }
        else if (scalar == typeof(bool))
        {
            Kind = TriggerFieldKind.Boolean;
        }
        else if (scalar.IsEnum)
        {
            Kind = TriggerFieldKind.Select;
            _options = EnumNames(scalar);
        }
        else if (element is { IsEnum: true })
        {
            Kind = TriggerFieldKind.MultiSelect;
            _options = EnumNames(element);
        }
        else if (element == typeof(string) && choice is not null)
        {
            Kind = TriggerFieldKind.MultiSelect;
        }
        else
        {
            throw new InvalidOperationException(
                $"{where} ({_type.Name}) can't be a trigger field. Use a string, number, bool, enum, a list of enums, or "
                + "a list of strings with [TriggerOptions(…)] — or [JsonIgnore] it.");
        }

        if (choice is not null)
        {
            if (scalar != typeof(string) && element != typeof(string))
            {
                throw new InvalidOperationException($"{where}: [TriggerOptions] applies to string fields only.");
            }

            if (choice.Provider is { } provider && !typeof(ITriggerOptionsProvider).IsAssignableFrom(provider))
            {
                throw new InvalidOperationException(
                    $"{where}: {provider.FullName} does not implement {nameof(ITriggerOptionsProvider)}.");
            }

            _optionsProvider = choice.Provider;
            _options = choice.Provider is null ? choice.Values : null;
        }

        if (member?.GetCustomAttribute<RangeAttribute>() is { } range && Kind == TriggerFieldKind.Number)
        {
            Min = Convert.ToDouble(range.Minimum, CultureInfo.InvariantCulture);
            Max = Convert.ToDouble(range.Maximum, CultureInfo.InvariantCulture);
        }

        // A non-nullable number or enum can't be left blank whatever its attributes say; a checkbox never is.
        Required = Kind != TriggerFieldKind.Boolean
                   && (property.IsRequired
                       || member?.GetCustomAttribute<RequiredAttribute>() is not null
                       || member?.GetCustomAttribute<MinLengthAttribute>() is { Length: > 0 }
                       || (_type.IsValueType && Nullable.GetUnderlyingType(_type) is null));

        Default = JsonSerializer.SerializeToElement(_get(defaults), _type, RippleJson.Options);
    }

    /// <summary>The field's JSON property name.</summary>
    public string Name { get; }

    internal string ClrName { get; }

    public string Label { get; }

    public string? Description { get; }

    public TriggerFieldKind Kind { get; }

    /// <summary>A <see cref="TriggerFieldKind.Number"/> that takes whole numbers only.</summary>
    public bool Integer { get; }

    public bool Required { get; }

    public double? Min { get; }

    public double? Max { get; }

    /// <summary>The value the request's property initializer gives it.</summary>
    public JsonElement Default { get; }

    internal static IReadOnlyList<RippleTriggerField> For(Type requestType)
    {
        if (requestType.IsAbstract || requestType.GetConstructor(Type.EmptyTypes) is null)
        {
            throw new InvalidOperationException(
                $"{requestType.FullName} can't be a trigger request: it needs a public parameterless constructor "
                + "(its property initializers are the form's defaults).");
        }

        var defaults = Activator.CreateInstance(requestType)!;
        return RippleJson.Options.GetTypeInfo(requestType).Properties
            .Where(p => p.Set is not null)
            .Select(p => new RippleTriggerField(requestType, p, defaults))
            .ToList();
    }

    /// <summary>The list a select/multi-select offers right now; empty for the other kinds.</summary>
    public async ValueTask<IReadOnlyList<string>> GetOptionsAsync(IServiceProvider services, CancellationToken ct)
    {
        if (_optionsProvider is null)
        {
            return _options ?? [];
        }

        var provider = (ITriggerOptionsProvider)ActivatorUtilities.GetServiceOrCreateInstance(services, _optionsProvider);
        return await provider.GetOptionsAsync(ct);
    }

    /// <summary>The submitted values that aren't on offer. Compared as JSON, so an enum sent as an undefined number
    /// (which the serializer accepts) is caught by the same check as an unknown string.</summary>
    internal async ValueTask<IReadOnlyList<string>> InvalidChoicesAsync(object request, IServiceProvider services,
        CancellationToken ct)
    {
        if (Kind is not (TriggerFieldKind.Select or TriggerFieldKind.MultiSelect) || _get(request) is not { } value)
        {
            return [];
        }

        var json = JsonSerializer.SerializeToElement(value, _type, RippleJson.Options);
        var chosen = json.ValueKind == JsonValueKind.Array ? json.EnumerateArray().ToList() : [json];
        var options = await GetOptionsAsync(services, ct);
        return chosen.Select(c => c.ToString()).Where(c => !options.Contains(c)).ToList();
    }

    private static Type? ElementType(Type type)
        => type == typeof(string)
            ? null
            : type.GetInterfaces().Append(type)
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                ?.GetGenericArguments()[0];

    private static List<string> EnumNames(Type type)
        => Enum.GetValuesAsUnderlyingType(type).Cast<object>()
            .Select(v => JsonSerializer.SerializeToElement(Enum.ToObject(type, v), type, RippleJson.Options).ToString())
            .Distinct()
            .ToList();
}
