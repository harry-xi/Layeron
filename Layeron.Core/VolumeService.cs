using Layeron.Big3DArray;
using Layeron.Contracts;

namespace Layeron.Core;

/// <summary>Holds the active loaded volume and its metadata for the host and plugins.</summary>
public sealed class VolumeService : IVolumeService
{
    private readonly Lock _gate = new();
    private ReadonlyBig3DArray? _volume;
    private VolumeMetadata? _metadata;

    public ReadonlyBig3DArray? Volume
    {
        get
        {
            lock (_gate)
                return _volume;
        }
    }

    public VolumeMetadata? Metadata
    {
        get
        {
            lock (_gate)
                return _metadata;
        }
    }

    /// <summary>
    /// Reads the volume and its metadata as one consistent pair. Consumers that need both should
    /// prefer this over reading <see cref="Volume"/> and <see cref="Metadata"/> separately.
    /// </summary>
    public bool TryGetSnapshot(out ReadonlyBig3DArray? volume, out VolumeMetadata? metadata)
    {
        lock (_gate)
        {
            volume = _volume;
            metadata = _metadata;
            return volume is not null;
        }
    }

    public event EventHandler? VolumeChanged;

    public void SetVolume(ReadonlyBig3DArray volume, VolumeMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(metadata);

        if (volume.X != metadata.Width || volume.Y != metadata.Height || volume.Z != metadata.Depth)
        {
            throw new ArgumentException(
                $"Volume dimensions {volume.X}x{volume.Y}x{volume.Z} do not match metadata " +
                $"{metadata.Width}x{metadata.Height}x{metadata.Depth}.",
                nameof(metadata));
        }

        if (volume.ElementType != metadata.ElementType)
        {
            throw new ArgumentException(
                $"Volume element type {volume.ElementType} does not match metadata {metadata.ElementType}.",
                nameof(metadata));
        }

        if (!metadata.Spacing.IsPositiveFinite)
        {
            throw new ArgumentOutOfRangeException(
                nameof(metadata), "Physical spacing must be positive and finite.");
        }

        lock (_gate)
        {
            _volume = volume;
            _metadata = metadata;
        }

        VolumeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_volume is null && _metadata is null)
                return;

            _volume = null;
            _metadata = null;
        }

        VolumeChanged?.Invoke(this, EventArgs.Empty);
    }
}
