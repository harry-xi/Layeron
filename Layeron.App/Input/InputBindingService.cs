using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Platform;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Input;

/// <summary>Definition of a host command registered in the app command catalog.</summary>
public sealed record HostCommandDefinition(
    string Id,
    string Title,
    string Category,
    int Order,
    Action Execute,
    IReadOnlyList<string>? DefaultKeys = null,
    string? Description = null,
    Func<bool>? CanExecute = null,
    IconTemplate? Icon = null,
    bool AllowSpaceKey = false);

/// <summary>Definition of a host interaction action registered in the app interaction catalog.</summary>
public sealed record HostInteractionDefinition(
    string Id,
    string Title,
    string Category,
    string Context,
    int Order,
    IReadOnlyList<string> DefaultGestures,
    string? Description = null);

/// <summary>Resolved state of one command for the keybinding settings page.</summary>
public sealed record CommandBindingInfo(
    string Id,
    string Title,
    string? Description,
    string Category,
    int Order,
    bool IsHost,
    string? OwnerPluginId,
    IReadOnlyList<string> DefaultKeys,
    IReadOnlyList<string> ConfiguredKeys,
    IReadOnlyList<string> EffectiveKeys,
    bool IsOverridden,
    bool IsDisabled,
    IReadOnlyList<string> ConflictWith,
    bool AllowSpaceKey);

/// <summary>
/// Application-wide binding manager for both discrete command shortcuts and context interaction
/// gestures. It owns the <c>app.keybindings</c> settings section, merges host and plugin
/// contributions, resolves conflicts deterministically, synchronizes effective command shortcuts
/// into the attached window's MewUI <see cref="InputMap"/>, and exposes read-only query APIs to
/// plugin views through <see cref="IInputBindingsService"/>.
/// </summary>
public sealed class InputBindingService : IInputBindingsService, IDisposable
{
    private const ModifierKeys RealModifiers =
        ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift | ModifierKeys.Meta;

    private readonly ISettingsSection<KeybindingSettings> _section;
    private readonly IPluginLog? _log;
    private readonly ExtensionPoint<CommandContribution>? _commandPoint;
    private readonly ExtensionPoint<InteractionBindingContribution>? _interactionPoint;
    private readonly Dictionary<string, CommandEntry> _commands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InteractionEntry> _interactions = new(StringComparer.Ordinal);
    private readonly List<CommandEntry> _commandOrder = [];
    private readonly List<InteractionEntry> _interactionOrder = [];
    private readonly Dictionary<CommandContribution, CommandEntry> _pluginCommands =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<InteractionBindingContribution, InteractionEntry> _pluginInteractions =
        new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Command> _mappedCommands = [];

    private Dictionary<string, CommandState> _commandStates = new(StringComparer.Ordinal);
    private Dictionary<string, InteractionState> _interactionStates = new(StringComparer.Ordinal);
    private List<InteractionCandidate> _interactionCandidates = [];

    private Window? _window;
    private int _nextRegistrationIndex;
    private bool _disposed;

    public InputBindingService(ISettingsService settings, PluginManager plugins, IPluginLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(plugins);
        _log = log;
        _section = settings.GetSection<KeybindingSettings>(InputKeys.Section);
        _section.Changed += OnSettingsChanged;

        _commandPoint = plugins.Points.GetPoint<CommandContribution>();
        _interactionPoint = plugins.Points.GetPoint<InteractionBindingContribution>();

        if (_commandPoint is null)
        {
            _log?.Warn(
                $"Command extension point '{InputKeys.CommandsPoint}' is not defined; plugin commands are unavailable.");
        }
        else
        {
            foreach (var contribution in _commandPoint.Contributions)
            {
                try
                {
                    AddPluginCommand(contribution);
                }
                catch (Exception ex)
                {
                    _log?.Error(
                        $"Ignoring invalid command '{contribution.Value?.Id ?? "<null>"}' " +
                        $"from plugin '{contribution.OwnerPluginId}': {ex.Message}",
                        ex);
                }
            }

            _commandPoint.Added += OnCommandAdded;
            _commandPoint.Removed += OnCommandRemoved;
        }

        if (_interactionPoint is null)
        {
            _log?.Warn(
                $"Interaction extension point '{InputKeys.InteractionsPoint}' is not defined; " +
                "plugin interaction actions are unavailable.");
        }
        else
        {
            foreach (var contribution in _interactionPoint.Contributions)
            {
                try
                {
                    AddPluginInteraction(contribution);
                }
                catch (Exception ex)
                {
                    _log?.Error(
                        $"Ignoring invalid interaction '{contribution.Value?.Id ?? "<null>"}' " +
                        $"from plugin '{contribution.OwnerPluginId}': {ex.Message}",
                        ex);
                }
            }

            _interactionPoint.Added += OnInteractionAdded;
            _interactionPoint.Removed += OnInteractionRemoved;
        }

        RebuildAndNotify();
    }

    public event Action? Changed;

    // ── Host registration ─────────────────────────────────────────────

    /// <summary>Registers a host command and returns its MewUI <see cref="Command"/> for menus/toolbars.</summary>
    public Command RegisterHostCommand(HostCommandDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(definition.Id) ||
            !definition.Id.StartsWith(InputKeys.HostIdPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Host command id '{definition.Id}' must use the '{InputKeys.HostIdPrefix}' prefix.");
        }

        if (string.IsNullOrWhiteSpace(definition.Title))
            throw new InvalidOperationException($"Host command '{definition.Id}' needs a title.");
        if (definition.Execute is null)
            throw new InvalidOperationException($"Host command '{definition.Id}' needs an execute action.");
        if (_commands.ContainsKey(definition.Id))
            throw new InvalidOperationException($"Command '{definition.Id}' is already registered.");

        var defaults = ValidateDefaults(definition.Id, definition.DefaultKeys ?? [], definition.AllowSpaceKey);
        var command = new Command(definition.Id, definition.Title, definition.Icon);
        if (!string.IsNullOrWhiteSpace(definition.Description))
            command.Presentation.Description = definition.Description;

        var entry = new CommandEntry
        {
            Descriptor = new CommandDescriptor(
                definition.Id,
                definition.Title,
                definition.Description,
                string.IsNullOrWhiteSpace(definition.Category) ? I18n.T("category.other", "Other") : definition.Category.Trim(),
                definition.Order,
                defaults,
                IsHost: true,
                OwnerPluginId: null,
                AllowSpaceKey: definition.AllowSpaceKey),
            Command = command,
            Execute = definition.Execute,
            CanExecute = definition.CanExecute,
            RegistrationIndex = _nextRegistrationIndex++,
        };

        _commands.Add(entry.Descriptor.Id, entry);
        _commandOrder.Add(entry);

        try
        {
            RegisterCommandHandler(entry);
        }
        catch
        {
            _commands.Remove(entry.Descriptor.Id);
            _commandOrder.Remove(entry);
            throw;
        }

        RebuildAndNotify();
        return command;
    }

    /// <summary>Registers a host interaction action.</summary>
    public void RegisterHostInteraction(HostInteractionDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(definition.Id) ||
            !definition.Id.StartsWith(InputKeys.HostIdPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Host interaction id '{definition.Id}' must use the '{InputKeys.HostIdPrefix}' prefix.");
        }

        if (string.IsNullOrWhiteSpace(definition.Title))
            throw new InvalidOperationException($"Host interaction '{definition.Id}' needs a title.");
        if (string.IsNullOrWhiteSpace(definition.Context))
            throw new InvalidOperationException($"Host interaction '{definition.Id}' needs a context.");
        if (_interactions.ContainsKey(definition.Id))
            throw new InvalidOperationException($"Interaction '{definition.Id}' is already registered.");

        var defaults = ValidateInteractionDefaults(definition.Id, definition.DefaultGestures ?? []);
        var entry = new InteractionEntry
        {
            Descriptor = new InteractionDescriptor(
                definition.Id,
                definition.Title,
                definition.Description,
                string.IsNullOrWhiteSpace(definition.Category) ? I18n.T("category.other", "Other") : definition.Category.Trim(),
                definition.Context.Trim(),
                definition.Order,
                defaults,
                IsHost: true,
                OwnerPluginId: null),
            RegistrationIndex = _nextRegistrationIndex++,
        };

        _interactions.Add(entry.Descriptor.Id, entry);
        _interactionOrder.Add(entry);
        RebuildAndNotify();
    }

    // ── Window attachment ─────────────────────────────────────────────

    /// <summary>Attaches the main window whose command scope and input map receive the effective bindings.</summary>
    public void AttachWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (ReferenceEquals(_window, window))
            return;
        if (_window is not null)
            throw new InvalidOperationException("An input binding service can only be attached to one window at a time.");

        _window = window;
        window.Closed += OnWindowClosed;

        foreach (var entry in _commandOrder)
        {
            try
            {
                RegisterCommandHandler(entry);
            }
            catch (Exception ex)
            {
                _log?.Error($"Failed to register command handler for '{entry.Descriptor.Id}': {ex.Message}", ex);
            }
        }

        RebuildAndNotify();
    }

    /// <summary>Detaches the window and removes every command handler and input-map mapping it owned.</summary>
    public void DetachWindow()
    {
        var window = _window;
        if (window is null)
            return;

        window.Closed -= OnWindowClosed;
        foreach (var entry in _commandOrder)
        {
            entry.HandlerRegistration?.Dispose();
            entry.HandlerRegistration = null;
        }

        if (window.InputMap is { } map)
        {
            foreach (var command in _mappedCommands)
                map.Unmap(command);
        }

        _mappedCommands.Clear();
        _window = null;
    }

    private void OnWindowClosed()
    {
        DetachWindow();
    }

    // ── Plugin contributions ──────────────────────────────────────────

    private void OnCommandAdded(ExtensionContribution<CommandContribution> contribution)
    {
        try
        {
            AddPluginCommand(contribution);
        }
        catch (Exception ex)
        {
            _log?.Warn(
                $"Rejected command '{contribution.Value?.Id ?? "<null>"}' from plugin '{contribution.OwnerPluginId}': {ex.Message}");
            throw;
        }

        RebuildAndNotify();
    }

    private void OnCommandRemoved(ExtensionContribution<CommandContribution> contribution)
    {
        CommandEntry? entry;
        if (contribution.Value is { } value)
        {
            if (!_pluginCommands.TryGetValue(value, out entry))
                return;
            _pluginCommands.Remove(value);
        }
        else
        {
            return;
        }

        _commands.Remove(entry.Descriptor.Id);
        _commandOrder.Remove(entry);
        entry.HandlerRegistration?.Dispose();
        entry.HandlerRegistration = null;
        if (_window is { } window && _mappedCommands.Remove(entry.Command))
            window.InputMap.Unmap(entry.Command);

        RebuildAndNotify();
    }

    private void OnInteractionAdded(ExtensionContribution<InteractionBindingContribution> contribution)
    {
        try
        {
            AddPluginInteraction(contribution);
        }
        catch (Exception ex)
        {
            _log?.Warn(
                $"Rejected interaction '{contribution.Value?.Id ?? "<null>"}' from plugin '{contribution.OwnerPluginId}': {ex.Message}");
            throw;
        }

        RebuildAndNotify();
    }

    private void OnInteractionRemoved(ExtensionContribution<InteractionBindingContribution> contribution)
    {
        if (contribution.Value is not { } value || !_pluginInteractions.TryGetValue(value, out var entry))
            return;

        _pluginInteractions.Remove(value);
        _interactions.Remove(entry.Descriptor.Id);
        _interactionOrder.Remove(entry);
        RebuildAndNotify();
    }

    private void AddPluginCommand(ExtensionContribution<CommandContribution> contribution)
    {
        var command = contribution.Value
            ?? throw new InvalidOperationException("The command contribution is null.");
        command.Validate();

        var owner = contribution.OwnerPluginId;
        if (string.Equals(owner, PluginDescriptor.HostSourceId, StringComparison.Ordinal))
            throw new InvalidOperationException("Plugin command contributions cannot be owned by the host source.");

        var prefix = InputKeys.PluginOwnerPrefix(owner);
        if (!command.Id.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Command '{command.Id}' must use the id prefix '{prefix}' for plugin '{owner}'.");
        }

        if (_commands.ContainsKey(command.Id))
            throw new InvalidOperationException($"Command '{command.Id}' is already registered.");

        var defaults = ValidateDefaults(command.Id, command.DefaultKeys ?? [], allowSpaceKey: false);
        var mewCommand = new Command(command.Id, command.Title);
        if (!string.IsNullOrWhiteSpace(command.Description))
            mewCommand.Presentation.Description = command.Description;

        var entry = new CommandEntry
        {
            Descriptor = new CommandDescriptor(
                command.Id,
                command.Title,
                command.Description,
                string.IsNullOrWhiteSpace(command.Category) ? I18n.T("category.plugins", "Plugins") : command.Category.Trim(),
                command.Order,
                defaults,
                IsHost: false,
                OwnerPluginId: owner,
                AllowSpaceKey: false),
            Command = mewCommand,
            Execute = command.Execute,
            CanExecute = command.CanExecute,
            RegistrationIndex = _nextRegistrationIndex++,
        };

        _commands.Add(entry.Descriptor.Id, entry);
        _commandOrder.Add(entry);
        _pluginCommands[command] = entry;

        try
        {
            RegisterCommandHandler(entry);
        }
        catch
        {
            _pluginCommands.Remove(command);
            _commands.Remove(entry.Descriptor.Id);
            _commandOrder.Remove(entry);
            throw;
        }
    }

    private void AddPluginInteraction(ExtensionContribution<InteractionBindingContribution> contribution)
    {
        var interaction = contribution.Value
            ?? throw new InvalidOperationException("The interaction contribution is null.");
        interaction.Validate();

        var owner = contribution.OwnerPluginId;
        if (string.Equals(owner, PluginDescriptor.HostSourceId, StringComparison.Ordinal))
            throw new InvalidOperationException("Plugin interaction contributions cannot be owned by the host source.");

        var prefix = InputKeys.PluginOwnerPrefix(owner);
        if (!interaction.Id.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Interaction '{interaction.Id}' must use the id prefix '{prefix}' for plugin '{owner}'.");
        }

        if (!interaction.Context.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Interaction '{interaction.Id}' must use a plugin-owned context '{prefix}...' for plugin '{owner}'.");
        }

        if (_interactions.ContainsKey(interaction.Id))
            throw new InvalidOperationException($"Interaction '{interaction.Id}' is already registered.");

        var defaults = ValidateInteractionDefaults(interaction.Id, interaction.DefaultGestures ?? []);
        var entry = new InteractionEntry
        {
            Descriptor = new InteractionDescriptor(
                interaction.Id,
                interaction.Title,
                interaction.Description,
                string.IsNullOrWhiteSpace(interaction.Category) ? I18n.T("category.plugins", "Plugins") : interaction.Category.Trim(),
                interaction.Context.Trim(),
                interaction.Order,
                defaults,
                IsHost: false,
                OwnerPluginId: owner),
            RegistrationIndex = _nextRegistrationIndex++,
        };

        _interactions.Add(entry.Descriptor.Id, entry);
        _interactionOrder.Add(entry);
        _pluginInteractions[interaction] = entry;
    }

    private void RegisterCommandHandler(CommandEntry entry)
    {
        if (_window is null || entry.HandlerRegistration is not null)
            return;

        entry.HandlerRegistration = _window.Commands.Register(entry.Command, entry.Execute, entry.CanExecute);
    }

    // ── Settings mutations ────────────────────────────────────────────

    public void SetCommandBinding(string commandId, IReadOnlyList<string> sequences)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        if (!_commands.TryGetValue(commandId, out var commandEntry))
            throw new InvalidOperationException($"Command '{commandId}' is not registered.");

        var normalized = ValidateSequencesOrThrow(commandId, sequences, commandEntry.Descriptor.AllowSpaceKey);
        _section.Update(settings =>
        {
            settings.Commands ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
            settings.Commands[commandId] = [.. normalized];
        });
    }

    public bool ResetCommandBinding(string commandId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        var removed = false;
        _section.Update(settings =>
        {
            if (settings.Commands is not null)
                removed = settings.Commands.Remove(commandId);
        });
        return removed;
    }

    public void SetInteractionBinding(string actionId, IReadOnlyList<string> gestures)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionId);
        if (!_interactions.ContainsKey(actionId))
            throw new InvalidOperationException($"Interaction '{actionId}' is not registered.");

        var normalized = ValidateGesturesOrThrow(actionId, gestures);
        _section.Update(settings =>
        {
            settings.Interactions ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
            settings.Interactions[actionId] = [.. normalized];
        });
    }

    public bool ResetInteractionBinding(string actionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionId);
        var removed = false;
        _section.Update(settings =>
        {
            if (settings.Interactions is not null)
                removed = settings.Interactions.Remove(actionId);
        });
        return removed;
    }

    /// <summary>Clears every user override for commands and interactions, restoring all defaults.</summary>
    public void ResetAllOverrides()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _section.Update(settings =>
        {
            settings.Commands ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
            settings.Interactions ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
            settings.Commands.Clear();
            settings.Interactions.Clear();
        });
    }

    // ── Queries ───────────────────────────────────────────────────────

    public IReadOnlyList<CommandBindingInfo> GetCommandBindings()
    {
        List<CommandBindingInfo> result = [];
        foreach (var entry in _commandOrder)
        {
            if (!_commandStates.TryGetValue(entry.Descriptor.Id, out var state))
                continue;

            result.Add(new CommandBindingInfo(
                entry.Descriptor.Id,
                entry.Descriptor.Title,
                entry.Descriptor.Description,
                entry.Descriptor.Category,
                entry.Descriptor.Order,
                entry.Descriptor.IsHost,
                entry.Descriptor.OwnerPluginId,
                [.. entry.Descriptor.DefaultKeys],
                [.. state.ConfiguredStrings],
                [.. state.EffectiveStrings],
                state.IsOverridden,
                state.IsDisabled,
                [.. state.ConflictWith],
                entry.Descriptor.AllowSpaceKey));
        }

        return result;
    }

    public IReadOnlyList<InteractionBindingInfo> GetInteractionBindings() => GetInteractionBindingsCore(null);

    public IReadOnlyList<InteractionBindingInfo> GetInteractionBindings(string contextId) =>
        GetInteractionBindingsCore(contextId);

    private IReadOnlyList<InteractionBindingInfo> GetInteractionBindingsCore(string? contextId)
    {
        List<InteractionBindingInfo> result = [];
        foreach (var entry in _interactionOrder)
        {
            if (contextId is not null && !string.Equals(entry.Descriptor.Context, contextId, StringComparison.Ordinal))
                continue;
            if (!_interactionStates.TryGetValue(entry.Descriptor.Id, out var state))
                continue;

            result.Add(new InteractionBindingInfo(
                entry.Descriptor.Id,
                entry.Descriptor.Context,
                entry.Descriptor.Title,
                entry.Descriptor.Description,
                entry.Descriptor.Category,
                entry.Descriptor.Order,
                entry.Descriptor.IsHost,
                entry.Descriptor.OwnerPluginId,
                [.. entry.Descriptor.DefaultGestures],
                [.. state.ConfiguredStrings],
                [.. state.EffectiveStrings],
                state.IsOverridden,
                state.IsDisabled,
                [.. state.ConflictWith]));
        }

        return result;
    }

    public bool TryMatchInteraction(
        string contextId,
        InteractionTrigger trigger,
        ModifierKeys modifiers,
        IReadOnlyCollection<Key> heldKeys,
        out InteractionMatch match)
    {
        match = null!;
        heldKeys ??= Array.Empty<Key>();

        InteractionCandidate? best = null;
        foreach (var candidate in _interactionCandidates)
        {
            if (!string.Equals(candidate.Entry.Descriptor.Context, contextId, StringComparison.Ordinal))
                continue;
            if (candidate.Gesture.Trigger != trigger)
                continue;
            if (!candidate.Gesture.KeyConditionMatches(modifiers, heldKeys))
                continue;

            if (best is null || IsBetterMatch(candidate, best))
                best = candidate;
        }

        if (best is null)
            return false;

        match = new InteractionMatch(best.Entry.Descriptor.Id, best.Entry.Descriptor.Context, best.Gesture);
        return true;
    }

    /// <summary>Whether any effective pointer/hold interaction in <paramref name="contextId"/> uses <paramref name="key"/> as a held auxiliary key.</summary>
    public bool IsHoldKeyUsed(string contextId, Key key)
    {
        foreach (var candidate in _interactionCandidates)
        {
            if (string.Equals(candidate.Entry.Descriptor.Context, contextId, StringComparison.Ordinal) &&
                candidate.Gesture.Trigger != InteractionTrigger.KeyPress &&
                candidate.Gesture.HoldKey == key)
            {
                return true;
            }
        }

        return false;
    }

    public bool TryMatchKeyPress(
        string contextId,
        Key key,
        ModifierKeys modifiers,
        out InteractionMatch match)
    {
        match = null!;
        foreach (var candidate in _interactionCandidates)
        {
            if (!string.Equals(candidate.Entry.Descriptor.Context, contextId, StringComparison.Ordinal))
                continue;
            if (!candidate.Gesture.KeyPressMatches(key, modifiers))
                continue;

            match = new InteractionMatch(candidate.Entry.Descriptor.Id, candidate.Entry.Descriptor.Context, candidate.Gesture);
            return true;
        }

        return false;
    }

    public bool IsPointerConditionActive(
        string contextId,
        string actionId,
        ModifierKeys modifiers,
        IReadOnlyCollection<Key> heldKeys)
    {
        heldKeys ??= Array.Empty<Key>();
        if (!_interactionStates.TryGetValue(actionId, out var state))
            return false;
        if (!string.Equals(state.Entry.Descriptor.Context, contextId, StringComparison.Ordinal))
            return false;

        foreach (var candidate in state.EffectiveCandidates)
        {
            if (!candidate.Gesture.HasPointerTrigger)
                continue;
            if (candidate.Gesture.KeyConditionMatches(modifiers, heldKeys))
                return true;
        }

        return false;
    }

    public IReadOnlyList<string> GetCommandBindings(string commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId) || !_commandStates.TryGetValue(commandId, out var state))
            return [];
        return [.. state.EffectiveStrings];
    }

    /// <summary>Returns the MewUI command registered for <paramref name="commandId"/>, or null.</summary>
    public Command? FindCommand(string commandId) =>
        !string.IsNullOrWhiteSpace(commandId) && _commands.TryGetValue(commandId, out var entry)
            ? entry.Command
            : null;

    public string? GetCommandShortcutText(string commandId)
    {
        var keys = GetCommandBindings(commandId);
        return keys.Count == 0 ? null : FormatCommandShortcut(keys[0]);
    }

    /// <summary>Conflicts that assigning <paramref name="sequences"/> to <paramref name="commandId"/> would create.</summary>
    public IReadOnlyList<string> CheckCommandConflicts(string commandId, IReadOnlyList<string> sequences)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_commands.TryGetValue(commandId, out var commandEntry))
            throw new InvalidOperationException($"Command '{commandId}' is not registered.");

        var normalized = ValidateSequencesOrThrow(commandId, sequences, commandEntry.Descriptor.AllowSpaceKey);
        var states = ResolveCommands(commandId, normalized);
        return states.TryGetValue(commandId, out var state) ? [.. state.ConflictWith] : [];
    }

    /// <summary>Conflicts that assigning <paramref name="gestures"/> to <paramref name="actionId"/> would create.</summary>
    public IReadOnlyList<string> CheckInteractionConflicts(string actionId, IReadOnlyList<string> gestures)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_interactions.ContainsKey(actionId))
            throw new InvalidOperationException($"Interaction '{actionId}' is not registered.");

        var normalized = ValidateGesturesOrThrow(actionId, gestures);
        var states = ResolveInteractions(actionId, normalized);
        return states.TryGetValue(actionId, out var state) ? [.. state.ConflictWith] : [];
    }

    // ── Validation / display helpers ──────────────────────────────────

    public static bool TryValidateCommandShortcut(
        string? text,
        out string portable,
        out string error,
        bool allowSpaceKey = false)
    {
        if (!TryParseCommandSequence(text, allowSpaceKey, out _, out portable, out error))
        {
            portable = string.Empty;
            return false;
        }

        return true;
    }

    public static bool TryValidateInteractionGesture(string? text, out string portable, out string error)
    {
        if (!InteractionGesture.TryParse(text, out var gesture))
        {
            portable = string.Empty;
            error = string.IsNullOrWhiteSpace(text)
                ? I18n.T("input.error.emptyGesture", "Interaction gesture cannot be empty.")
                : I18n.T("input.error.invalidGesture", "Cannot parse interaction gesture: {0}", text);
            return false;
        }

        portable = gesture.ToString();
        error = string.Empty;
        return true;
    }

    public static string FormatCommandShortcut(string portable) =>
        KeySequence.TryParse(portable, out var sequence) ? sequence.ToDisplayString() : portable;

    public static string FormatInteractionGesture(string portable) =>
        InteractionGesture.TryParse(portable, out var gesture) ? gesture.ToDisplayString() : portable;

    // ── Resolution ────────────────────────────────────────────────────

    private void OnSettingsChanged(object? sender, EventArgs e) => RebuildAndNotify();

    private void RebuildAndNotify()
    {
        if (_disposed)
            return;

        try
        {
            _commandStates = ResolveCommands(null, null);
            _interactionStates = ResolveInteractions(null, null);
            _interactionCandidates = BuildInteractionCandidates(_interactionStates);
            SyncInputMap();
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to resolve input bindings: {ex.Message}", ex);
        }

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        if (Changed is not { } handlers)
            return;

        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                _log?.Error($"An input binding listener failed: {ex.Message}", ex);
            }
        }
    }

    private void SyncInputMap()
    {
        var window = _window;
        if (window is null)
            return;

        var map = window.InputMap;
        foreach (var command in _mappedCommands)
            map.Unmap(command);
        _mappedCommands.Clear();

        foreach (var entry in _commandOrder)
        {
            if (!_commandStates.TryGetValue(entry.Descriptor.Id, out var state))
                continue;
            if (state.EffectiveCandidates.Count == 0)
                continue;

            var sequences = state.EffectiveCandidates.Select(candidate => candidate.Original).ToArray();
            var alternatives = sequences.Length > 1 ? sequences[1..] : [];
            map.Map(entry.Command, sequences[0], alternatives);
            _mappedCommands.Add(entry.Command);
        }
    }

    private Dictionary<string, CommandState> ResolveCommands(string? hypotheticalId, List<string>? hypotheticalSequences)
    {
        var overrides = SnapshotMap(_section.Value.Commands);
        Dictionary<string, CommandState> states = new(StringComparer.Ordinal);
        var allCandidates = new List<CommandCandidate>();

        foreach (var entry in _commandOrder)
        {
            var id = entry.Descriptor.Id;
            var hasOverride = hypotheticalId is not null && string.Equals(hypotheticalId, id, StringComparison.Ordinal)
                ? true
                : overrides.ContainsKey(id);

            List<string>? rawOverride = null;
            if (hypotheticalId is not null && string.Equals(hypotheticalId, id, StringComparison.Ordinal))
                rawOverride = hypotheticalSequences is null ? [] : [.. hypotheticalSequences];
            else if (overrides.TryGetValue(id, out var stored))
                rawOverride = stored;

            var state = new CommandState(entry);
            var usedOverride = false;
            var candidates = new List<CommandCandidate>();

            if (hasOverride)
            {
                state.IsOverridden = true;
                var raw = rawOverride ?? [];
                if (raw.Count == 0)
                {
                    state.IsDisabled = true;
                    usedOverride = true;
                }
                else
                {
                    foreach (var value in raw)
                    {
                        if (TryParseCommandSequence(value, entry.Descriptor.AllowSpaceKey, out var sequence, out var canonical, out var error))
                        {
                            AddCommandCandidate(candidates, entry, canonical, sequence, tier: 0);
                        }
                        else
                        {
                            _log?.Warn($"Ignoring invalid shortcut override '{value}' for command '{id}': {error}");
                        }
                    }

                    if (candidates.Count > 0)
                    {
                        usedOverride = true;
                    }
                    else
                    {
                        _log?.Warn($"Shortcut override for command '{id}' has no valid entries; using the default.");
                    }
                }
            }

            if (!usedOverride)
            {
                var tier = entry.Descriptor.IsHost ? 1 : 2;
                foreach (var value in entry.Descriptor.DefaultKeys)
                {
                    if (TryParseCommandSequence(value, entry.Descriptor.AllowSpaceKey, out var sequence, out var canonical, out var error))
                        AddCommandCandidate(candidates, entry, canonical, sequence, tier);
                    else
                        _log?.Warn($"Ignoring invalid default shortcut '{value}' for command '{id}': {error}");
                }
                state.ConfiguredStrings.AddRange(candidates.Select(candidate => candidate.Portable));
            }
            else
            {
                state.ConfiguredStrings.AddRange(candidates.Select(candidate => candidate.Portable));
            }

            state.AllCandidates = candidates;
            states[id] = state;
            allCandidates.AddRange(candidates);
        }

        // Resolve conflicts across commands (exact or prefix shadowing). Priority: user override >
        // host default > plugin default, then registration order.
        foreach (var candidate in allCandidates)
        {
            foreach (var other in allCandidates)
            {
                if (ReferenceEquals(candidate, other) ||
                    ReferenceEquals(candidate.Entry, other.Entry))
                {
                    continue;
                }

                if (!SequencesOverlap(candidate.Normalized, other.Normalized))
                    continue;

                states[candidate.Entry.Descriptor.Id].ConflictWith.Add(other.Entry.Descriptor.Id);
                states[other.Entry.Descriptor.Id].ConflictWith.Add(candidate.Entry.Descriptor.Id);

                if (ComparePriority(other, candidate) < 0)
                    candidate.Shadowed = true;
            }
        }

        // Within one command a shorter sequence shadows a longer sequence starting with it; MewUI
        // always runs the single stroke first, so the longer alternative would be unreachable.
        foreach (var state in states.Values)
        {
            var candidates = state.AllCandidates;
            for (var i = 0; i < candidates.Count; i++)
            {
                for (var j = 0; j < candidates.Count; j++)
                {
                    if (i == j)
                        continue;
                    var shorter = candidates[i];
                    var longer = candidates[j];
                    if (shorter.Normalized.Length >= longer.Normalized.Length)
                        continue;
                    if (longer.Normalized.StartsWith(shorter.Normalized))
                    {
                        longer.Shadowed = true;
                        _log?.Warn(
                            $"Shortcut '{longer.Portable}' of command '{state.Entry.Descriptor.Id}' is shadowed " +
                            $"by '{shorter.Portable}' of the same command.");
                    }
                }
            }

            foreach (var conflict in state.ConflictWith)
                _ = conflict; // keep list in declaration order for now
            state.ConflictWith = state.ConflictWith
                .Where(id => !string.Equals(id, state.Entry.Descriptor.Id, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var candidate in candidates)
            {
                if (!candidate.Shadowed)
                {
                    state.EffectiveCandidates.Add(candidate);
                    state.EffectiveStrings.Add(candidate.Portable);
                }
            }

            foreach (var conflict in state.ConflictWith)
            {
                _log?.Warn(
                    $"Shortcut conflict for command '{state.Entry.Descriptor.Id}': overlaps with '{conflict}'.");
            }
        }

        return states;
    }

    private static void AddCommandCandidate(
        List<CommandCandidate> candidates,
        CommandEntry entry,
        string portable,
        KeySequence sequence,
        int tier)
    {
        var normalized = NormalizeSequence(sequence);
        foreach (var existing in candidates)
        {
            if (existing.Normalized.Equals(normalized))
                return;
        }

        candidates.Add(new CommandCandidate(entry, portable, sequence, normalized, tier));
    }

    private Dictionary<string, InteractionState> ResolveInteractions(string? hypotheticalId, List<string>? hypotheticalGestures)
    {
        var overrides = SnapshotMap(_section.Value.Interactions);
        Dictionary<string, InteractionState> states = new(StringComparer.Ordinal);
        var allCandidates = new List<InteractionCandidate>();

        foreach (var entry in _interactionOrder)
        {
            var id = entry.Descriptor.Id;
            var hasOverride = hypotheticalId is not null && string.Equals(hypotheticalId, id, StringComparison.Ordinal)
                ? true
                : overrides.ContainsKey(id);

            List<string>? rawOverride = null;
            if (hypotheticalId is not null && string.Equals(hypotheticalId, id, StringComparison.Ordinal))
                rawOverride = hypotheticalGestures is null ? [] : [.. hypotheticalGestures];
            else if (overrides.TryGetValue(id, out var stored))
                rawOverride = stored;

            var state = new InteractionState(entry);
            var usedOverride = false;
            var candidates = new List<InteractionCandidate>();

            if (hasOverride)
            {
                state.IsOverridden = true;
                var raw = rawOverride ?? [];
                if (raw.Count == 0)
                {
                    state.IsDisabled = true;
                    usedOverride = true;
                }
                else
                {
                    foreach (var value in raw)
                    {
                        if (TryParseInteractionGesture(value, out var gesture, out var canonical, out var error))
                        {
                            AddInteractionCandidate(candidates, entry, canonical, gesture, tier: 0);
                        }
                        else
                        {
                            _log?.Warn($"Ignoring invalid interaction override '{value}' for action '{id}': {error}");
                        }
                    }

                    if (candidates.Count > 0)
                        usedOverride = true;
                    else
                        _log?.Warn($"Interaction override for action '{id}' has no valid entries; using the default.");
                }
            }

            if (!usedOverride)
            {
                var tier = entry.Descriptor.IsHost ? 1 : 2;
                foreach (var value in entry.Descriptor.DefaultGestures)
                {
                    if (TryParseInteractionGesture(value, out var gesture, out var canonical, out var error))
                        AddInteractionCandidate(candidates, entry, canonical, gesture, tier);
                    else
                        _log?.Warn($"Ignoring invalid default gesture '{value}' for action '{id}': {error}");
                }
            }

            state.ConfiguredStrings.AddRange(candidates.Select(candidate => candidate.Portable));
            state.AllCandidates = candidates;
            states[id] = state;
            allCandidates.AddRange(candidates);
        }

        foreach (var candidate in allCandidates)
        {
            foreach (var other in allCandidates)
            {
                if (ReferenceEquals(candidate, other) ||
                    ReferenceEquals(candidate.Entry, other.Entry) ||
                    !string.Equals(candidate.Entry.Descriptor.Context, other.Entry.Descriptor.Context, StringComparison.Ordinal) ||
                    !candidate.Gesture.HasSameCondition(other.Gesture))
                {
                    continue;
                }

                states[candidate.Entry.Descriptor.Id].ConflictWith.Add(other.Entry.Descriptor.Id);
                states[other.Entry.Descriptor.Id].ConflictWith.Add(candidate.Entry.Descriptor.Id);

                if (ComparePriority(other, candidate) < 0)
                    candidate.Shadowed = true;
            }
        }

        foreach (var state in states.Values)
        {
            state.ConflictWith = state.ConflictWith
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var candidate in state.AllCandidates)
            {
                if (!candidate.Shadowed)
                {
                    state.EffectiveCandidates.Add(candidate);
                    state.EffectiveStrings.Add(candidate.Portable);
                }
            }

            foreach (var conflict in state.ConflictWith)
            {
                _log?.Warn(
                    $"Interaction conflict for action '{state.Entry.Descriptor.Id}': overlaps with '{conflict}'.");
            }
        }

        return states;
    }

    private static void AddInteractionCandidate(
        List<InteractionCandidate> candidates,
        InteractionEntry entry,
        string portable,
        InteractionGesture gesture,
        int tier)
    {
        foreach (var existing in candidates)
        {
            if (existing.Gesture.HasSameCondition(gesture))
                return;
        }

        candidates.Add(new InteractionCandidate(entry, portable, gesture, tier, candidates.Count));
    }

    private static List<InteractionCandidate> BuildInteractionCandidates(Dictionary<string, InteractionState> states)
    {
        List<InteractionCandidate> result = [];
        foreach (var entry in states.Values.OrderBy(state => state.Entry.RegistrationIndex))
            result.AddRange(entry.EffectiveCandidates);
        return result;
    }

    private static bool IsBetterMatch(InteractionCandidate candidate, InteractionCandidate current)
    {
        var specificity = candidate.Gesture.Specificity.CompareTo(current.Gesture.Specificity);
        if (specificity != 0)
            return specificity > 0;

        var registration = candidate.Entry.RegistrationIndex.CompareTo(current.Entry.RegistrationIndex);
        if (registration != 0)
            return registration < 0;

        return candidate.OrderInAction < current.OrderInAction;
    }

    private static int ComparePriority(CommandCandidate candidate, CommandCandidate other)
    {
        var tier = candidate.Tier.CompareTo(other.Tier);
        if (tier != 0)
            return tier;
        return candidate.Entry.RegistrationIndex.CompareTo(other.Entry.RegistrationIndex);
    }

    private static int ComparePriority(InteractionCandidate candidate, InteractionCandidate other)
    {
        var tier = candidate.Tier.CompareTo(other.Tier);
        if (tier != 0)
            return tier;
        var registration = candidate.Entry.RegistrationIndex.CompareTo(other.Entry.RegistrationIndex);
        if (registration != 0)
            return registration;
        return candidate.OrderInAction.CompareTo(other.OrderInAction);
    }

    private static bool SequencesOverlap(ResolvedSequence left, ResolvedSequence right) =>
        left.StartsWith(right) || right.StartsWith(left);

    private static ResolvedSequence NormalizeSequence(KeySequence sequence)
    {
        var strokes = sequence.Strokes;
        var result = new ResolvedStroke[strokes.Length];
        for (var i = 0; i < strokes.Length; i++)
        {
            var stroke = strokes[i];
            result[i] = new ResolvedStroke(stroke.Key, ResolveModifiers(stroke.Modifiers));
        }

        return new ResolvedSequence(result);
    }

    private static ModifierKeys ResolveModifiers(ModifierKeys modifiers)
    {
        var result = modifiers & RealModifiers;
        if ((modifiers & ModifierKeys.Primary) != 0)
            result |= PlatformConventions.Current.PrimaryModifier & RealModifiers;
        return result;
    }

    private static List<string> ValidateDefaults(string commandId, IReadOnlyList<string> defaults, bool allowSpaceKey)
    {
        List<string> result = [];
        foreach (var value in defaults)
        {
            if (!TryParseCommandSequence(value, allowSpaceKey, out _, out var canonical, out var error))
                throw new InvalidOperationException($"Command '{commandId}' has an invalid default shortcut '{value}': {error}");
            result.Add(canonical);
        }

        return result;
    }

    private static List<string> ValidateInteractionDefaults(string actionId, IReadOnlyList<string> defaults)
    {
        List<string> result = [];
        foreach (var value in defaults)
        {
            if (!TryParseInteractionGesture(value, out _, out var canonical, out var error))
                throw new InvalidOperationException($"Interaction '{actionId}' has an invalid default gesture '{value}': {error}");
            result.Add(canonical);
        }

        return result;
    }

    private static List<string> ValidateSequencesOrThrow(string commandId, IReadOnlyList<string> sequences, bool allowSpaceKey)
    {
        ArgumentNullException.ThrowIfNull(sequences);
        List<string> result = [];
        foreach (var value in sequences)
        {
            if (!TryParseCommandSequence(value, allowSpaceKey, out _, out var canonical, out var error))
                throw new ArgumentException($"Invalid shortcut for command '{commandId}': {error}", nameof(sequences));
            result.Add(canonical);
        }

        return result;
    }

    private static List<string> ValidateGesturesOrThrow(string actionId, IReadOnlyList<string> gestures)
    {
        ArgumentNullException.ThrowIfNull(gestures);
        List<string> result = [];
        foreach (var value in gestures)
        {
            if (!TryParseInteractionGesture(value, out _, out var canonical, out var error))
                throw new ArgumentException($"Invalid interaction gesture for action '{actionId}': {error}", nameof(gestures));
            result.Add(canonical);
        }

        return result;
    }

    private static bool TryParseCommandSequence(
        string? text,
        bool allowSpaceKey,
        out KeySequence sequence,
        out string canonical,
        out string error)
    {
        sequence = default;
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = I18n.T("input.error.emptyShortcut", "Shortcut cannot be empty.");
            return false;
        }

        if (!KeySequence.TryParse(text, out sequence) || sequence.Length == 0)
        {
            error = I18n.T("input.error.invalidShortcut", "Cannot parse shortcut: {0}", text);
            return false;
        }

        var primary = PlatformConventions.Current.PrimaryModifier & RealModifiers;
        var spaceAllowed = allowSpaceKey && sequence.Length == 1 &&
                           sequence.Strokes[0].Key == Key.Space &&
                           ResolveModifiers(sequence.Strokes[0].Modifiers) == ModifierKeys.None;
        foreach (var stroke in sequence.Strokes)
        {
            var resolved = ResolveModifiers(stroke.Modifiers);
            var isFunctionKey = stroke.Key is >= Key.F1 and <= Key.F24;
            var hasNonShiftModifier = (resolved & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Meta)) != 0;
            if (!hasNonShiftModifier && !isFunctionKey && !(spaceAllowed && stroke.Key == Key.Space))
            {
                error = I18n.T("input.error.shortcutRequiresModifier", "Shortcuts must include Ctrl, Alt, or Win, or use F1–F24.");
                return false;
            }

            var reservedEdit =
                resolved == primary && stroke.Key is Key.X or Key.C or Key.V or Key.A or Key.Z or Key.Y;
            var reservedRedo = resolved == (primary | ModifierKeys.Shift) && stroke.Key == Key.Z;
            if (reservedEdit || reservedRedo)
            {
                error = I18n.T("input.error.reservedShortcut", "This shortcut is reserved for text editing and cannot be bound to an application command.");
                return false;
            }
        }

        canonical = sequence.ToString();
        error = string.Empty;
        return true;
    }

    private static bool TryParseInteractionGesture(
        string? text,
        out InteractionGesture gesture,
        out string canonical,
        out string error)
    {
        if (!InteractionGesture.TryParse(text, out gesture))
        {
            canonical = string.Empty;
            error = string.IsNullOrWhiteSpace(text)
                ? I18n.T("input.error.emptyGesture", "Interaction gesture cannot be empty.")
                : I18n.T("input.error.invalidGesture", "Cannot parse interaction gesture: {0}", text);
            return false;
        }

        canonical = gesture.ToString();
        error = string.Empty;
        return true;
    }

    private static Dictionary<string, List<string>> SnapshotMap(Dictionary<string, List<string>>? map)
    {
        Dictionary<string, List<string>> result = new(StringComparer.Ordinal);
        if (map is null)
            return result;
        foreach (var pair in map)
            result[pair.Key] = pair.Value is null ? [] : [.. pair.Value];
        return result;
    }

    // ── Internal models ───────────────────────────────────────────────

    private sealed record CommandDescriptor(
        string Id,
        string Title,
        string? Description,
        string Category,
        int Order,
        IReadOnlyList<string> DefaultKeys,
        bool IsHost,
        string? OwnerPluginId,
        bool AllowSpaceKey);

    private sealed record InteractionDescriptor(
        string Id,
        string Title,
        string? Description,
        string Category,
        string Context,
        int Order,
        IReadOnlyList<string> DefaultGestures,
        bool IsHost,
        string? OwnerPluginId);

    private sealed class CommandEntry
    {
        public required CommandDescriptor Descriptor { get; init; }
        public required Command Command { get; init; }
        public required Action Execute { get; init; }
        public Func<bool>? CanExecute { get; init; }
        public int RegistrationIndex { get; init; }
        public CommandRegistration? HandlerRegistration { get; set; }
    }

    private sealed class InteractionEntry
    {
        public required InteractionDescriptor Descriptor { get; init; }
        public int RegistrationIndex { get; init; }
    }

    private sealed class CommandState(CommandEntry entry)
    {
        public CommandEntry Entry { get; } = entry;
        public List<CommandCandidate> AllCandidates { get; set; } = [];
        public List<CommandCandidate> EffectiveCandidates { get; } = [];
        public List<string> ConfiguredStrings { get; } = [];
        public List<string> EffectiveStrings { get; } = [];
        public List<string> ConflictWith { get; set; } = [];
        public bool IsOverridden { get; set; }
        public bool IsDisabled { get; set; }
    }

    private sealed class InteractionState(InteractionEntry entry)
    {
        public InteractionEntry Entry { get; } = entry;
        public List<InteractionCandidate> AllCandidates { get; set; } = [];
        public List<InteractionCandidate> EffectiveCandidates { get; } = [];
        public List<string> ConfiguredStrings { get; } = [];
        public List<string> EffectiveStrings { get; } = [];
        public List<string> ConflictWith { get; set; } = [];
        public bool IsOverridden { get; set; }
        public bool IsDisabled { get; set; }
    }

    private sealed class CommandCandidate(
        CommandEntry entry,
        string portable,
        KeySequence original,
        ResolvedSequence normalized,
        int tier)
    {
        public CommandEntry Entry { get; } = entry;
        public string Portable { get; } = portable;
        public KeySequence Original { get; } = original;
        public ResolvedSequence Normalized { get; } = normalized;
        public int Tier { get; } = tier;
        public bool Shadowed { get; set; }
    }

    private sealed class InteractionCandidate(
        InteractionEntry entry,
        string portable,
        InteractionGesture gesture,
        int tier,
        int orderInAction)
    {
        public InteractionEntry Entry { get; } = entry;
        public string Portable { get; } = portable;
        public InteractionGesture Gesture { get; } = gesture;
        public int Tier { get; } = tier;
        public int OrderInAction { get; } = orderInAction;
        public bool Shadowed { get; set; }
    }

    private readonly record struct ResolvedStroke(Key Key, ModifierKeys Modifiers);

    private readonly struct ResolvedSequence(ResolvedStroke[] strokes) : IEquatable<ResolvedSequence>
    {
        private readonly ResolvedStroke[] _strokes = strokes;

        public int Length => _strokes.Length;

        public bool StartsWith(ResolvedSequence other)
        {
            if (other.Length > Length)
                return false;
            for (var i = 0; i < other.Length; i++)
            {
                if (!_strokes[i].Equals(other._strokes[i]))
                    return false;
            }

            return true;
        }

        public bool Equals(ResolvedSequence other)
        {
            if (other.Length != Length)
                return false;
            for (var i = 0; i < Length; i++)
            {
                if (!_strokes[i].Equals(other._strokes[i]))
                    return false;
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is ResolvedSequence other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var stroke in _strokes)
                hash.Add(stroke);
            return hash.ToHashCode();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _section.Changed -= OnSettingsChanged;

        if (_commandPoint is not null)
        {
            _commandPoint.Added -= OnCommandAdded;
            _commandPoint.Removed -= OnCommandRemoved;
        }

        if (_interactionPoint is not null)
        {
            _interactionPoint.Added -= OnInteractionAdded;
            _interactionPoint.Removed -= OnInteractionRemoved;
        }

        DetachWindow();
        _commands.Clear();
        _interactions.Clear();
        _commandOrder.Clear();
        _interactionOrder.Clear();
        _pluginCommands.Clear();
        _pluginInteractions.Clear();
        _commandStates.Clear();
        _interactionStates.Clear();
        _interactionCandidates.Clear();
        _section.Dispose();
        Changed = null;
    }
}
