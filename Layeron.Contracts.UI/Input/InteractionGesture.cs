using System.Text;
using Aprillz.MewUI;
using Aprillz.MewUI.Platform;
using Layeron.Localization;

namespace Layeron.Contracts.UI;

/// <summary>What pointer event drives an interaction binding.</summary>
public enum InteractionTrigger
{
    /// <summary>A modifier or held key alone, with no pointer trigger (hover/auxiliary state).</summary>
    Hold = 0,
    Wheel = 1,
    LeftButton = 2,
    RightButton = 3,
    MiddleButton = 4,

    /// <summary>A discrete key press (optionally with modifiers), e.g. PageUp / PageDown slice stepping.</summary>
    KeyPress = 5,
}

/// <summary>
/// A configurable interaction condition: modifier keys + optional held auxiliary key + pointer trigger.
/// Command shortcuts stay on MewUI's <see cref="KeySequence"/> model; interactions describe the keys held
/// while a pointer gesture is performed (e.g. <c>Shift+Wheel</c> or <c>Primary+LeftButton</c>).
/// </summary>
public readonly record struct InteractionGesture
{
    private const ModifierKeys RealModifiers = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift | ModifierKeys.Meta;

    public InteractionGesture(ModifierKeys modifiers = ModifierKeys.None, Key holdKey = Key.None, InteractionTrigger trigger = InteractionTrigger.Hold)
    {
        if (trigger == InteractionTrigger.KeyPress && holdKey == Key.None)
            throw new ArgumentException("A key-press interaction must name a key.", nameof(holdKey));
        if (trigger == InteractionTrigger.Hold && modifiers == ModifierKeys.None && holdKey == Key.None)
            throw new ArgumentException("An interaction gesture must name a modifier, a held key or a pointer trigger.", nameof(trigger));

        Modifiers = modifiers;
        HoldKey = holdKey;
        Trigger = trigger;
    }

    /// <summary>Modifiers as written in the portable form (may contain <see cref="ModifierKeys.Primary"/>).</summary>
    public ModifierKeys Modifiers { get; init; }

    /// <summary>Optional non-modifier auxiliary key held with the gesture (e.g. Space).</summary>
    public Key HoldKey { get; init; }

    public InteractionTrigger Trigger { get; init; }

    /// <summary>Modifiers with <see cref="ModifierKeys.Primary"/> resolved for the current platform.</summary>
    public ModifierKeys ResolvedModifiers
    {
        get
        {
            var modifiers = Modifiers & RealModifiers;
            if ((Modifiers & ModifierKeys.Primary) != 0)
                modifiers |= PlatformConventions.Current.PrimaryModifier & RealModifiers;
            return modifiers;
        }
    }

    /// <summary>How many keys (modifiers + auxiliary key) the condition requires; higher wins.</summary>
    public int Specificity => CountBits(ResolvedModifiers) + (HoldKey == Key.None ? 0 : 1);

    /// <summary>Whether this gesture requires a pointer trigger (Wheel or a mouse button).</summary>
    public bool HasPointerTrigger => Trigger is InteractionTrigger.Wheel or InteractionTrigger.LeftButton
        or InteractionTrigger.RightButton or InteractionTrigger.MiddleButton;

    /// <summary>Whether this gesture is a discrete key press rather than a held state or pointer gesture.</summary>
    public bool IsKeyboardTrigger => Trigger == InteractionTrigger.KeyPress;

    /// <summary>Whether a key event with the given key and modifiers triggers this key-press binding.</summary>
    public bool KeyPressMatches(Key key, ModifierKeys currentModifiers) =>
        Trigger == InteractionTrigger.KeyPress &&
        HoldKey == key &&
        ResolvedModifiers == (currentModifiers & RealModifiers);

    private static int CountBits(ModifierKeys modifiers)
    {
        var count = 0;
        if ((modifiers & ModifierKeys.Control) != 0) count++;
        if ((modifiers & ModifierKeys.Alt) != 0) count++;
        if ((modifiers & ModifierKeys.Shift) != 0) count++;
        if ((modifiers & ModifierKeys.Meta) != 0) count++;
        return count;
    }

    /// <summary>
    /// Whether the modifier/hold-key part of the gesture is satisfied by the current keyboard state.
    /// Pointer trigger and whether a button is pressed are checked separately by the caller.
    /// </summary>
    public bool KeyConditionMatches(ModifierKeys currentModifiers, IReadOnlyCollection<Key> heldKeys)
    {
        var required = ResolvedModifiers;
        var current = currentModifiers & RealModifiers;
        if ((required & current) != required)
            return false;

        if (HoldKey != Key.None && !ContainsKey(heldKeys, HoldKey))
            return false;

        return true;
    }

    private static bool ContainsKey(IReadOnlyCollection<Key> keys, Key key)
    {
        if (keys is IReadOnlySet<Key> set)
            return set.Contains(key);
        foreach (var candidate in keys)
        {
            if (candidate == key)
                return true;
        }
        return false;
    }

    /// <summary>Identity for conflict/specificity comparisons; Primary is resolved first.</summary>
    public bool HasSameCondition(InteractionGesture other) =>
        Trigger == other.Trigger &&
        HoldKey == other.HoldKey &&
        ResolvedModifiers == other.ResolvedModifiers;

    /// <summary>Parses the portable form: modifiers, optional held key and optional trigger joined by '+'.</summary>
    public static bool TryParse(string? text, out InteractionGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var modifiers = ModifierKeys.None;
        var holdKey = Key.None;
        var trigger = InteractionTrigger.Hold;
        var sawTrigger = false;
        var sawAnything = false;

        var tokens = text.Split('+');
        foreach (var raw in tokens)
        {
            var token = raw.Trim();
            if (token.Length == 0)
                return false;

            if (TryParseModifier(token, out var modifier))
            {
                modifiers |= modifier;
                sawAnything = true;
                continue;
            }

            if (TryParseTrigger(token, out var parsedTrigger))
            {
                if (sawTrigger)
                    return false;
                trigger = parsedTrigger;
                sawTrigger = true;
                sawAnything = true;
                continue;
            }

            if (holdKey != Key.None || !TryParseKey(token, out holdKey) || holdKey == Key.None)
                return false;
            sawAnything = true;
        }

        if (!sawAnything)
            return false;

        if (!sawTrigger)
        {
            // A bare key is a key press (PageDown, Space, ...); modifiers alone are a held state (Ctrl).
            trigger = holdKey != Key.None ? InteractionTrigger.KeyPress : InteractionTrigger.Hold;
        }

        if (trigger == InteractionTrigger.KeyPress && holdKey == Key.None)
            return false;
        if (trigger == InteractionTrigger.Hold && modifiers == ModifierKeys.None && holdKey == Key.None)
            return false;

        gesture = new InteractionGesture(modifiers, holdKey, trigger);
        return true;
    }

    public static InteractionGesture Parse(string text) =>
        TryParse(text, out var gesture) ? gesture : throw new FormatException($"'{text}' is not an interaction gesture.");

    /// <summary>Returns the portable form accepted by <see cref="TryParse"/>.</summary>
    public override string ToString()
    {
        var builder = new StringBuilder();
        AppendModifier(builder, Modifiers, ModifierKeys.Primary, "Primary");
        AppendModifier(builder, Modifiers, ModifierKeys.Control, "Ctrl");
        AppendModifier(builder, Modifiers, ModifierKeys.Alt, "Alt");
        AppendModifier(builder, Modifiers, ModifierKeys.Shift, "Shift");
        AppendModifier(builder, Modifiers, ModifierKeys.Meta, "Meta");
        if (HoldKey != Key.None)
            AppendToken(builder, KeyPortableName(HoldKey));
        if (Trigger == InteractionTrigger.Hold && HoldKey != Key.None)
            AppendToken(builder, "Hold");
        else if (HasPointerTrigger)
            AppendToken(builder, TriggerPortableName(Trigger));
        // A bare key already means KeyPress; modifiers alone already mean Hold.
        return builder.ToString();
    }

    /// <summary>Returns a localized, platform-appropriate display string such as <c>Ctrl + Left Button</c>.</summary>
    public string ToDisplayString() => ToDisplayString(I18n.Current);

    /// <summary>Returns a display string formatted with a specific localization service.</summary>
    public string ToDisplayString(LocalizationService localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        var modifiers = ResolvedModifiers;
        var parts = new List<string>(4);
        if ((modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((modifiers & ModifierKeys.Meta) != 0) parts.Add("Win");
        if (HoldKey != Key.None)
            parts.Add(KeyDisplayName(HoldKey, localizer));
        if (HasPointerTrigger)
            parts.Add(TriggerDisplayName(Trigger, localizer));

        if (parts.Count == 0)
            return localizer.T("gesture.unbound", "Unbound");

        var joined = string.Join(" + ", parts);
        return Trigger == InteractionTrigger.Hold
            ? localizer.T("gesture.holdPrefix", "Hold {0}", joined)
            : joined;
    }

    private static string TriggerPortableName(InteractionTrigger trigger) => trigger switch
    {
        InteractionTrigger.Wheel => "Wheel",
        InteractionTrigger.LeftButton => "LeftButton",
        InteractionTrigger.RightButton => "RightButton",
        InteractionTrigger.MiddleButton => "MiddleButton",
        _ => "Hold",
    };

    private static string TriggerDisplayName(InteractionTrigger trigger, LocalizationService localizer) => trigger switch
    {
        InteractionTrigger.Wheel => localizer.T("gesture.trigger.wheel", "Wheel"),
        InteractionTrigger.LeftButton => localizer.T("gesture.trigger.leftButton", "Left Button"),
        InteractionTrigger.RightButton => localizer.T("gesture.trigger.rightButton", "Right Button"),
        InteractionTrigger.MiddleButton => localizer.T("gesture.trigger.middleButton", "Middle Button"),
        _ => localizer.T("gesture.trigger.hold", "Hold"),
    };

    /// <summary>Localized display name of a single key for editors and previews.</summary>
    public static string FormatKeyName(Key key) => FormatKeyName(key, I18n.Current);

    /// <summary>Localized display name of a single key using a specific localization service.</summary>
    public static string FormatKeyName(Key key, LocalizationService localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return key == Key.None ? localizer.T("gesture.key.none", "None") : KeyDisplayName(key, localizer);
    }

    private static string KeyPortableName(Key key) => key switch
    {
        Key.D0 => "0",
        Key.D1 => "1",
        Key.D2 => "2",
        Key.D3 => "3",
        Key.D4 => "4",
        Key.D5 => "5",
        Key.D6 => "6",
        Key.D7 => "7",
        Key.D8 => "8",
        Key.D9 => "9",
        _ => key.ToString(),
    };

    private static string KeyDisplayName(Key key, LocalizationService localizer) => key switch
    {
        Key.Space => localizer.T("gesture.key.space", "Space"),
        Key.D0 => "0",
        Key.D1 => "1",
        Key.D2 => "2",
        Key.D3 => "3",
        Key.D4 => "4",
        Key.D5 => "5",
        Key.D6 => "6",
        Key.D7 => "7",
        Key.D8 => "8",
        Key.D9 => "9",
        Key.Backspace => "Backspace",
        Key.Delete => "Del",
        Key.Enter => "Enter",
        Key.Escape => "Esc",
        Key.Tab => "Tab",
        Key.Left => "Left",
        Key.Right => "Right",
        Key.Up => "Up",
        Key.Down => "Down",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PgUp",
        Key.PageDown => "PgDn",
        Key.ContextMenu => "Menu",
        Key.Add => "+",
        Key.Subtract => "-",
        Key.Multiply => "*",
        Key.Divide => "/",
        Key.Decimal => ".",
        _ => key.ToString(),
    };

    private static void AppendModifier(StringBuilder builder, ModifierKeys modifiers, ModifierKeys flag, string name)
    {
        if ((modifiers & flag) != 0)
            AppendToken(builder, name);
    }

    private static void AppendToken(StringBuilder builder, string token)
    {
        if (builder.Length > 0)
            builder.Append('+');
        builder.Append(token);
    }

    private static bool TryParseModifier(string token, out ModifierKeys modifier)
    {
        if (token.Equals("Primary", StringComparison.OrdinalIgnoreCase)) { modifier = ModifierKeys.Primary; return true; }
        if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || token.Equals("Control", StringComparison.OrdinalIgnoreCase)) { modifier = ModifierKeys.Control; return true; }
        if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase)) { modifier = ModifierKeys.Alt; return true; }
        if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase)) { modifier = ModifierKeys.Shift; return true; }
        if (token.Equals("Meta", StringComparison.OrdinalIgnoreCase) || token.Equals("Win", StringComparison.OrdinalIgnoreCase) || token.Equals("Cmd", StringComparison.OrdinalIgnoreCase)) { modifier = ModifierKeys.Meta; return true; }
        modifier = ModifierKeys.None;
        return false;
    }

    private static bool TryParseTrigger(string token, out InteractionTrigger trigger)
    {
        if (token.Equals("Wheel", StringComparison.OrdinalIgnoreCase)) { trigger = InteractionTrigger.Wheel; return true; }
        if (token.Equals("Left", StringComparison.OrdinalIgnoreCase) || token.Equals("LeftButton", StringComparison.OrdinalIgnoreCase)) { trigger = InteractionTrigger.LeftButton; return true; }
        if (token.Equals("Right", StringComparison.OrdinalIgnoreCase) || token.Equals("RightButton", StringComparison.OrdinalIgnoreCase)) { trigger = InteractionTrigger.RightButton; return true; }
        if (token.Equals("Middle", StringComparison.OrdinalIgnoreCase) || token.Equals("MiddleButton", StringComparison.OrdinalIgnoreCase)) { trigger = InteractionTrigger.MiddleButton; return true; }
        if (token.Equals("Hold", StringComparison.OrdinalIgnoreCase)) { trigger = InteractionTrigger.Hold; return true; }
        if (token.Equals("Press", StringComparison.OrdinalIgnoreCase) || token.Equals("KeyPress", StringComparison.OrdinalIgnoreCase)) { trigger = InteractionTrigger.KeyPress; return true; }
        trigger = InteractionTrigger.Hold;
        return false;
    }

    private static bool TryParseKey(string token, out Key key)
    {
        if (token.Length == 1)
        {
            var ch = token[0];
            if (ch >= '0' && ch <= '9')
            {
                key = (Key)((int)Key.D0 + (ch - '0'));
                return true;
            }
            if (ch >= 'A' && ch <= 'Z')
            {
                key = (Key)((int)Key.A + (ch - 'A'));
                return true;
            }
            if (ch >= 'a' && ch <= 'z')
            {
                key = (Key)((int)Key.A + (ch - 'a'));
                return true;
            }
        }

        if (Enum.TryParse<Key>(token, ignoreCase: true, out key) && key != Key.None)
            return true;

        switch (token)
        {
            case ",": key = Key.Comma; return true;
            case ".": key = Key.Period; return true;
            case "-": key = Key.Minus; return true;
            case "=": key = Key.Equal; return true;
            case "[": key = Key.BracketLeft; return true;
            case "]": key = Key.BracketRight; return true;
            case "\\": key = Key.Backslash; return true;
            case ";": key = Key.Semicolon; return true;
            case "'": key = Key.Quote; return true;
            case "/": key = Key.Slash; return true;
            case "`": key = Key.Backquote; return true;
        }

        key = Key.None;
        return false;
    }
}
