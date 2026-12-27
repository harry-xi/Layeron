using System.Diagnostics;
using System.Globalization;
using Layeron.Big3DArray;
using Layeron.Contracts;

namespace Layeron.Storage.Sqlite;

/// <summary>
/// Imports a legacy split-file project (<c>volume.b3d</c> + <c>.b3m</c> masks) into a new
/// SQLite <c>.layeron</c> project. The legacy files are loaded into memory with the existing
/// <see cref="Big3DArrayFactory.Load"/> / <see cref="Big3DBitMap.LoadStream"/> IO, then written
/// through the normal project creation and <see cref="SqliteProject.SaveMaskBlocks"/> save paths.
/// </summary>
public static class LegacyProjectImporter
{
    public static LegacyImportResult Import(
        LegacyProjectInfo project,
        string targetPath,
        bool overwrite = false,
        IProgress<LegacyImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        var fullTarget = Path.GetFullPath(targetPath);
        if (Directory.Exists(fullTarget))
            throw new IOException($"Project target is a directory: '{fullTarget}'.");
        if (File.Exists(fullTarget) && !overwrite)
            throw new IOException($"Project file already exists: '{fullTarget}'.");
        if (SamePath(fullTarget, project.Volume.Path) ||
            project.Masks.Any(mask => SamePath(fullTarget, mask.Path)))
        {
            throw new IOException("The target project path must differ from the legacy source files.");
        }

        var directory = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = fullTarget + ".tmp";
        DeleteBestEffort(tempPath);
        SqliteProjectWriter.DeleteSidecars(tempPath);

        var stopwatch = Stopwatch.StartNew();
        var maskTotal = project.Masks.Count;
        var lastReportTimestamp = 0L;
        var lastStage = (LegacyImportStage)(-1);
        void Report(
            LegacyImportStage stage,
            double fraction,
            string? layerName = null,
            long completed = 0,
            long total = 0,
            bool force = false)
        {
            if (progress is null)
                return;

            var now = Stopwatch.GetTimestamp();
            if (!force && stage == lastStage && now - lastReportTimestamp < Stopwatch.Frequency / 20)
                return;

            lastReportTimestamp = now;
            lastStage = stage;
            progress.Report(new LegacyImportProgress(
                stage,
                Math.Clamp(fraction, 0.0, 1.0),
                layerName,
                (int)Math.Min(completed, int.MaxValue),
                (int)Math.Min(total, int.MaxValue)));
        }

        try
        {
            Report(LegacyImportStage.Preparing, 0.0, "volume", 0, maskTotal + 1, force: true);
            cancellationToken.ThrowIfCancellationRequested();

            // Step 1: load legacy data into memory using the existing Big3DArray IO.
            var volume = LoadLegacyVolume(project.Volume);
            EnsureSameVolume(volume, project.Volume);
            Report(LegacyImportStage.Preparing, 0.05, "volume", 1, maskTotal + 1, force: true);

            var masks = new List<LoadedMask>(maskTotal);
            for (var i = 0; i < maskTotal; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var expected = project.Masks[i];
                var (mask, bitmap) = LoadLegacyMask(expected);
                if (!bitmap.MatchesDimensions(volume.X, volume.Y, volume.Z))
                {
                    throw new InvalidDataException(
                        $"Mask file '{mask.Path}' dimensions {mask.Width} x {mask.Height} x {mask.Depth} " +
                        $"do not match volume dimensions {volume.X} x {volume.Y} x {volume.Z}.");
                }

                masks.Add(new LoadedMask(mask, bitmap));
                Report(
                    LegacyImportStage.Preparing,
                    0.05 + 0.10 * (i + 1) / Math.Max(1, maskTotal),
                    mask.Name,
                    i + 2,
                    maskTotal + 1,
                    force: true);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Step 2: write through the normal project creation and mask save paths.
            var metadata = new VolumeMetadata(
                volume.X, volume.Y, volume.Z, volume.ElementType, PhysicalSpacing.Unit);
            Report(LegacyImportStage.WritingVolume, 0.15, "volume", 0, 1, force: true);
            SqliteProjectWriter.CreateVolumeProject(tempPath, volume, metadata, overwrite: true);
            cancellationToken.ThrowIfCancellationRequested();
            Report(LegacyImportStage.WritingVolume, 0.55, "volume", 1, 1, force: true);

            long storedMaskBlocks = 0;
            using (var targetProject = SqliteProject.OpenReadWrite(tempPath))
            {
                for (var i = 0; i < masks.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var loaded = masks[i];
                    Report(
                        LegacyImportStage.WritingMasks,
                        0.55 + 0.35 * i / Math.Max(1, masks.Count),
                        $"{loaded.Header.Name} ({i + 1}/{masks.Count})",
                        i,
                        masks.Count,
                        force: true);

                    var record = targetProject.CreateMask(
                        loaded.Header.Name,
                        loaded.Header.ColorArgb,
                        loaded.Header.Visible);
                    var allBlocks = new int[loaded.Bitmap.BlockCount];
                    for (var block = 0; block < allBlocks.Length; block++)
                        allBlocks[block] = block;

                    targetProject.SaveMaskBlocks(record.Id, allBlocks, loaded.Bitmap, cancellationToken);
                    storedMaskBlocks += loaded.Bitmap.OccupiedBlockCount;
                    targetProject.SetMeta($"import.mask.{record.Id}.source", loaded.Header.Path);
                    targetProject.SetMeta(
                        $"import.mask.{record.Id}.stored_blocks",
                        loaded.Bitmap.OccupiedBlockCount.ToString(CultureInfo.InvariantCulture));
                    Report(
                        LegacyImportStage.WritingMasks,
                        0.55 + 0.35 * (i + 1) / Math.Max(1, masks.Count),
                        $"{loaded.Header.Name} ({i + 1}/{masks.Count})",
                        i + 1,
                        masks.Count,
                        force: true);
                }

                targetProject.SetMeta("import.completed", "1");
                targetProject.SetMeta("import.completed_at", DateTimeOffset.UtcNow.ToString("O"));
                targetProject.SetMeta("import.mask_count", masks.Count.ToString(CultureInfo.InvariantCulture));
                targetProject.SetMeta("import.volume_blocks", project.VolumeBlockCount.ToString(CultureInfo.InvariantCulture));
                targetProject.SetMeta("import.stored_mask_blocks", storedMaskBlocks.ToString(CultureInfo.InvariantCulture));
                targetProject.SetMeta("import.source_directory", project.SourceDirectory);
                targetProject.SetMeta("import.source_volume", Path.GetFileName(project.Volume.Path));
                targetProject.Checkpoint();
            }

            SqliteProjectWriter.DeleteSidecars(tempPath);
            Report(LegacyImportStage.Finalizing, 0.99, "finalizing", 1, 1, force: true);

            File.Move(tempPath, fullTarget, overwrite: true);
            // Remove stale sidecars that belonged to a replaced project, never to the new temp db.
            SqliteProjectWriter.DeleteSidecars(fullTarget);

            stopwatch.Stop();
            Report(LegacyImportStage.Finalizing, 1.0, "done", 1, 1, force: true);

            return new LegacyImportResult(
                fullTarget,
                masks.Count,
                project.VolumeBlockCount,
                storedMaskBlocks,
                project.TotalFileBytes,
                stopwatch.Elapsed);
        }
        catch
        {
            DeleteBestEffort(tempPath);
            try
            {
                SqliteProjectWriter.DeleteSidecars(tempPath);
            }
            catch
            {
                // Best-effort cleanup of a failed import.
            }

            throw;
        }
    }

    private static ReadonlyBig3DArray LoadLegacyVolume(LegacyVolumeHeader expected)
    {
        try
        {
            return Big3DArrayFactory.Load(expected.Path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidDataException(
                $"Legacy volume file '{expected.Path}' could not be read: {ex.Message}", ex);
        }
    }

    private static (LegacyMaskHeader Header, Big3DBitMap Bitmap) LoadLegacyMask(LegacyMaskHeader expected)
    {
        try
        {
            using var stream = new FileStream(
                expected.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1024 * 1024, FileOptions.SequentialScan);
            var prefix = LegacyMaskFile.ReadPrefix(stream, expected.Path);
            var bitmap = Big3DBitMap.LoadStream(stream);

            var actual = new LegacyMaskHeader(
                expected.Path,
                prefix.Name,
                prefix.R,
                prefix.G,
                prefix.B,
                prefix.A,
                prefix.Visible,
                bitmap.SizeX,
                bitmap.SizeY,
                bitmap.SizeZ,
                bitmap.BlocksX,
                bitmap.BlocksY,
                bitmap.BlocksZ,
                expected.IsCompressed,
                expected.FileBytes);
            EnsureSameMask(actual, expected);
            return (actual, bitmap);
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("Legacy mask", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidDataException(
                $"Legacy mask file '{expected.Path}' could not be read: {ex.Message}", ex);
        }
    }

    private static void EnsureSameVolume(ReadonlyBig3DArray actual, LegacyVolumeHeader expected)
    {
        if (actual.ElementType != expected.ElementType ||
            actual.X != expected.Width || actual.Y != expected.Height || actual.Z != expected.Depth ||
            actual.BlocksX != expected.BlocksX || actual.BlocksY != expected.BlocksY || actual.BlocksZ != expected.BlocksZ)
        {
            throw new InvalidDataException(
                $"Legacy volume '{expected.Path}' changed after preflight; inspect the source again.");
        }
    }

    private static void EnsureSameMask(LegacyMaskHeader actual, LegacyMaskHeader expected)
    {
        if (actual.Width != expected.Width || actual.Height != expected.Height || actual.Depth != expected.Depth ||
            actual.BlocksX != expected.BlocksX || actual.BlocksY != expected.BlocksY || actual.BlocksZ != expected.BlocksZ ||
            !string.Equals(actual.Name, expected.Name, StringComparison.Ordinal) ||
            actual.R != expected.R || actual.G != expected.G || actual.B != expected.B || actual.A != expected.A ||
            actual.Visible != expected.Visible)
        {
            throw new InvalidDataException(
                $"Legacy mask '{expected.Path}' changed after preflight; inspect the source again.");
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a),
            Path.GetFullPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void DeleteBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record LoadedMask(LegacyMaskHeader Header, Big3DBitMap Bitmap);
}
