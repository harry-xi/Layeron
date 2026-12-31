using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Layeron.Big3DArray
{
    /// <summary>
    /// Read-only base of a large 3D volume of scalar voxels. Exposes dimensions,
    /// block grid sizes and the stored element type, and provides serialization.
    /// Element storage and access live in the generic <see cref="ReadonlyBig3DArray{T}"/>.
    /// </summary>
    public abstract class ReadonlyBig3DArray
    {
        public int X { get; }
        public int Y { get; }
        public int Z { get; }

        public int BlocksX { get; }
        public int BlocksY { get; }
        public int BlocksZ { get; }

        /// <summary>The physical bit depth of each voxel.</summary>
        public abstract PixelElementType ElementType { get; }

        /// <summary>
        /// Edge length of one storage block. Volumes are stored as cubic blocks of
        /// <see cref="BlockEdge"/>^3 elements, so bulk consumers iterate blocks instead of voxels.
        /// </summary>
        public const int BlockEdge = 64;

        /// <summary>Number of elements in one storage block (<see cref="BlockEdge"/>^3).</summary>
        public const int BlockVolumeElements = BlockEdge * BlockEdge * BlockEdge;

        /// <summary>Total number of storage blocks (<see cref="BlocksX"/> * <see cref="BlocksY"/> * <see cref="BlocksZ"/>).</summary>
        public int BlockCount => checked(BlocksX * BlocksY * BlocksZ);

        /// <summary>
        /// Block index of the block containing voxel (x, y, z), in the same order as
        /// <see cref="BlockCount"/> enumerates blocks: <c>bx + BlocksX * (by + BlocksY * bz)</c>.
        /// </summary>
        public int GetBlockIndex(int x, int y, int z)
        {
            if ((uint)x >= (uint)X || (uint)y >= (uint)Y || (uint)z >= (uint)Z)
                throw new IndexOutOfRangeException();
            return x / BlockEdge + BlocksX * (y / BlockEdge + BlocksY * (z / BlockEdge));
        }

        /// <summary>
        /// World-space origin (minimum corner) of the block with the given index.
        /// Voxel <c>(origin.X + lx, origin.Y + ly, origin.Z + lz)</c> of the block is at
        /// local offset <c>lz * BlockEdge * BlockEdge + ly * BlockEdge + lx</c> in the block span.
        /// </summary>
        public (int X, int Y, int Z) GetBlockOrigin(int blockIndex)
        {
            if ((uint)blockIndex >= (uint)BlockCount)
                throw new ArgumentOutOfRangeException(nameof(blockIndex));

            var bx = blockIndex % BlocksX;
            var by = blockIndex / BlocksX % BlocksY;
            var bz = blockIndex / (BlocksX * BlocksY);
            return (bx * BlockEdge, by * BlockEdge, bz * BlockEdge);
        }

        /// <summary>
        /// True when the block lies entirely inside the volume, i.e. every element of its span is a real
        /// voxel. False for blocks on the far edge of a volume whose size is not a multiple of
        /// <see cref="BlockEdge"/>.
        /// </summary>
        public bool IsBlockFullyInside(int blockIndex)
        {
            var origin = GetBlockOrigin(blockIndex);
            return origin.X + BlockEdge <= X && origin.Y + BlockEdge <= Y && origin.Z + BlockEdge <= Z;
        }

        /// <summary>
        /// Enumerates the parts of a storage block that are inside the volume, as (offset, count) ranges
        /// over <c>GetBlockSpan(blockIndex)</c>.
        /// <para>
        /// This is what a whole-volume traversal must use: storage always allocates complete
        /// <see cref="BlockEdge"/>^3 blocks, so an edge block of a volume whose size is not a multiple of
        /// the block edge contains padding that holds no data - and, being untouched memory, could hold
        /// anything. Interior blocks yield one range covering the whole block, so the common case pays
        /// nothing for this; edge blocks yield one range per in-volume row. Reading the raw span instead
        /// is only correct when <see cref="IsBlockFullyInside"/> holds or the padding is irrelevant.
        /// </para>
        /// </summary>
        public void ForEachInVolumeRange(int blockIndex, Action<int, int> range)
        {
            ArgumentNullException.ThrowIfNull(range);

            if (IsBlockFullyInside(blockIndex))
            {
                range(0, BlockVolumeElements);
                return;
            }

            var origin = GetBlockOrigin(blockIndex);
            var columns = Math.Min(BlockEdge, X - origin.X);
            var rows = Math.Min(BlockEdge, Y - origin.Y);

            for (var localZ = 0; localZ < BlockEdge && origin.Z + localZ < Z; localZ++)
            {
                for (var localY = 0; localY < rows; localY++)
                    range(localZ * BlockEdge * BlockEdge + localY * BlockEdge, columns);
            }
        }

        protected ReadonlyBig3DArray(int x, int y, int z)
        {
            if (x <= 0 || y <= 0 || z <= 0)
                throw new ArgumentOutOfRangeException(nameof(x), "Dimensions must be positive.");

            X = x;
            Y = y;
            Z = z;
            BlocksX = (int)((x + (long)VolumeIO.BlockSize - 1) / VolumeIO.BlockSize);
            BlocksY = (int)((y + (long)VolumeIO.BlockSize - 1) / VolumeIO.BlockSize);
            BlocksZ = (int)((z + (long)VolumeIO.BlockSize - 1) / VolumeIO.BlockSize);
            if ((long)BlocksX * BlocksY > int.MaxValue / BlocksZ)
                throw new ArgumentOutOfRangeException(nameof(x), "Volume contains too many blocks.");
        }

        /// <summary>
        /// Save the volume to a file. <paramref name="compression"/> defaults to <see cref="VolumeCompression.None"/>
        /// because compression costs more CPU than the I/O it saves on modern storage; use
        /// <see cref="VolumeCompression.GZip"/> when the file is meant for transfer or archival.
        /// </summary>
        public void Save(string filePath, VolumeCompression compression = VolumeCompression.None)
        {
            var tempPath = $"{filePath}.tmp-{Environment.ProcessId}";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                    bufferSize: 1024 * 1024))
                {
                    SaveStream(fs, compression);
                }

                if (File.Exists(filePath))
                    File.Delete(filePath);
                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Preserve the original failure.
                }
                throw;
            }
        }

        /// <summary>
        /// Save the volume to an already-open stream, optionally gzip-compressed. Loading detects
        /// the encoding automatically.
        /// </summary>
        public void SaveStream(Stream stream, VolumeCompression compression = VolumeCompression.None)
        {
            if (compression == VolumeCompression.GZip)
            {
                using var gz = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
                using var writer = new BinaryWriter(gz, System.Text.Encoding.UTF8, leaveOpen: true);
                WriteCore(writer);
            }
            else
            {
                using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                WriteCore(writer);
            }
        }

        void WriteCore(BinaryWriter writer)
        {
            VolumeHeader.Write(writer, new VolumeHeader(ElementType, X, Y, Z, BlocksX, BlocksY, BlocksZ));
            WriteBlocks(writer);
        }

        protected abstract void WriteBlocks(BinaryWriter writer);
    }

    /// <summary>
    /// Generic read-only base of a large 3D volume. Blocks of 64x64x64 elements are stored
    /// in arrays keyed by block grid position (blocks in x - y - z order, elements inside a
    /// block in z - y - x order). Supports only <see cref="byte"/> (8-bit) and
    /// <see cref="ushort"/> (16-bit) element types.
    /// </summary>
    public abstract class ReadonlyBig3DArray<T> : ReadonlyBig3DArray where T : unmanaged
    {
        static ReadonlyBig3DArray()
        {
            if (typeof(T) != typeof(byte) && typeof(T) != typeof(ushort))
                throw new InvalidOperationException($"Unsupported element type {typeof(T)}; only byte and ushort are supported.");
        }

        readonly T[][]? blocks;
        readonly byte[][]? rawBlocks;

        /// <summary>
        /// The storage blocks, reachable from derived types in this assembly: the mutable subclass's
        /// bulk writers commit whole slices and blocks through it instead of the per-voxel setter.
        /// </summary>
        private protected T[][] Blocks => blocks ??
            throw new InvalidOperationException("This volume is backed by raw bytes and is read-only.");

        private int BlockSpanCount => blocks?.Length ?? rawBlocks!.Length;

        private ReadOnlySpan<T> BlockSpan(int blockIndex) =>
            blocks is not null
                ? blocks[blockIndex]
                : MemoryMarshal.Cast<byte, T>(rawBlocks![blockIndex]);

        protected ReadonlyBig3DArray(int x, int y, int z) : base(x, y, z)
        {
            blocks = new T[BlockCount][];
            for (var i = 0; i < blocks.Length; i++)
                blocks[i] = new T[VolumeIO.BlockVolume];
        }

        internal ReadonlyBig3DArray(int x, int y, int z, T[][] blocks) : base(x, y, z)
        {
            this.blocks = blocks;
        }

        internal ReadonlyBig3DArray(int x, int y, int z, byte[][] rawBlocks) : base(x, y, z)
        {
            this.rawBlocks = rawBlocks;
        }

        /// <summary>
        /// Builds a read-only volume whose blocks are already stored as serialized little-endian
        /// bytes (for example the BLOBs read from SQLite). No element conversion or copy is made:
        /// element access reinterprets each byte array in place, so 16-bit projects do not pay for
        /// a transient byte[] per block plus a widened ushort[] copy.
        /// </summary>
        public static ReadonlyBig3DArray<T> FromRawBlocks(int x, int y, int z, byte[][] rawBlocks)
        {
            if (x <= 0 || y <= 0 || z <= 0)
                throw new ArgumentOutOfRangeException(nameof(x), "Dimensions must be positive.");
            ArgumentNullException.ThrowIfNull(rawBlocks);
            if (!BitConverter.IsLittleEndian)
                throw new PlatformNotSupportedException("Raw block loading requires a little-endian platform.");

            var blocksX = (int)((x + (long)VolumeIO.BlockSize - 1) / VolumeIO.BlockSize);
            var blocksY = (int)((y + (long)VolumeIO.BlockSize - 1) / VolumeIO.BlockSize);
            var blocksZ = (int)((z + (long)VolumeIO.BlockSize - 1) / VolumeIO.BlockSize);
            if ((long)blocksX * blocksY > int.MaxValue / blocksZ)
                throw new ArgumentOutOfRangeException(nameof(x), "Volume contains too many blocks.");
            var expectedBlocks = checked(blocksX * blocksY * blocksZ);
            var expectedBytes = VolumeIO.BlockVolume * Unsafe.SizeOf<T>();

            if (rawBlocks.Length != expectedBlocks)
            {
                throw new ArgumentException(
                    $"Expected {expectedBlocks} blocks for {x}x{y}x{z}, got {rawBlocks.Length}.",
                    nameof(rawBlocks));
            }

            for (var i = 0; i < rawBlocks.Length; i++)
            {
                if (rawBlocks[i] is null)
                    throw new ArgumentException($"Block {i} is null.", nameof(rawBlocks));
                if (rawBlocks[i].Length != expectedBytes)
                {
                    throw new ArgumentException(
                        $"Block {i} has {rawBlocks[i].Length} bytes; expected {expectedBytes}.",
                        nameof(rawBlocks));
                }
            }

            return new RawBlockReadonlyBig3DArray<T>(x, y, z, rawBlocks);
        }

        private sealed class RawBlockReadonlyBig3DArray<TElement> : ReadonlyBig3DArray<TElement>
            where TElement : unmanaged
        {
            internal RawBlockReadonlyBig3DArray(int x, int y, int z, byte[][] rawBlocks)
                : base(x, y, z, rawBlocks)
            {
            }
        }

        public sealed override PixelElementType ElementType =>
            typeof(T) == typeof(byte) ? PixelElementType.Byte : PixelElementType.UInt16;

        protected T GetAt(int x, int y, int z)
        {
            if ((uint)x >= (uint)X || (uint)y >= (uint)Y || (uint)z >= (uint)Z)
                throw new IndexOutOfRangeException();
            var blockX = x / VolumeIO.BlockSize;
            var blockY = y / VolumeIO.BlockSize;
            var blockZ = z / VolumeIO.BlockSize;
            var blockIndex = blockX + BlocksX * (blockY + BlocksY * blockZ);
            var block = BlockSpan(blockIndex);
            var localX = x - blockX * VolumeIO.BlockSize;
            var localY = y - blockY * VolumeIO.BlockSize;
            var localZ = z - blockZ * VolumeIO.BlockSize;
            var localIndex = localZ * VolumeIO.BlockSize * VolumeIO.BlockSize + localY * VolumeIO.BlockSize + localX;
            return block[localIndex];
        }

        protected void SetAt(int x, int y, int z, T value)
        {
            if ((uint)x >= (uint)X || (uint)y >= (uint)Y || (uint)z >= (uint)Z)
                throw new IndexOutOfRangeException();
            var blockX = x / VolumeIO.BlockSize;
            var blockY = y / VolumeIO.BlockSize;
            var blockZ = z / VolumeIO.BlockSize;
            var blockIndex = blockX + BlocksX * (blockY + BlocksY * blockZ);
            var block = Blocks[blockIndex];
            var localX = x - blockX * VolumeIO.BlockSize;
            var localY = y - blockY * VolumeIO.BlockSize;
            var localZ = z - blockZ * VolumeIO.BlockSize;
            var localIndex = localZ * VolumeIO.BlockSize * VolumeIO.BlockSize + localY * VolumeIO.BlockSize + localX;
            block[localIndex] = value;
        }

        public T this[int x, int y, int z] => GetAt(x, y, z);

        /// <summary>
        /// Direct, zero-copy view of one storage block's raw elements. The returned span is
        /// the live backing store of the volume: treat it as read-only for the lifetime of
        /// the call and do not cache it. Elements are laid out z - y - x, i.e. the voxel at
        /// block-local (lx, ly, lz) is at index <c>lz * 64 * 64 + ly * 64 + lx</c>.
        /// <para>
        /// This is the high-performance global traversal primitive: iterate
        /// <c>for (int i = 0; i &lt; volume.BlockCount; i++)</c>, read
        /// <c>GetBlockSpan(i)</c> and process 262144 elements with scalar/SIMD code, instead of
        /// calling the per-voxel indexer. It never copies or widens the volume, so peak memory
        /// stays at one copy regardless of element type.
        /// </para>
        /// </summary>
        public ReadOnlySpan<T> GetBlockSpan(int blockIndex)
        {
            if ((uint)blockIndex >= (uint)BlockSpanCount)
                throw new ArgumentOutOfRangeException(nameof(blockIndex));
            return BlockSpan(blockIndex);
        }

        /// <summary>Direct, zero-copy view of one storage block addressed by block grid position.</summary>
        public ReadOnlySpan<T> GetBlockSpan(int blockX, int blockY, int blockZ)
        {
            if ((uint)blockX >= (uint)BlocksX || (uint)blockY >= (uint)BlocksY || (uint)blockZ >= (uint)BlocksZ)
                throw new ArgumentOutOfRangeException(nameof(blockX));
            return BlockSpan(blockX + BlocksX * (blockY + BlocksY * blockZ));
        }

        /// <summary>Copies one storage block into a caller-owned buffer (no allocation).</summary>
        public void CopyBlock(int blockIndex, Span<T> destination)
        {
            if ((uint)blockIndex >= (uint)BlockSpanCount)
                throw new ArgumentOutOfRangeException(nameof(blockIndex));
            if (destination.Length < BlockVolumeElements)
                throw new ArgumentException($"Destination must hold at least {BlockVolumeElements} elements.", nameof(destination));
            BlockSpan(blockIndex).CopyTo(destination);
        }

        /// <summary>
        /// Copies a rectangular region into a dense array shaped <c>[sizeZ, sizeY, sizeX]</c>, so
        /// <c>roi[lz, ly, lx]</c> holds voxel <c>(x0 + lx, y0 + ly, z0 + lz)</c>.
        /// <para>
        /// This is the "hand a region to something that wants a plain array" primitive - a script, a
        /// numeric library, a file writer. It walks the blocks the region intersects and copies only the
        /// rows that fall inside, instead of walking the region with the per-voxel indexer, so a region
        /// spanning several blocks costs one block lookup and no bounds check per voxel.
        /// </para>
        /// </summary>
        public T[,,] ReadRoi(int x0, int y0, int z0, int sizeX, int sizeY, int sizeZ)
        {
            if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0)
                throw new ArgumentOutOfRangeException(nameof(sizeX), "Region size must be positive.");
            if (x0 < 0 || y0 < 0 || z0 < 0 ||
                (long)x0 + sizeX > X || (long)y0 + sizeY > Y || (long)z0 + sizeZ > Z)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(x0),
                    $"Region ({x0},{y0},{z0}) {sizeX}x{sizeY}x{sizeZ} does not fit in {X}x{Y}x{Z}.");
            }

            var roi = new T[sizeZ, sizeY, sizeX];
            var roiSpan = MemoryMarshal.CreateSpan(
                ref Unsafe.As<byte, T>(ref MemoryMarshal.GetArrayDataReference(roi)), roi.Length);
            var lastX = x0 + sizeX;
            var lastY = y0 + sizeY;
            var lastZ = z0 + sizeZ;

            for (var bz = z0 / VolumeIO.BlockSize; bz <= (lastZ - 1) / VolumeIO.BlockSize; bz++)
            for (var by = y0 / VolumeIO.BlockSize; by <= (lastY - 1) / VolumeIO.BlockSize; by++)
            for (var bx = x0 / VolumeIO.BlockSize; bx <= (lastX - 1) / VolumeIO.BlockSize; bx++)
            {
                var block = BlockSpan(bx + BlocksX * (by + BlocksY * bz));
                var originX = bx * VolumeIO.BlockSize;
                var originY = by * VolumeIO.BlockSize;
                var originZ = bz * VolumeIO.BlockSize;

                var xs = Math.Max(x0, originX);
                var ys = Math.Max(y0, originY);
                var zs = Math.Max(z0, originZ);
                var xe = Math.Min(lastX, originX + VolumeIO.BlockSize);
                var ye = Math.Min(lastY, originY + VolumeIO.BlockSize);
                var ze = Math.Min(lastZ, originZ + VolumeIO.BlockSize);

                for (var z = zs; z < ze; z++)
                {
                    var localZ = z - originZ;
                    for (var y = ys; y < ye; y++)
                    {
                        var localY = y - originY;
                        var rowStart = localZ * VolumeIO.BlockSize * VolumeIO.BlockSize + localY * VolumeIO.BlockSize;
                        var sourceIndex = rowStart + (xs - originX);

                        // Destination columns are offset by where the region starts in this block: for a
                        // region crossing a block edge the second block's columns land after the first's,
                        // not on top of them.
                        var destinationIndex = ((z - z0) * sizeY + (y - y0)) * sizeX + (xs - x0);
                        var count = xe - xs;
                        block.Slice(sourceIndex, count).CopyTo(roiSpan.Slice(destinationIndex, count));
                    }
                }
            }

            return roi;
        }

        /// <summary>
        /// Extract the XY-slice at the given z. The returned array has shape [Y, X] and
        /// slice[y, x] holds this[x, y, z]. Implemented by iterating the blocks that intersect
        /// the plane and bulk-copying each block's rows rather than calling the indexer per voxel.
        /// </summary>
        public T[,] GetXYSlice(int z)
        {
            if ((uint)z >= (uint)Z)
                throw new IndexOutOfRangeException();

            var slice = new T[Y, X];
            var blockZ = z / VolumeIO.BlockSize;
            var localZ = z - blockZ * VolumeIO.BlockSize;
            var lzBase = localZ * VolumeIO.BlockSize * VolumeIO.BlockSize;

            for (var blockY = 0; blockY < BlocksY; blockY++)
            {
                var y0 = blockY * VolumeIO.BlockSize;
                var rows = Math.Min(VolumeIO.BlockSize, Y - y0);
                for (var blockX = 0; blockX < BlocksX; blockX++)
                {
                    var x0 = blockX * VolumeIO.BlockSize;
                    var cols = Math.Min(VolumeIO.BlockSize, X - x0);
                    var block = BlockSpan(blockX + BlocksX * (blockY + BlocksY * blockZ));
                    for (var ly = 0; ly < rows; ly++)
                    {
                        var rowBase = lzBase + ly * VolumeIO.BlockSize;
                        for (var lx = 0; lx < cols; lx++)
                            slice[y0 + ly, x0 + lx] = block[rowBase + lx];
                    }
                }
            }
            return slice;
        }

        /// <summary>
        /// Extract the XZ-slice at the given y. The returned array has shape [Z, X] and
        /// slice[z, x] holds this[x, y, z].
        /// </summary>
        public T[,] GetXZSlice(int y)
        {
            if ((uint)y >= (uint)Y)
                throw new IndexOutOfRangeException();

            var slice = new T[Z, X];
            var blockY = y / VolumeIO.BlockSize;
            var localY = y - blockY * VolumeIO.BlockSize;
            var lyBase = localY * VolumeIO.BlockSize;

            for (var blockZ = 0; blockZ < BlocksZ; blockZ++)
            {
                var z0 = blockZ * VolumeIO.BlockSize;
                var rows = Math.Min(VolumeIO.BlockSize, Z - z0);
                for (var blockX = 0; blockX < BlocksX; blockX++)
                {
                    var x0 = blockX * VolumeIO.BlockSize;
                    var cols = Math.Min(VolumeIO.BlockSize, X - x0);
                    var block = BlockSpan(blockX + BlocksX * (blockY + BlocksY * blockZ));
                    for (var lz = 0; lz < rows; lz++)
                    {
                        var zBase = lz * VolumeIO.BlockSize * VolumeIO.BlockSize + lyBase;
                        for (var lx = 0; lx < cols; lx++)
                            slice[z0 + lz, x0 + lx] = block[zBase + lx];
                    }
                }
            }
            return slice;
        }

        /// <summary>
        /// Extract the YZ-slice at the given x. The returned array has shape [Z, Y] and
        /// slice[z, y] holds this[x, y, z].
        /// </summary>
        public T[,] GetYZSlice(int x)
        {
            if ((uint)x >= (uint)X)
                throw new IndexOutOfRangeException();

            var slice = new T[Z, Y];
            var blockX = x / VolumeIO.BlockSize;
            var localX = x - blockX * VolumeIO.BlockSize;

            for (var blockZ = 0; blockZ < BlocksZ; blockZ++)
            {
                var z0 = blockZ * VolumeIO.BlockSize;
                var rows = Math.Min(VolumeIO.BlockSize, Z - z0);
                for (var blockY = 0; blockY < BlocksY; blockY++)
                {
                    var y0 = blockY * VolumeIO.BlockSize;
                    var cols = Math.Min(VolumeIO.BlockSize, Y - y0);
                    var block = BlockSpan(blockX + BlocksX * (blockY + BlocksY * blockZ));
                    for (var lz = 0; lz < rows; lz++)
                    {
                        var zBase = lz * VolumeIO.BlockSize * VolumeIO.BlockSize;
                        for (var ly = 0; ly < cols; ly++)
                            slice[z0 + lz, y0 + ly] = block[zBase + ly * VolumeIO.BlockSize + localX];
                    }
                }
            }
            return slice;
        }

        /// <summary>
        /// Copy the XY-slice at the given z into a caller-owned buffer in row-major order
        /// (<c>destination[y * X + x]</c> holds this[x, y, z]). Performs block-row span copies
        /// and never allocates; unlike <see cref="GetXYSlice"/> this is safe on the hot path.
        /// </summary>
        public void CopyXYSlice(int z, Span<T> destination)
        {
            if ((uint)z >= (uint)Z)
                throw new ArgumentOutOfRangeException(nameof(z));
            var pixelCount = checked(X * Y);
            if (destination.Length < pixelCount)
                throw new ArgumentException($"Destination must hold at least {pixelCount} elements.", nameof(destination));

            var blockZ = z / VolumeIO.BlockSize;
            var localZ = z - blockZ * VolumeIO.BlockSize;
            var lzBase = localZ * VolumeIO.BlockSize * VolumeIO.BlockSize;

            for (var blockY = 0; blockY < BlocksY; blockY++)
            {
                var y0 = blockY * VolumeIO.BlockSize;
                var rows = Math.Min(VolumeIO.BlockSize, Y - y0);
                for (var blockX = 0; blockX < BlocksX; blockX++)
                {
                    var x0 = blockX * VolumeIO.BlockSize;
                    var cols = Math.Min(VolumeIO.BlockSize, X - x0);
                    var block = BlockSpan(blockX + BlocksX * (blockY + BlocksY * blockZ));
                    for (var ly = 0; ly < rows; ly++)
                    {
                        var rowBase = lzBase + ly * VolumeIO.BlockSize;
                        var destinationIndex = (y0 + ly) * X + x0;
                        block.Slice(rowBase, cols).CopyTo(destination.Slice(destinationIndex, cols));
                    }
                }
            }
        }

        /// <summary>
        /// Copy the XZ-slice at the given y into a caller-owned buffer in row-major order
        /// (<c>destination[z * X + x]</c> holds this[x, y, z]). No managed allocation.
        /// </summary>
        public void CopyXZSlice(int y, Span<T> destination)
        {
            if ((uint)y >= (uint)Y)
                throw new ArgumentOutOfRangeException(nameof(y));
            var pixelCount = checked(X * Z);
            if (destination.Length < pixelCount)
                throw new ArgumentException($"Destination must hold at least {pixelCount} elements.", nameof(destination));

            var blockY = y / VolumeIO.BlockSize;
            var localY = y - blockY * VolumeIO.BlockSize;
            var lyBase = localY * VolumeIO.BlockSize;

            for (var blockZ = 0; blockZ < BlocksZ; blockZ++)
            {
                var z0 = blockZ * VolumeIO.BlockSize;
                var rows = Math.Min(VolumeIO.BlockSize, Z - z0);
                for (var blockX = 0; blockX < BlocksX; blockX++)
                {
                    var x0 = blockX * VolumeIO.BlockSize;
                    var cols = Math.Min(VolumeIO.BlockSize, X - x0);
                    var block = BlockSpan(blockX + BlocksX * (blockY + BlocksY * blockZ));
                    for (var lz = 0; lz < rows; lz++)
                    {
                        var zBase = lz * VolumeIO.BlockSize * VolumeIO.BlockSize + lyBase;
                        var destinationIndex = (z0 + lz) * X + x0;
                        block.Slice(zBase, cols).CopyTo(destination.Slice(destinationIndex, cols));
                    }
                }
            }
        }

        /// <summary>
        /// Copy the YZ-slice at the given x into a caller-owned buffer in row-major order
        /// (<c>destination[z * Y + y]</c> holds this[x, y, z]). Reads strided by the block row
        /// pitch directly from each block span; no managed allocation.
        /// </summary>
        public void CopyYZSlice(int x, Span<T> destination)
        {
            if ((uint)x >= (uint)X)
                throw new ArgumentOutOfRangeException(nameof(x));
            var pixelCount = checked(Y * Z);
            if (destination.Length < pixelCount)
                throw new ArgumentException($"Destination must hold at least {pixelCount} elements.", nameof(destination));

            var blockX = x / VolumeIO.BlockSize;
            var localX = x - blockX * VolumeIO.BlockSize;

            for (var blockZ = 0; blockZ < BlocksZ; blockZ++)
            {
                var z0 = blockZ * VolumeIO.BlockSize;
                var rows = Math.Min(VolumeIO.BlockSize, Z - z0);
                for (var blockY = 0; blockY < BlocksY; blockY++)
                {
                    var y0 = blockY * VolumeIO.BlockSize;
                    var cols = Math.Min(VolumeIO.BlockSize, Y - y0);
                    var block = BlockSpan(blockX + BlocksX * (blockY + BlocksY * blockZ));
                    for (var lz = 0; lz < rows; lz++)
                    {
                        var zBase = lz * VolumeIO.BlockSize * VolumeIO.BlockSize + localX;
                        var destinationIndex = (z0 + lz) * Y + y0;
                        for (var ly = 0; ly < cols; ly++)
                            destination[destinationIndex + ly] = block[zBase + ly * VolumeIO.BlockSize];
                    }
                }
            }
        }

        protected sealed override void WriteBlocks(BinaryWriter writer)
        {
            for (var i = 0; i < BlockSpanCount; i++)
                VolumeIO.WriteBlock(writer, BlockSpan(i));
        }

        internal static T[][] ReadBlocks(BinaryReader reader, int blockCount)
        {
            var blocks = new T[blockCount][];
            for (var i = 0; i < blockCount; i++)
                blocks[i] = VolumeIO.ReadBlock<T>(reader);
            return blocks;
        }
    }

    /// <summary>
    /// Mutable 3D volume of 8-bit or 16-bit scalar voxels. Supports <c>byte</c> (8-bit)
    /// and <c>ushort</c> (16-bit) element types only.
    /// </summary>
    public class Big3DArray<T> : ReadonlyBig3DArray<T> where T : unmanaged
    {
        public Big3DArray(int x, int y, int z) : base(x, y, z)
        {
        }

        internal Big3DArray(int x, int y, int z, T[][] blocks) : base(x, y, z, blocks)
        {
        }

        /// <summary>
        /// Build a volume from already-materialized storage blocks (x-fastest block order, each block
        /// laid out z - y - x). This is the load path for SQLite and other block-oriented containers,
        /// which read one complete 64^3 block array at a time and hand ownership over without an
        /// extra copy or slice-by-slice fill.
        /// </summary>
        public static Big3DArray<T> FromBlocks(int x, int y, int z, T[][] blocks)
        {
            if (x <= 0 || y <= 0 || z <= 0)
                throw new ArgumentOutOfRangeException(nameof(x), "Dimensions must be positive.");
            ArgumentNullException.ThrowIfNull(blocks);

            var blocksX = (int)((x + (long)VolumeIO.BlockSize - 1) / VolumeIO.BlockSize);
            var blocksY = (int)((y + (long)VolumeIO.BlockSize - 1) / VolumeIO.BlockSize);
            var blocksZ = (int)((z + (long)VolumeIO.BlockSize - 1) / VolumeIO.BlockSize);
            if ((long)blocksX * blocksY > int.MaxValue / blocksZ)
                throw new ArgumentOutOfRangeException(nameof(x), "Volume contains too many blocks.");
            var expected = checked(blocksX * blocksY * blocksZ);

            if (blocks.Length != expected)
            {
                throw new ArgumentException(
                    $"Expected {expected} blocks for {x}x{y}x{z}, got {blocks.Length}.",
                    nameof(blocks));
            }

            for (var i = 0; i < blocks.Length; i++)
            {
                if (blocks[i] is null)
                    throw new ArgumentException($"Block {i} is null.", nameof(blocks));
                if (blocks[i].Length != ReadonlyBig3DArray.BlockVolumeElements)
                {
                    throw new ArgumentException(
                        $"Block {i} has {blocks[i].Length} elements; expected " +
                        $"{ReadonlyBig3DArray.BlockVolumeElements}.",
                        nameof(blocks));
                }
            }

            return new Big3DArray<T>(x, y, z, blocks);
        }

        public new T this[int x, int y, int z]
        {
            get => GetAt(x, y, z);
            set => SetAt(x, y, z, value);
        }

        /// <summary>
        /// Initialize the array with the given images; the image in images[0] corresponds to
        /// z = 0, images[1] to z = 1, etc. Images are clamped to the array dimensions.
        /// </summary>
        /// <param name="images">The images, shape [height, width] = [Y, X]</param>
        public void Init(IEnumerable<T[,]> images)
        {
            var z = 0;
            foreach (var image in images)
            {
                if (z >= Z)
                    break;

                if (image.GetLength(0) >= Y && image.GetLength(1) >= X)
                {
                    // Full-size slice: one row-wise copy per row instead of a per-voxel loop.
                    SetXYSlice(z, image);
                }
                else
                {
                    var height = Math.Min(image.GetLength(0), Y);
                    var width = Math.Min(image.GetLength(1), X);
                    CopyXYSlice(z, image, height, width);
                }
                z++;
            }
        }

        /// <summary>
        /// Write one XY-slice at <paramref name="z"/> from a <c>[Y, X]</c> buffer - the write side of
        /// <see cref="ReadonlyBig3DArray{T}.GetXYSlice"/>, taking the same shape <see cref="Init"/> does.
        /// <para>
        /// This is what a loader or decoder uses instead of the indexer, because it naturally produces
        /// one plane at a time and a slice row is contiguous in both the buffer and a storage block.
        /// The buffer must be at least [Y, X]; anything larger is ignored.
        /// </para>
        /// </summary>
        public void SetXYSlice(int z, T[,] values)
        {
            ArgumentNullException.ThrowIfNull(values);
            if ((uint)z >= (uint)Z)
                throw new IndexOutOfRangeException();
            if (values.GetLength(0) < Y || values.GetLength(1) < X)
            {
                throw new ArgumentException(
                    $"Slice buffer must be at least [{Y}, {X}]; got [{values.GetLength(0)}, {values.GetLength(1)}].",
                    nameof(values));
            }
            // Rows move through BlockCopy: a slice is rank-2 and a storage block is rank-1, and the
            // array APIs refuse to copy across ranks even though a row is contiguous in both.
            var elementSize = Unsafe.SizeOf<T>();
            var stride = values.GetLength(1) * elementSize;
            var blockZ = z / VolumeIO.BlockSize;
            var localZ = z - blockZ * VolumeIO.BlockSize;
            for (var y = 0; y < Y; y++)
            {
                var rowBase = localZ * VolumeIO.BlockSize * VolumeIO.BlockSize
                              + y % VolumeIO.BlockSize * VolumeIO.BlockSize;
                var source = y * stride;
                var written = 0;
                for (var blockX = 0; blockX < BlocksX; blockX++)
                {
                    var columns = Math.Min(VolumeIO.BlockSize, X - written);
                    Buffer.BlockCopy(
                        values,
                        source + written * elementSize,
                        Blocks[blockX + BlocksX * (y / VolumeIO.BlockSize + BlocksY * blockZ)],
                        // Destination is block-local: every block starts at local x = 0, while
                        // `written` is the offset inside the whole slice row.
                        rowBase * elementSize,
                        columns * elementSize);
                    written += columns;
                }
            }
        }

        /// <summary>
        /// Copy a clamped image slice <paramref name="values"/> (shape [height, width]) into the
        /// storage blocks for slice <paramref name="z"/>, one contiguous row segment per block.
        /// </summary>
        private void CopyXYSlice(int z, T[,] values, int height, int width)
        {
            var elementSize = Unsafe.SizeOf<T>();
            var stride = values.GetLength(1) * elementSize;
            var blockZ = z / VolumeIO.BlockSize;
            var localZ = z - blockZ * VolumeIO.BlockSize;
            for (var y = 0; y < height; y++)
            {
                var rowBase = localZ * VolumeIO.BlockSize * VolumeIO.BlockSize
                              + y % VolumeIO.BlockSize * VolumeIO.BlockSize;
                var source = y * stride;
                var written = 0;
                for (var blockX = 0; blockX < BlocksX && written < width; blockX++)
                {
                    var columns = Math.Min(VolumeIO.BlockSize, width - written);
                    Buffer.BlockCopy(
                        values,
                        source + written * elementSize,
                        Blocks[blockX + BlocksX * (y / VolumeIO.BlockSize + BlocksY * blockZ)],
                        rowBase * elementSize,
                        columns * elementSize);
                    written += columns;
                }
            }
        }

        /// <summary>
        /// Fill the whole 3D array using a generator function that receives coordinates (x, y, z)
        /// and returns the value to write at that position.
        /// </summary>
        /// <param name="generator">Function that returns the value for given x,y,z</param>
        public void Fill(Func<int, int, int, T> generator)
        {
            if (generator == null)
                throw new ArgumentNullException(nameof(generator));

            var blockSize = VolumeIO.BlockSize;
            for (var bz = 0; bz < BlocksZ; bz++)
            {
                var z0 = bz * blockSize;
                var zEnd = Math.Min(z0 + blockSize, Z);
                for (var by = 0; by < BlocksY; by++)
                {
                    var y0 = by * blockSize;
                    var yEnd = Math.Min(y0 + blockSize, Y);
                    for (var bx = 0; bx < BlocksX; bx++)
                    {
                        var x0 = bx * blockSize;
                        var xEnd = Math.Min(x0 + blockSize, X);
                        var block = Blocks[bx + BlocksX * (by + BlocksY * bz)];
                        for (var z = z0; z < zEnd; z++)
                        {
                            var localZ = z - z0;
                            for (var y = y0; y < yEnd; y++)
                            {
                                var rowBase = localZ * blockSize * blockSize + (y - y0) * blockSize;
                                for (var x = x0; x < xEnd; x++)
                                    block[rowBase + (x - x0)] = generator(x, y, z);
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Build a volume from a sequence of image file paths (one per z-layer). Each image is
        /// converted to <typeparamref name="T"/> values using the provided converter. Images with
        /// values beyond 255 (for byte) are clamped to the element range.
        /// </summary>
        /// <param name="imagePaths">Ordered file paths, images[0] = z=0</param>
        /// <param name="imageToValues">Converter: file path -&gt; T[height,width] array</param>
        /// <param name="width">Array X dimension (image width is clamped to this)</param>
        /// <param name="height">Array Y dimension (image height is clamped to this)</param>
        /// <param name="depth">Array Z dimension (number of layers to use)</param>
        public static Big3DArray<T> FromImages(
            IEnumerable<string> imagePaths,
            Func<string, T[,]> imageToValues,
            int width, int height, int depth)
        {
            var array = new Big3DArray<T>(width, height, depth);
            var z = 0;
            foreach (var path in imagePaths)
            {
                if (z >= depth) break;
                var img = imageToValues(path);
                if (img.GetLength(0) >= height && img.GetLength(1) >= width)
                {
                    // Full-size image (the normal case): bulk row copy instead of per-voxel writes.
                    array.SetXYSlice(z, img);
                }
                else
                {
                    var h = Math.Min(img.GetLength(0), height);
                    var w = Math.Min(img.GetLength(1), width);
                    array.CopyXYSlice(z, img, h, w);
                }
                z++;
            }
            return array;
        }
    }
}