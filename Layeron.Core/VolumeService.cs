using Layeron.Big3DArray;
using Layeron.Contracts;

namespace Layeron.Core;

/// <summary>Holds the active loaded volume and its metadata for the host and plugins.</summary>
public sealed class VolumeService : IVolumeService
{
    private readonly Lock _gate = new();

    public ReadonlyBig3DArray? Volume { get; private set; }

    public VolumeMetadata? Metadata { get; private set; }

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
            Volume = volume;
            Metadata = metadata;
        }

        VolumeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (Volume is null && Metadata is null)
                return;

            Volume = null;
            Metadata = null;
        }

        VolumeChanged?.Invoke(this, EventArgs.Empty);
    }
}
