using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Layeron.Big3DArray;
using Layeron.Contracts;
using Layeron.Core.Masks;
using Microsoft.Data.Sqlite;

namespace Layeron.Storage.Sqlite;

/// <summary>
/// Owns one long-lived SQLite project connection. The connection stays open for the whole session
/// and is released only when the project/app is closed; all operations on it are serialized.
/// The schema is the sole baseline (no legacy schema is read or maintained).
/// </summary>
public sealed class SqliteProject : IMaskStore, IDisposable
{
    private const int BlockVoxels = ProjectSchema.BlockEdge * ProjectSchema.BlockEdge * ProjectSchema.BlockEdge;
    private static readonly JsonSerializerOptions MetadataJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();
    private bool _disposed;

    private SqliteProject(SqliteConnection connection, string path, IReadOnlyList<VolexInfo> volexes)
    {
        _connection = connection;
        Path = path;
        Volexes = volexes;
    }

    public string Path { get; }

    public IReadOnlyList<VolexInfo> Volexes { get; }

    /// <summary>Opens a read-only connection (inspection and tests). The connection stays alive until disposed.</summary>
    public static SqliteProject OpenReadOnly(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("Layeron project file not found.", path);

        SqliteProvider.EnsureInitialized();

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        connection.Open();

        try
        {
            Exec(connection, "PRAGMA busy_timeout=5000");
            Exec(connection, "PRAGMA foreign_keys=ON");
            Exec(connection, "PRAGMA cache_size=-16384");
            Exec(connection, "PRAGMA temp_store=MEMORY");

            ValidateSchema(connection);
            return new SqliteProject(connection, path, ReadVolexes(connection));
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens the project with a persistent read-write connection used for the entire session.
    /// Closing the project (or the application) disposes this connection.
    /// </summary>
    public static SqliteProject OpenReadWrite(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("Layeron project file not found.", path);

        SqliteProvider.EnsureInitialized();

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        connection.Open();

        try
        {
            Exec(connection, "PRAGMA journal_mode=WAL");
            Exec(connection, "PRAGMA synchronous=NORMAL");
            Exec(connection, "PRAGMA foreign_keys=ON");
            Exec(connection, "PRAGMA busy_timeout=5000");
            Exec(connection, "PRAGMA cache_size=-16384");
            Exec(connection, "PRAGMA temp_store=MEMORY");

            ValidateSchema(connection);
            return new SqliteProject(connection, path, ReadVolexes(connection));
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public VolumeMetadata ReadVolumeMetadata()
    {
        var volex = FindVolex();

        var spacing = PhysicalSpacing.Unit;
        string? unit = null;

        var json = ReadMeta(ProjectSchema.VolumeMetadataKey);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var document = JsonSerializer.Deserialize<VolumeMetadataDocument>(json, MetadataJsonOptions);
                if (document is not null)
                {
                    var candidate = new PhysicalSpacing(
                        document.SpacingX, document.SpacingY, document.SpacingZ);
                    if (candidate.IsPositiveFinite)
                        spacing = candidate;
                    unit = document.Unit;
                }
            }
            catch (JsonException)
            {
                // Missing/corrupt spacing degrades to 1:1:1 instead of blocking the volume.
            }
        }

        return new VolumeMetadata(
            volex.DimX,
            volex.DimY,
            volex.DimZ,
            volex.ElementType,
            spacing,
            unit);
    }

    public ReadonlyBig3DArray LoadVolume()
    {
        var volex = FindVolex();
        if (volex.BlockOrder != BlockOrder.XFastest)
        {
            throw new InvalidDataException(
                $"Volex '{volex.Name}' uses block order {volex.BlockOrder}; volumes must be x-fastest.");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return volex.ElementType switch
            {
                PixelElementType.Byte => LoadVolumeCore<byte>(volex),
                PixelElementType.UInt16 => LoadVolumeCore<ushort>(volex),
                _ => throw new InvalidDataException(
                    $"Volex '{volex.Name}' has unsupported element type {volex.ElementType}."),
            };
        }
    }

    // ── Mask metadata (IMaskStore) ───────────────────────────────────────

    public IReadOnlyList<MaskRecord> ReadMasks()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var result = new List<MaskRecord>();
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT id, name, dim_x, dim_y, dim_z, blocks_x, blocks_y, blocks_z,
                       block_edge, color_argb, visible
                FROM masks
                ORDER BY id
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new MaskRecord(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.GetInt32(6),
                    reader.GetInt32(7),
                    reader.GetInt32(8),
                    reader.IsDBNull(9) ? null : reader.GetInt32(9),
                    reader.GetInt32(10) != 0));
            }

            return result;
        }
    }

    public MaskRecord CreateMask(string name, int? colorArgb, bool visible)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var volex = FindVolex();
            using var transaction = _connection.BeginTransaction();
            using (var command = _connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO masks(
                        name, dim_x, dim_y, dim_z, blocks_x, blocks_y, blocks_z,
                        block_edge, block_order, compression, color_argb, visible)
                    VALUES(
                        $name, $x, $y, $z, $bx, $by, $bz,
                        $edge, 1, 1, $color, $visible)
                    """;
                command.Parameters.AddWithValue("$name", name);
                command.Parameters.AddWithValue("$x", volex.DimX);
                command.Parameters.AddWithValue("$y", volex.DimY);
                command.Parameters.AddWithValue("$z", volex.DimZ);
                command.Parameters.AddWithValue("$bx", volex.BlocksX);
                command.Parameters.AddWithValue("$by", volex.BlocksY);
                command.Parameters.AddWithValue("$bz", volex.BlocksZ);
                command.Parameters.AddWithValue("$edge", ProjectSchema.BlockEdge);
                command.Parameters.AddWithValue("$color", (object?)colorArgb ?? DBNull.Value);
                command.Parameters.AddWithValue("$visible", visible ? 1 : 0);
                command.ExecuteNonQuery();
            }

            long id;
            using (var idCommand = _connection.CreateCommand())
            {
                idCommand.Transaction = transaction;
                idCommand.CommandText = "SELECT last_insert_rowid()";
                id = (long)idCommand.ExecuteScalar()!;
            }

            transaction.Commit();
            return new MaskRecord(
                id,
                name,
                volex.DimX,
                volex.DimY,
                volex.DimZ,
                volex.BlocksX,
                volex.BlocksY,
                volex.BlocksZ,
                ProjectSchema.BlockEdge,
                colorArgb,
                visible);
        }
    }

    public void RenameMask(long id, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ExecuteMaskUpdate(
            "UPDATE masks SET name = $value WHERE id = $id",
            id,
            SqliteType.Text,
            name);
    }

    public void SetMaskVisible(long id, bool visible) =>
        ExecuteMaskUpdate(
            "UPDATE masks SET visible = $value WHERE id = $id",
            id,
            SqliteType.Integer,
            visible ? 1 : 0);

    public void SetMaskColor(long id, int? colorArgb) =>
        ExecuteMaskUpdate(
            "UPDATE masks SET color_argb = $value WHERE id = $id",
            id,
            SqliteType.Integer,
            colorArgb);

    public void DeleteMask(long id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM masks WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            if (command.ExecuteNonQuery() == 0)
                throw new KeyNotFoundException($"Mask {id} was not found.");
            transaction.Commit();
        }
    }

    public Big3DBitMap LoadMask(long id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var info = ReadMaskInfo(id);

            var bitmap = new Big3DBitMap(info.DimX, info.DimY, info.DimZ);
            var words = new ulong[Big3DBitMap.BlockWordCount];
            var packed = new byte[ProjectSchema.MaskBlockBytes];

            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT block_index, state, payload
                FROM mask_blocks
                WHERE mask_id = $mask
                ORDER BY block_index
                """;
            command.Parameters.AddWithValue("$mask", id);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = reader.GetInt64(0);
                var state = reader.GetInt32(1);

                var bz = (int)(index % info.BlocksZ);
                var by = (int)(index / info.BlocksZ % info.BlocksY);
                var bx = (int)(index / ((long)info.BlocksZ * info.BlocksY));
                if ((uint)bx >= (uint)info.BlocksX || (uint)by >= (uint)info.BlocksY || (uint)bz >= (uint)info.BlocksZ)
                {
                    throw new InvalidDataException(
                        $"Mask '{info.Name}' block index {index} is outside {info.BlocksX}x{info.BlocksY}x{info.BlocksZ}.");
                }

                if (state == 1)
                {
                    Array.Fill(words, ulong.MaxValue);
                }
                else if (state == 2)
                {
                    var payload = reader.GetFieldValue<byte[]>(2);
                    DecodeMaskPayload(info, index, payload, packed, cancellationToken);
                    PackedBytesToWords(packed, words);
                }
                else
                {
                    throw new InvalidDataException(
                        $"Mask '{info.Name}' block {index} has invalid state {state}.");
                }

                bitmap.SetBlockPacked(bx, by, bz, words);
            }

            return bitmap;
        }
    }

    public void SaveMaskBlocks(
        long id,
        IReadOnlyCollection<int> blockIndices,
        Big3DBitMap bitmap,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(blockIndices);
        ArgumentNullException.ThrowIfNull(bitmap);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var info = ReadMaskInfo(id);
            if (!bitmap.MatchesDimensions(info.DimX, info.DimY, info.DimZ))
            {
                throw new ArgumentException(
                    "Bitmap dimensions do not match the stored mask dimensions.", nameof(bitmap));
            }

            // Collect the block operations first so large saves can gzip mixed blocks in parallel
            // before the single serialized SQLite writer commits them.
            var operations = new List<MaskBlockSaveOperation>();
            var words = new ulong[Big3DBitMap.BlockWordCount];
            foreach (var index in blockIndices.Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (index < 0)
                    throw new ArgumentOutOfRangeException(nameof(blockIndices), $"Invalid mask block index {index}.");
                var bz = index % info.BlocksZ;
                var by = index / info.BlocksZ % info.BlocksY;
                var bx = index / (info.BlocksZ * info.BlocksY);
                if (bx >= info.BlocksX || by >= info.BlocksY || bz >= info.BlocksZ)
                    throw new ArgumentOutOfRangeException(nameof(blockIndices), $"Invalid mask block index {index}.");

                var occupation = bitmap.GetBlockOccupation(bx, by, bz);
                if (occupation == Big3DBitMap.BlockOccupation.Empty)
                    operations.Add(new MaskBlockSaveOperation(index, 0, null, null));
                else if (occupation == Big3DBitMap.BlockOccupation.Full)
                    operations.Add(new MaskBlockSaveOperation(index, 1, null, Array.Empty<byte>()));
                else
                {
                    bitmap.CopyBlockPacked(bx, by, bz, words);
                    var packed = WordsToPackedBytes(words);
                    operations.Add(new MaskBlockSaveOperation(index, 2, packed, null));
                }
            }

            var mixed = new List<int>();
            for (var i = 0; i < operations.Count; i++)
            {
                if (operations[i].State == 2)
                    mixed.Add(i);
            }

            if (mixed.Count == 1)
            {
                var operation = operations[mixed[0]];
                operation.Payload = Compress(operation.Packed!);
            }
            else if (mixed.Count > 1)
            {
                Parallel.ForEach(
                    mixed,
                    CompressionParallelism,
                    i =>
                    {
                        var operation = operations[i];
                        operation.Payload = Compress(operation.Packed!);
                    });
            }

            using var transaction = _connection.BeginTransaction();
            using var deleteCommand = _connection.CreateCommand();
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "DELETE FROM mask_blocks WHERE mask_id = $mask AND block_index = $index";
            deleteCommand.Parameters.AddWithValue("$mask", id);
            var deleteIndex = deleteCommand.Parameters.Add("$index", SqliteType.Integer);
            deleteCommand.Prepare();

            using var upsertCommand = _connection.CreateCommand();
            upsertCommand.Transaction = transaction;
            upsertCommand.CommandText = """
                INSERT INTO mask_blocks(mask_id, block_index, state, payload)
                VALUES($mask, $index, $state, $payload)
                ON CONFLICT(mask_id, block_index)
                DO UPDATE SET state = excluded.state, payload = excluded.payload
                """;
            upsertCommand.Parameters.AddWithValue("$mask", id);
            var upsertIndex = upsertCommand.Parameters.Add("$index", SqliteType.Integer);
            var upsertState = upsertCommand.Parameters.Add("$state", SqliteType.Integer);
            var upsertPayload = upsertCommand.Parameters.Add("$payload", SqliteType.Blob);
            upsertCommand.Prepare();

            foreach (var operation in operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (operation.State == 0)
                {
                    deleteIndex.Value = operation.Index;
                    deleteCommand.ExecuteNonQuery();
                    continue;
                }

                upsertIndex.Value = operation.Index;
                upsertState.Value = operation.State;
                upsertPayload.Value = operation.Payload!;
                upsertCommand.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>Checkpoints pending WAL pages into the main project file.</summary>
    public void Checkpoint()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Exec(_connection, "PRAGMA wal_checkpoint(TRUNCATE)");
        }
    }

    /// <summary>Writes one audit/meta key, replacing an existing value.</summary>
    internal void SetMeta(string key, string value)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO meta(key, value) VALUES($k, $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """;
            command.Parameters.AddWithValue("$k", key);
            command.Parameters.AddWithValue("$v", value);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _connection.Dispose();
        }
    }

    // ── Volex internals ──────────────────────────────────────────────────

    private VolexInfo FindVolex() =>
        Volexes.FirstOrDefault(v => v.Name == "volume")
        ?? Volexes.FirstOrDefault()
        ?? throw new InvalidDataException("Project contains no volex.");

    private ReadonlyBig3DArray LoadVolumeCore<T>(VolexInfo volex) where T : unmanaged
    {
        var blocks = LoadRawBlocks(volex);
        return ReadonlyBig3DArray<T>.FromRawBlocks(volex.DimX, volex.DimY, volex.DimZ, blocks);
    }

    private byte[][] LoadRawBlocks(VolexInfo volex)
    {
        var expectedCount = checked(volex.BlocksX * volex.BlocksY * volex.BlocksZ);
        var blocks = new byte[expectedCount][];
        var blockBytes = BlockVoxels * (volex.ElementType == PixelElementType.UInt16 ? 2 : 1);

        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT block_index, state, payload
            FROM volex_blocks
            WHERE volex_id = $volex
            ORDER BY block_index
            """;
        command.Parameters.AddWithValue("$volex", volex.Id);

        using var reader = command.ExecuteReader();
        var expectedIndex = 0;
        while (reader.Read())
        {
            var index = reader.GetInt64(0);
            var state = reader.GetInt32(1);
            var payload = reader.GetFieldValue<byte[]>(2);

            if (index != expectedIndex)
            {
                throw new InvalidDataException(
                    $"Volex '{volex.Name}' is missing block {expectedIndex} (found {index}).");
            }

            if (state != 2)
            {
                throw new InvalidDataException(
                    $"Volex '{volex.Name}' block {index} has invalid state {state}; expected 2.");
            }

            blocks[expectedIndex] = DecodePayload(volex, index, payload, blockBytes);
            expectedIndex++;
        }

        if (expectedIndex != expectedCount)
        {
            throw new InvalidDataException(
                $"Volex '{volex.Name}' expected {expectedCount} blocks, got {expectedIndex}.");
        }

        return blocks;
    }

    private static byte[] DecodePayload(VolexInfo volex, long index, byte[] payload, int expectedBytes)
    {
        if (volex.Compression == BlockCompression.None)
        {
            if (payload.Length != expectedBytes)
            {
                throw new InvalidDataException(
                    $"Volex '{volex.Name}' block {index} payload is {payload.Length} bytes; expected {expectedBytes}.");
            }

            return payload;
        }

        if (volex.Compression != BlockCompression.GZip)
        {
            throw new InvalidDataException(
                $"Volex '{volex.Name}' uses unsupported compression {volex.Compression}.");
        }

        using var input = new MemoryStream(payload, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        var decoded = new byte[expectedBytes];
        gzip.ReadExactly(decoded);
        return decoded;
    }

    private string? ReadMeta(string key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT value FROM meta WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string;
        }
    }

    private static void ValidateSchema(SqliteConnection connection)
    {
        var userVersion = ScalarLong(connection, "PRAGMA user_version");
        if (userVersion != ProjectSchema.UserVersion)
        {
            throw new InvalidDataException(
                $"Unsupported Layeron project schema version {userVersion}; expected {ProjectSchema.UserVersion}.");
        }

        foreach (var table in new[] { "meta", "volexes", "volex_blocks", "masks", "mask_blocks" })
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
            check.Parameters.AddWithValue("$name", table);
            if (Convert.ToInt64(check.ExecuteScalar()) == 0)
                throw new InvalidDataException($"Not a Layeron project: missing table '{table}'.");
        }
    }

    private static List<VolexInfo> ReadVolexes(SqliteConnection connection)
    {
        var result = new List<VolexInfo>();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, name, dim_x, dim_y, dim_z, blocks_x, blocks_y, blocks_z,
                   block_edge, element_type, block_order, compression
            FROM volexes
            ORDER BY id
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new VolexInfo(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetInt32(8),
                (PixelElementType)reader.GetInt32(9),
                (BlockOrder)reader.GetInt32(10),
                (BlockCompression)reader.GetInt32(11)));
        }

        return result;
    }

    private MaskRecord ReadMaskInfo(long id)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT id, name, dim_x, dim_y, dim_z, blocks_x, blocks_y, blocks_z,
                   block_edge, color_argb, visible, block_order
            FROM masks
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new KeyNotFoundException($"Mask {id} was not found.");

        var record = new MaskRecord(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetInt32(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.GetInt32(10) != 0);
        var order = (BlockOrder)reader.GetInt32(11);
        if (order != BlockOrder.ZFastest)
        {
            throw new InvalidDataException(
                $"Mask '{record.Name}' uses block order {order}; masks must be z-fastest.");
        }

        return record;
    }

    private void ExecuteMaskUpdate(string sql, long id, SqliteType valueType, object? value)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.Add("$value", valueType).Value = value ?? DBNull.Value;
            if (command.ExecuteNonQuery() == 0)
                throw new KeyNotFoundException($"Mask {id} was not found.");
            transaction.Commit();
        }
    }

    private static void DecodeMaskPayload(
        MaskRecord info,
        long index,
        byte[] payload,
        byte[] destination,
        CancellationToken cancellationToken)
    {
        if (payload.Length == 0)
            throw new InvalidDataException($"Mask '{info.Name}' block {index} has an empty payload.");

        using var input = new MemoryStream(payload, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        try
        {
            gzip.ReadExactly(destination);
        }
        catch (EndOfStreamException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException(
                $"Mask '{info.Name}' block {index} compressed payload is truncated.");
        }

        if (gzip.ReadByte() != -1)
            throw new InvalidDataException($"Mask '{info.Name}' block {index} payload has trailing data.");
    }

    private static void PackedBytesToWords(byte[] packed, ulong[] words)
    {
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.Cast<byte, ulong>(packed.AsSpan()).CopyTo(words);
            return;
        }

        for (var i = 0; i < words.Length; i++)
            words[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(packed.AsSpan(i * 8, 8));
    }

    private static byte[] WordsToPackedBytes(ulong[] words)
    {
        var packed = new byte[words.Length * sizeof(ulong)];
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(words.AsSpan()).CopyTo(packed);
            return packed;
        }

        for (var i = 0; i < words.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(packed.AsSpan(i * 8, 8), words[i]);
        return packed;
    }

    private static readonly ParallelOptions CompressionParallelism = new()
    {
        MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 12),
    };

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream(data.Length / 3 + 64);
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(data);
        return output.ToArray();
    }

    private sealed class MaskBlockSaveOperation(int index, int state, byte[]? packed, byte[]? payload)
    {
        public int Index { get; } = index;
        public int State { get; } = state;
        public byte[]? Packed { get; } = packed;
        public byte[]? Payload { get; set; } = payload;
    }

    internal static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private sealed record VolumeMetadataDocument(
        double SpacingX,
        double SpacingY,
        double SpacingZ,
        string? Unit);
}
