using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Layeron.Big3DArray;
using Microsoft.Data.Sqlite;

namespace SqliteVolumeBench;

/// <summary>
/// Experiment: store the real Layeron scene (volume + masks) in SQLite in the same
/// block-oriented shape the app uses today (64^3 blocks, packed 1-bit mask blocks),
/// then compare against the native .b3d/.b3m files.
/// </summary>
internal static class Program
{
    const int BlockEdge = 64;
    const int BlockVoxels = BlockEdge * BlockEdge * BlockEdge;          // 262144
    const int MaskBlockBytes = BlockVoxels / 8;                          // 32768
    const int VolumeHeaderBytes = 33;

    static int BlockBytes(int elementType) => BlockVoxels * (elementType == 1 ? 2 : 1);
    static int BlockBytes(Layer layer) => BlockBytes(layer.ElementType);

    static string _dataDir = @"C:\Users\harry\Desktop\shen-png";
    static string _workDir = Path.Combine(Environment.CurrentDirectory, "out");
    static int _cacheMb = 256;

    static int Main(string[] args)
    {
        InstallNativeSqliteResolver();
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());

        var command = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "all";
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--data" && i + 1 < args.Length) _dataDir = args[++i];
            else if (args[i] == "--work" && i + 1 < args.Length) _workDir = args[++i];
            else if (args[i] == "--cache" && i + 1 < args.Length) _cacheMb = int.Parse(args[++i]);
        }

        Directory.CreateDirectory(_workDir);
        Console.WriteLine($"priority: {ApplyForegroundPriority()}");
        Console.WriteLine($"data : {_dataDir}");
        Console.WriteLine($"work : {_workDir}");
        Console.WriteLine($"sqlite: {SQLiteVersion()}");
        Console.WriteLine();

        try
        {
            switch (command)
            {
                case "ratio": Ratio(); break;
                case "tune": Tune(); break;
                case "build": Build(); break;
                case "bench": Bench(); break;
                case "memory": MemoryExisting(); break;
                case "mem-existing": MemoryExisting(); break;
                case "mem-sqlite": MemorySqlite(_cacheMb); break;
                case "probe": Probe(); break;
                case "verify": Verify(); break;
                case "scan-options": ScanOptions(); break;
                case "scan-cache": ScanCache(); break;
                case "mem-random": MemRandom(); break;
                case "slices": Slices(); break;
                case "session": Session(); break;
                case "compress": Compress(); break;
                case "cow": Cow(); break;
                case "all":
                    Ratio();
                    Tune();
                    Build();
                    Bench();
                    break;
                default:
                    Console.Error.WriteLine($"unknown command '{command}' (ratio|tune|build|bench|all)");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }

        return 0;
    }

    // ---------------------------------------------------------------- setup

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess, int processInformationClass, ref PROCESS_POWER_THROTTLING_STATE state, uint size);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint milliseconds);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    /// <summary>
    /// Approximate a foreground scheduling class: High priority, highest thread priority, 1 ms
    /// timer resolution and no EcoQoS execution-speed throttling. Measurement runs are short and
    /// explicit, so this is safe; the old priority is not restored (the process exits soon).
    /// </summary>
    static string ApplyForegroundPriority()
    {
        var notes = new List<string>();
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
            notes.Add("High");
        }
        catch (Exception ex) { notes.Add("priority failed: " + ex.GetType().Name); }

        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
            notes.Add("thread=Highest");
        }
        catch (Exception ex) { notes.Add("thread failed: " + ex.GetType().Name); }

        try
        {
            timeBeginPeriod(1);
            notes.Add("timer=1ms");
        }
        catch (Exception ex) { notes.Add("timer failed: " + ex.GetType().Name); }

        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = 0x1, StateMask = 0 };
            bool ok = SetProcessInformation(
                Process.GetCurrentProcess().Handle, 4, ref state, (uint)Marshal.SizeOf(state));
            notes.Add(ok ? "ecoqos=off" : "ecoqos=API failed");
        }
        catch (Exception ex) { notes.Add("ecoqos failed: " + ex.GetType().Name); }

        return string.Join(", ", notes);
    }

    static void InstallNativeSqliteResolver()
    {
        // SQLitePCLRaw's "sqlite3" provider P/Invokes the plain "sqlite3" name. Windows ships a
        // SQLite build as winsqlite3.dll, so point the import at it instead of shipping a native dll.
        NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly, (name, _, _) =>
        {
            if (name is "sqlite3" or "sqlite3.dll")
            {
                foreach (var candidate in new[] { @"C:\Windows\System32\winsqlite3.dll", "winsqlite3.dll" })
                {
                    if (NativeLibrary.TryLoad(candidate, out var handle)) return handle;
                }
            }

            return IntPtr.Zero;
        });
    }

    static string SQLiteVersion()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "select sqlite_version()";
        return (string)cmd.ExecuteScalar()!;
    }

    // ---------------------------------------------------------------- real data

    sealed record VolumeFile(string Path, int X, int Y, int Z, int BX, int BY, int BZ, int ElementType, long FileBytes);

    sealed record MaskFile(string Path, string Name, int X, int Y, int Z, int BX, int BY, int BZ, bool Gzip, long FileBytes);

    static VolumeFile ReadVolumeFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[VolumeHeaderBytes];
        fs.ReadExactly(header);
        if (BinaryPrimitives.ReadInt32LittleEndian(header) != 0x3244334C)
            throw new InvalidDataException("not an L3D2 volume");
        return new VolumeFile(
            path,
            BinaryPrimitives.ReadInt32LittleEndian(header[9..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[13..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[17..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[21..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[25..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[29..]),
            header[8],
            new FileInfo(path).Length);
    }

    static MaskFile ReadMaskFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
        var name = reader.ReadString();
        reader.ReadBytes(4);          // RGBA
        reader.ReadBoolean();         // visibility
        var bodyStart = fs.Position;

        var magic = reader.ReadBytes(4);
        var isGzip = magic.Length == 4 && magic[0] == 'B' && magic[1] == '3' && magic[2] == 'M' && magic[3] == 'C';
        int x, y, z;
        Span<byte> dims = stackalloc byte[12];
        if (isGzip)
        {
            using var gz = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: true);
            gz.ReadExactly(dims);
        }
        else
        {
            fs.Position = bodyStart;
            fs.ReadExactly(dims);
        }

        x = BinaryPrimitives.ReadInt32LittleEndian(dims);
        y = BinaryPrimitives.ReadInt32LittleEndian(dims[4..]);
        z = BinaryPrimitives.ReadInt32LittleEndian(dims[8..]);
        return new MaskFile(
            path, name, x, y, z,
            (x + BlockEdge - 1) / BlockEdge,
            (y + BlockEdge - 1) / BlockEdge,
            (z + BlockEdge - 1) / BlockEdge,
            isGzip,
            new FileInfo(path).Length);
    }

    static VolumeFile Volume() => ReadVolumeFile(Path.Combine(_dataDir, "volume.b3d"));

    static List<MaskFile> Masks()
    {
        var result = new List<MaskFile>();
        foreach (var path in Directory.EnumerateFiles(_dataDir, "*.b3m").OrderBy(p => p, StringComparer.Ordinal))
        {
            try
            {
                var mask = ReadMaskFile(path);
                if (mask.X > 0 && mask.Y > 0 && mask.Z > 0) result.Add(mask);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  ! skip {Path.GetFileName(path)}: {ex.GetType().Name}");
            }
        }

        return result;
    }

    // ---------------------------------------------------------------- database shape

    const string VolumeName = "volume";

    static SqliteConnection OpenForBuild(string path, int pageSize)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();
        Exec(connection, $"PRAGMA page_size={pageSize}");
        Exec(connection, "PRAGMA journal_mode=OFF");
        Exec(connection, "PRAGMA synchronous=OFF");
        Exec(connection, "PRAGMA locking_mode=EXCLUSIVE");
        Exec(connection, "PRAGMA cache_size=-1048576");   // 1 GiB page cache
        Exec(connection, "PRAGMA temp_store=MEMORY");
        return connection;
    }

    static SqliteConnection OpenForRead(string path, int mmapMb = 0)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        connection.Open();
        Exec(connection, "PRAGMA cache_size=-1048576");
        Exec(connection, "PRAGMA temp_store=MEMORY");
        if (mmapMb > 0) Exec(connection, $"PRAGMA mmap_size={mmapMb * 1024L * 1024L}");
        return connection;
    }

    /// <summary>Copy a blob column into <paramref name="buffer"/> without allocating a byte[].</summary>
    static int ReadBlob(SqliteDataReader reader, int ordinal, byte[] buffer)
    {
        var length = reader.GetBytes(ordinal, 0, null, 0, 0);
        if (length <= 0) return 0;
        return (int)reader.GetBytes(ordinal, 0, buffer, 0, (int)Math.Min(buffer.Length, length));
    }

    static void Exec(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    sealed record BuildOptions
    {
        public int PageSize = 65536;
        // For very large blobs a rowid table + unique index is markedly faster than WITHOUT ROWID
        // (see the tuning table): a WITHOUT ROWID row keeps the whole 256 KiB payload inside the
        // primary-key b-tree, which makes point lookups walk the payload pages.
        public bool WithoutRowid = false;
        public bool IncludeVolume = true;
        public int VolumeBlockLimit = int.MaxValue;
        public bool IncludeMasks = true;
        public int MaskLimit = int.MaxValue;
        public bool MaskGzip = true;
        public string DbPath = "";
    }

    static (long BuildMillis, long Bytes, long Rows, long LogicalPayload) BuildDatabase(BuildOptions options)
    {
        if (File.Exists(options.DbPath)) File.Delete(options.DbPath);
        if (File.Exists(options.DbPath + "-journal")) File.Delete(options.DbPath + "-journal");
        if (File.Exists(options.DbPath + "-wal")) File.Delete(options.DbPath + "-wal");

        var volume = Volume();
        var masks = options.IncludeMasks ? Masks() : new List<MaskFile>();

        using var connection = OpenForBuild(options.DbPath, options.PageSize);
        Exec(connection, """
            CREATE TABLE layers(
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                kind INTEGER NOT NULL,
                dim_x INTEGER NOT NULL, dim_y INTEGER NOT NULL, dim_z INTEGER NOT NULL,
                blocks_x INTEGER NOT NULL, blocks_y INTEGER NOT NULL, blocks_z INTEGER NOT NULL,
                element_type INTEGER NOT NULL,
                block_edge INTEGER NOT NULL,
                compression INTEGER NOT NULL,
                source_path TEXT NOT NULL,
                source_bytes INTEGER NOT NULL,
                source_encoding TEXT NOT NULL
            )
            """);
        Exec(connection, options.WithoutRowid
            ? "CREATE TABLE blocks(layer_id INTEGER NOT NULL, block_index INTEGER NOT NULL, state INTEGER NOT NULL, payload BLOB NOT NULL, PRIMARY KEY(layer_id, block_index)) WITHOUT ROWID"
            : "CREATE TABLE blocks(id INTEGER PRIMARY KEY, layer_id INTEGER NOT NULL, block_index INTEGER NOT NULL, state INTEGER NOT NULL, payload BLOB NOT NULL); CREATE UNIQUE INDEX ix_blocks ON blocks(layer_id, block_index)");

        var buildTimer = Stopwatch.StartNew();
        long rows = 0, payloadBytes = 0;

        if (options.IncludeVolume)
        {
            Exec(connection, "BEGIN");
            InsertLayer(connection, 1, VolumeName, 0, volume.X, volume.Y, volume.Z, volume.BX, volume.BY, volume.BZ,
                volume.ElementType, 0, volume.Path, volume.FileBytes, "L3D2/raw");
            (rows, payloadBytes) = InsertVolume(connection, 1, volume, options.VolumeBlockLimit);
            Exec(connection, "COMMIT");
            Console.WriteLine($"  volume: {rows} blocks, {payloadBytes / 1048576.0:F1} MiB payload");
        }

        long nextId = options.IncludeVolume ? 2 : 1;
        var maskCount = 0;
        foreach (var mask in masks)
        {
            if (maskCount >= options.MaskLimit) break;
            Exec(connection, "BEGIN");
            InsertLayer(connection, nextId, mask.Name, 1, mask.X, mask.Y, mask.Z, mask.BX, mask.BY, mask.BZ,
                2, options.MaskGzip ? 1 : 0, mask.Path, mask.FileBytes, mask.Gzip ? "B3MC/gzip" : "legacy/raw");
            var (mRows, mPayload) = InsertMask(connection, nextId, mask, options.MaskGzip);
            Exec(connection, "COMMIT");
            rows += mRows;
            payloadBytes += mPayload;
            Console.WriteLine($"  mask {nextId - (options.IncludeVolume ? 1 : 0),2}: {mask.Name,-38} {mRows,5} blocks, {mPayload / 1024.0:F0} KiB payload");
            nextId++;
            maskCount++;
        }

        // Force the page cache out to the file and fold the WAL/journal back in.
        Exec(connection, "PRAGMA shrink_memory");
        connection.Close();
        buildTimer.Stop();

        var bytes = new FileInfo(options.DbPath).Length;
        Console.WriteLine($"  database: {bytes / 1048576.0:F1} MiB, {rows} block rows, build {buildTimer.ElapsedMilliseconds} ms");
        return (buildTimer.ElapsedMilliseconds, bytes, rows, payloadBytes);
    }

    static void InsertLayer(SqliteConnection connection, long id, string name, int kind,
        int x, int y, int z, int bx, int by, int bz, int elementType, int compression,
        string sourcePath, long sourceBytes, string sourceEncoding)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO layers(id,name,kind,dim_x,dim_y,dim_z,blocks_x,blocks_y,blocks_z,
                               element_type,block_edge,compression,source_path,source_bytes,source_encoding)
            VALUES($id,$name,$kind,$x,$y,$z,$bx,$by,$bz,$et,$be,$c,$p,$sb,$se)
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$x", x);
        cmd.Parameters.AddWithValue("$y", y);
        cmd.Parameters.AddWithValue("$z", z);
        cmd.Parameters.AddWithValue("$bx", bx);
        cmd.Parameters.AddWithValue("$by", by);
        cmd.Parameters.AddWithValue("$bz", bz);
        cmd.Parameters.AddWithValue("$et", elementType);
        cmd.Parameters.AddWithValue("$be", BlockEdge);
        cmd.Parameters.AddWithValue("$c", compression);
        cmd.Parameters.AddWithValue("$p", sourcePath);
        cmd.Parameters.AddWithValue("$sb", sourceBytes);
        cmd.Parameters.AddWithValue("$se", sourceEncoding);
        cmd.ExecuteNonQuery();
    }

    static (long Rows, long Bytes) InsertVolume(SqliteConnection connection, long layerId, VolumeFile volume, int limit)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO blocks(layer_id,block_index,state,payload) VALUES($l,$i,2,$p)";
        cmd.Parameters.Add("$l", SqliteType.Integer).Value = layerId;
        var pIndex = cmd.Parameters.Add("$i", SqliteType.Integer);
        var pPayload = cmd.Parameters.Add("$p", SqliteType.Blob);
        cmd.Prepare();

        using var fs = new FileStream(volume.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
            FileOptions.SequentialScan);
        fs.Seek(VolumeHeaderBytes, SeekOrigin.Begin);
        var buffer = new byte[BlockBytes(volume.ElementType)];
        long rows = 0, bytes = 0;
        var total = (long)volume.BX * volume.BY * volume.BZ;
        for (long block = 0; block < total && block < limit; block++)
        {
            fs.ReadExactly(buffer);
            pIndex.Value = block;
            pPayload.Value = buffer;
            cmd.ExecuteNonQuery();
            rows++;
            bytes += buffer.Length;
        }

        return (rows, bytes);
    }

    static (long Rows, long Bytes) InsertMask(SqliteConnection connection, long layerId, MaskFile mask, bool gzip)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO blocks(layer_id,block_index,state,payload) VALUES($l,$i,$s,$p)";
        cmd.Parameters.Add("$l", SqliteType.Integer).Value = layerId;
        var pIndex = cmd.Parameters.Add("$i", SqliteType.Integer);
        var pState = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pPayload = cmd.Parameters.Add("$p", SqliteType.Blob);
        cmd.Prepare();

        using var fs = new FileStream(mask.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20,
            FileOptions.SequentialScan);
        using (var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true))
        {
            reader.ReadString();
            reader.ReadBytes(4);
            reader.ReadBoolean();
        }

        var magic = new byte[4];
        fs.ReadExactly(magic);
        Stream body;
        if (magic[0] == 'B' && magic[1] == '3' && magic[2] == 'M' && magic[3] == 'C')
            body = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: true);
        else
        {
            fs.Position -= 4;
            body = fs;
        }

        using var bodyOwner = body;
        Span<byte> dims = stackalloc byte[12];
        body.ReadExactly(dims);

        var buffer = new byte[MaskBlockBytes];
        long rows = 0, bytes = 0;
        var total = (long)mask.BX * mask.BY * mask.BZ;
        for (long block = 0; block < total; block++)
        {
            var state = body.ReadByte();
            if (state < 0) throw new EndOfStreamException();
            if (state == 0) continue;

            pIndex.Value = block;
            pState.Value = state;
            if (state == 1)
            {
                pPayload.Value = Array.Empty<byte>();
            }
            else if (state == 2)
            {
                body.ReadExactly(buffer);
                pPayload.Value = gzip ? Gzip(buffer) : buffer;
                bytes += buffer.Length;
            }
            else
            {
                throw new InvalidDataException($"bad block state {state}");
            }

            cmd.ExecuteNonQuery();
            rows++;
        }

        return (rows, bytes);
    }

    static byte[] Gzip(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream(data.Length / 3 + 64);
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(data);
        return ms.ToArray();
    }

    static byte[]? Gunzip(byte[] data)
    {
        using var input = new MemoryStream(data, writable: false);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(data.Length * 4);
        gz.CopyTo(output);
        return output.ToArray();
    }

    sealed record Layer(long Id, string Name, int Kind, int X, int Y, int Z, int BX, int BY, int BZ,
        int ElementType, int Compression, string SourcePath, long SourceBytes);

    static List<Layer> ReadLayers(SqliteConnection connection)
    {
        var result = new List<Layer>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id,name,kind,dim_x,dim_y,dim_z,blocks_x,blocks_y,blocks_z,element_type,compression,source_path,source_bytes
            FROM layers ORDER BY id
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new Layer(
                reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5),
                reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8),
                reader.GetInt32(9), reader.GetInt32(10), reader.GetString(11), reader.GetInt64(12)));
        }

        return result;
    }

    // ---------------------------------------------------------------- checksums

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Fold(ReadOnlySpan<byte> data)
    {
        ulong h = (ulong)data.Length * 0x9E3779B97F4A7C15UL;
        var words = MemoryMarshal.Cast<byte, ulong>(data[..(data.Length & ~7)]);
        foreach (var word in words)
        {
            h ^= word;
            h = (h << 17) | (h >> 47);
        }

        return h;
    }

    // ---------------------------------------------------------------- timing

    static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    static void Section(string title)
    {
        Console.WriteLine();
        Console.WriteLine("== " + title + " " + new string('=', Math.Max(0, 70 - title.Length)));
    }

    static void Row(params object[] cells)
    {
        Console.WriteLine(string.Join("  ", cells.Select(c => Convert.ToString(c)?.PadRight(12) ?? "")));
    }

    // ---------------------------------------------------------------- ratio

    static void Ratio()
    {
        Section("Mask compression ratios (payload only)");
        Row("mask", "raw MB", "gz whole", "gz/block", "gz/group8", "gz/group64", "blocks");

        foreach (var mask in Masks())
        {
            var payloads = ReadMaskPayloads(mask);
            var raw = payloads.Sum(p => (long)p.Length);
            if (raw == 0) continue;

            var whole = Gzip(payloads.SelectMany(p => p).ToArray()).Length;
            long perBlock = 0;
            var t = Stopwatch.StartNew();
            foreach (var payload in payloads) perBlock += Gzip(payload).Length;
            var blockMs = t.ElapsedMilliseconds;

            long group8 = 0, group64 = 0;
            for (var i = 0; i < payloads.Count; i += 8)
                group8 += Gzip(Concat(payloads, i, 8)).Length;
            for (var i = 0; i < payloads.Count; i += 64)
                group64 += Gzip(Concat(payloads, i, 64)).Length;

            Row(mask.Name.Length > 30 ? mask.Name[..30] : mask.Name,
                $"{raw / 1048576.0:F1}",
                $"{whole / 1024.0:F0}K",
                $"{perBlock / 1024.0:F0}K",
                $"{group8 / 1024.0:F0}K",
                $"{group64 / 1024.0:F0}K",
                $"{payloads.Count} ({blockMs}ms)");
        }

        Console.WriteLine("  (gz whole = what the current .b3m does; gz/block = one blob per 64^3 block)");
    }

    static byte[] Concat(List<byte[]> payloads, int start, int count)
    {
        var take = Math.Min(count, payloads.Count - start);
        var size = 0;
        for (var i = 0; i < take; i++) size += payloads[start + i].Length;
        var result = new byte[size];
        var offset = 0;
        for (var i = 0; i < take; i++)
        {
            payloads[start + i].CopyTo(result, offset);
            offset += payloads[start + i].Length;
        }

        return result;
    }

    static List<byte[]> ReadMaskPayloads(MaskFile mask)
    {
        var payloads = new List<byte[]>();
        using var fs = new FileStream(mask.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using (var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true))
        {
            reader.ReadString();
            reader.ReadBytes(4);
            reader.ReadBoolean();
        }

        var magic = new byte[4];
        fs.ReadExactly(magic);
        Stream body;
        if (magic[0] == 'B' && magic[1] == '3' && magic[2] == 'M' && magic[3] == 'C')
            body = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: true);
        else
        {
            fs.Position -= 4;
            body = fs;
        }

        using var bodyOwner = body;
        Span<byte> dims = stackalloc byte[12];
        body.ReadExactly(dims);
        var buffer = new byte[MaskBlockBytes];
        var total = (long)mask.BX * mask.BY * mask.BZ;
        for (long block = 0; block < total; block++)
        {
            var state = body.ReadByte();
            if (state == 0) continue;
            if (state == 1) continue;
            body.ReadExactly(buffer);
            payloads.Add(buffer[..]);   // copy: buffer is reused
        }

        return payloads;
    }

    // ---------------------------------------------------------------- tune (small subset)

    static void Tune()
    {
        var volumeForSize = Volume();
        var blockBytes = BlockBytes(volumeForSize.ElementType);
        Section($"Tuning matrix (first 512 volume blocks = {512 * blockBytes / 1048576.0:F0} MiB)");
        var variants = new (string Name, int PageSize, bool WithoutRowid)[]
        {
            ("page 4K  (without rowid)", 4096, true),
            ("page 16K (without rowid)", 16384, true),
            ("page 64K (without rowid)", 65536, true),
            ("page 4K  (rowid + index)", 4096, false),
            ("page 64K (rowid + index)", 65536, false),
        };

        var dbs = new List<(string Name, string Path)>();
        foreach (var variant in variants)
        {
            var path = Path.Combine(_workDir, $"sub_{variant.PageSize}_{(variant.WithoutRowid ? "wor" : "rowid")}.sqlite");
            var options = new BuildOptions
            {
                DbPath = path,
                PageSize = variant.PageSize,
                WithoutRowid = variant.WithoutRowid,
                IncludeMasks = false,
                VolumeBlockLimit = 512,
            };
            BuildDatabase(options);
            dbs.Add((variant.Name, path));
        }

        Row("variant", "scan ms", "scan MB/s", "rand ms", "rand MB/s", "p99 ms", "db MiB");
        foreach (var (name, path) in dbs)
        {
            using var connection = OpenForRead(path);
            var scan = BenchScan(connection, 1, 512, reps: 3, blockBytes);
            var random = BenchRandomSqlite(connection, 1, 512, operations: 400, reps: 3, blockBytes);
            var file = new FileInfo(path).Length;
            Row(name, $"{scan.MedianMs:F0}", $"{scan.MbPerSecond:F0}",
                $"{random.MeanMs:F3}", $"{random.MbPerSecond:F0}", $"{random.P99Ms:F3}",
                $"{file / 1048576.0:F0}");
        }

        Section("mmap on page-64K rowid variant");
        var p64 = dbs.First(d => d.Name == "page 64K (rowid + index)").Path;
        Row("mmap", "rand ms", "p99 ms", "rand MB/s");
        foreach (var mmapMb in new[] { 0, 256, 1024 })
        {
            using var connection = OpenForRead(p64, mmapMb);
            var random = BenchRandomSqlite(connection, 1, 512, operations: 400, reps: 3, blockBytes);
            Row($"{mmapMb} MiB", $"{random.MeanMs:F3}", $"{random.P99Ms:F3}", $"{random.MbPerSecond:F0}");
        }

        Section($"Whole-volume-as-one-blob variant ({512 * blockBytes / 1048576.0:F0} MiB)");
        var blobPath = Path.Combine(_workDir, "sub_blob.sqlite");
        BuildBlobDatabase(blobPath, 512);

        var (blobScanMs, blobScanMbps, blobRand, blobP99) = BenchBlob(blobPath, 512);
        var volume = volumeForSize;
        var (fileScanMs, fileScanMbps) = BenchFileScan(volume, 512);
        var fileRandom = BenchRandomFile(volume, 512, 400, reps: 3);
        Row("file pread", $"{fileScanMs:F0}ms {fileScanMbps:F0}MB/s", $"rand {fileRandom.MeanMs:F3}ms p99 {fileRandom.P99Ms:F3}ms {fileRandom.MbPerSecond:F0}MB/s");
        Row("sqlite blob", $"{blobScanMs:F0}ms {blobScanMbps:F0}MB/s", $"rand {blobRand:F3}ms p99 {blobP99:F3}ms");
        Row("sqlite blocks", "see table above", "");

        foreach (var (_, path) in dbs.Append(("blob", blobPath)))
        {
            try { File.Delete(path); } catch { }
        }
    }

    static void BuildBlobDatabase(string path, int blockCount)
    {
        if (File.Exists(path)) File.Delete(path);
        var volume = Volume();
        var blockBytes = BlockBytes(volume.ElementType);
        using var connection = OpenForBuild(path, 65536);
        Exec(connection, "CREATE TABLE layers(id INTEGER PRIMARY KEY, name TEXT, data BLOB NOT NULL)");
        Exec(connection, "BEGIN");
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO layers(name,data) VALUES('volume', zeroblob($len)); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$len", (long)blockCount * blockBytes);
            var rowid = Convert.ToInt64(cmd.ExecuteScalar());
            using var fs = new FileStream(volume.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            fs.Seek(VolumeHeaderBytes, SeekOrigin.Begin);
            using var blob = new SqliteBlob(connection, "layers", "data", rowid, readOnly: false);
            var buffer = new byte[1 << 20];
            long remaining = (long)blockCount * blockBytes;
            while (remaining > 0)
            {
                var take = (int)Math.Min(buffer.Length, remaining);
                fs.ReadExactly(buffer, 0, take);
                blob.Write(buffer, 0, take);
                remaining -= take;
            }
        }

        Exec(connection, "COMMIT");
        connection.Close();
        Console.WriteLine($"  blob db: {new FileInfo(path).Length / 1048576.0:F1} MiB");
    }

    static (double ScanMs, double ScanMbps, double RandMs, double P99Ms) BenchBlob(string path, int blockCount)
    {
        var volume = Volume();
        var blockBytes = BlockBytes(volume.ElementType);
        using var connection = OpenForRead(path);
        var scanTimes = new List<double>();
        for (var rep = 0; rep < 3; rep++)
        {
            var sw = Stopwatch.StartNew();
            using var blob = new SqliteBlob(connection, "layers", "data", 1, readOnly: true);
            var buffer = new byte[1 << 20];
            long remaining = (long)blockCount * blockBytes;
            ulong acc = 0;
            while (remaining > 0)
            {
                var take = (int)Math.Min(buffer.Length, remaining);
                blob.ReadExactly(buffer, 0, take);
                acc ^= Fold(buffer.AsSpan(0, take));
                remaining -= take;
            }

            sw.Stop();
            if (rep > 0) scanTimes.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(acc);
        }

        var rng = new Random(42);
        var randomTimes = new List<double>();      // per-op milliseconds
        var indices = Enumerable.Range(0, 400).Select(_ => rng.Next(blockCount)).ToArray();
        var buffer2 = new byte[blockBytes];
        for (var rep = 0; rep < 3; rep++)
        {
            using var blob = new SqliteBlob(connection, "layers", "data", 1, readOnly: true);
            foreach (var block in indices)
            {
                var sw = Stopwatch.StartNew();
                blob.Position = (long)block * blockBytes;
                blob.ReadExactly(buffer2, 0, blockBytes);
                sw.Stop();
                if (rep > 0) randomTimes.Add(sw.Elapsed.TotalMilliseconds);
            }
        }

        var scan = Median(scanTimes);
        var random = randomTimes.Count == 0 ? 0 : randomTimes.Average();
        var p99 = Percentile(randomTimes, 0.99);
        return (scan, blockCount * blockBytes / 1048576.0 / (scan / 1000.0), random, p99);
    }

    static double Percentile(List<double> values, double q)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * q))];
    }

    /// <summary>
    /// Serialized block index of a voxel. Volumes are written block-x fastest; masks are written
    /// z fastest (SaveStream loops x, then y, then z), which is easy to get wrong.
    /// </summary>
    static long BlockIndex(Layer layer, int x, int y, int z)
    {
        var bx = x / BlockEdge;
        var by = y / BlockEdge;
        var bz = z / BlockEdge;
        return layer.Kind == 1
            ? (long)bx * layer.BY * layer.BZ + by * layer.BZ + bz
            : bx + layer.BX * (by + layer.BY * bz);
    }

    // ---------------------------------------------------------------- memory

    static void FullGc()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    static (long Managed, long Private, long WorkingSet) Snapshot()
    {
        var process = Process.GetCurrentProcess();
        process.Refresh();
        return (GC.GetTotalMemory(forceFullCollection: false), process.PrivateMemorySize64, process.WorkingSet64);
    }

    static long DbCacheBytes(SqliteConnection connection)
    {
        int current, highWater;
        // SQLITE_DBSTATUS_CACHE_USED = 1: heap bytes used by this connection's pager caches.
        var rc = SQLitePCL.raw.sqlite3_db_status(connection.Handle, 1, out current, out highWater, 0);
        return rc == 0 ? current : -1;
    }

    /// <summary>
    /// Existing format steady state: the whole volume and every mask are materialized in managed
    /// memory, as the app does today. Run in a fresh process so measurements are not polluted by
    /// earlier benchmark allocations.
    /// </summary>
    static void MemoryExisting()
    {
        var volume = Volume();
        var masks = Masks();

        FullGc();
        var baseline = Snapshot();
        Console.WriteLine($"  baseline             managed {Mb(baseline.Managed),7:F0}  private {Mb(baseline.Private),7:F0}  working set {Mb(baseline.WorkingSet),7:F0} MiB");

        var array = Big3DArrayFactory.Load(volume.Path);
        FullGc();
        var volumeSnap = Snapshot();
        Console.WriteLine($"  .b3d volume          managed {Mb(volumeSnap.Managed),7:F0}  private {Mb(volumeSnap.Private),7:F0}  working set {Mb(volumeSnap.WorkingSet),7:F0} MiB  (+{Mb(volumeSnap.Private - baseline.Private):F0})");

        var bitmaps = masks.Select(LoadBitmap).ToList();
        FullGc();
        var bothSnap = Snapshot();
        Console.WriteLine($"  + {bitmaps.Count} .b3m masks     managed {Mb(bothSnap.Managed),7:F0}  private {Mb(bothSnap.Private),7:F0}  working set {Mb(bothSnap.WorkingSet),7:F0} MiB  (+{Mb(bothSnap.Private - baseline.Private):F0})");
        GC.KeepAlive(array);
        GC.KeepAlive(bitmaps);
    }

    /// <summary>
    /// SQLite steady state when everything is still loaded into memory: read the volume and every
    /// mask into the same in-memory shapes, then report memory (a) with the connection and its page
    /// cache alive, (b) after PRAGMA shrink_memory, (c) after closing the connection. Run in a fresh
    /// process for a clean baseline.
    /// </summary>
    static void MemorySqlite(int cacheMb)
    {
        var dbPath = Path.Combine(_workDir, "shen.sqlite");
        if (!File.Exists(dbPath))
        {
            Console.Error.WriteLine($"missing {dbPath}; run 'build' first");
            Environment.Exit(2);
        }

        List<Layer> layers;
        using (var metadata = OpenForRead(dbPath)) layers = ReadLayers(metadata);
        var volumeLayer = layers.Single(l => l.Kind == 0);

        FullGc();
        var baseline = Snapshot();
        Console.WriteLine($"  baseline (cache {cacheMb,4} MiB) managed {Mb(baseline.Managed),7:F0}  private {Mb(baseline.Private),7:F0}  working set {Mb(baseline.WorkingSet),7:F0} MiB");

        using var connection = OpenForRead(dbPath);
        Exec(connection, $"PRAGMA cache_size=-{cacheMb * 1024}");

        var sw = Stopwatch.StartNew();
        var blocks = ReadVolumeBlocks(connection, volumeLayer);
        var bitmaps = layers.Where(l => l.Kind == 1).Select(l => ReadMaskBitmap(connection, l)).ToList();
        sw.Stop();

        FullGc();
        var loaded = Snapshot();
        var sqlite = SQLitePCL.raw.sqlite3_memory_used();
        var cache = DbCacheBytes(connection);
        Console.WriteLine($"  loaded in {sw.Elapsed.TotalSeconds,5:F1}s     managed {Mb(loaded.Managed),7:F0}  private {Mb(loaded.Private),7:F0}  working set {Mb(loaded.WorkingSet),7:F0} MiB  (+{Mb(loaded.Private - baseline.Private):F0})  sqlite {Mb(sqlite):F0} MiB  pager {Mb(cache):F0} MiB");

        Exec(connection, "PRAGMA shrink_memory");
        FullGc();
        var shrunk = Snapshot();
        var sqlite2 = SQLitePCL.raw.sqlite3_memory_used();
        Console.WriteLine($"  shrink_memory        managed {Mb(shrunk.Managed),7:F0}  private {Mb(shrunk.Private),7:F0}  working set {Mb(shrunk.WorkingSet),7:F0} MiB  (+{Mb(shrunk.Private - baseline.Private):F0})  sqlite {Mb(sqlite2):F0} MiB");

        connection.Close();
        FullGc();
        var closed = Snapshot();
        Console.WriteLine($"  connection closed    managed {Mb(closed.Managed),7:F0}  private {Mb(closed.Private),7:F0}  working set {Mb(closed.WorkingSet),7:F0} MiB  (+{Mb(closed.Private - baseline.Private):F0})");

        GC.KeepAlive(blocks);
        GC.KeepAlive(bitmaps);
    }

    static double Mb(long bytes) => bytes / 1048576.0;

    static void ScanVolumeIntoCache(SqliteConnection connection, Layer layer) => ScanLayerIntoCache(connection, layer);

    static void ScanLayerIntoCache(SqliteConnection connection, Layer layer)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT payload FROM blocks WHERE layer_id=$l ORDER BY block_index";
        cmd.Parameters.AddWithValue("$l", layer.Id);
        using var reader = cmd.ExecuteReader();
        var buffer = new byte[BlockBytes(layer)];
        ulong acc = 0;
        while (reader.Read())
        {
            var length = ReadBlob(reader, 0, buffer);
            acc ^= Fold(buffer.AsSpan(0, length));
        }

        GC.KeepAlive(acc);
    }

    // ---------------------------------------------------------------- full build + bench

    static void Build()
    {
        Section("Full database build");
        var options = new BuildOptions
        {
            DbPath = Path.Combine(_workDir, "shen.sqlite"),
            PageSize = 65536,
            WithoutRowid = false,
            IncludeMasks = true,
            MaskGzip = true,
        };
        var (ms, bytes, rows, payload) = BuildDatabase(options);
        using var connection = OpenForRead(options.DbPath);
        var pageSize = ScalarLong(connection, "PRAGMA page_size");
        var pageCount = ScalarLong(connection, "PRAGMA page_count");
        var freelist = ScalarLong(connection, "PRAGMA freelist_count");
        Row("total", $"{ms} ms", $"{rows} rows", $"{payload / 1048576.0:F1} MiB payload",
            $"{bytes / 1048576.0:F1} MiB file");
        Row("pages", $"{pageSize} B", $"{pageCount} pages", $"{freelist} free");
    }

    static void Verify()
    {
        var dbPath = Path.Combine(_workDir, "shen.sqlite");
        List<Layer> layers;
        using (var metadata = OpenForRead(dbPath)) layers = ReadLayers(metadata);
        var big = layers.Where(l => l.Kind == 1).OrderByDescending(l => l.SourceBytes).First();
        Console.WriteLine($"layer {big.Id} {big.Name} dims {big.X}x{big.Y}x{big.Z} src {big.SourceBytes}");
        var bitmap = LoadBitmap(ReadMaskFile(big.SourcePath));
        var rng = new Random(1234);
        var voxels = Enumerable.Range(0, 2000).Select(_ => (X: rng.Next(big.X), Y: rng.Next(big.Y), Z: rng.Next(big.Z))).ToArray();
        using var connection = OpenForRead(dbPath);
        int mismatches = 0, legacySet = 0, sqliteSet = 0;
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT state,payload FROM blocks WHERE layer_id=$l AND block_index=$b";
        cmd.Parameters.AddWithValue("$l", big.Id);
        var pBlock = cmd.Parameters.Add("$b", SqliteType.Integer);
        foreach (var (x, y, z) in voxels)
        {
            var expected = bitmap[x, y, z];
            if (expected) legacySet++;
            var bx = x / BlockEdge; var by = y / BlockEdge; var bz = z / BlockEdge;
            var index = BlockIndex(big, x, y, z);
            pBlock.Value = index;
            using var reader = cmd.ExecuteReader();
            bool full = false; byte[]? payload = null; int state = -1;
            if (reader.Read())
            {
                state = reader.GetInt32(0);
                if (state == 1) full = true;
                else if (state == 2)
                {
                    payload = reader.GetFieldValue<byte[]>(1);
                    if (big.Compression == 1) payload = Gunzip(payload);
                }
            }
            var actual = full;
            if (payload is not null)
            {
                var lx = x - bx * BlockEdge; var ly = y - by * BlockEdge; var lz = z - bz * BlockEdge;
                var word = (lz << 6) | ly;
                actual = (payload[word * 8 + (lx >> 3)] & (1 << (lx & 7))) != 0;
            }
            if (actual) sqliteSet++;
            if (actual != expected)
            {
                if (mismatches < 10)
                    Console.WriteLine($"mismatch ({x},{y},{z}) block {index} state {state} expected {expected} actual {actual} payloadLen {payload?.Length}");
                mismatches++;
            }
        }
        Console.WriteLine($"mismatches {mismatches}, legacy {legacySet}, sqlite {sqliteSet}");
    }

    static void ScanOptions()
    {
        var dbPath = Path.Combine(_workDir, "shen.sqlite");
        List<Layer> layers;
        using (var metadata = OpenForRead(dbPath)) layers = ReadLayers(metadata);
        var volumeLayer = layers.Single(l => l.Kind == 0);
        var mb = volumeLayer.BX * volumeLayer.BY * volumeLayer.BZ * BlockBytes(volumeLayer) / 1048576.0;

        Row("method", "mmap MiB", "cache MiB", "ms", "MB/s");
        foreach (var mmap in new[] { 0, 2048 })
        foreach (var method in new[] { "GetBytes", "GetFieldValue", "GetStream", "BlobIncr" })
        foreach (var cache in new[] { 16, 256 })
        {
            using var connection = OpenForRead(dbPath, mmap);
            Exec(connection, $"PRAGMA cache_size=-{cache * 1024}");
            var times = new List<double>();
            for (var rep = 0; rep < 3; rep++)
            {
                var sw = Stopwatch.StartNew();
                ulong acc = 0;
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = method == "BlobIncr"
                        ? "SELECT rowid,payload FROM blocks WHERE layer_id=$l ORDER BY block_index"
                        : "SELECT payload FROM blocks WHERE layer_id=$l ORDER BY block_index";
                    cmd.Parameters.AddWithValue("$l", volumeLayer.Id);
                    using var reader = cmd.ExecuteReader();
                    switch (method)
                    {
                        case "GetBytes":
                        {
                            var buffer = new byte[BlockBytes(volumeLayer)];
                            while (reader.Read())
                            {
                                var length = ReadBlob(reader, 0, buffer);
                                acc ^= Fold(buffer.AsSpan(0, length));
                            }

                            break;
                        }
                        case "GetFieldValue":
                            while (reader.Read())
                                acc ^= Fold(reader.GetFieldValue<byte[]>(0));
                            break;
                        case "GetStream":
                        {
                            var buffer = new byte[1 << 20];
                            while (reader.Read())
                            {
                                using var stream = reader.GetStream(0);
                                int read;
                                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                                    acc ^= Fold(buffer.AsSpan(0, read));
                            }

                            break;
                        }
                        case "BlobIncr":
                        {
                            var buffer = new byte[1 << 20];
                            while (reader.Read())
                            {
                                using var stream = reader.GetStream(1);
                                int read;
                                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                                    acc ^= Fold(buffer.AsSpan(0, read));
                            }

                            break;
                        }
                    }
                }

                sw.Stop();
                if (rep > 0) times.Add(sw.Elapsed.TotalMilliseconds);
                GC.KeepAlive(acc);
            }

            var median = Median(times);
            Row(method, mmap, cache, $"{median:F0}", $"{mb / (median / 1000):F0}");
        }
    }

    static void ScanCache()
    {
        var dbPath = Path.Combine(_workDir, "shen.sqlite");
        List<Layer> layers;
        using (var metadata = OpenForRead(dbPath)) layers = ReadLayers(metadata);
        var volumeLayer = layers.Single(l => l.Kind == 0);
        var blockBytes = BlockBytes(volumeLayer);
        var mb = volumeLayer.BX * volumeLayer.BY * volumeLayer.BZ * blockBytes / 1048576.0;

        foreach (var cache in new[] { 16, 64, 256, 1024 })
        {
            using var connection = OpenForRead(dbPath);
            Exec(connection, $"PRAGMA cache_size=-{cache * 1024}");
            var times = new List<double>();
            for (var rep = 0; rep < 6; rep++)
            {
                var sw = Stopwatch.StartNew();
                ulong acc = 0;
                var buffer = new byte[blockBytes];
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT payload FROM blocks WHERE layer_id=$l ORDER BY block_index";
                    cmd.Parameters.AddWithValue("$l", volumeLayer.Id);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var length = ReadBlob(reader, 0, buffer);
                        acc ^= Fold(buffer.AsSpan(0, length));
                    }
                }

                sw.Stop();
                times.Add(sw.Elapsed.TotalMilliseconds);
                GC.KeepAlive(acc);
            }

            Row($"cache {cache,4} MiB", string.Join(" ", times.Select(t => $"{t:F0}")), $"{mb / (Median(times) / 1000):F0} MB/s");
        }

        var volume = Volume();
        var fileTimes = new List<double>();
        for (var rep = 0; rep < 6; rep++)
        {
            var sw = Stopwatch.StartNew();
            using var fs = new FileStream(volume.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            var buffer = new byte[1 << 20];
            ulong acc = 0;
            int read;
            while ((read = fs.Read(buffer)) > 0) acc ^= Fold(buffer.AsSpan(0, read));
            sw.Stop();
            fileTimes.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(acc);
        }

        Row("raw file", string.Join(" ", fileTimes.Select(t => $"{t:F0}")), $"{mb / (Median(fileTimes) / 1000):F0} MB/s");
    }

    /// <summary>
    /// In-memory random access baseline. Once the data is loaded, this is what the app actually
    /// does; SQLite is not involved at all. Compare with the file/SQLite point-read numbers.
    /// </summary>
    static void MemRandom()
    {
        var volume = Volume();
        ReadonlyBig3DArray array = Big3DArrayFactory.Load(volume.Path);
        var rng = new Random(99);

        var (voxelNs, blockUs, blockMbps) = MeasureVolumeRandom(array, rng);

        const int coords = 2_000_000;
        const int passes = 10;
        var maskFile = Masks().OrderByDescending(m => m.FileBytes).First();
        var bitmap = LoadBitmap(maskFile);
        var mxs = new int[coords];
        var mys = new int[coords];
        var mzs = new int[coords];
        for (var i = 0; i < coords; i++)
        {
            mxs[i] = rng.Next(maskFile.X);
            mys[i] = rng.Next(maskFile.Y);
            mzs[i] = rng.Next(maskFile.Z);
        }

        ulong acc = 0;
        for (var i = 0; i < coords; i++) acc ^= bitmap[mxs[i], mys[i], mzs[i]] ? 1UL : 0UL;  // warm-up
        var sw = Stopwatch.StartNew();
        for (var pass = 0; pass < passes; pass++)
        for (var i = 0; i < coords; i++)
            acc ^= bitmap[mxs[i], mys[i], mzs[i]] ? 1UL : 0UL;
        sw.Stop();
        var maskVoxelNs = sw.Elapsed.TotalNanoseconds / (coords * (double)passes);

        var packed = new ulong[Big3DBitMap.BlockWordCount];
        var maskBlocks = Enumerable.Range(0, 2000)
            .Select(_ => (X: rng.Next(bitmap.BlocksX), Y: rng.Next(bitmap.BlocksY), Z: rng.Next(bitmap.BlocksZ)))
            .ToArray();
        sw.Restart();
        foreach (var (x, y, z) in maskBlocks)
        {
            bitmap.CopyBlockPacked(x, y, z, packed);
            acc ^= packed[0];
        }

        sw.Stop();
        var maskBlockUs = sw.Elapsed.TotalMilliseconds * 1000 / maskBlocks.Length;

        var blockBytes = BlockBytes(volume.ElementType);
        Row("in-memory volume voxel", $"{voxelNs:F1} ns", $"{1e9 / voxelNs / 1e6:F0} Mlookups/s");
        Row($"in-memory {blockBytes / 1024} KiB block scan", $"{blockUs:F1} us", $"{blockMbps:F0} MB/s");
        Row("in-memory mask voxel", $"{maskVoxelNs:F1} ns", $"{1e9 / maskVoxelNs / 1e6:F0} Mlookups/s");
        Row("in-memory 32 KiB mask block copy", $"{maskBlockUs:F1} us");

        GC.KeepAlive(acc);
        GC.KeepAlive(array);
        GC.KeepAlive(bitmap);
    }

    static (double VoxelNs, double BlockUs, double BlockMbps) MeasureVolumeRandom(ReadonlyBig3DArray array, Random rng)
    {
        var method = typeof(Program).GetMethod(nameof(MeasureVolumeRandomCore), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var closed = method.MakeGenericMethod(array switch
        {
            ReadonlyBig3DArray<byte> => typeof(byte),
            ReadonlyBig3DArray<ushort> => typeof(ushort),
            _ => throw new InvalidOperationException(),
        });
        return ((double, double, double))closed.Invoke(null, new object[] { array, rng })!;
    }

    static (double VoxelNs, double BlockUs, double BlockMbps) MeasureVolumeRandomCore<T>(
        ReadonlyBig3DArray<T> array, Random rng) where T : unmanaged
    {
        const int coords = 2_000_000;
        const int passes = 10;
        var xs = new int[coords];
        var ys = new int[coords];
        var zs = new int[coords];
        for (var i = 0; i < coords; i++)
        {
            xs[i] = rng.Next(array.X);
            ys[i] = rng.Next(array.Y);
            zs[i] = rng.Next(array.Z);
        }

        ulong acc = 0;
        for (var i = 0; i < coords; i++) acc ^= Convert.ToUInt64(array[xs[i], ys[i], zs[i]]);   // warm-up
        var sw = Stopwatch.StartNew();
        for (var pass = 0; pass < passes; pass++)
        for (var i = 0; i < coords; i++)
            acc ^= Convert.ToUInt64(array[xs[i], ys[i], zs[i]]);
        sw.Stop();
        var voxelNs = sw.Elapsed.TotalNanoseconds / (coords * (double)passes);

        var blockBytes = BlockBytes((int)array.ElementType);
        var blockIndices = Enumerable.Range(0, 2000).Select(_ => rng.Next(array.BlockCount)).ToArray();
        sw.Restart();
        foreach (var block in blockIndices)
            acc ^= Fold(MemoryMarshal.AsBytes(array.GetBlockSpan(block)));
        sw.Stop();
        var blockUs = sw.Elapsed.TotalMilliseconds * 1000 / blockIndices.Length;
        var blockMbps = blockBytes / 1048576.0 / (sw.Elapsed.TotalMilliseconds / 1000 / blockIndices.Length);

        GC.KeepAlive(acc);
        return (voxelNs, blockUs, blockMbps);
    }

    static void Probe()
    {
        var dbPath = Path.Combine(_workDir, "shen.sqlite");
        FullGc();
        var baseline = Snapshot();
        Console.WriteLine($"baseline       managed {Mb(baseline.Managed):F1} private {Mb(baseline.Private):F1} ws {Mb(baseline.WorkingSet):F1} MiB");
        using var connection = OpenForRead(dbPath);
        Exec(connection, "PRAGMA cache_size=-1048576");
        Console.WriteLine($"pager before: {Mb(DbCacheBytes(connection)):F1} MiB, sqlite {Mb(SQLitePCL.raw.sqlite3_memory_used()):F1} MiB");
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT sum(length(payload)) FROM blocks WHERE layer_id=1";
            var sum = cmd.ExecuteScalar();
            var snap = Snapshot();
            Console.WriteLine($"aggregate scan sum={sum}, pager {Mb(DbCacheBytes(connection)):F1} MiB, sqlite {Mb(SQLitePCL.raw.sqlite3_memory_used()):F1} MiB, private {Mb(snap.Private):F1} ws {Mb(snap.WorkingSet):F1}");
        }

        ScanVolumeIntoCache(connection, new Layer(1, "v", 0, 1361, 1361, 901, 22, 22, 15, 0, 0, "", 0));
        var after = Snapshot();
        Console.WriteLine($"blob scan      pager {Mb(DbCacheBytes(connection)):F1} MiB, sqlite {Mb(SQLitePCL.raw.sqlite3_memory_used()):F1} MiB, private {Mb(after.Private):F1} ws {Mb(after.WorkingSet):F1}");
        FullGc();
        var gc = Snapshot();
        Console.WriteLine($"after gc       pager {Mb(DbCacheBytes(connection)):F1} MiB, sqlite {Mb(SQLitePCL.raw.sqlite3_memory_used()):F1} MiB, private {Mb(gc.Private):F1} ws {Mb(gc.WorkingSet):F1}");
    }

    static void Bench()
    {
        var dbPath = Path.Combine(_workDir, "shen.sqlite");
        if (!File.Exists(dbPath))
        {
            Console.Error.WriteLine($"missing {dbPath}; run 'build' first");
            Environment.Exit(2);
        }

        var volume = Volume();
        List<Layer> layers;
        using (var metadata = OpenForRead(dbPath)) layers = ReadLayers(metadata);
        using var connection = OpenForRead(dbPath);

        var volumeLayer = layers.Single(l => l.Kind == 0);
        var maskLayers = layers.Where(l => l.Kind == 1).ToList();
        var volumeMb = volume.FileBytes / 1048576.0;
        var blockCount = volumeLayer.BX * volumeLayer.BY * volumeLayer.BZ;
        var blockBytes = BlockBytes(volumeLayer);
        var slicesPerView = volumeLayer.BX * volumeLayer.BY;
        var sliceMb = slicesPerView * blockBytes / 1048576.0;

        Section("1. Full volume: load the whole volume into memory");
        Row("impl", "min/med/max ms", "MB/s", "note");
        var fileRead = BenchRawFileRead(volume, 3);
        Row("raw file read", Spread(fileRead), $"{volumeMb / (Median(fileRead) / 1000):F0}", "I/O ceiling, no materialization");

        var existingLoad = BenchLoadVolumeExisting(volume, 2);
        Row("Big3DArray.Load", Spread(existingLoad), $"{volumeMb / (Median(existingLoad) / 1000):F0}", $"existing format -> {blockCount} x {blockBytes / 1024} KiB arrays");

        var sqliteLoad = BenchLoadVolumeSqlite(connection, volumeLayer, 2);
        Row("SQLite -> byte[][]", Spread(sqliteLoad), $"{volumeMb / (Median(sqliteLoad) / 1000):F0}", "one row per 64^3 block, same layout");

        var sqliteScan = BenchScanSqlite(connection, volumeLayer, 3);
        Row("SQLite -> reusable buffer", Spread(sqliteScan), $"{volumeMb / (Median(sqliteScan) / 1000):F0}", "I/O only, no block arrays");

        Section("2. Full masks: load every mask into a Big3DBitMap");
        Row("mask", "blocks", "file ms", "sqlite ms", "slowdown", "file MiB", "db MiB");
        double totalFile = 0, totalSqlite = 0;
        long totalBlocks = 0, totalDb = 0, totalSource = 0;
        foreach (var layer in maskLayers)
        {
            var source = ReadMaskFile(layer.SourcePath);
            var fileMs = Median(BenchLoadMaskExisting(source, 2));
            var sqliteMs = Median(BenchLoadMaskSqlite(connection, layer, 2));
            var blocks = ScalarLong(connection, $"SELECT COUNT(*) FROM blocks WHERE layer_id={layer.Id}");
            var dbBytes = ScalarLong(connection, $"SELECT COALESCE(SUM(length(payload)),0) FROM blocks WHERE layer_id={layer.Id}");
            totalFile += fileMs;
            totalSqlite += sqliteMs;
            totalBlocks += blocks;
            totalDb += dbBytes;
            totalSource += layer.SourceBytes;

            Row(layer.Name.Length > 28 ? layer.Name[..28] : layer.Name, blocks,
                $"{fileMs:F0}", $"{sqliteMs:F0}", $"{sqliteMs / Math.Max(1, fileMs):F2}x",
                $"{layer.SourceBytes / 1048576.0:F2}", $"{dbBytes / 1048576.0:F2}");
        }

        Row("TOTAL", totalBlocks, $"{totalFile:F0}", $"{totalSqlite:F0}", $"{totalSqlite / Math.Max(1, totalFile):F2}x",
            $"{totalSource / 1048576.0:F1}", $"{totalDb / 1048576.0:F1}");

        Section($"3. Secondary: random {blockBytes / 1024} KiB block reads (warm cache)");
        Row("impl", "mean ms", "p50 ms", "p99 ms", "MB/s");
        var fileRandom = BenchRandomFile(volume, blockCount, 2000, reps: 1);
        var sqliteRandom = BenchRandomSqlite(connection, volumeLayer.Id, blockCount, 2000, reps: 1, blockBytes);
        Row("file RandomAccess", $"{fileRandom.MeanMs:F3}", $"{fileRandom.P50Ms:F3}", $"{fileRandom.P99Ms:F3}", $"{fileRandom.MbPerSecond:F0}");
        Row("sqlite point select", $"{sqliteRandom.MeanMs:F3}", $"{sqliteRandom.P50Ms:F3}", $"{sqliteRandom.P99Ms:F3}", $"{sqliteRandom.MbPerSecond:F0}");

        Section($"4. Secondary: random Z slice ({slicesPerView} blocks = {sliceMb:F0} MiB per slice)");
        var slices = Enumerable.Range(0, 4).Select(i => (i * 211) % volumeLayer.Z).ToArray();
        var fileSlice = BenchSlicesFile(volume, volumeLayer, slices);
        var sqliteSlice = BenchSlicesSqlite(connection, volumeLayer, slices);
        Row("file RandomAccess", $"{fileSlice:F0} ms", $"{slices.Length} slices", $"{fileSlice / slices.Length:F0} ms/slice");
        Row("sqlite point select", $"{sqliteSlice:F0} ms", $"{slices.Length} slices", $"{sqliteSlice / slices.Length:F0} ms/slice");

        Section("5. Database size");
        var dbFile = new FileInfo(dbPath).Length;
        Row("sqlite file", $"{dbFile / 1048576.0:F1} MiB");
        Row("volume.b3d", $"{volume.FileBytes / 1048576.0:F1} MiB");
        Row("mask files", $"{totalSource / 1048576.0:F1} MiB", $"{maskLayers.Count} files");
        Row("combined original", $"{(volume.FileBytes + totalSource) / 1048576.0:F1} MiB");
        Row("sqlite / original", $"{(double)dbFile / (volume.FileBytes + totalSource):F2}x");
    }

    static string Spread(List<double> values) =>
        values.Count == 0 ? "-" : $"{values.Min():F0}/{Median(values):F0}/{values.Max():F0}";

    static List<double> BenchRawFileRead(VolumeFile volume, int reps)
    {
        var times = new List<double>();
        for (var i = 0; i < reps + 1; i++)
        {
            var sw = Stopwatch.StartNew();
            using var fs = new FileStream(volume.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            var buffer = new byte[1 << 20];
            ulong acc = 0;
            int read;
            while ((read = fs.Read(buffer)) > 0) acc ^= Fold(buffer.AsSpan(0, read));
            sw.Stop();
            if (i > 0) times.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(acc);
        }

        return times;
    }

    static List<double> BenchLoadVolumeExisting(VolumeFile volume, int reps)
    {
        var times = new List<double>();
        for (var i = 0; i < reps + 1; i++)
        {
            var sw = Stopwatch.StartNew();
            var array = Big3DArrayFactory.Load(volume.Path);
            sw.Stop();
            if (i > 0) times.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(array);
            array = null!;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        }

        return times;
    }

    static List<double> BenchLoadVolumeSqlite(SqliteConnection connection, Layer layer, int reps)
    {
        var times = new List<double>();
        for (var i = 0; i < reps + 1; i++)
        {
            var sw = Stopwatch.StartNew();
            var blocks = ReadVolumeBlocks(connection, layer);
            sw.Stop();
            if (i > 0) times.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(blocks);
            blocks = null!;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        }

        return times;
    }

    static byte[][] ReadVolumeBlocks(SqliteConnection connection, Layer layer)
    {
        var count = layer.BX * layer.BY * layer.BZ;
        var blocks = new byte[count][];
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT payload FROM blocks WHERE layer_id=$l ORDER BY block_index";
        cmd.Parameters.AddWithValue("$l", layer.Id);
        using var reader = cmd.ExecuteReader();
        var i = 0;
        while (reader.Read()) blocks[i++] = reader.GetFieldValue<byte[]>(0);
        if (i != count) throw new InvalidDataException($"expected {count} blocks, got {i}");
        return blocks;
    }

    static List<double> BenchScanSqlite(SqliteConnection connection, Layer layer, int reps)
    {
        var times = new List<double>();
        var buffer = new byte[BlockBytes(layer)];
        for (var i = 0; i < reps + 1; i++)
        {
            var sw = Stopwatch.StartNew();
            ulong acc = 0;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT payload FROM blocks WHERE layer_id=$l ORDER BY block_index";
                cmd.Parameters.AddWithValue("$l", layer.Id);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var length = ReadBlob(reader, 0, buffer);
                    acc ^= Fold(buffer.AsSpan(0, length));
                }
            }

            sw.Stop();
            if (i > 0) times.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(acc);
        }

        return times;
    }

    static List<double> BenchLoadMaskExisting(MaskFile mask, int reps)
    {
        var times = new List<double>();
        for (var i = 0; i < reps + 1; i++)
        {
            var sw = Stopwatch.StartNew();
            var bitmap = LoadBitmap(mask);
            sw.Stop();
            if (i > 0) times.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(bitmap);
            bitmap = null!;
        }

        return times;
    }

    static List<double> BenchLoadMaskSqlite(SqliteConnection connection, Layer layer, int reps)
    {
        var times = new List<double>();
        for (var i = 0; i < reps + 1; i++)
        {
            var sw = Stopwatch.StartNew();
            var bitmap = ReadMaskBitmap(connection, layer);
            sw.Stop();
            if (i > 0) times.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(bitmap);
            bitmap = null!;
        }

        return times;
    }

    static Big3DBitMap ReadMaskBitmap(SqliteConnection connection, Layer layer)
    {
        var bitmap = new Big3DBitMap(layer.X, layer.Y, layer.Z);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT block_index,state,payload FROM blocks WHERE layer_id=$l ORDER BY block_index";
        cmd.Parameters.AddWithValue("$l", layer.Id);
        using var reader = cmd.ExecuteReader();

        var packed = new byte[MaskBlockBytes];
        var words = new ulong[Big3DBitMap.BlockWordCount];
        while (reader.Read())
        {
            var index = reader.GetInt64(0);
            var state = reader.GetInt32(1);
            var bz = (int)(index % layer.BZ);
            var by = (int)(index / layer.BZ % layer.BY);
            var bx = (int)(index / ((long)layer.BZ * layer.BY));

            if (state == 1)
            {
                Array.Fill(words, ulong.MaxValue);
            }
            else
            {
                var payload = reader.GetFieldValue<byte[]>(2);
                if (layer.Compression == 1)
                {
                    using var input = new MemoryStream(payload, writable: false);
                    using var gz = new GZipStream(input, CompressionMode.Decompress);
                    gz.ReadExactly(packed);
                }
                else
                {
                    payload.CopyTo(packed, 0);
                }

                MemoryMarshal.Cast<byte, ulong>(packed.AsSpan()).CopyTo(words);
            }

            bitmap.SetBlockPacked(bx, by, bz, words);
        }

        return bitmap;
    }

    static (double MeanMs, double P50Ms, double P99Ms, double MbPerSecond) BenchRandomFile(VolumeFile volume, int blockCount, int operations, int reps)
    {
        var rng = new Random(42);
        var indices = Enumerable.Range(0, operations).Select(_ => rng.Next(blockCount)).ToArray();
        var blockBytes = BlockBytes(volume.ElementType);
        var buffer = new byte[blockBytes];
        var times = new List<double>(operations * reps);
        using var handle = File.OpenHandle(volume.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        for (var rep = 0; rep < reps + 1; rep++)
        {
            foreach (var block in indices)
            {
                var sw = Stopwatch.StartNew();
                ReadExactly(handle, buffer, VolumeHeaderBytes + (long)block * blockBytes);
                sw.Stop();
                if (rep > 0) times.Add(sw.Elapsed.TotalMilliseconds);
            }
        }

        var mean = times.Average();
        var mbps = blockBytes / 1048576.0 / (mean / 1000.0);
        return (mean, Percentile(times, 0.50), Percentile(times, 0.99), mbps);
    }

    static void ReadExactly(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = RandomAccess.Read(handle, buffer[read..], offset + read);
            if (n <= 0) throw new EndOfStreamException();
            read += n;
        }
    }

    sealed record SqliteRandomResult(double MeanMs, double P50Ms, double P99Ms, double MbPerSecond);

    static SqliteRandomResult BenchRandomSqlite(SqliteConnection connection, long layerId, int blockCount, int operations, int reps, int blockBytes)
    {
        var rng = new Random(42);
        var indices = Enumerable.Range(0, operations).Select(_ => rng.Next(blockCount)).ToArray();
        var times = new List<double>(operations * reps);
        var buffer = new byte[blockBytes];
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT payload FROM blocks WHERE layer_id=$l AND block_index=$b";
        cmd.Parameters.AddWithValue("$l", layerId);
        var pBlock = cmd.Parameters.Add("$b", SqliteType.Integer);
        cmd.Prepare();

        for (var rep = 0; rep < reps + 1; rep++)
        {
            foreach (var block in indices)
            {
                pBlock.Value = block;
                var sw = Stopwatch.StartNew();
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    var length = ReadBlob(reader, 0, buffer);
                    sw.Stop();
                    if (rep > 0)
                    {
                        times.Add(sw.Elapsed.TotalMilliseconds);
                        GC.KeepAlive(buffer[0]);
                        _ = length;
                    }
                }
                else
                {
                    sw.Stop();
                    if (rep > 0) times.Add(sw.Elapsed.TotalMilliseconds);
                }
            }
        }

        var mean = times.Average();
        var mbps = blockBytes / 1048576.0 / (mean / 1000.0);
        return new SqliteRandomResult(mean, Percentile(times, 0.50), Percentile(times, 0.99), mbps);
    }

    static (double MedianMs, double MbPerSecond) BenchScan(SqliteConnection connection, long layerId, int blockCount, int reps, int blockBytes)
    {
        var times = new List<double>();
        for (var rep = 0; rep < reps + 1; rep++)
        {
            var sw = Stopwatch.StartNew();
            ulong acc = 0;
            var buffer = new byte[blockBytes];
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT payload FROM blocks WHERE layer_id=$l ORDER BY block_index";
                cmd.Parameters.AddWithValue("$l", layerId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var length = ReadBlob(reader, 0, buffer);
                    acc ^= Fold(buffer.AsSpan(0, length));
                }
            }

            sw.Stop();
            if (rep > 0) times.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(acc);
        }

        var median = Median(times);
        return (median, blockCount * blockBytes / 1048576.0 / (median / 1000));
    }

    static (double MedianMs, double MbPerSecond) BenchFileScan(VolumeFile volume, int blockCount)
    {
        var blockBytes = BlockBytes(volume.ElementType);
        var times = new List<double>();
        for (var rep = 0; rep < 4; rep++)
        {
            var sw = Stopwatch.StartNew();
            using var fs = new FileStream(volume.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            fs.Seek(VolumeHeaderBytes, SeekOrigin.Begin);
            var buffer = new byte[1 << 20];
            long remaining = (long)blockCount * blockBytes;
            ulong acc = 0;
            while (remaining > 0)
            {
                var take = (int)Math.Min(buffer.Length, remaining);
                fs.ReadExactly(buffer, 0, take);
                acc ^= Fold(buffer.AsSpan(0, take));
                remaining -= take;
            }

            sw.Stop();
            if (rep > 0) times.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(acc);
        }

        var median = Median(times);
        return (median, blockCount * blockBytes / 1048576.0 / (median / 1000));
    }

    static double BenchSlicesFile(VolumeFile volume, Layer layer, int[] sliceZ)
    {
        var blockBytes = BlockBytes(volume.ElementType);
        var buffer = new byte[blockBytes];
        using var handle = File.OpenHandle(volume.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        var times = new List<double>();
        for (var rep = 0; rep < 3; rep++)
        {
            foreach (var z in sliceZ)
            {
                var bz = z / BlockEdge;
                var sw = Stopwatch.StartNew();
                ulong acc = 0;
                for (var by = 0; by < layer.BY; by++)
                for (var bx = 0; bx < layer.BX; bx++)
                {
                    var block = bx + layer.BX * (by + layer.BY * bz);
                    ReadExactly(handle, buffer, VolumeHeaderBytes + (long)block * blockBytes);
                    acc ^= Fold(buffer);
                }

                sw.Stop();
                if (rep > 0) times.Add(sw.Elapsed.TotalMilliseconds);
                GC.KeepAlive(acc);
            }
        }

        return Median(times) * sliceZ.Length;
    }

    static double BenchSlicesSqlite(SqliteConnection connection, Layer layer, int[] sliceZ)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT payload FROM blocks WHERE layer_id=$l AND block_index=$b";
        cmd.Parameters.AddWithValue("$l", layer.Id);
        var pBlock = cmd.Parameters.Add("$b", SqliteType.Integer);
        cmd.Prepare();
        var blockBytes = BlockBytes(layer);
        var buffer = new byte[blockBytes];
        var times = new List<double>();
        for (var rep = 0; rep < 3; rep++)
        {
            foreach (var z in sliceZ)
            {
                var bz = z / BlockEdge;
                var sw = Stopwatch.StartNew();
                ulong acc = 0;
                for (var by = 0; by < layer.BY; by++)
                for (var bx = 0; bx < layer.BX; bx++)
                {
                    var block = bx + layer.BX * (by + layer.BY * bz);
                    pBlock.Value = block;
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                    {
                        var length = ReadBlob(reader, 0, buffer);
                        acc ^= Fold(buffer.AsSpan(0, length));
                    }
                }

                sw.Stop();
                if (rep > 0) times.Add(sw.Elapsed.TotalMilliseconds);
                GC.KeepAlive(acc);
            }
        }

        return Median(times) * sliceZ.Length;
    }

    static (long Rows, long Bytes) WalkMaskFile(MaskFile mask)
    {
        long rows = 0, bytes = 0;
        using var fs = new FileStream(mask.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using (var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true))
        {
            reader.ReadString();
            reader.ReadBytes(4);
            reader.ReadBoolean();
        }

        var magic = new byte[4];
        fs.ReadExactly(magic);
        Stream body;
        if (magic[0] == 'B' && magic[1] == '3' && magic[2] == 'M' && magic[3] == 'C')
            body = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: true);
        else
        {
            fs.Position -= 4;
            body = fs;
        }

        using var owner = body;
        Span<byte> dims = stackalloc byte[12];
        body.ReadExactly(dims);
        var buffer = new byte[MaskBlockBytes];
        ulong acc = 0;
        var total = (long)mask.BX * mask.BY * mask.BZ;
        for (long block = 0; block < total; block++)
        {
            var state = body.ReadByte();
            if (state == 0) continue;
            rows++;
            if (state == 2)
            {
                body.ReadExactly(buffer);
                acc ^= Fold(buffer);
                bytes += buffer.Length;
            }
            else
            {
                acc ^= (ulong)state;
            }
        }

        GC.KeepAlive(acc);
        return (rows, bytes);
    }

    static (long Rows, long Bytes) WalkMaskSqlite(SqliteConnection connection, Layer layer)
    {
        long rows = 0, bytes = 0;
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT state,payload FROM blocks WHERE layer_id=$l ORDER BY block_index";
        cmd.Parameters.AddWithValue("$l", layer.Id);
        using var reader = cmd.ExecuteReader();
        ulong acc = 0;
        while (reader.Read())
        {
            rows++;
            var state = reader.GetInt32(0);
            if (state == 2)
            {
                var payload = reader.GetFieldValue<byte[]>(1);
                if (layer.Compression == 1) payload = Gunzip(payload)!;
                acc ^= Fold(payload);
                bytes += payload.Length;
            }
            else
            {
                acc ^= (ulong)state;
            }
        }

        GC.KeepAlive(acc);
        return (rows, bytes);
    }

    static Big3DBitMap LoadBitmap(MaskFile mask)
    {
        using var fs = new FileStream(mask.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using (var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true))
        {
            reader.ReadString();
            reader.ReadBytes(4);
            reader.ReadBoolean();
        }

        return Big3DBitMap.LoadStream(fs);
    }

    static SqliteConnection OpenForSession(string path, int cacheMb)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            Cache = SqliteCacheMode.Private,
        }.ToString());
        connection.Open();
        Exec(connection, "PRAGMA journal_mode=WAL");
        Exec(connection, "PRAGMA synchronous=NORMAL");
        Exec(connection, "PRAGMA busy_timeout=5000");
        Exec(connection, $"PRAGMA cache_size=-{cacheMb * 1024}");
        Exec(connection, "PRAGMA temp_store=MEMORY");
        return connection;
    }

    static (double GcMs, long Managed, long Private, long WorkingSet) CollectRelease()
    {
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 2; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            GC.WaitForPendingFinalizers();
        }

        sw.Stop();
        var s = Snapshot();
        return (sw.Elapsed.TotalMilliseconds, s.Managed, s.Private, s.WorkingSet);
    }

    static long WalBytes(string dbPath)
    {
        var wal = dbPath + "-wal";
        return File.Exists(wal) ? new FileInfo(wal).Length : 0;
    }

    static byte[] MakeTextBytes(int targetBytes)
    {
        const string line = "2026-12-17T12:00:00Z INFO voxel 12345 mask 7 value 0.123456 stage done\n";
        var lineSpan = Encoding.ASCII.GetBytes(line);
        var lineBytes = lineSpan.Length;
        var count = targetBytes / lineBytes + 1;
        var bytes = new byte[count * lineBytes];
        for (var i = 0; i < count; i++) lineSpan.CopyTo(bytes, i * lineBytes);
        Array.Resize(ref bytes, targetBytes);
        return bytes;
    }

    static (double SelP50, double SelP95, double SelP99, double UpdP50, double UpdP99, double BatchMs) MeasureSmallRows(
        SqliteConnection connection, string[] keys, int operations, Random rng)
    {
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT value FROM meta WHERE key=$k";
        var pSel = select.Parameters.Add("$k", SqliteType.Text);
        select.Prepare();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE meta SET value=$v WHERE key=$k";
        var pUpdK = update.Parameters.Add("$k", SqliteType.Text);
        var pUpdV = update.Parameters.Add("$v", SqliteType.Text);
        update.Prepare();

        // warm-up
        for (var i = 0; i < 100; i++)
        {
            pSel.Value = keys[rng.Next(keys.Length)];
            select.ExecuteScalar();
        }

        var selTimes = new List<double>(operations);
        for (var i = 0; i < operations; i++)
        {
            pSel.Value = keys[rng.Next(keys.Length)];
            var sw = Stopwatch.StartNew();
            select.ExecuteScalar();
            sw.Stop();
            selTimes.Add(sw.Elapsed.TotalMilliseconds);
        }

        var updTimes = new List<double>(operations);
        for (var i = 0; i < operations; i++)
        {
            pUpdK.Value = keys[rng.Next(keys.Length)];
            pUpdV.Value = "u" + i.ToString();
            var sw = Stopwatch.StartNew();
            update.ExecuteNonQuery();
            sw.Stop();
            updTimes.Add(sw.Elapsed.TotalMilliseconds);
        }

        var swBatch = Stopwatch.StartNew();
        Exec(connection, "BEGIN");
        for (var i = 0; i < 100; i++)
        {
            pUpdK.Value = keys[i];
            pUpdV.Value = "b" + i.ToString();
            update.ExecuteNonQuery();
        }
        Exec(connection, "COMMIT");
        swBatch.Stop();

        return (Percentile(selTimes, 0.50), Percentile(selTimes, 0.95), Percentile(selTimes, 0.99),
            Percentile(updTimes, 0.50), Percentile(updTimes, 0.99), swBatch.Elapsed.TotalMilliseconds);
    }

    static void InsertMetaRows(SqliteConnection connection, int count)
    {
        Exec(connection, "BEGIN");
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO meta(key,value) VALUES($k,$v)";
        var pk = cmd.Parameters.Add("$k", SqliteType.Text);
        var pv = cmd.Parameters.Add("$v", SqliteType.Text);
        cmd.Prepare();
        for (var i = 0; i < count; i++)
        {
            pk.Value = $"k{i:D6}";
            pv.Value = "v" + i.ToString();
            cmd.ExecuteNonQuery();
        }
        Exec(connection, "COMMIT");
    }

    static void RunArchiveTests(SqliteConnection connection, string dbPath, Random rng)
    {
        Row("size", "codec", "stored", "write ms", "read ms", "WAL after MiB");
        var sw = new Stopwatch();
        foreach (var sizeMb in new[] { 1, 10, 50 })
        {
            var data = MakeTextBytes(sizeMb * 1024 * 1024);
            foreach (var codec in new[] { "none", "gzip" })
            {
                var stored = codec == "gzip" ? Gzip(data) : data;
                Exec(connection, "BEGIN");
                sw.Restart();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "INSERT INTO archives(name,bytes,codec,data) VALUES($n,$b,$c,$d); SELECT last_insert_rowid();";
                    cmd.Parameters.AddWithValue("$n", $"archive-{sizeMb}mb.{codec}");
                    cmd.Parameters.AddWithValue("$b", data.Length);
                    cmd.Parameters.AddWithValue("$c", codec);
                    cmd.Parameters.AddWithValue("$d", stored);
                    cmd.ExecuteScalar();
                }
                Exec(connection, "COMMIT");
                var writeMs = sw.Elapsed.TotalMilliseconds;
                var walAfter = WalBytes(dbPath);
                sw.Restart();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT data FROM archives WHERE name=$n";
                    cmd.Parameters.AddWithValue("$n", $"archive-{sizeMb}mb.{codec}");
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                    {
                        var got = reader.GetFieldValue<byte[]>(0);
                        if (codec == "gzip") got = Gunzip(got)!;
                        GC.KeepAlive(got);
                        Row($"{sizeMb} MiB", codec, $"{stored.Length / 1048576.0:F2} MiB", $"{writeMs:F1}", $"{sw.Elapsed.TotalMilliseconds:F1}", $"{walAfter / 1048576.0:F1}");
                    }
                }
            }
        }
    }

    static void Session()
    {
        var dbPath = Path.Combine(_workDir, "shen.sqlite");
        if (!File.Exists(dbPath)) { Console.Error.WriteLine($"missing {dbPath}; run 'build' first"); Environment.Exit(2); }
        var volume = Volume();
        List<Layer> layers;
        using (var meta = OpenForRead(dbPath)) layers = ReadLayers(meta);
        var volumeLayer = layers.Single(l => l.Kind == 0);
        var maskLayers = layers.Where(l => l.Kind == 1).OrderByDescending(l => l.SourceBytes).ToList();
        const int cacheMb = 32;
        using var connection = OpenForSession(dbPath, cacheMb);
        Console.WriteLine($"  session: journal={ScalarString(connection, "PRAGMA journal_mode")}, sync={ScalarString(connection, "PRAGMA synchronous")}, cache={ScalarString(connection, "PRAGMA cache_size")}, autocheckpoint={ScalarString(connection, "PRAGMA wal_autocheckpoint")}, auto_vacuum={ScalarString(connection, "PRAGMA auto_vacuum")}");

        Exec(connection, "CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        Exec(connection, "CREATE TABLE IF NOT EXISTS archives(id INTEGER PRIMARY KEY, name TEXT NOT NULL, bytes INTEGER NOT NULL, codec TEXT NOT NULL, data BLOB NOT NULL)");
        Exec(connection, "DELETE FROM meta");
        Exec(connection, "DELETE FROM archives");

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        var baseSnap = Snapshot();
        Console.WriteLine($"  baseline (open)       managed {Mb(baseSnap.Managed):F0} private {Mb(baseSnap.Private):F0} ws {Mb(baseSnap.WorkingSet):F0} MiB sqlite {Mb(SQLitePCL.raw.sqlite3_memory_used()):F0} pager {Mb(DbCacheBytes(connection)):F0}");

        Section("1. One-time volume load");
        var sw = Stopwatch.StartNew();
        var volumeBlocks = ReadVolumeBlocks(connection, volumeLayer);
        sw.Stop();
        var volSnap = Snapshot();
        var volMb = (long)volumeLayer.BX * volumeLayer.BY * volumeLayer.BZ * BlockBytes(volumeLayer) / 1048576.0;
        Row("volume load", $"{sw.Elapsed.TotalMilliseconds:F0} ms", $"{volMb:F1} MiB", $"{(volMb / (sw.Elapsed.TotalMilliseconds / 1000)):F0} MiB/s");
        Console.WriteLine($"  after volume          managed {Mb(volSnap.Managed):F0} private {Mb(volSnap.Private):F0} ws {Mb(volSnap.WorkingSet):F0} MiB sqlite {Mb(SQLitePCL.raw.sqlite3_memory_used()):F0} pager {Mb(DbCacheBytes(connection)):F0}");
        Exec(connection, "PRAGMA shrink_memory");
        var shrunkSnap = Snapshot();
        Console.WriteLine($"  after shrink_memory   managed {Mb(shrunkSnap.Managed):F0} private {Mb(shrunkSnap.Private):F0} ws {Mb(shrunkSnap.WorkingSet):F0} MiB sqlite {Mb(SQLitePCL.raw.sqlite3_memory_used()):F0} pager {Mb(DbCacheBytes(connection)):F0}");

        Section("2. Small rows (10k meta rows, WAL+NORMAL)");
        sw.Restart();
        InsertMetaRows(connection, 10000);
        sw.Stop();
        Row("insert 10k rows", $"{sw.Elapsed.TotalMilliseconds:F1} ms");
        var keys = Enumerable.Range(0, 10000).Select(i => $"k{i:D6}").ToArray();
        var rng = new Random(42);
        var sr = MeasureSmallRows(connection, keys, 500, rng);
        Row("select p50/p95/p99", $"{sr.SelP50:F3}/{sr.SelP95:F3}/{sr.SelP99:F3} ms");
        Row("update autocommit p50/p99", $"{sr.UpdP50:F3}/{sr.UpdP99:F3} ms", "100-row batch", $"{sr.BatchMs:F2} ms");

        Section("3. Archive text BLOBs");
        RunArchiveTests(connection, dbPath, rng);
        var srAfterArchive = MeasureSmallRows(connection, keys, 200, rng);
        Row("small rows after archive", $"{srAfterArchive.SelP50:F3}/{srAfterArchive.SelP95:F3}/{srAfterArchive.SelP99:F3} ms select", $"{srAfterArchive.UpdP50:F3}/{srAfterArchive.UpdP99:F3} ms update");
        sw.Restart();
        Exec(connection, "PRAGMA wal_checkpoint(TRUNCATE)");
        Row("wal_checkpoint(TRUNCATE)", $"{sw.Elapsed.TotalMilliseconds:F1} ms", $"WAL {WalBytes(dbPath) / 1048576.0:F2} MiB");
        var archRelease = CollectRelease();
        Row("archive locals released", $"gc {archRelease.GcMs:F0} ms", $"managed {Mb(archRelease.Managed):F0} private {Mb(archRelease.Private):F0} ws {Mb(archRelease.WorkingSet):F0}");
        Exec(connection, "PRAGMA shrink_memory");
        var shrunkAfter = Snapshot();
        Row("after shrink_memory", $"managed {Mb(shrunkAfter.Managed):F0} private {Mb(shrunkAfter.Private):F0} ws {Mb(shrunkAfter.WorkingSet):F0} sqlite {Mb(SQLitePCL.raw.sqlite3_memory_used()):F0} pager {Mb(DbCacheBytes(connection)):F0}");

        Section("4. Mask load/unload and deterministic release");
        sw.Restart();
        var allMasks = maskLayers.Select(l => ReadMaskBitmap(connection, l)).ToList();
        sw.Stop();
        var allSnap = Snapshot();
        Row("all 14 masks load", $"{sw.Elapsed.TotalMilliseconds:F0} ms", $"managed {Mb(allSnap.Managed):F0} private {Mb(allSnap.Private):F0} ws {Mb(allSnap.WorkingSet):F0}");
        allMasks.Clear();
        var release = CollectRelease();
        Row("unload all + collect", $"{release.GcMs:F0} ms", $"managed {Mb(release.Managed):F0} private {Mb(release.Private):F0} ws {Mb(release.WorkingSet):F0}");

        var biggest = maskLayers.First();
        var loadTimes = new List<double>();
        var gcTimes = new List<double>();
        var snaps = new List<(int Cycle, double GcMs, long Managed, long Private, long Ws)>();
        for (var cycle = 0; cycle < 15; cycle++)
        {
            sw.Restart();
            var bitmap = ReadMaskBitmap(connection, biggest);
            sw.Stop();
            loadTimes.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(bitmap);
            bitmap = null!;
            var rel = CollectRelease();
            gcTimes.Add(rel.GcMs);
            if (cycle % 5 == 4) snaps.Add((cycle + 1, rel.GcMs, rel.Managed, rel.Private, rel.WorkingSet));
        }
        Row("big mask load x15 p50/p95", $"{Percentile(loadTimes, 0.50):F0}/{Percentile(loadTimes, 0.95):F0} ms", "collect p50/p95", $"{Percentile(gcTimes, 0.50):F1}/{Percentile(gcTimes, 0.95):F1} ms");
        foreach (var s in snaps)
            Row($"cycle {s.Cycle}", $"gc {s.GcMs:F1} ms", $"managed {Mb(s.Managed):F0} private {Mb(s.Private):F0} ws {Mb(s.Ws):F0}");

        sw.Restart();
        Exec(connection, "PRAGMA shrink_memory");
        var finalSnap = Snapshot();
        Row("final shrink_memory", $"{sw.Elapsed.TotalMilliseconds:F1} ms", $"managed {Mb(finalSnap.Managed):F0} private {Mb(finalSnap.Private):F0} ws {Mb(finalSnap.WorkingSet):F0} sqlite {Mb(SQLitePCL.raw.sqlite3_memory_used()):F0} pager {Mb(DbCacheBytes(connection)):F0}");
        Row("freelist_count", $"{ScalarLong(connection, "PRAGMA freelist_count")}", $"db {new FileInfo(dbPath).Length / 1048576.0:F1} MiB", $"free {ScalarLong(connection, "PRAGMA freelist_count") * 65536 / 1048576.0:F1} MiB");
        Exec(connection, "PRAGMA optimize");
        GC.KeepAlive(volumeBlocks);
    }

    static string ScalarString(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    static string Stats(List<double> values) =>
        $"{Percentile(values, 0.50):F1}/{Percentile(values, 0.95):F1}/{Percentile(values, 0.99):F1}";

    static void Slices()
    {
        var dbPath = Path.Combine(_workDir, "shen.sqlite");
        if (!File.Exists(dbPath)) { Console.Error.WriteLine($"missing {dbPath}; run 'build' first"); Environment.Exit(2); }
        var volume = Volume();
        List<Layer> layers;
        using (var meta = OpenForRead(dbPath)) layers = ReadLayers(meta);
        var maskLayers = layers.Where(l => l.Kind == 1).ToList();

        Section("1. In-memory volume slices (warm)");
        Row("orientation", "samples", "p50 ms", "p95 ms", "p99 ms");
        var array = Big3DArrayFactory.Load(volume.Path);
        var (vxy, vxz, vyz) = MeasureVolumeSlices(array, 15);
        Row("XY (z)", vxy.Count, $"{Percentile(vxy, 0.50):F2}", $"{Percentile(vxy, 0.95):F2}", $"{Percentile(vxy, 0.99):F2}");
        Row("XZ (y)", vxz.Count, $"{Percentile(vxz, 0.50):F2}", $"{Percentile(vxz, 0.95):F2}", $"{Percentile(vxz, 0.99):F2}");
        Row("YZ (x)", vyz.Count, $"{Percentile(vyz, 0.50):F2}", $"{Percentile(vyz, 0.95):F2}", $"{Percentile(vyz, 0.99):F2}");
        GC.KeepAlive(array);

        Section("2. In-memory mask slices (warm)");
        Row("mask", "mixed", "XY p50/p95/p99", "XZ p50/p95/p99", "YZ p50/p95/p99");
        foreach (var mask in Masks().OrderByDescending(m => m.FileBytes))
        {
            var bitmap = LoadBitmap(mask);
            var (mxy, mxz, myz) = MeasureMaskSlices(bitmap, 15);
            var mixed = CountMixed(bitmap);
            Row(mask.Name.Length > 26 ? mask.Name[..26] : mask.Name, mixed,
                Stats(mxy), Stats(mxz), Stats(myz));
            bitmap = null!;
        }

        Section("3. DB-backed mask XY slice (cold: only intersecting blocks; cache 16 MiB)");
        using var connection = OpenForRead(dbPath);
        Exec(connection, "PRAGMA cache_size=-16384");
        Row("mask", "blocks/slice", "slice p50/p95/p99 ms", "full load ms");
        foreach (var layer in maskLayers.OrderByDescending(l => l.SourceBytes))
        {
            var stats = MeasureMaskSliceSqlite(connection, layer, 6);
            var full = Median(BenchLoadMaskSqlite(connection, layer, 1));
            var perSlice = layer.BY * layer.BX;
            Row(layer.Name.Length > 26 ? layer.Name[..26] : layer.Name, perSlice,
                Stats(stats), $"{full:F1}");
        }
    }

    static (List<double> Xy, List<double> Xz, List<double> Yz) MeasureVolumeSlices(ReadonlyBig3DArray array, int samples)
    {
        if (array is ReadonlyBig3DArray<byte> b8) return MeasureVolumeSlicesCore(b8, samples);
        if (array is ReadonlyBig3DArray<ushort> b16) return MeasureVolumeSlicesCore(b16, samples);
        throw new InvalidOperationException();
    }

    static (List<double> Xy, List<double> Xz, List<double> Yz) MeasureVolumeSlicesCore<T>(
        ReadonlyBig3DArray<T> array, int samples) where T : unmanaged
    {
        var xy = new List<double>(); var xz = new List<double>(); var yz = new List<double>();
        // warm-up
        GC.KeepAlive(array.GetXYSlice(array.Z / 2));
        GC.KeepAlive(array.GetXZSlice(array.Y / 2));
        GC.KeepAlive(array.GetYZSlice(array.X / 2));

        for (var i = 0; i < samples; i++)
        {
            var z = (i * array.Z / samples + 1) % array.Z;
            var sw = Stopwatch.StartNew();
            var s0 = array.GetXYSlice(z);
            sw.Stop();
            xy.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(s0);

            var y = (i * array.Y / samples + 1) % array.Y;
            sw.Restart();
            var s1 = array.GetXZSlice(y);
            sw.Stop();
            xz.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(s1);

            var x = (i * array.X / samples + 1) % array.X;
            sw.Restart();
            var s2 = array.GetYZSlice(x);
            sw.Stop();
            yz.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(s2);
        }

        return (xy, xz, yz);
    }

    static (List<double> Xy, List<double> Xz, List<double> Yz) MeasureMaskSlices(Big3DBitMap bitmap, int samples)
    {
        var xy = new List<double>(); var xz = new List<double>(); var yz = new List<double>();
        GC.KeepAlive(bitmap.GetXYSlice(bitmap.SizeZ / 2));
        GC.KeepAlive(bitmap.GetXZSlice(bitmap.SizeY / 2));
        GC.KeepAlive(bitmap.GetYZSlice(bitmap.SizeX / 2));
        for (var i = 0; i < samples; i++)
        {
            var z = (i * bitmap.SizeZ / samples + 1) % bitmap.SizeZ;
            var sw = Stopwatch.StartNew();
            var s0 = bitmap.GetXYSlice(z);
            sw.Stop();
            xy.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(s0);

            var y = (i * bitmap.SizeY / samples + 1) % bitmap.SizeY;
            sw.Restart();
            var s1 = bitmap.GetXZSlice(y);
            sw.Stop();
            xz.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(s1);

            var x = (i * bitmap.SizeX / samples + 1) % bitmap.SizeX;
            sw.Restart();
            var s2 = bitmap.GetYZSlice(x);
            sw.Stop();
            yz.Add(sw.Elapsed.TotalMilliseconds);
            GC.KeepAlive(s2);
        }

        return (xy, xz, yz);
    }

    static int CountMixed(Big3DBitMap bitmap)
    {
        var count = 0;
        for (var x = 0; x < bitmap.BlocksX; x++)
        for (var y = 0; y < bitmap.BlocksY; y++)
        for (var z = 0; z < bitmap.BlocksZ; z++)
            if (bitmap.GetBlockOccupation(x, y, z) == Big3DBitMap.BlockOccupation.Mixed) count++;
        return count;
    }

    static void GunzipTo(byte[] payload, byte[] destination)
    {
        using var input = new MemoryStream(payload, writable: false);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        gz.ReadExactly(destination);
    }

    static List<double> MeasureMaskSliceSqlite(SqliteConnection connection, Layer layer, int samples)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT state,payload FROM blocks WHERE layer_id=$l AND block_index=$b";
        cmd.Parameters.AddWithValue("$l", layer.Id);
        var pBlock = cmd.Parameters.Add("$b", SqliteType.Integer);
        cmd.Prepare();
        var packed = new byte[MaskBlockBytes];
        var times = new List<double>();
        bool warmed = false;

        for (var i = 0; i <= samples; i++)
        {
            var z = (i * layer.Z / samples + 3) % layer.Z;
            var bz = z / BlockEdge;
            var lz = z - bz * BlockEdge;
            var sw = Stopwatch.StartNew();
            var slice = new bool[layer.Y, layer.X];
            for (var by = 0; by < layer.BY; by++)
            {
                var y0 = by * BlockEdge;
                var rows = Math.Min(BlockEdge, layer.Y - y0);
                for (var bx = 0; bx < layer.BX; bx++)
                {
                    var x0 = bx * BlockEdge;
                    var cols = Math.Min(BlockEdge, layer.X - x0);
                    var index = (long)(bx * layer.BY + by) * layer.BZ + bz;
                    pBlock.Value = index;
                    using var reader = cmd.ExecuteReader();
                    if (!reader.Read()) continue;
                    var state = reader.GetInt32(0);
                    if (state == 1)
                    {
                        for (var ly = 0; ly < rows; ly++)
                        for (var lx = 0; lx < cols; lx++) slice[y0 + ly, x0 + lx] = true;
                    }
                    else if (state == 2)
                    {
                        var payload = reader.GetFieldValue<byte[]>(1);
                        if (layer.Compression == 1) GunzipTo(payload, packed);
                        else payload.CopyTo(packed, 0);
                        var words = MemoryMarshal.Cast<byte, ulong>(packed.AsSpan());
                        var lzBase = lz << 6;
                        for (var ly = 0; ly < rows; ly++)
                        {
                            var word = words[lzBase | ly];
                            while (word != 0)
                            {
                                var lx = System.Numerics.BitOperations.TrailingZeroCount(word);
                                if (lx >= cols) break;
                                slice[y0 + ly, x0 + lx] = true;
                                word &= word - 1;
                            }
                        }
                    }
                }
            }

            sw.Stop();
            if (warmed) times.Add(sw.Elapsed.TotalMilliseconds);
            warmed = true;
            GC.KeepAlive(slice);
        }

        return times;
    }

    static void Compress()
    {
        var payloads = Masks().SelectMany(ReadMaskPayloads).ToList();
        Console.WriteLine($"  mixed blocks: {payloads.Count}, current bitset payload: {payloads.Sum(p => (long)p.Length) / 1048576.0:F2} MiB");
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        var scratch = new byte[800_000];
        var dst = new ulong[Big3DBitMap.BlockWordCount];

        Section("In-memory mixed-block encodings (payload bytes; adaptive includes 1-byte tag)");
        Row("codec", "encoded MiB", "vs bitset", "encode ms", "decode ms", "enc us/blk", "dec us/blk", "est 400-block decode ms");
        var baseline = BenchCodec("bitset", payloads, p => p.ToArray(), (enc, d) =>
        {
            enc.CopyTo(MemoryMarshal.AsBytes(d.AsSpan()));
        }, dst);
        var bitsetDecodeUs = PercentileMsToUs(baseline.DecodeMs, payloads.Count);
        Row("bitset", $"{baseline.EncodedMiB:F2}", "1.000", $"{baseline.EncodeMs:F0}", $"{baseline.DecodeMs:F0}",
            $"{baseline.EncodeMs * 1000 / payloads.Count:F1}", $"{bitsetDecodeUs:F1}", $"{bitsetDecodeUs * 400 / 1000:F2}");

        var word = BenchCodec("wordlist", payloads, EncodeWordList, DecodeWordList, dst);
        Row("wordlist", $"{word.EncodedMiB:F2}", $"{word.EncodedMiB / baseline.EncodedMiB:F3}", $"{word.EncodeMs:F0}", $"{word.DecodeMs:F0}",
            $"{word.EncodeMs * 1000 / payloads.Count:F1}", $"{PercentileMsToUs(word.DecodeMs, payloads.Count):F1}", $"{PercentileMsToUs(word.DecodeMs, payloads.Count) * 400 / 1000:F2}");

        var setBits = BenchCodec("setbits", payloads, p => EncodeSetBits(p, scratch), DecodeSetBits, dst);
        Row("setbits(delta)", $"{setBits.EncodedMiB:F2}", $"{setBits.EncodedMiB / baseline.EncodedMiB:F3}", $"{setBits.EncodeMs:F0}", $"{setBits.DecodeMs:F0}",
            $"{setBits.EncodeMs * 1000 / payloads.Count:F1}", $"{PercentileMsToUs(setBits.DecodeMs, payloads.Count):F1}", $"{PercentileMsToUs(setBits.DecodeMs, payloads.Count) * 400 / 1000:F2}");

        var adaptive = BenchCodec("adaptive", payloads, p => EncodeAdaptive(p, scratch), DecodeAdaptive, dst);
        Row("adaptive", $"{adaptive.EncodedMiB:F2}", $"{adaptive.EncodedMiB / baseline.EncodedMiB:F3}", $"{adaptive.EncodeMs:F0}", $"{adaptive.DecodeMs:F0}",
            $"{adaptive.EncodeMs * 1000 / payloads.Count:F1}", $"{PercentileMsToUs(adaptive.DecodeMs, payloads.Count):F1}", $"{PercentileMsToUs(adaptive.DecodeMs, payloads.Count) * 400 / 1000:F2}");
        Console.WriteLine("  (est 400-block decode = one mask z-slice worth of blocks; in-memory bitset slice is much cheaper because it only copies 512 B/block)");
    }

    static double PercentileMsToUs(double totalMs, int count) => totalMs * 1000 / Math.Max(1, count);

    sealed record CodecResult(double EncodedMiB, double EncodeMs, double DecodeMs);

    delegate byte[] EncodeFunc(ReadOnlySpan<byte> payload);
    delegate void DecodeFunc(ReadOnlySpan<byte> encoded, ulong[] dst);

    static CodecResult BenchCodec(
        string name,
        List<byte[]> payloads,
        EncodeFunc encode,
        DecodeFunc decode,
        ulong[] dst)
    {
        // warm-up
        for (var i = 0; i < Math.Min(50, payloads.Count); i++) { var e = encode(payloads[i]); decode(e, dst); }
        var encoded = new List<byte[]>(payloads.Count);
        var sw = Stopwatch.StartNew();
        long bytes = 0;
        foreach (var p in payloads) { var e = encode(p); bytes += e.Length; encoded.Add(e); }
        sw.Stop();
        var encodeMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        foreach (var e in encoded) decode(e, dst);
        sw.Stop();
        var decodeMs = sw.Elapsed.TotalMilliseconds;
        GC.KeepAlive(dst);

        // Validate the first few blocks against the source bitset.
        var check = Math.Min(20, payloads.Count);
        for (var i = 0; i < check; i++)
        {
            decode(encoded[i], dst);
            if (!MemoryMarshal.AsBytes(dst.AsSpan()).SequenceEqual(payloads[i]))
                throw new InvalidDataException($"codec {name} round-trip mismatch at block {i}");
        }

        encoded.Clear();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        return new CodecResult(Mb(bytes), encodeMs, decodeMs);
    }

    static byte[] EncodeWordList(ReadOnlySpan<byte> payload)
    {
        var words = MemoryMarshal.Cast<byte, ulong>(payload);
        int nz = 0;
        foreach (var w in words) if (w != 0) nz++;
        var result = new byte[2 + nz * 10];
        BinaryPrimitives.WriteUInt16LittleEndian(result, (ushort)nz);
        var pos = 2;
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (w == 0) continue;
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos), (ushort)i);
            BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(pos + 2), w);
            pos += 10;
        }
        return result;
    }

    static void DecodeWordList(ReadOnlySpan<byte> encoded, ulong[] dst)
    {
        Array.Clear(dst);
        var nz = BinaryPrimitives.ReadUInt16LittleEndian(encoded);
        var pos = 2;
        for (var i = 0; i < nz; i++)
        {
            var idx = BinaryPrimitives.ReadUInt16LittleEndian(encoded.Slice(pos));
            var w = BinaryPrimitives.ReadUInt64LittleEndian(encoded.Slice(pos + 2));
            dst[idx] = w;
            pos += 10;
        }
    }

    static void WriteVarint(byte[] buffer, ref int pos, int value)
    {
        while (value >= 0x80)
        {
            buffer[pos++] = (byte)((value & 0x7f) | 0x80);
            value >>= 7;
        }
        buffer[pos++] = (byte)value;
    }

    static int ReadVarint(ReadOnlySpan<byte> data, ref int pos)
    {
        int value = 0, shift = 0;
        while (true)
        {
            var b = data[pos++];
            value |= (b & 0x7f) << shift;
            if ((b & 0x80) == 0) return value;
            shift += 7;
        }
    }

    static byte[] EncodeSetBits(ReadOnlySpan<byte> payload, byte[] scratch)
    {
        var words = MemoryMarshal.Cast<byte, ulong>(payload);
        var pos = 0;
        var prev = 0;
        for (var w = 0; w < words.Length; w++)
        {
            var word = words[w];
            var bitBase = w << 6;
            while (word != 0)
            {
                var bit = System.Numerics.BitOperations.TrailingZeroCount(word);
                var index = bitBase + bit;
                WriteVarint(scratch, ref pos, index - prev);
                prev = index;
                word &= word - 1;
            }
        }
        return scratch.AsSpan(0, pos).ToArray();
    }

    static void DecodeSetBits(ReadOnlySpan<byte> encoded, ulong[] dst)
    {
        Array.Clear(dst);
        var pos = 0;
        var index = 0;
        while (pos < encoded.Length)
        {
            index += ReadVarint(encoded, ref pos);
            dst[index >> 6] |= 1UL << (index & 63);
        }
    }

    static byte[] EncodeAdaptive(ReadOnlySpan<byte> payload, byte[] scratch)
    {
        var words = MemoryMarshal.Cast<byte, ulong>(payload);
        int nz = 0, pop = 0;
        foreach (var w in words)
        {
            if (w != 0) nz++;
            pop += System.Numerics.BitOperations.PopCount(w);
        }

        var best = new byte[1 + MaskBlockBytes];
        best[0] = 0; // bitset
        payload.CopyTo(best.AsSpan(1));

        if (nz <= 3200)
        {
            var wl = EncodeWordList(payload);
            if (1 + wl.Length < best.Length)
            {
                best = new byte[1 + wl.Length];
                best[0] = 1;
                wl.CopyTo(best, 1);
            }
        }

        if (pop <= 16000)
        {
            var sb = EncodeSetBits(payload, scratch);
            if (1 + sb.Length < best.Length)
            {
                best = new byte[1 + sb.Length];
                best[0] = 2;
                sb.CopyTo(best, 1);
            }
        }

        return best;
    }

    static void DecodeAdaptive(ReadOnlySpan<byte> encoded, ulong[] dst)
    {
        var tag = encoded[0];
        var body = encoded[1..];
        switch (tag)
        {
            case 0: body.CopyTo(MemoryMarshal.AsBytes(dst.AsSpan())); break;
            case 1: DecodeWordList(body, dst); break;
            case 2: DecodeSetBits(body, dst); break;
            default: throw new InvalidDataException("bad codec tag");
        }
    }

    static void Cow()
    {
        var masks = Masks();
        var chosen = masks
            .Select(m => (Mask: m, Payloads: ReadMaskPayloads(m)))
            .OrderByDescending(x => x.Payloads.Count)
            .First();
        var payloads = chosen.Payloads;
        var n = payloads.Count;
        Console.WriteLine($"  COW prototype mask: {chosen.Mask.Name}, mixed blocks: {n}, full copy: {n * MaskBlockBytes / 1048576.0:F1} MiB");

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        var before = GC.GetTotalMemory(true);
        var sw = Stopwatch.StartNew();
        var deep = new byte[n][];
        for (var i = 0; i < n; i++) deep[i] = (byte[])payloads[i].Clone();
        sw.Stop();
        var afterDeep = GC.GetTotalMemory(true);
        Row("deep copy", $"{sw.Elapsed.TotalMilliseconds:F1} ms", $"+{Mb(afterDeep - before):F1} MiB");
        deep = null!;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);

        // Block holders: 1 owner initially; a snapshot increments refs; first write clones.
        var original = new BlockHolder[n];
        for (var i = 0; i < n; i++) original[i] = new BlockHolder(payloads[i], 1);
        var baselineMem = GC.GetTotalMemory(true);
        sw.Restart();
        var snapshot = new BlockHolder[n];
        for (var i = 0; i < n; i++) { snapshot[i] = original[i]; original[i].Refs++; }
        sw.Stop();
        var afterSnap = GC.GetTotalMemory(true);
        Row("COW snapshot", $"{sw.Elapsed.TotalMilliseconds:F2} ms", $"+{Mb(afterSnap - baselineMem):F1} MiB");

        foreach (var pct in new[] { 1, 10, 50 })
        {
            var count = Math.Max(1, n * pct / 100);
            // Start from a fresh original+snapshot state.
            for (var i = 0; i < n; i++)
            {
                original[i] = snapshot[i];
                original[i].Refs = 2;
            }
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            var memBefore = GC.GetTotalMemory(true);
            sw.Restart();
            for (var i = 0; i < count; i++)
            {
                var old = original[i];
                if (old.Refs > 1)
                {
                    old.Refs--;
                    var fresh = new BlockHolder((byte[])old.Data.Clone(), 1);
                    original[i] = fresh;
                }
                else
                {
                    // already private; mutate in place
                    old.Data[0] ^= 1;
                }
            }
            sw.Stop();
            var memAfter = GC.GetTotalMemory(false);
            var extra = (long)count * MaskBlockBytes;
            Row($"modify {pct}% ({count})", $"{sw.Elapsed.TotalMilliseconds:F1} ms", $"+{extra / 1048576.0:F1} MiB data", $"{Mb(memAfter - memBefore):F1} MiB net");
        }

        // Slice-like read benchmark: copy 512 B plane per block from shared data.
        var sliceSamples = 400;
        var plane = new ulong[64];
        for (var i = 0; i < sliceSamples; i++)
        {
            var words = MemoryMarshal.Cast<byte, ulong>(original[i % n].Data);
            var baseIndex = ((i % 64) << 6);
            for (var j = 0; j < 64; j++) plane[j] = words[baseIndex + j];
        }
        var sliceTimes = new List<double>();
        ulong acc = 0;
        for (var rep = 0; rep < 20; rep++)
        {
            sw.Restart();
            for (var i = 0; i < sliceSamples; i++)
            {
                var words = MemoryMarshal.Cast<byte, ulong>(original[i % n].Data);
                var baseIndex = ((i % 64) << 6);
                for (var j = 0; j < 64; j++) plane[j] = words[baseIndex + j];
                acc ^= plane[0];
            }
            sw.Stop();
            sliceTimes.Add(sw.Elapsed.TotalMicroseconds);
        }
        Row("400-block plane copy", $"{Percentile(sliceTimes, 0.50):F1} us", "per slice (median of 20)");
        GC.KeepAlive(acc);
        GC.KeepAlive(snapshot);
        GC.KeepAlive(original);
        GC.KeepAlive(payloads);
    }

    sealed class BlockHolder
    {
        public byte[] Data;
        public int Refs;
        public BlockHolder(byte[] data, int refs) { Data = data; Refs = refs; }
    }

    static int QueryVoxelsSqlite(SqliteConnection connection, Layer layer, (int X, int Y, int Z)[] voxels, bool cache)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT state,payload FROM blocks WHERE layer_id=$l AND block_index=$b";
        cmd.Parameters.AddWithValue("$l", layer.Id);
        var pBlock = cmd.Parameters.Add("$b", SqliteType.Integer);
        cmd.Prepare();

        var blocks = new Dictionary<long, (bool Full, byte[]? Payload)>();
        var set = 0;
        foreach (var (x, y, z) in voxels)
        {
            var bx = x / BlockEdge;
            var by = y / BlockEdge;
            var bz = z / BlockEdge;
            var index = BlockIndex(layer, x, y, z);
            bool full = false;
            byte[]? payload;
            if (cache && blocks.TryGetValue(index, out var cached))
            {
                (full, payload) = cached;
            }
            else
            {
                pBlock.Value = index;
                payload = null;
                using (var reader = cmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        var state = reader.GetInt32(0);
                        if (state == 1) full = true;
                        else if (state == 2)
                        {
                            payload = reader.GetFieldValue<byte[]>(1);
                            if (layer.Compression == 1) payload = Gunzip(payload);
                        }
                    }
                }

                if (cache) blocks[index] = (full, payload);
            }

            if (full) { set++; continue; }
            if (payload is null) continue;
            var lx = x - bx * BlockEdge;
            var ly = y - by * BlockEdge;
            var lz = z - bz * BlockEdge;
            var word = (lz << 6) | ly;
            if ((payload[word * 8 + (lx >> 3)] & (1 << (lx & 7))) != 0) set++;
        }

        return set;
    }
}
