using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Core.Masks;

namespace Layeron.App.Tools.Editing;

public enum SlicePointerPhase
{
    Press,
    Move,
    Release,
    Hover,
    SecondaryPress,
}

public enum SliceToolKey
{
    Enter,
    Escape,
}

[Flags]
public enum SliceKeyModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
}

public readonly record struct SlicePoint(double U, double V);

public enum SliceCursor
{
    Arrow,
    Crosshair,
    Disc,
}

public enum SliceToolOptionKind
{
    Number,
    Toggle,
    Choice,
}

public sealed class SliceToolOption
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public SliceToolOptionKind Kind { get; init; }
    public double Min { get; init; }
    public double Max { get; init; }
    public double Step { get; init; } = 1;
    public double NumberDefault { get; init; }
    public bool ToggleDefault { get; init; }
    public IReadOnlyList<string>? Choices { get; init; }
    public int ChoiceDefault { get; init; }
}

public sealed class SliceToolDescriptor
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public string? Group { get; init; }
    public int Order { get; init; }
    public SliceCursor Cursor { get; init; } = SliceCursor.Crosshair;
    public string? CursorRadiusOption { get; init; }
    public IReadOnlyList<SliceToolOption>? Options { get; init; }
}

public readonly record struct SlicePreviewBounds(int X0, int Y0, int X1, int Y1);

public sealed record SlicePreview(
    SlicePlane Plane,
    int Index,
    bool[,] Region,
    int ColorArgb,
    SlicePreviewBounds? Bounds = null);

public sealed record SliceOverlay(
    IReadOnlyList<SlicePoint>? Path = null,
    IReadOnlyList<SlicePoint>? Points = null,
    bool[,]? Region = null,
    SlicePlane Plane = SlicePlane.XY,
    int Index = 0);

public interface ISliceTool
{
    SliceToolDescriptor Descriptor { get; }
    void Activate(ISliceToolContext context);
    void Deactivate();
    void HandlePointer(in SlicePointerEvent e);
    void HandleKey(SliceToolKey key);
    bool WantsSecondaryPress => false;
}

public readonly record struct SlicePointerEvent(
    SlicePlane Plane,
    int Index,
    double U,
    double V,
    SlicePointerPhase Phase,
    SliceKeyModifiers Modifiers,
    int ClickCount);

/// <summary>A transaction-backed edit scope: Dispose commits, Cancel rolls back.</summary>
public sealed class MaskEditScope : IDisposable
{
    private readonly MaskEditTransaction _transaction;
    private readonly MaskEditingController _controller;
    private bool _done;

    internal MaskEditScope(MaskEditTransaction transaction, MaskEditingController controller)
    {
        _transaction = transaction;
        _controller = controller;
    }

    public void Write(SlicePlane plane, int index, bool[,] region, MaskWriteMode mode)
    {
        if (_done)
            return;
        _transaction.WriteSlice(plane, index, region, mode);
    }

    public void WriteDiscs(
        SlicePlane plane,
        int index,
        IReadOnlyList<(double U, double V)> centers,
        double radius,
        int depth,
        MaskWriteMode mode)
    {
        if (_done)
            return;
        _transaction.WriteDiscs(plane, index, centers, radius, depth, mode);
    }

    public void Cancel()
    {
        if (_done)
            return;
        _done = true;
        _transaction.Cancel();
    }

    public void Dispose()
    {
        if (_done)
            return;
        _done = true;
        var edit = _transaction.Commit();
        if (edit is not null)
            _controller.PushExecuted(edit);
    }
}

public interface ISliceToolContext
{
    int GetPlaneU(SlicePlane plane);
    int GetPlaneV(SlicePlane plane);
    int GetPlaneCount(SlicePlane plane);
    int GetPlaneIndex(SlicePlane plane);
    double[,] ReadSlice(SlicePlane plane, int index);
    double[,]? GetLiveWireCost(SlicePlane plane, int index);
    double GetIntensityMax();

    bool CanEdit { get; }
    long? ActiveMaskId { get; }
    MaskWriteMode WriteMode { get; }
    bool AutoConnectEnabled { get; }
    int AutoConnectMaxGap { get; }
    MaskEditScope BeginEdit(string description);
    void AutoConnectRegion(MaskEditScope scope, SlicePlane plane, int index, bool[,] region, MaskWriteMode mode);
    void WriteDiscs(MaskEditScope scope, SlicePlane plane, int index, IReadOnlyList<(double U, double V)> centers, double radius, int depth, MaskWriteMode mode);

    void SetOverlay(SliceOverlay? overlay);
    void SetSlicePreview(string owner, IReadOnlyList<SlicePreview>? previews);
    void SetBusyStatus(string? status);
    void Post(Action action);

    double GetNumber(string optionId);
    bool GetToggle(string optionId);
    int GetChoice(string optionId);

    bool TryGetActiveMaskBitmap(out Big3DBitMap bitmap);
    int NextMaskColor { get; }
    int ActiveMaskColor { get; }
    Task<IMask?> CreateMaskAsync(string name, Big3DBitMap bitmap, int colorArgb, string description);
    Task CommitComputedEditAsync(MaskBlockEdit edit);
    void RequestGlobalSeed(SlicePlane plane, int index, double u, double v);
}
