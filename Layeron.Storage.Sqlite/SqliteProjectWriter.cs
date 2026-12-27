using System.Runtime.InteropServices;
using System.Text.Json;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Microsoft.Data.Sqlite;

namespace Layeron.Storage.Sqlite;

/// <summary>
/// Creates the sole Layeron project schema and writes a volume. Keeps the schema initialization
/// in one place for tests and import flows.
/// </summary>
public static class SqliteProjectWriter
{
    public static void CreateVolumeProject(
        string path,
        ReadonlyBig3DArray volume,
        VolumeMetadata? metadata = null,
        bool overwrite = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(volume);

        metadata ??= new VolumeMetadata(
            volume.X, volume.Y, volume.Z, volume.ElementType, PhysicalSpacing.Unit);

        if (metadata.Width != volume.X || metadata.Height != volume.Y || metadata.Depth != volume.Z)
            throw new ArgumentException("Volume metadata dimensions do not match the volume.", nameof(metadata));
        if (metadata.ElementType != volume.ElementType)
            throw new ArgumentException("Volume metadata element type does not match the volume.", nameof(metadata));

        var fullPath = Path.GetFullPath(path);
        DeleteExistingProjectFiles(fullPath, overwrite);

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using var connection = OpenForCreate(fullPath);
        using var transaction = connection.BeginTransaction();

        InsertMeta(connection, transaction, ProjectSchema.FormatVersionKey, ProjectSchema.FormatVersion);
        InsertMeta(connection, transaction, "created_at", DateTimeOffset.UtcNow.ToString("O"));
        InsertMeta(connection, transaction, ProjectSchema.VolumeMetadataKey, SerializeVolumeMetadata(metadata));

        using (var volexCommand = connection.CreateCommand())
        {
            volexCommand.Transaction = transaction;
            volexCommand.CommandText = """
                INSERT INTO volexes(
                    id, name, dim_x, dim_y, dim_z, blocks_x, blocks_y, blocks_z,
                    block_edge, element_type, block_order, compression)
                VALUES(
                    1, 'volume', $x, $y, $z, $bx, $by, $bz,
                    $edge, $et, 0, 0)
                """;
            volexCommand.Parameters.AddWithValue("$x", volume.X);
            volexCommand.Parameters.AddWithValue("$y", volume.Y);
            volexCommand.Parameters.AddWithValue("$z", volume.Z);
            volexCommand.Parameters.AddWithValue("$bx", volume.BlocksX);
            volexCommand.Parameters.AddWithValue("$by", volume.BlocksY);
            volexCommand.Parameters.AddWithValue("$bz", volume.BlocksZ);
            volexCommand.Parameters.AddWithValue("$edge", ProjectSchema.BlockEdge);
            volexCommand.Parameters.AddWithValue("$et", (int)volume.ElementType);
            volexCommand.ExecuteNonQuery();
        }

        using (var blockCommand = connection.CreateCommand())
        {
            blockCommand.Transaction = transaction;
            blockCommand.CommandText = """
                INSERT INTO volex_blocks(volex_id, block_index, state, payload)
                VALUES(1, $i, 2, $p)
                """;
            var indexParameter = blockCommand.Parameters.Add("$i", SqliteType.Integer);
            var payloadParameter = blockCommand.Parameters.Add("$p", SqliteType.Blob);
            blockCommand.Prepare();

            WriteBlocks(volume, indexParameter, payloadParameter, blockCommand);
        }

        transaction.Commit();
    }

    /// <summary>
    /// Opens a brand-new project database in bulk-build mode. The caller owns the connection and
    /// must insert the metadata/volex rows and commit its own transactions.
    /// </summary>
    internal static SqliteConnection OpenForCreate(string fullPath)
    {
        SqliteProvider.EnsureInitialized();

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        connection.Open();

        try
        {
            SqliteProject.Exec(connection, "PRAGMA page_size=65536");
            SqliteProject.Exec(connection, "PRAGMA auto_vacuum=INCREMENTAL");
            SqliteProject.Exec(connection, "PRAGMA journal_mode=OFF");
            SqliteProject.Exec(connection, "PRAGMA synchronous=OFF");
            SqliteProject.Exec(connection, "PRAGMA locking_mode=EXCLUSIVE");
            SqliteProject.Exec(connection, "PRAGMA cache_size=-32768");
            SqliteProject.Exec(connection, "PRAGMA temp_store=MEMORY");
            CreateSchema(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static string SerializeVolumeMetadata(VolumeMetadata metadata) =>
        JsonSerializer.Serialize(new VolumeMetadataDocument(
            metadata.Spacing.X, metadata.Spacing.Y, metadata.Spacing.Z, metadata.Unit));

    internal static void InsertMeta(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        string value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v)";
        command.Parameters.AddWithValue("$k", key);
        command.Parameters.AddWithValue("$v", value);
        command.ExecuteNonQuery();
    }

    internal static void DeleteExistingProjectFiles(string fullPath, bool overwrite)
    {
        if (File.Exists(fullPath))
        {
            if (!overwrite)
                throw new IOException($"Project file already exists: '{fullPath}'.");
            File.Delete(fullPath);
        }

        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = fullPath + suffix;
            if (File.Exists(sidecar))
                File.Delete(sidecar);
        }
    }

    internal static void DeleteSidecars(string fullPath)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = fullPath + suffix;
            if (File.Exists(sidecar))
                File.Delete(sidecar);
        }
    }

    private static void CreateSchema(SqliteConnection connection)
    {
        SqliteProject.Exec(connection, """
            CREATE TABLE meta(
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE volexes(
                id           INTEGER PRIMARY KEY,
                name         TEXT    NOT NULL,
                dim_x        INTEGER NOT NULL,
                dim_y        INTEGER NOT NULL,
                dim_z        INTEGER NOT NULL,
                blocks_x     INTEGER NOT NULL,
                blocks_y     INTEGER NOT NULL,
                blocks_z     INTEGER NOT NULL,
                block_edge   INTEGER NOT NULL,
                element_type INTEGER NOT NULL,
                block_order  INTEGER NOT NULL,
                compression  INTEGER NOT NULL
            );
            CREATE TABLE volex_blocks(
                id          INTEGER PRIMARY KEY,
                volex_id    INTEGER NOT NULL REFERENCES volexes(id) ON DELETE CASCADE,
                block_index INTEGER NOT NULL,
                state       INTEGER NOT NULL,
                payload     BLOB    NOT NULL,
                UNIQUE(volex_id, block_index)
            );
            CREATE TABLE masks(
                id           INTEGER PRIMARY KEY,
                name         TEXT    NOT NULL,
                dim_x        INTEGER NOT NULL,
                dim_y        INTEGER NOT NULL,
                dim_z        INTEGER NOT NULL,
                blocks_x     INTEGER NOT NULL,
                blocks_y     INTEGER NOT NULL,
                blocks_z     INTEGER NOT NULL,
                block_edge   INTEGER NOT NULL,
                block_order  INTEGER NOT NULL,
                compression  INTEGER NOT NULL,
                color_argb   INTEGER,
                visible      INTEGER NOT NULL DEFAULT 0 CHECK(visible IN (0, 1))
            );
            CREATE TABLE mask_blocks(
                id          INTEGER PRIMARY KEY,
                mask_id     INTEGER NOT NULL REFERENCES masks(id) ON DELETE CASCADE,
                block_index INTEGER NOT NULL,
                state       INTEGER NOT NULL CHECK(state IN (1, 2)),
                payload     BLOB    NOT NULL,
                UNIQUE(mask_id, block_index)
            );
            PRAGMA user_version=1;
            """);
    }

    private static void WriteBlocks(
        ReadonlyBig3DArray volume,
        SqliteParameter indexParameter,
        SqliteParameter payloadParameter,
        SqliteCommand command)
    {
        var blockBytes = ReadonlyBig3DArray.BlockVolumeElements *
                         (volume.ElementType == PixelElementType.UInt16 ? 2 : 1);
        var buffer = new byte[blockBytes];
        switch (volume)
        {
            case ReadonlyBig3DArray<byte> v8:
                for (var i = 0; i < v8.BlockCount; i++)
                {
                    v8.GetBlockSpan(i).CopyTo(buffer);
                    indexParameter.Value = i;
                    payloadParameter.Value = buffer;
                    command.ExecuteNonQuery();
                }
                break;
            case ReadonlyBig3DArray<ushort> v16:
                for (var i = 0; i < v16.BlockCount; i++)
                {
                    MemoryMarshal.AsBytes(v16.GetBlockSpan(i)).CopyTo(buffer);
                    indexParameter.Value = i;
                    payloadParameter.Value = buffer;
                    command.ExecuteNonQuery();
                }
                break;
            default:
                throw new NotSupportedException($"Unsupported volume type {volume.GetType().Name}.");
        }
    }

    private sealed record VolumeMetadataDocument(
        double SpacingX,
        double SpacingY,
        double SpacingZ,
        string? Unit);
}

