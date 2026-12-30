using System.Reflection;
using x86cc.RippleEngine.Core;

namespace x86cc.RippleEngine.Engine;

/// <summary>
/// The triggers this process can fire, populated at startup by <c>AddTrigger</c> / <c>AddTriggersFromAssembly</c>.
/// Everything about a trigger's shape is checked here, so an unusable request type fails at the registration call
/// rather than when an operator opens the page.
/// </summary>
public sealed class RippleTriggerRegistry
{
    private readonly Dictionary<string, RippleTrigger> _triggers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The registered triggers, ordered by group, then title.</summary>
    public IReadOnlyList<RippleTrigger> Triggers
        => _triggers.Values
            .OrderBy(t => t.Group, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The trigger called <paramref name="name"/>, or null.</summary>
    public RippleTrigger? Find(string name) => _triggers.GetValueOrDefault(name);

    internal void Register(Type triggerType)
    {
        var trigger = RippleTrigger.For(triggerType);
        if (_triggers.TryGetValue(trigger.Name, out var existing) && existing.TriggerType != triggerType)
        {
            throw new InvalidOperationException(
                $"Trigger name '{trigger.Name}' is used by both {existing.TriggerType.FullName} and "
                + $"{triggerType.FullName}. Give one a distinct name with [RippleTrigger(\"…\")].");
        }

        // Same type again (an explicit AddTrigger plus an assembly scan): harmless.
        _triggers[trigger.Name] = trigger;
    }

    internal static IEnumerable<Type> Discover(Assembly assembly)
        => assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }
                                          && RippleTrigger.RequestTypesOf(t).Any());
}
