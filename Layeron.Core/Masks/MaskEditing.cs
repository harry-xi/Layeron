using Layeron.Big3DArray;

namespace Layeron.Core.Masks;

/// <summary>Orthogonal slice plane. Buffer layout is always [V, U].</summary>
public enum SlicePlane
{
    XY = 0,
    XZ = 1,
    YZ = 2,
}

public enum MaskWriteMode
{
    Set,
    Clear,
}

/// <summary>Changed storage block of one mask: packed words before and after an edit.</summary>
public sealed record MaskBlockDelta(int BlockIndex, ulong[] Before, ulong[] After);

/// <summary>One undoable content edit. Only blocks whose bits actually changed are retained.</summary>
public sealed record MaskBlockEdit(long MaskId, string Description, IReadOnlyList<MaskBlockDelta> Blocks)
{
    public long MemoryBytes => Blocks.Count * Big3DBitMap.BlockWordCount * sizeof(ulong) * 2L;
}

/// <summary>One undoable entry in the project mask history.</summary>
public interface IMaskHistoryCommand
{
    string Description { get; }
    long MemoryBytes { get; }
    bool IsValid { get; }
    Task UndoAsync(CancellationToken cancellationToken = default);
    Task RedoAsync(CancellationToken cancellationToken = default);
}

/// <summary>Undo/redo command for a block-level content edit of an existing mask.</summary>
public sealed class MaskBlockEditCommand : IMaskHistoryCommand
{
    private readonly MaskService _service;
    private readonly MaskBlockEdit _edit;
    private readonly long _maskId;

    public MaskBlockEditCommand(MaskService service, MaskBlockEdit edit)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _edit = edit ?? throw new ArgumentNullException(nameof(edit));
        _maskId = edit.MaskId;
    }

    public string Description => _edit.Description;

    public long MemoryBytes => _edit.MemoryBytes;

    public bool IsValid => _service.HasMask(_maskId);

    public Task UndoAsync(CancellationToken cancellationToken = default) =>
        _service.ApplyBlockEditAsync(_edit, useAfter: false, cancellationToken);

    public Task RedoAsync(CancellationToken cancellationToken = default) =>
        _service.ApplyBlockEditAsync(_edit, useAfter: true, cancellationToken);
}

/// <summary>
/// Undo/redo command for creating a whole new mask. Undo removes it; redo recreates it with the
/// retained bitmap, so the history does not depend on the deleted mask id staying alive.
/// </summary>
public sealed class CreateMaskHistoryCommand : IMaskHistoryCommand
{
    private readonly MaskService _service;
    private readonly string _name;
    private readonly int? _colorArgb;
    private readonly bool _visible;
    private readonly Big3DBitMap _bitmap;
    private long _maskId;

    public CreateMaskHistoryCommand(
        MaskService service,
        long maskId,
        string name,
        Big3DBitMap bitmap,
        int? colorArgb,
        bool visible,
        string description)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _maskId = maskId;
        _name = name;
        _bitmap = bitmap ?? throw new ArgumentNullException(nameof(bitmap));
        _colorArgb = colorArgb;
        _visible = visible;
        Description = description;
    }

    public long MaskId => _maskId;

    public string Description { get; }

    public long MemoryBytes => Math.Max(1, _bitmap.OccupiedBlockCount) * Big3DBitMap.BlockWordCount * sizeof(ulong);

    public bool IsValid => true;

    public async Task UndoAsync(CancellationToken cancellationToken = default)
    {
        if (!_service.HasMask(_maskId))
            return;
        await _service.DeleteAsync(_maskId, cancellationToken).ConfigureAwait(false);
    }

    public async Task RedoAsync(CancellationToken cancellationToken = default)
    {
        if (_service.HasMask(_maskId))
            return;
        var mask = await _service.CreateFromBitmapAsync(
            _name, _bitmap, _colorArgb, _visible, cancellationToken).ConfigureAwait(false);
        _maskId = mask.Id;
    }
}

/// <summary>Project-wide mask undo/redo history. Preview state never enters this stack.</summary>
public sealed class MaskEditHistory
{
    public const long DefaultBudgetBytes = 512L * 1024 * 1024;

    private readonly MaskService _service;
    private readonly Stack<IMaskHistoryCommand> _undo = new();
    private readonly Stack<IMaskHistoryCommand> _redo = new();
    private long _memoryBytes;
    private bool _busy;

    public MaskEditHistory(MaskService service, long budgetBytes = DefaultBudgetBytes)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        BudgetBytes = Math.Max(1, budgetBytes);
    }

    public event EventHandler? Changed;

    public long BudgetBytes { get; }

    public bool CanUndo => _undo.Count > 0 && !_busy;

    public bool CanRedo => _redo.Count > 0 && !_busy;

    public bool IsBusy => _busy;

    public string? UndoDescription => _undo.Count > 0 ? _undo.Peek().Description : null;

    public string? RedoDescription => _redo.Count > 0 ? _redo.Peek().Description : null;

    public void PushExecuted(MaskBlockEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        Push(new MaskBlockEditCommand(_service, edit));
    }

    public void Push(IMaskHistoryCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        _redo.Clear();
        _undo.Push(command);
        _memoryBytes += command.MemoryBytes;
        Trim();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void PushCreatedMask(CreateMaskHistoryCommand command) => Push(command);

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        _memoryBytes = 0;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> UndoAsync(CancellationToken cancellationToken = default)
    {
        if (_busy || _undo.Count == 0)
            return false;

        _busy = true;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            var command = _undo.Pop();
            _memoryBytes -= command.MemoryBytes;
            if (command.IsValid)
                await command.UndoAsync(cancellationToken).ConfigureAwait(false);
            _redo.Push(command);
            return true;
        }
        finally
        {
            _busy = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<bool> RedoAsync(CancellationToken cancellationToken = default)
    {
        if (_busy || _redo.Count == 0)
            return false;

        _busy = true;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            var command = _redo.Pop();
            if (command.IsValid)
                await command.RedoAsync(cancellationToken).ConfigureAwait(false);
            _undo.Push(command);
            _memoryBytes += command.MemoryBytes;
            Trim();
            return true;
        }
        finally
        {
            _busy = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Trim()
    {
        if (_undo.Count <= 1)
            return;

        var keep = _undo.ToArray().Reverse().ToList();
        while (keep.Count > 1 && _memoryBytes > BudgetBytes)
        {
            var oldest = keep[0];
            keep.RemoveAt(0);
            _memoryBytes -= oldest.MemoryBytes;
        }

        if (keep.Count == _undo.Count)
            return;

        _undo.Clear();
        foreach (var command in keep)
            _undo.Push(command);
    }
}

/// <summary>
/// Direct, block-tracked edit of one loaded mask. Writes mutate the bitmap immediately so brush
/// strokes are visible while dragging. Commit returns only changed blocks; Cancel restores every
/// block captured before the first write. Always used on the UI thread.
/// </summary>
public sealed class MaskEditTransaction : IDisposable
{
    private readonly MaskService _service;
    private readonly Big3DBitMap _bitmap;
    private readonly Dictionary<int, ulong[]> _before = new();
    private readonly Lock _gate = new();
    private bool _completed;

    public MaskEditTransaction(MaskService service, long maskId, Big3DBitMap bitmap, string description)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        MaskId = maskId;
        _bitmap = bitmap ?? throw new ArgumentNullException(nameof(bitmap));
        Description = string.IsNullOrWhiteSpace(description) ? "Mask edit" : description;
    }

    public long MaskId { get; }

    public string Description { get; }

    public bool HasChanges => _before.Count > 0;

    public void WriteSlice(SlicePlane plane, int index, bool[,] region, MaskWriteMode mode)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        ArgumentNullException.ThrowIfNull(region);

        var (u, v) = plane switch
        {
            SlicePlane.XY => (_bitmap.SizeX, _bitmap.SizeY),
            SlicePlane.XZ => (_bitmap.SizeX, _bitmap.SizeZ),
            _ => (_bitmap.SizeY, _bitmap.SizeZ),
        };
        if (region.GetLength(0) != v || region.GetLength(1) != u)
            throw new ArgumentException($"Region shape [{region.GetLength(0)}, {region.GetLength(1)}] does not match plane [{v}, {u}].", nameof(region));

        var count = plane switch
        {
            SlicePlane.XY => _bitmap.SizeZ,
            SlicePlane.XZ => _bitmap.SizeY,
            _ => _bitmap.SizeX,
        };
        if ((uint)index >= (uint)count)
            throw new ArgumentOutOfRangeException(nameof(index));

        CapturePlaneBlocks(plane, index);

        var set = mode == MaskWriteMode.Set;
        bool[,] slice = plane switch
        {
            SlicePlane.XY => _bitmap.GetXYSlice(index),
            SlicePlane.XZ => _bitmap.GetXZSlice(index),
            _ => _bitmap.GetYZSlice(index),
        };
        for (var y = 0; y < v; y++)
        {
            for (var x = 0; x < u; x++)
            {
                if (!region[y, x])
                    continue;
                slice[y, x] = set;
            }
        }

        switch (plane)
        {
            case SlicePlane.XY:
                _bitmap.SetXYSlice(index, slice);
                break;
            case SlicePlane.XZ:
                _bitmap.SetXZSlice(index, slice);
                break;
            default:
                _bitmap.SetYZSlice(index, slice);
                break;
        }

        _service.NotifyContentChanged(MaskId);
    }

    /// <summary>
    /// Batches every interpolated disc of one pointer move into one slice read/write per touched
    /// slice and one change notification. This keeps brush/eraser drags O(move) instead of O(stamp).
    /// </summary>
    public void WriteDiscs(
        SlicePlane plane,
        int index,
        IReadOnlyList<(double U, double V)> centers,
        double radius,
        int depth,
        MaskWriteMode mode)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        if (centers.Count == 0)
            return;

        var (width, height, count) = plane switch
        {
            SlicePlane.XY => (_bitmap.SizeX, _bitmap.SizeY, _bitmap.SizeZ),
            SlicePlane.XZ => (_bitmap.SizeX, _bitmap.SizeZ, _bitmap.SizeY),
            _ => (_bitmap.SizeY, _bitmap.SizeZ, _bitmap.SizeX),
        };
        if ((uint)index >= (uint)count)
            throw new ArgumentOutOfRangeException(nameof(index));

        depth = Math.Max(0, depth);
        var first = Math.Max(0, index - depth);
        var last = Math.Min(count - 1, index + depth);
        for (var sliceIndex = first; sliceIndex <= last; sliceIndex++)
            CapturePlaneBlocks(plane, sliceIndex);

        var set = mode == MaskWriteMode.Set;
        var r2 = radius * radius;
        const double epsilon = 1e-9;
        for (var sliceIndex = first; sliceIndex <= last; sliceIndex++)
        {
            var slice = plane switch
            {
                SlicePlane.XY => _bitmap.GetXYSlice(sliceIndex),
                SlicePlane.XZ => _bitmap.GetXZSlice(sliceIndex),
                _ => _bitmap.GetYZSlice(sliceIndex),
            };

            foreach (var (u, v) in centers)
            {
                if (!double.IsFinite(u) || !double.IsFinite(v) || !double.IsFinite(radius))
                    continue;
                if (radius <= 0)
                {
                    var px = (int)Math.Floor(u);
                    var py = (int)Math.Floor(v);
                    if ((uint)px < (uint)width && (uint)py < (uint)height)
                        slice[py, px] = set;
                    continue;
                }

                var x0 = Math.Max(0, (int)Math.Ceiling(u - radius - epsilon));
                var x1 = Math.Min(width - 1, (int)Math.Floor(u + radius + epsilon));
                var y0 = Math.Max(0, (int)Math.Ceiling(v - radius - epsilon));
                var y1 = Math.Min(height - 1, (int)Math.Floor(v + radius + epsilon));
                if (x0 > x1 || y0 > y1)
                    continue;
                for (var y = y0; y <= y1; y++)
                {
                    var dy = y - v;
                    var dy2 = dy * dy;
                    for (var x = x0; x <= x1; x++)
                    {
                        var dx = x - u;
                        if (dx * dx + dy2 <= r2 + epsilon)
                            slice[y, x] = set;
                    }
                }
            }

            switch (plane)
            {
                case SlicePlane.XY:
                    _bitmap.SetXYSlice(sliceIndex, slice);
                    break;
                case SlicePlane.XZ:
                    _bitmap.SetXZSlice(sliceIndex, slice);
                    break;
                default:
                    _bitmap.SetYZSlice(sliceIndex, slice);
                    break;
            }
        }

        _service.NotifyContentChanged(MaskId);
    }

    public MaskBlockEdit? Commit()
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        _completed = true;

        var words = new ulong[Big3DBitMap.BlockWordCount];
        var deltas = new List<MaskBlockDelta>();
        foreach (var (blockIndex, before) in _before)
        {
            DecodeBlock(blockIndex, out var bx, out var by, out var bz);
            _bitmap.CopyBlockPacked(bx, by, bz, words);
            if (before.AsSpan().SequenceEqual(words))
                continue;
            deltas.Add(new MaskBlockDelta(blockIndex, before, (ulong[])words.Clone()));
        }

        if (deltas.Count == 0)
            return null;

        var edit = new MaskBlockEdit(MaskId, Description, deltas);
        _service.SaveBlocksAsync(MaskId, deltas.Select(delta => delta.BlockIndex).ToArray());
        return edit;
    }

    public void Cancel()
    {
        if (_completed)
            return;
        _completed = true;

        foreach (var (blockIndex, before) in _before)
        {
            DecodeBlock(blockIndex, out var bx, out var by, out var bz);
            _bitmap.SetBlockPacked(bx, by, bz, before);
        }

        if (_before.Count > 0)
            _service.NotifyContentChanged(MaskId);
        _before.Clear();
    }

    public void Dispose()
    {
        if (!_completed)
            Cancel();
    }

    private void CapturePlaneBlocks(SlicePlane plane, int index)
    {
        const int edge = Big3DBitMap.BlockEdge;
        switch (plane)
        {
            case SlicePlane.XY:
            {
                var bz = index / edge;
                for (var bx = 0; bx < _bitmap.BlocksX; bx++)
                for (var by = 0; by < _bitmap.BlocksY; by++)
                    CaptureBlock(bx, by, bz);
                break;
            }
            case SlicePlane.XZ:
            {
                var by = index / edge;
                for (var bx = 0; bx < _bitmap.BlocksX; bx++)
                for (var bz = 0; bz < _bitmap.BlocksZ; bz++)
                    CaptureBlock(bx, by, bz);
                break;
            }
            default:
            {
                var bx = index / edge;
                for (var by = 0; by < _bitmap.BlocksY; by++)
                for (var bz = 0; bz < _bitmap.BlocksZ; bz++)
                    CaptureBlock(bx, by, bz);
                break;
            }
        }
    }

    private void CaptureBlock(int bx, int by, int bz)
    {
        var blockIndex = bx + _bitmap.BlocksX * (by + _bitmap.BlocksY * bz);
        if (_before.ContainsKey(blockIndex))
            return;
        var words = new ulong[Big3DBitMap.BlockWordCount];
        _bitmap.CopyBlockPacked(bx, by, bz, words);
        _before[blockIndex] = words;
    }

    private void DecodeBlock(int blockIndex, out int bx, out int by, out int bz)
    {
        bz = blockIndex / (_bitmap.BlocksX * _bitmap.BlocksY);
        var rest = blockIndex - bz * _bitmap.BlocksX * _bitmap.BlocksY;
        by = rest / _bitmap.BlocksX;
        bx = rest - by * _bitmap.BlocksX;
    }
}
