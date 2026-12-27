using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace Layeron.App.Input;

/// <summary>
/// Tracks the modifier keys and non-modifier auxiliary keys currently held in one window. Views use
/// the snapshot for live interaction matching (e.g. holding an auxiliary key), and
/// <see cref="Changed"/> lets hover visuals update immediately when a key changes without waiting
/// for the mouse to move. State resets when the window deactivates so keys can never stay stuck.
/// </summary>
public sealed class WindowInputStateTracker : IDisposable
{
    private readonly Window _window;
    private readonly HashSet<Key> _heldKeys = [];
    private ModifierKeys _modifiers;
    private bool _disposed;

    public WindowInputStateTracker(Window window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _window.PreviewKeyDown += OnPreviewKeyDown;
        _window.PreviewKeyUp += OnPreviewKeyUp;
        _window.Deactivated += OnDeactivated;
        _window.Closed += OnWindowClosed;
    }

    /// <summary>Modifier keys currently held in the window.</summary>
    public ModifierKeys Modifiers => _modifiers;

    /// <summary>Non-modifier keys currently held in the window (e.g. Space).</summary>
    public IReadOnlyCollection<Key> HeldKeys => _heldKeys;

    public bool IsKeyHeld(Key key) => _heldKeys.Contains(key);

    public event Action? Changed;

    private void OnPreviewKeyDown(KeyEventArgs e)
    {
        var changed = false;
        if (e.Modifiers != _modifiers)
        {
            _modifiers = e.Modifiers;
            changed = true;
        }

        if (e.Key != Key.None && _heldKeys.Add(e.Key))
            changed = true;

        if (changed)
            RaiseChanged();
    }

    private void OnPreviewKeyUp(KeyEventArgs e)
    {
        var changed = false;
        if (e.Key != Key.None && _heldKeys.Remove(e.Key))
            changed = true;

        if (e.Modifiers != _modifiers)
        {
            _modifiers = e.Modifiers;
            changed = true;
        }

        if (changed)
            RaiseChanged();
    }

    private void OnDeactivated()
    {
        if (_heldKeys.Count == 0 && _modifiers == ModifierKeys.None)
            return;

        _heldKeys.Clear();
        _modifiers = ModifierKeys.None;
        RaiseChanged();
    }

    private void OnWindowClosed() => ResetState();

    private void ResetState()
    {
        if (_heldKeys.Count == 0 && _modifiers == ModifierKeys.None)
            return;

        _heldKeys.Clear();
        _modifiers = ModifierKeys.None;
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
            catch
            {
                // Input state listeners must never break key routing.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _window.PreviewKeyDown -= OnPreviewKeyDown;
        _window.PreviewKeyUp -= OnPreviewKeyUp;
        _window.Deactivated -= OnDeactivated;
        _window.Closed -= OnWindowClosed;
        _heldKeys.Clear();
        _modifiers = ModifierKeys.None;
        Changed = null;
    }
}
