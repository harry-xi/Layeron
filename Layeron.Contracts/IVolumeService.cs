using Layeron.Big3DArray;

namespace Layeron.Contracts;

/// <summary>
/// The host's active volume. Plugins read the loaded volume and its metadata from here; the host
/// owns opening/replacing it.
/// </summary>
public interface IVolumeService
{
    ReadonlyBig3DArray? Volume { get; }

    VolumeMetadata? Metadata { get; }

    /// <summary>Raised after the active volume is loaded, replaced or cleared.</summary>
    event EventHandler? VolumeChanged;
}
