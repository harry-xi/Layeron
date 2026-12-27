using Aprillz.MewUI;
using Layeron.Plugin;

namespace Layeron.Contracts.UI;

/// <summary>
/// A plugin-contributed command. The host creates the MewUI <see cref="Command"/>, registers its
/// handler in the main window's command scope and exposes it to the keybinding settings page. Plugin
/// helpers scope <see cref="Id"/> as <c>plugin.&lt;pluginId&gt;.&lt;localId&gt;</c>.
/// </summary>
[ExtensionPointId(InputKeys.CommandsPoint)]
public sealed record CommandContribution
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public string? Category { get; init; }

    public int Order { get; init; } = 100;

    /// <summary>Default portable key sequences, e.g. <c>Primary+Alt+R</c>.</summary>
    public IReadOnlyList<string> DefaultKeys { get; init; } = [];

    public required Action Execute { get; init; }

    public Func<bool>? CanExecute { get; init; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
            throw new InvalidOperationException("A command contribution must declare a non-empty Id.");
        if (string.IsNullOrWhiteSpace(Title))
            throw new InvalidOperationException($"Command '{Id}' must declare a non-empty Title.");
        if (Execute is null)
            throw new InvalidOperationException($"Command '{Id}' must provide an Execute action.");

        foreach (var key in DefaultKeys ?? [])
        {
            if (!KeySequence.TryParse(key, out _))
                throw new InvalidOperationException($"Command '{Id}' has an invalid default key '{key}'.");
        }
    }
}

/// <summary>
/// A plugin-contributed interaction action. The action's behaviour lives in the contributing plugin's
/// view; the host supplies the action's resolved bindings and conflict handling through
/// <see cref="IInputBindingsService"/>.
/// </summary>
[ExtensionPointId(InputKeys.InteractionsPoint)]
public sealed record InteractionBindingContribution
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public string? Category { get; init; }

    public required string Context { get; init; }

    public int Order { get; init; } = 100;

    /// <summary>Default portable interaction gestures, e.g. <c>Shift+Wheel</c>.</summary>
    public IReadOnlyList<string> DefaultGestures { get; init; } = [];

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
            throw new InvalidOperationException("An interaction contribution must declare a non-empty Id.");
        if (string.IsNullOrWhiteSpace(Title))
            throw new InvalidOperationException($"Interaction '{Id}' must declare a non-empty Title.");
        if (string.IsNullOrWhiteSpace(Context))
            throw new InvalidOperationException($"Interaction '{Id}' must declare a non-empty Context.");

        foreach (var gesture in DefaultGestures ?? [])
        {
            if (!InteractionGesture.TryParse(gesture, out _))
                throw new InvalidOperationException($"Interaction '{Id}' has an invalid default gesture '{gesture}'.");
        }
    }
}

/// <summary>Resolved state of one interaction action for settings UI, hints and plugins.</summary>
public sealed record InteractionBindingInfo(
    string ActionId,
    string Context,
    string Title,
    string? Description,
    string Category,
    int Order,
    bool IsHost,
    string? OwnerPluginId,
    IReadOnlyList<string> DefaultGestures,
    IReadOnlyList<string> ConfiguredGestures,
    IReadOnlyList<string> EffectiveGestures,
    bool IsOverridden,
    bool IsDisabled,
    IReadOnlyList<string> ConflictWith);

/// <summary>The winning interaction action for a pointer event in one context.</summary>
public sealed record InteractionMatch(string ActionId, string Context, InteractionGesture Gesture);

/// <summary>
/// Read-only keybinding view exposed to plugins. The host owns persistence, validation and conflict
/// resolution; plugin views query effective bindings and subscribe to <see cref="Changed"/>.
/// </summary>
public interface IInputBindingsService
{
    event Action? Changed;

    /// <summary>Effective interaction actions in <paramref name="contextId"/>, ordered by category/order.</summary>
    IReadOnlyList<InteractionBindingInfo> GetInteractionBindings(string contextId);

    /// <summary>
    /// Resolves the most specific effective interaction for a pointer trigger. Conditions whose keys
    /// are a subset of the held modifiers/keys match; the one requiring the most keys wins, with ties
    /// broken by registration order.
    /// </summary>
    bool TryMatchInteraction(
        string contextId,
        InteractionTrigger trigger,
        ModifierKeys modifiers,
        IReadOnlyCollection<Key> heldKeys,
        out InteractionMatch match);

    /// <summary>
    /// Resolves an effective key-press interaction (e.g. PageUp / PageDown) in
    /// <paramref name="contextId"/>. Modifiers are matched exactly after resolving Primary.
    /// </summary>
    bool TryMatchKeyPress(
        string contextId,
        Key key,
        ModifierKeys modifiers,
        out InteractionMatch match);

    /// <summary>
    /// Whether the key condition (modifiers + optional held key) of any pointer-trigger gesture for
    /// <paramref name="actionId"/> is currently satisfied. Used for live hover hints such as the
    /// auxiliary-key cursor without requiring a button to be pressed.
    /// </summary>
    bool IsPointerConditionActive(
        string contextId,
        string actionId,
        ModifierKeys modifiers,
        IReadOnlyCollection<Key> heldKeys);

    /// <summary>Portable effective key sequences for a command, or empty when unbound.</summary>
    IReadOnlyList<string> GetCommandBindings(string commandId);

    /// <summary>Display text of the primary effective shortcut for a command, or null when unbound.</summary>
    string? GetCommandShortcutText(string commandId);
}

/// <summary>Plugin-facing helpers for commands and interaction actions.</summary>
public static class InputRegistryExtensions
{
    /// <summary>Contributes a command; <paramref name="command"/> uses a plugin-local id.</summary>
    public static IDisposable AddCommand(this IPluginContext context, CommandContribution command)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(command);
        command.Validate();

        var id = InputKeys.ScopePluginId(context.PluginId, command.Id);
        var scoped = string.Equals(id, command.Id, StringComparison.Ordinal)
            ? command
            : command with { Id = id };

        return context.Registry.Contribute(scoped);
    }

    /// <summary>
    /// Contributes an interaction action; the action id and context use plugin-local names unless
    /// they already carry the same plugin's prefix.
    /// </summary>
    public static IDisposable AddInteractionAction(this IPluginContext context, InteractionBindingContribution interaction)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(interaction);
        interaction.Validate();

        var id = InputKeys.ScopePluginId(context.PluginId, interaction.Id);
        var contextId = InputKeys.ScopePluginId(context.PluginId, interaction.Context);
        var scoped = interaction with { Id = id, Context = contextId };

        return context.Registry.Contribute(scoped);
    }
}
