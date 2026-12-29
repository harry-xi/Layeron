using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Core.Masks;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Coordinates the active target mask, whole-mask creation and undo/redo for all editing surfaces.
/// All members are used on the UI thread except the background persistence owned by MaskService.
/// </summary>
public sealed class MaskEditingController : IDisposable
{
    public const int DefaultNewMaskColor = unchecked((int)0x80FFD54F);

    private static readonly int[] MaskPalette =
    [
        unchecked((int)0x80FF5252),
        unchecked((int)0x8050C878),
        unchecked((int)0x804A90FF),
        unchecked((int)0x80FFD54F),
        unchecked((int)0x80FF8A3D),
        unchecked((int)0x80B06CFF),
        unchecked((int)0x8038C8D8),
    ];

    private readonly MaskService _service;
    private readonly MaskEditHistory _history;
    private long? _activeMaskId;
    private bool _disposed;

    public MaskEditingController(MaskService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _history = new MaskEditHistory(service);
        _history.Changed += OnHistoryChanged;
        _service.Changed += OnMasksChanged;
        EnsureActiveSelection();
    }

    public event EventHandler? ActiveMaskChanged;

    public event EventHandler? HistoryChanged;

    public MaskService Service => _service;

    public MaskEditHistory History => _history;

    public IReadOnlyList<IMask> Masks => _service.Masks;

    public long? ActiveMaskId => _activeMaskId;

    public IMask? ActiveMask => _activeMaskId is { } id
        ? _service.Masks.FirstOrDefault(mask => mask.Id == id)
        : null;

    public bool CanUndo => _history.CanUndo;

    public bool CanRedo => _history.CanRedo;

    /// <summary>Colour that the next newly created mask will receive (first unused palette colour).</summary>
    public int NextMaskColor
    {
        get
        {
            var used = new HashSet<int>();
            foreach (var mask in _service.Masks)
            {
                if (mask.ColorArgb is { } argb)
                    used.Add(argb & 0x00FFFFFF);
            }
            foreach (var color in MaskPalette)
            {
                if (!used.Contains(color & 0x00FFFFFF))
                    return color;
            }
            return MaskPalette[_service.Masks.Count % MaskPalette.Length];
        }
    }

    public void SetActiveMask(long? id)
    {
        if (id is { } value && !_service.HasMask(value))
            return;
        if (_activeMaskId == id)
            return;
        _activeMaskId = id;
        ActiveMaskChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool TryGetLoadedBitmap(long id, out Big3DBitMap bitmap) =>
        _service.TryGetLoadedBitmap(id, out bitmap);

    public string MakeUniqueName(string baseName)
    {
        var name = string.IsNullOrWhiteSpace(baseName) ? "Mask" : baseName.Trim();
        var names = _service.Masks.Select(mask => mask.Name).ToHashSet(StringComparer.Ordinal);
        if (!names.Contains(name))
            return name;

        for (var i = 2; ; i++)
        {
            var candidate = $"{name} ({i})";
            if (!names.Contains(candidate))
                return candidate;
        }
    }

    /// <summary>Creates and persists a new mask and records one undoable creation command.</summary>
    public async Task<IMask> CreateMaskAsync(
        string name,
        Big3DBitMap bitmap,
        int? colorArgb = null,
        string? description = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var uniqueName = MakeUniqueName(name);
        var color = colorArgb ?? NextMaskColor;
        var mask = await _service.CreateFromBitmapAsync(
            uniqueName, bitmap, color, visible: true, cancellationToken).ConfigureAwait(true);

        _history.PushCreatedMask(new CreateMaskHistoryCommand(
            _service,
            mask.Id,
            mask.Name,
            bitmap,
            color,
            visible: true,
            description ?? $"Create {mask.Name}"));
        SetActiveMask(mask.Id);
        return mask;
    }

    public void PushExecuted(MaskBlockEdit edit) => _history.PushExecuted(edit);

    public async Task<bool> UndoAsync()
    {
        var changed = await _history.UndoAsync().ConfigureAwait(true);
        EnsureActiveSelection();
        return changed;
    }

    public async Task<bool> RedoAsync()
    {
        var changed = await _history.RedoAsync().ConfigureAwait(true);
        EnsureActiveSelection();
        return changed;
    }

    public void ClearHistory()
    {
        _history.Clear();
        EnsureActiveSelection();
    }

    private void OnHistoryChanged(object? sender, EventArgs e) => HistoryChanged?.Invoke(this, EventArgs.Empty);

    private void OnMasksChanged(object? sender, EventArgs e)
    {
        // The active mask may have been removed or the project reopened.
        EnsureActiveSelection();
    }

    private void EnsureActiveSelection()
    {
        var masks = _service.Masks;
        if (_activeMaskId is { } id && masks.Any(mask => mask.Id == id))
            return;

        var next = masks.FirstOrDefault(mask => mask.IsVisible) ?? masks.FirstOrDefault();
        var nextId = next?.Id;
        if (_activeMaskId == nextId)
            return;
        _activeMaskId = nextId;
        ActiveMaskChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _history.Changed -= OnHistoryChanged;
        _service.Changed -= OnMasksChanged;
    }
}
