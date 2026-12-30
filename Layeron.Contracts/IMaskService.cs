using Layeron.Big3DArray;

namespace Layeron.Contracts;

/// <summary>Runtime state of a mask's pixel data. Only these two states are persisted in memory.</summary>
public enum MaskLoadState
{
    /// <summary>Metadata is available; the bitmap has not been read from the project yet.</summary>
    Unloaded,

    /// <summary>The complete bitmap is resident in memory.</summary>
    Loaded,
}

/// <summary>
/// A mask in the current project. Metadata is always available; pixel data is loaded in full on
/// demand through <see cref="EnsureLoadedAsync"/>.
/// </summary>
public interface IMask
{
    long Id { get; }

    string Name { get; }

    /// <summary>Packed ARGB colour. The alpha channel is the overlay opacity.</summary>
    int? ColorArgb { get; }

    bool IsVisible { get; }

    int DimX { get; }
    int DimY { get; }
    int DimZ { get; }

    MaskLoadState State { get; }

    bool IsLoaded { get; }

    /// <summary>True while an asynchronous full load is in flight.</summary>
    bool IsLoading { get; }

    event EventHandler? Changed;

    /// <summary>
    /// Returns the complete bitmap, loading all blocks from the project on first access. Concurrent
    /// callers share one load. Caller cancellation stops waiting but does not abort the shared load.
    /// </summary>
    Task<Big3DBitMap> EnsureLoadedAsync(CancellationToken cancellationToken = default);
}

/// <summary>A conservative voxel-space box of mask pixels affected by one content change.</summary>
public readonly record struct MaskContentBounds(int MinX, int MaxX, int MinY, int MaxY, int MinZ, int MaxZ);

public sealed class MaskContentChangedEventArgs : EventArgs
{
    public MaskContentChangedEventArgs(long maskId, MaskContentBounds? bounds = null)
    {
        MaskId = maskId;
        Bounds = bounds;
    }

    public long MaskId { get; }

    /// <summary>Null means the change may affect any displayed slice.</summary>
    public MaskContentBounds? Bounds { get; }
}

/// <summary>
/// The active project's masks. All consumers that need pixel data call
/// <see cref="GetBitmapAsync"/> or <see cref="IMask.EnsureLoadedAsync"/>; there is no
/// synchronous bitmap accessor on the contract.
/// </summary>
public interface IMaskService
{
    IReadOnlyList<IMask> Masks { get; }

    /// <summary>True while a project is bound to the service.</summary>
    bool HasProject { get; }

    event EventHandler? Changed;

    /// <summary>Raised when pixel content changes without changing mask metadata/listing.</summary>
    event EventHandler<MaskContentChangedEventArgs>? ContentChanged;

    Task<IMask> CreateAsync(
        string name,
        int? colorArgb = null,
        bool visible = true,
        CancellationToken cancellationToken = default);

    Task RenameAsync(long id, string name, CancellationToken cancellationToken = default);

    Task SetVisibleAsync(long id, bool visible, CancellationToken cancellationToken = default);

    Task SetColorAsync(long id, int colorArgb, CancellationToken cancellationToken = default);

    Task DeleteAsync(long id, CancellationToken cancellationToken = default);

    Task<Big3DBitMap> GetBitmapAsync(long id, CancellationToken cancellationToken = default);
}

