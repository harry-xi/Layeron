using Layeron.Big3DArray;

namespace Layeron.Storage.Sqlite;

/// <summary>
/// Preflights a legacy split-file project (<c>volume.b3d</c> plus <c>.b3m</c> masks) without
/// loading voxel or bitmap blocks. Header parsing is delegated to
/// <see cref="Big3DArrayFactory.PeekHeader"/> and <see cref="Big3DBitMap.PeekHeader"/>; only the
/// mask container prefix (name, RGBA, visibility) lives outside those body formats.
/// </summary>
public static class LegacyProjectInspector
{
    public static LegacyProjectInfo Inspect(string sourcePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = Path.GetFullPath(sourcePath);
        string volumePath;
        string directory;

        if (Directory.Exists(fullPath))
        {
            directory = fullPath;
            volumePath = Path.Combine(fullPath, "volume.b3d");
            if (!File.Exists(volumePath))
            {
                var candidates = Directory.EnumerateFiles(
                        fullPath,
                        "*.b3d",
                        new EnumerationOptions
                        {
                            RecurseSubdirectories = false,
                            MatchCasing = MatchCasing.CaseInsensitive,
                            IgnoreInaccessible = false,
                        })
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                volumePath = candidates.Length switch
                {
                    1 => candidates[0],
                    0 => throw new FileNotFoundException(
                        "Legacy project folder does not contain volume.b3d.", fullPath),
                    _ => throw new InvalidDataException(
                        $"Legacy project folder contains multiple .b3d files and no volume.b3d: {fullPath}"),
                };
            }
        }
        else if (File.Exists(fullPath))
        {
            volumePath = fullPath;
            directory = Path.GetDirectoryName(fullPath)
                ?? throw new InvalidDataException($"Cannot determine the folder of '{fullPath}'.");
        }
        else
        {
            throw new FileNotFoundException("Legacy project path not found.", fullPath);
        }

        var volumeHeader = Big3DArrayFactory.PeekHeader(volumePath);
        var volume = new LegacyVolumeHeader(
            volumePath,
            volumeHeader.ElementType,
            volumeHeader.X,
            volumeHeader.Y,
            volumeHeader.Z,
            volumeHeader.BlocksX,
            volumeHeader.BlocksY,
            volumeHeader.BlocksZ,
            volumeHeader.IsCompressed,
            new FileInfo(volumePath).Length);
        cancellationToken.ThrowIfCancellationRequested();

        var maskPaths = Directory.EnumerateFiles(
                directory,
                "*.b3m",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    MatchCasing = MatchCasing.CaseInsensitive,
                    IgnoreInaccessible = false,
                })
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var masks = new List<LegacyMaskHeader>(maskPaths.Length);
        foreach (var maskPath in maskPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mask = ReadMaskHeader(maskPath, cancellationToken);
            if (mask.Width != volume.Width || mask.Height != volume.Height || mask.Depth != volume.Depth)
            {
                throw new InvalidDataException(
                    $"Mask file '{maskPath}' dimensions {mask.Width} x {mask.Height} x {mask.Depth} " +
                    $"do not match volume dimensions {volume.Width} x {volume.Height} x {volume.Depth}.");
            }

            masks.Add(mask);
        }

        return new LegacyProjectInfo(fullPath, directory, volume, masks);
    }

    private static LegacyMaskHeader ReadMaskHeader(string path, CancellationToken cancellationToken)
    {
        var bytes = new FileInfo(path).Length;
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1024 * 1024, FileOptions.SequentialScan);
        var prefix = LegacyMaskFile.ReadPrefix(stream, path);
        cancellationToken.ThrowIfCancellationRequested();
        var header = Big3DBitMap.PeekHeader(stream);
        return new LegacyMaskHeader(
            path,
            prefix.Name,
            prefix.R,
            prefix.G,
            prefix.B,
            prefix.A,
            prefix.Visible,
            header.SizeX,
            header.SizeY,
            header.SizeZ,
            header.BlocksX,
            header.BlocksY,
            header.BlocksZ,
            header.IsCompressed,
            bytes);
    }
}
