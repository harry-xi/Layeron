using Aprillz.MewUI;
using Layeron.App.Controls;
using Layeron.App.Tools.Geometry;
using Layeron.App.ViewModels;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Core.Masks;

namespace Layeron.App.Tools.Editing;

public readonly record struct SeedMarker(SlicePlane Plane, int Index, SlicePoint Point, int Number);

/// <summary>
/// Owns the active slice tool, its per-tool option values, pointer routing and preview overlays.
/// The host never writes mask bits itself; tools do so through <see cref="MaskEditScope"/>.
/// </summary>
public sealed class SliceToolHost : ISliceToolContext, IDisposable
{
    private readonly SliceViewerState _state;
    private readonly IVolumeService _volumes;
    private readonly MaskEditingController _controller;
    private readonly Dictionary<string, ISliceTool> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, double>> _numbers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, bool>> _toggles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _choices = new(StringComparer.Ordinal);
    private readonly Dictionary<(SlicePlane Plane, int Index), (ReadonlyBig3DArray Volume, double[,] Cost)> _costCache = new();
    private readonly Dictionary<(SlicePlane Plane, int Index), int> _sliceBitmapVersions = new();
    private readonly Dictionary<(SlicePlane Plane, int Index), int> _sliceVisualVersions = new();
    private readonly Dictionary<string, (Big3DBitMap Bitmap, int ColorArgb)> _externalPreviews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<SlicePreview>> _slicePreviews = new(StringComparer.Ordinal);
    private (Big3DBitMap Bitmap, int ColorArgb)[] _externalPreviewSnapshot = Array.Empty<(Big3DBitMap Bitmap, int ColorArgb)>();
    private readonly Dictionary<(SlicePlane Plane, int Index), List<SlicePreview>> _slicePreviewsBySlice = new();
    private readonly Dictionary<(SlicePlane Plane, int Index), List<SeedMarker>> _seedMarkersBySlice = new();
    private readonly RegionAutoConnect _autoConnect = new();
    private MaskWriteMode _writeMode = MaskWriteMode.Set;
    private bool _autoConnectEnabled = true;
    private int _autoConnectMaxGap = 16;
    private ISliceTool? _activeTool;
    private SliceOverlay? _overlay;
    private IReadOnlyList<SeedMarker> _seedMarkers = [];
    private string? _busyStatus;
    private int _globalBitmapVersion;
    private int _globalVisualVersion;
    private bool _disposed;

    public SliceToolHost(SliceViewerState state, IVolumeService volumes, MaskEditingController controller)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _controller.ActiveMaskChanged += OnActiveMaskChanged;
        _controller.Service.Changed += OnMasksChanged;
        _ = EnsureActiveMaskLoadedAsync();
    }

    public event EventHandler? ActiveToolChanged;
    public event EventHandler? OptionsChanged;
    public event EventHandler? VisualChanged;
    public event EventHandler? StatusChanged;
    public event Action<SlicePlane, int, double, double>? GlobalSeedRequested;

    public ISliceTool? ActiveTool => _activeTool;

    public string? ActiveToolId => _activeTool?.Descriptor.Id;

    public string? BusyStatus => _busyStatus;

    public SliceOverlay? Overlay => _overlay;

    /// <summary>
    /// Incremented only when a change affects pixels baked into a slice bitmap (region previews or
    /// external mask previews). Path/point overlays stay vector-only and just repaint.
    /// </summary>
    public int BitmapVersion { get; private set; }

    /// <summary>
    /// Per displayed plane/slice bitmap revision. A stroke preview only affects the matching
    /// orientation and slice, so the other two views do not have to rebuild or repaint.
    /// </summary>
    public int GetBitmapVersion(SliceOrientation orientation, int slice) =>
        _globalBitmapVersion + _sliceBitmapVersions.GetValueOrDefault((PlaneOf(orientation), slice));

    /// <summary>Per displayed plane/slice visual revision including vector overlays.</summary>
    public int GetVisualVersion(SliceOrientation orientation, int slice) =>
        _globalVisualVersion + _sliceVisualVersions.GetValueOrDefault((PlaneOf(orientation), slice));

    public SliceViewerState State => _state;

    public int NextMaskColor => _controller.NextMaskColor;

    public int ActiveMaskColor => _controller.ActiveMask?.ColorArgb ?? _controller.NextMaskColor;

    public IReadOnlyList<(Big3DBitMap Bitmap, int ColorArgb)> ExternalPreviews => _externalPreviewSnapshot;

    public IReadOnlyList<SlicePreview> GetSlicePreviews(SliceOrientation orientation, int slice)
    {
        if (_slicePreviewsBySlice.Count == 0)
            return Array.Empty<SlicePreview>();
        var plane = PlaneOf(orientation);
        return _slicePreviewsBySlice.TryGetValue((plane, slice), out var result)
            ? result
            : Array.Empty<SlicePreview>();
    }

    public IReadOnlyList<SeedMarker> SeedMarkers => _seedMarkers;

    public bool HasActiveTool => _activeTool is not null;

    public bool WantsSecondaryPress => _activeTool?.WantsSecondaryPress ?? false;

    public void RegisterTool(ISliceTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        _tools[tool.Descriptor.Id] = tool;
    }

    public IReadOnlyList<SliceToolDescriptor> ToolDescriptors => _tools.Values
        .Select(tool => tool.Descriptor)
        .OrderBy(descriptor => descriptor.Order)
        .ToArray();

    public void ActivateTool(string id)
    {
        if (!_tools.TryGetValue(id, out var tool))
            return;
        if (ReferenceEquals(_activeTool, tool))
            return;

        if (_activeTool is not null)
        {
            _activeTool.HandleKey(SliceToolKey.Escape);
            _activeTool.Deactivate();
        }

        _overlay = null;
        _activeTool = tool;
        tool.Activate(this);
        _ = EnsureActiveMaskLoadedAsync();
        _globalVisualVersion++;
        ActiveToolChanged?.Invoke(this, EventArgs.Empty);
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DeactivateTool()
    {
        if (_activeTool is null)
            return;
        _activeTool.HandleKey(SliceToolKey.Escape);
        _activeTool.Deactivate();
        _activeTool = null;
        _overlay = null;
        SetBusyStatus(null);
        _globalVisualVersion++;
        ActiveToolChanged?.Invoke(this, EventArgs.Empty);
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetOption(string toolId, string optionId, double value)
    {
        if (!_numbers.TryGetValue(toolId, out var map))
            _numbers[toolId] = map = new(StringComparer.Ordinal);
        map[optionId] = value;
        OptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetOption(string toolId, string optionId, bool value)
    {
        if (!_toggles.TryGetValue(toolId, out var map))
            _toggles[toolId] = map = new(StringComparer.Ordinal);
        map[optionId] = value;
        OptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetOption(string toolId, string optionId, int value)
    {
        if (!_choices.TryGetValue(toolId, out var map))
            _choices[toolId] = map = new(StringComparer.Ordinal);
        map[optionId] = value;
        OptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    public double GetOptionNumber(string toolId, SliceToolOption option) =>
        _numbers.TryGetValue(toolId, out var map) && map.TryGetValue(option.Id, out var value)
            ? value
            : option.NumberDefault;

    public bool GetOptionToggle(string toolId, SliceToolOption option) =>
        _toggles.TryGetValue(toolId, out var map) && map.TryGetValue(option.Id, out var value)
            ? value
            : option.ToggleDefault;

    public int GetOptionChoice(string toolId, SliceToolOption option) =>
        _choices.TryGetValue(toolId, out var map) && map.TryGetValue(option.Id, out var value)
            ? value
            : option.ChoiceDefault;

    public SliceOverlay? GetOverlay(SliceOrientation orientation, int slice)
    {
        if (_overlay is null)
            return null;
        var plane = PlaneOf(orientation);
        return _overlay.Plane == plane && _overlay.Index == slice ? _overlay : null;
    }

    public IReadOnlyList<SeedMarker> GetSeedMarkers(SliceOrientation orientation, int slice)
    {
        if (_seedMarkersBySlice.Count == 0)
            return Array.Empty<SeedMarker>();
        var plane = PlaneOf(orientation);
        return _seedMarkersBySlice.TryGetValue((plane, slice), out var result)
            ? result
            : Array.Empty<SeedMarker>();
    }

    public void SetExternalPreview(string owner, Big3DBitMap? bitmap, int colorArgb = unchecked((int)0x80FFD54F))
    {
        if (bitmap is null)
        {
            if (!_externalPreviews.Remove(owner))
                return;
        }
        else
        {
            _externalPreviews[owner] = (bitmap, colorArgb);
        }
        _externalPreviewSnapshot = _externalPreviews.Count == 0
            ? Array.Empty<(Big3DBitMap Bitmap, int ColorArgb)>()
            : _externalPreviews.Values.ToArray();
        _globalBitmapVersion++;
        _globalVisualVersion++;
        BitmapVersion++;
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetSlicePreview(string owner, IReadOnlyList<SlicePreview>? previews)
    {
        _slicePreviews.TryGetValue(owner, out var previous);
        if (previews is null || previews.Count == 0)
        {
            if (!_slicePreviews.Remove(owner))
                return;
        }
        else
        {
            _slicePreviews[owner] = previews;
        }

        RebuildSlicePreviewSnapshot();
        BumpPreviewVersions(previous);
        BumpPreviewVersions(previews);
        BitmapVersion++;
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildSlicePreviewSnapshot()
    {
        _slicePreviewsBySlice.Clear();
        foreach (var previews in _slicePreviews.Values)
        {
            foreach (var preview in previews)
            {
                var key = (preview.Plane, preview.Index);
                if (!_slicePreviewsBySlice.TryGetValue(key, out var list))
                    _slicePreviewsBySlice[key] = list = new List<SlicePreview>();
                list.Add(preview);
            }
        }
    }

    private void BumpPreviewVersions(IReadOnlyList<SlicePreview>? previews)
    {
        if (previews is null)
            return;
        foreach (var preview in previews)
        {
            var key = (preview.Plane, preview.Index);
            _sliceBitmapVersions[key] = _sliceBitmapVersions.GetValueOrDefault(key) + 1;
            _sliceVisualVersions[key] = _sliceVisualVersions.GetValueOrDefault(key) + 1;
        }
    }

    private void BumpSliceVisual(SlicePlane plane, int index)
    {
        var key = (plane, index);
        _sliceVisualVersions[key] = _sliceVisualVersions.GetValueOrDefault(key) + 1;
    }

    private void BumpSliceBitmap(SlicePlane plane, int index)
    {
        var key = (plane, index);
        _sliceBitmapVersions[key] = _sliceBitmapVersions.GetValueOrDefault(key) + 1;
    }

    public void SetSeedMarkers(IReadOnlyList<SeedMarker> markers)
    {
        _seedMarkers = markers ?? Array.Empty<SeedMarker>();
        _seedMarkersBySlice.Clear();
        foreach (var marker in _seedMarkers)
        {
            var key = (marker.Plane, marker.Index);
            if (!_seedMarkersBySlice.TryGetValue(key, out var bucket))
                _seedMarkersBySlice[key] = bucket = new List<SeedMarker>();
            bucket.Add(marker);
        }
        _globalVisualVersion++;
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool HandlePointer(
        SliceOrientation orientation,
        SlicePointerPhase phase,
        double u,
        double v,
        SliceKeyModifiers modifiers,
        int clickCount)
    {
        if (_activeTool is null || !_state.HasVolume)
            return false;

        var plane = PlaneOf(orientation);
        var e = new SlicePointerEvent(plane, _state.PlaneSlice(orientation), u, v, phase, modifiers, clickCount);
        _activeTool.HandlePointer(in e);
        return true;
    }

    public bool HandleKey(SliceToolKey key)
    {
        if (_activeTool is null)
            return false;
        _activeTool.HandleKey(key);
        return true;
    }

    public static SlicePlane PlaneOf(SliceOrientation orientation) => orientation switch
    {
        SliceOrientation.Axial => SlicePlane.XY,
        SliceOrientation.Coronal => SlicePlane.XZ,
        _ => SlicePlane.YZ,
    };

    public static SliceKeyModifiers ModifiersOf(ModifierKeys modifiers)
    {
        var result = SliceKeyModifiers.None;
        if ((modifiers & ModifierKeys.Shift) != 0) result |= SliceKeyModifiers.Shift;
        if ((modifiers & ModifierKeys.Control) != 0) result |= SliceKeyModifiers.Control;
        if ((modifiers & ModifierKeys.Alt) != 0) result |= SliceKeyModifiers.Alt;
        return result;
    }

    // ── ISliceToolContext ────────────────────────────────────────────────

    public int GetPlaneU(SlicePlane plane)
    {
        if (!_state.HasVolume)
            return 0;
        return plane switch
        {
            SlicePlane.XY => _state.Volume!.X,
            SlicePlane.XZ => _state.Volume!.X,
            _ => _state.Volume!.Y,
        };
    }

    public int GetPlaneV(SlicePlane plane)
    {
        if (!_state.HasVolume)
            return 0;
        return plane switch
        {
            SlicePlane.XY => _state.Volume!.Y,
            SlicePlane.XZ => _state.Volume!.Z,
            _ => _state.Volume!.Z,
        };
    }

    public int GetPlaneCount(SlicePlane plane)
    {
        if (!_state.HasVolume)
            return 0;
        return plane switch
        {
            SlicePlane.XY => _state.Volume!.Z,
            SlicePlane.XZ => _state.Volume!.Y,
            _ => _state.Volume!.X,
        };
    }

    public int GetPlaneIndex(SlicePlane plane)
    {
        if (!_state.HasVolume)
            return 0;
        return plane switch
        {
            SlicePlane.XY => _state.Z,
            SlicePlane.XZ => _state.Y,
            _ => _state.X,
        };
    }

    public double[,] ReadSlice(SlicePlane plane, int index)
    {
        var volume = _state.Volume ?? throw new InvalidOperationException("No volume is loaded.");
        if (volume is ReadonlyBig3DArray<byte> v8)
        {
            return plane switch
            {
                SlicePlane.XY => ToDouble(v8.GetXYSlice(index)),
                SlicePlane.XZ => ToDouble(v8.GetXZSlice(index)),
                _ => ToDouble(v8.GetYZSlice(index)),
            };
        }

        var v16 = (ReadonlyBig3DArray<ushort>)volume;
        return plane switch
        {
            SlicePlane.XY => ToDouble(v16.GetXYSlice(index)),
            SlicePlane.XZ => ToDouble(v16.GetXZSlice(index)),
            _ => ToDouble(v16.GetYZSlice(index)),
        };
    }

    public double[,]? GetLiveWireCost(SlicePlane plane, int index)
    {
        if (_state.Volume is not { } volume)
            return null;
        var key = (plane, index);
        if (_costCache.TryGetValue(key, out var cached) && ReferenceEquals(cached.Volume, volume))
            return cached.Cost;
        var cost = LiveWire.CostMap(ReadSlice(plane, index));
        _costCache[key] = (volume, cost);
        return cost;
    }

    public double GetIntensityMax() => _state.Volume?.ElementType == PixelElementType.Byte ? 255.0 : 65535.0;

    public bool CanEdit =>
        _state.HasVolume &&
        _controller.ActiveMaskId is { } id &&
        _controller.TryGetLoadedBitmap(id, out _);

    public long? ActiveMaskId => _controller.ActiveMaskId;

    public MaskWriteMode WriteMode
    {
        get => _writeMode;
        set
        {
            if (_writeMode == value)
                return;
            _writeMode = value;
            OptionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool AutoConnectEnabled
    {
        get => _autoConnectEnabled;
        set
        {
            if (_autoConnectEnabled == value)
                return;
            _autoConnectEnabled = value;
            OptionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public int AutoConnectMaxGap
    {
        get => _autoConnectMaxGap;
        set
        {
            var clamped = Math.Clamp(value, 2, 1024);
            if (_autoConnectMaxGap == clamped)
                return;
            _autoConnectMaxGap = clamped;
            OptionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public MaskEditScope BeginEdit(string description)
    {
        if (_controller.ActiveMaskId is not { } id || !_controller.TryGetLoadedBitmap(id, out var bitmap))
            throw new InvalidOperationException("No loaded active mask is available for editing.");
        return new MaskEditScope(
            new MaskEditTransaction(_controller.Service, id, bitmap, description),
            _controller);
    }

    public void WriteDiscs(
        MaskEditScope scope,
        SlicePlane plane,
        int index,
        IReadOnlyList<(double U, double V)> centers,
        double radius,
        int depth,
        MaskWriteMode mode) =>
        scope.WriteDiscs(plane, index, centers, radius, depth, mode);

    public void AutoConnectRegion(MaskEditScope scope, SlicePlane plane, int index, bool[,] region, MaskWriteMode mode)
    {
        _autoConnect.OnRegionCommit(
            scope,
            _controller.ActiveMaskId,
            plane,
            index,
            region,
            mode,
            _autoConnectEnabled,
            _autoConnectMaxGap);
    }

    public void ResetSessionState()
    {
        _autoConnect.Reset();
        _costCache.Clear();
    }

    public void SetOverlay(SliceOverlay? overlay)
    {
        var previous = _overlay;
        var regionChanged = !ReferenceEquals(previous?.Region, overlay?.Region);
        _overlay = overlay;
        if (previous is not null)
            BumpSliceVisual(previous.Plane, previous.Index);
        if (overlay is not null)
            BumpSliceVisual(overlay.Plane, overlay.Index);
        if (regionChanged)
        {
            if (previous?.Region is not null)
                BumpSliceBitmap(previous.Plane, previous.Index);
            if (overlay?.Region is not null)
                BumpSliceBitmap(overlay.Plane, overlay.Index);
            BitmapVersion++;
        }
        VisualChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetBusyStatus(string? status)
    {
        if (string.Equals(_busyStatus, status, StringComparison.Ordinal))
            return;
        _busyStatus = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Post(Action action)
    {
        if (_disposed)
            return;
        var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
        if (dispatcher is null || dispatcher.IsOnUIThread)
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
                action();
        });
    }

    public double GetNumber(string optionId)
    {
        var option = FindOption(optionId);
        return option is null || _activeTool is null
            ? 0
            : GetOptionNumber(_activeTool.Descriptor.Id, option);
    }

    public bool GetToggle(string optionId)
    {
        var option = FindOption(optionId);
        return option is not null && _activeTool is not null && GetOptionToggle(_activeTool.Descriptor.Id, option);
    }

    public int GetChoice(string optionId)
    {
        var option = FindOption(optionId);
        return option is null || _activeTool is null ? 0 : GetOptionChoice(_activeTool.Descriptor.Id, option);
    }

    public bool TryGetActiveMaskBitmap(out Big3DBitMap bitmap)
    {
        if (_controller.ActiveMaskId is { } id)
            return _controller.TryGetLoadedBitmap(id, out bitmap);
        bitmap = null!;
        return false;
    }

    public Task<IMask?> CreateMaskAsync(string name, Big3DBitMap bitmap, int colorArgb, string description) =>
        _controller.CreateMaskAsync(name, bitmap, colorArgb, description)!;

    public async Task CommitComputedEditAsync(MaskBlockEdit edit)
    {
        await _controller.Service.ApplyBlockEditAsync(edit, useAfter: true).ConfigureAwait(true);
        _controller.PushExecuted(edit);
    }

    public void RequestGlobalSeed(SlicePlane plane, int index, double u, double v) =>
        GlobalSeedRequested?.Invoke(plane, index, u, v);

    private SliceToolOption? FindOption(string optionId) =>
        _activeTool?.Descriptor.Options?.FirstOrDefault(option =>
            string.Equals(option.Id, optionId, StringComparison.Ordinal));

    private static double[,] ToDouble(byte[,] source)
    {
        var result = new double[source.GetLength(0), source.GetLength(1)];
        for (var y = 0; y < source.GetLength(0); y++)
        for (var x = 0; x < source.GetLength(1); x++)
            result[y, x] = source[y, x];
        return result;
    }

    private static double[,] ToDouble(ushort[,] source)
    {
        var result = new double[source.GetLength(0), source.GetLength(1)];
        for (var y = 0; y < source.GetLength(0); y++)
        for (var x = 0; x < source.GetLength(1); x++)
            result[y, x] = source[y, x];
        return result;
    }

    private void OnActiveMaskChanged(object? sender, EventArgs e) => _ = EnsureActiveMaskLoadedAsync();

    private void OnMasksChanged(object? sender, EventArgs e) => _ = EnsureActiveMaskLoadedAsync();

    private async Task EnsureActiveMaskLoadedAsync()
    {
        if (_disposed || _controller.ActiveMask is not { } mask)
            return;
        if (mask.IsLoaded)
            return;
        try
        {
            await _controller.Service.GetBitmapAsync(mask.Id).ConfigureAwait(false);
        }
        catch
        {
            // A removed/failed mask simply leaves CanEdit false.
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _activeTool?.HandleKey(SliceToolKey.Escape);
        _activeTool?.Deactivate();
        _activeTool = null;
        _controller.ActiveMaskChanged -= OnActiveMaskChanged;
        _controller.Service.Changed -= OnMasksChanged;
        _costCache.Clear();
    }
}
