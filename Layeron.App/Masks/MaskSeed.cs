using Layeron.App.Models;

namespace Layeron.App.Masks;

/// <summary>
/// A mask voxel the user picked as the seed of a region grow, plus the layer it was picked in.
/// <para>
/// The seed is session state rather than tool state: the slice tool only picks it, while the grow
/// itself is started from the mask tools panel (which owns the connectivity option, the progress
/// bar and the output layer). Keeping it in the session is what lets the click and the button live
/// in two different panels and still see the same seed.
/// </para>
/// </summary>
public readonly record struct MaskSeed(int X, int Y, int Z, MaskLayer Layer);
