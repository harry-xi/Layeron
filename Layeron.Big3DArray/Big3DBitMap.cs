using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Layeron.Big3DArray
{
    /// <summary>Header of a serialized bitmap stream (compressed or legacy raw).</summary>
    public sealed record Big3DBitMapFileHeader(
        int SizeX,
        int SizeY,
        int SizeZ,
        int BlocksX,
        int BlocksY,
        int BlocksZ,
        bool IsCompressed);

    /// <summary>
    /// A large 3D bitmap stored in blocks of 64*64*64 bits.
    /// Total dimensions are fixed at construction time.
    /// Storage is always a dense Block?[,,] array keyed by block index; blocks are
    /// created lazily only where data exists and released again when they become empty.
    /// Block backing uses packed 64-bit words (one word per local (z, y) row) and a small counter
    /// for fast all-zero/all-one detection. Coordinates are ints (0..size-1). Indexer this[x,y,z]
    /// provides get/set access.
    /// </summary>
    public class Big3DBitMap
    {
        /// <summary>Whether one storage block is empty, fully set, or partly set.</summary>
        public enum BlockOccupation
        {
            /// <summary>No bits are set; the block is stored as a null reference.</summary>
            Empty,

            /// <summary>Every bit is set; the block is the shared immutable full block.</summary>
            Full,

            /// <summary>Some bits are set and some are not.</summary>
            Mixed,
        }

        // Block and indexing constants
        private const int BlockSize = BlockEdge;
        private const int BlockVolume = BlockEdge * BlockEdge * BlockEdge; // 262144

        /// <summary>Edge length of one storage block; identical to the volume block layout.</summary>
        public const int BlockEdge = 64;

        /// <summary>Number of elements in one storage block (<see cref="BlockEdge"/>^3).</summary>
        public const int BlockVolumeElements = BlockEdge * BlockEdge * BlockEdge;

        /// <summary>
        /// Number of 64-bit words in one packed block. Each word holds the 64 X bits of one
        /// <c>(z, y)</c> row, and word index is <c>(localZ &lt;&lt; 6) | localY</c>.
        /// This is the canonical packed layout used by <see cref="CopyBlockPacked"/> and
        /// <see cref="SetBlockPacked"/>.
        /// </summary>
        public const int BlockWordCount = BlockVolumeElements / 64;

        // overall sizes (in elements)
        private readonly int _sizeX, _sizeY, _sizeZ;

        // block grid sizes
        private readonly int _blocksX, _blocksY, _blocksZ;

        // Dense storage: block-per-grid-cell; null where a block is empty.
        private readonly Block?[,,] _array;

        /// <summary>
        /// Create a Big3DBitMap with fixed total sizes. Always uses the dense
        /// array-backed representation.
        /// </summary>
        public Big3DBitMap(int sizeX, int sizeY, int sizeZ)
        {
            if (sizeX <= 0) throw new ArgumentOutOfRangeException(nameof(sizeX), sizeX, "size must be positive and less than zero");
            if (sizeY <= 0) throw new ArgumentOutOfRangeException(nameof(sizeY), sizeY, "size must be positive and less than zero");
            if (sizeZ <= 0) throw new ArgumentOutOfRangeException(nameof(sizeZ), sizeZ, "size must be positive and less than zero");
            _sizeX = sizeX;
            _sizeY = sizeY;
            _sizeZ = sizeZ;
            _blocksX = (int)((sizeX + (long)BlockSize - 1) / BlockSize);
            _blocksY = (int)((sizeY + (long)BlockSize - 1) / BlockSize);
            _blocksZ = (int)((sizeZ + (long)BlockSize - 1) / BlockSize);
            if ((long)_blocksX * _blocksY > int.MaxValue / _blocksZ)
                throw new ArgumentOutOfRangeException(nameof(sizeX), "Bitmap contains too many blocks.");
            _array = new Block?[_blocksX, _blocksY, _blocksZ];
        }

        /// <summary>The number of elements along the X axis.</summary>
        public int SizeX => _sizeX;

        /// <summary>The number of elements along the Y axis.</summary>
        public int SizeY => _sizeY;

        /// <summary>The number of elements along the Z axis.</summary>
        public int SizeZ => _sizeZ;

        /// <summary>
        /// The number of blocks that currently hold data (non-empty blocks).
        /// </summary>
        public long OccupiedBlockCount => CountNonNullBlocks();

        /// <summary>Returns true if the given dimensions match this bitmap's dimensions.</summary>
        public bool MatchesDimensions(int x, int y, int z) =>
            _sizeX == x && _sizeY == y && _sizeZ == z;

        /// <summary>Number of blocks along the X axis.</summary>
        public int BlocksX => _blocksX;

        /// <summary>Number of blocks along the Y axis.</summary>
        public int BlocksY => _blocksY;

        /// <summary>Number of blocks along the Z axis.</summary>
        public int BlocksZ => _blocksZ;

        /// <summary>Total number of storage blocks.</summary>
        public int BlockCount => checked(_blocksX * _blocksY * _blocksZ);

        /// <summary>
        /// How much of one storage block is set. Blocks are collapsed to the shared empty and full
        /// forms on every write, so the answer is exact and cheap: a lookup plus a reference test.
        /// </summary>
        public BlockOccupation GetBlockOccupation(int blockX, int blockY, int blockZ)
        {
            if ((uint)blockX >= (uint)_blocksX
                || (uint)blockY >= (uint)_blocksY
                || (uint)blockZ >= (uint)_blocksZ)
            {
                throw new ArgumentOutOfRangeException(nameof(blockX));
            }

            var block = _array[blockX, blockY, blockZ];

            if (block is null)
                return BlockOccupation.Empty;

            return ReferenceEquals(block, Block.Full) ? BlockOccupation.Full : BlockOccupation.Mixed;
        }

        /// <summary>
        /// Summarises the occupied blocks in one scan: the inclusive block-space bounds, how many
        /// blocks are occupied, and how many of those are fully set.
        /// <para>
        /// Consumers that only need to visit the populated part of a large, mostly empty volume use
        /// the bounds to crop their working grid. The bounds are block aligned, so they may include
        /// some empty blocks at the edges; that is deliberate, because it makes the crop independent
        /// of which individual voxel in an edge block is set.
        /// </para>
        /// </summary>
        public BlockStatistics GetBlockStatistics()
        {
            var minX = int.MaxValue;
            var minY = int.MaxValue;
            var minZ = int.MaxValue;
            var maxX = -1;
            var maxY = -1;
            var maxZ = -1;
            var occupied = 0;
            var full = 0;

            for (var x = 0; x < _blocksX; x++)
            for (var y = 0; y < _blocksY; y++)
            for (var z = 0; z < _blocksZ; z++)
            {
                var block = _array[x, y, z];

                if (block is null)
                    continue;

                occupied++;

                if (ReferenceEquals(block, Block.Full))
                    full++;

                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
                if (z < minZ) minZ = z;
                if (z > maxZ) maxZ = z;
            }

            if (occupied == 0)
                return new BlockStatistics(false, 0, 0, 0, 0, 0, 0, BlockCount, 0, 0);

            return new BlockStatistics(
                true,
                minX,
                maxX,
                minY,
                maxY,
                minZ,
                maxZ,
                BlockCount,
                occupied,
                full);
        }

        /// <summary>
        /// Replace one whole storage block from a value buffer, with the same block layout
        /// as <see cref="ReadonlyBig3DArray{T}.GetBlockSpan"/>: <paramref name="values"/> holds
        /// <see cref="BlockVolumeElements"/> booleans in z - y - x order, i.e. the bit for
        /// block-local (lx, ly, lz) is at index <c>lz * 64 * 64 + ly * 64 + lx</c>.
        /// <para>
        /// This is the bulk counterpart of the per-voxel indexer for producers such as
        /// segmentation: a whole 64^3 block is committed in one call, shared empty/full
        /// blocks are reused automatically, and no per-voxel bounds check runs.
        /// Values outside the bitmap (edge blocks) must be false; they are ignored.
        /// </para>
        /// </summary>
        public void SetBlock(int blockX, int blockY, int blockZ, ReadOnlySpan<bool> values)
        {
            if ((uint)blockX >= (uint)_blocksX || (uint)blockY >= (uint)_blocksY || (uint)blockZ >= (uint)_blocksZ)
                throw new ArgumentOutOfRangeException(nameof(blockX));
            if (values.Length != BlockVolumeElements)
                throw new ArgumentException($"Block buffer must hold {BlockVolumeElements} values.", nameof(values));

            GetValidExtents(blockX, blockY, blockZ, out var validX, out var validY, out var validZ);
            _array[blockX, blockY, blockZ] = Block.FromValues(values, validX, validY, validZ);
        }

        /// <summary>
        /// Copies one whole storage block into <paramref name="destination"/> in the canonical packed
        /// layout: <see cref="BlockWordCount"/> 64-bit words, word index <c>(localZ &lt;&lt; 6) | localY</c>,
        /// bit <c>localX</c> inside each word. Empty blocks produce all-zero words, full blocks produce
        /// all-one words. The buffer is copy-based so callers never receive a span into the map's
        /// backing storage.
        /// </summary>
        public void CopyBlockPacked(int blockX, int blockY, int blockZ, Span<ulong> destination)
        {
            if ((uint)blockX >= (uint)_blocksX || (uint)blockY >= (uint)_blocksY || (uint)blockZ >= (uint)_blocksZ)
                throw new ArgumentOutOfRangeException(nameof(blockX));
            if (destination.Length != BlockWordCount)
                throw new ArgumentException($"Destination must hold {BlockWordCount} words.", nameof(destination));

            var block = _array[blockX, blockY, blockZ];
            if (block is null)
                destination.Clear();
            else
            {
                block.CopyWordsTo(destination);
                GetValidExtents(blockX, blockY, blockZ, out var validX, out var validY, out var validZ);
                if (validX != BlockSize || validY != BlockSize || validZ != BlockSize)
                    Block.MaskPadding(destination, validX, validY, validZ);
            }
        }

        /// <summary>
        /// Replaces one whole storage block from <paramref name="values"/> in the canonical packed
        /// layout used by <see cref="CopyBlockPacked"/>. All-zero words release the block, all-one
        /// words collapse it to the shared full block. Bits outside the volume (edge-block padding)
        /// must be zero, matching <see cref="SetBlock"/>.
        /// </summary>
        public void SetBlockPacked(int blockX, int blockY, int blockZ, ReadOnlySpan<ulong> values)
        {
            if ((uint)blockX >= (uint)_blocksX || (uint)blockY >= (uint)_blocksY || (uint)blockZ >= (uint)_blocksZ)
                throw new ArgumentOutOfRangeException(nameof(blockX));
            if (values.Length != BlockWordCount)
                throw new ArgumentException($"Block buffer must hold {BlockWordCount} words.", nameof(values));

            GetValidExtents(blockX, blockY, blockZ, out var validX, out var validY, out var validZ);
            _array[blockX, blockY, blockZ] = Block.FromWords(values, validX, validY, validZ);
        }

        /// <summary>
        /// Clears every block that is currently occupied, leaving an all-false bitmap.
        /// Bulk reset for producers that rebuild a mask in place.
        /// </summary>
        public void ClearAllBlocks()
        {
            for (var x = 0; x < _blocksX; x++)
            for (var y = 0; y < _blocksY; y++)
            for (var z = 0; z < _blocksZ; z++)
                _array[x, y, z] = null;
        }

        /// <summary>Indexer access at element coordinates (x,y,z). Throws IndexOutOfRangeException if out of bounds.</summary>
        public bool this[int x, int y, int z]
        {
            get
            {
                ValidateCoords(x, y, z);
                Localize(x, y, z, out var bx, out var by, out var bz, out var lx, out var ly, out var lz);
                var b = _array[bx, by, bz];
                return b?[lx, ly, lz] ?? false;
            }
            set
            {
                ValidateCoords(x, y, z);
                Localize(x, y, z, out var bx, out var by, out var bz, out var lx, out var ly, out var lz);
                var b = _array[bx, by, bz];

                if (b == null)
                {
                    // Empty (shared null) -> materialize a private block if writing 1.
                    if (!value) return; // already zero
                    b = Block.CreateEmpty();
                    _array[bx, by, bz] = b;
                    b[lx, ly, lz] = value;
                }
                else if (ReferenceEquals(b, Block.Full))
                {
                    // Full singleton -> no-op for writing 1; copy-on-write to clear a bit.
                    if (value) return; // already one
                    GetValidExtents(bx, by, bz, out var validX, out var validY, out var validZ);
                    if (validX * validY * validZ == 1)
                    {
                        _array[bx, by, bz] = null;
                        return;
                    }
                    b = Block.MaterializeFromFull(lx, ly, lz, validX, validY, validZ);
                    _array[bx, by, bz] = b;
                    return; // private normal block; neither all-zero nor all-one
                }
                else
                {
                    b[lx, ly, lz] = value;
                }

                if (b.IsAllZero)
                {
                    _array[bx, by, bz] = null;
                }
                else if (b.IsAllOne)
                {
                    _array[bx, by, bz] = Block.Full;
                }
                else
                {
                    GetValidExtents(bx, by, bz, out var validX, out var validY, out var validZ);
                    if (b.SetCount == validX * validY * validZ)
                        _array[bx, by, bz] = Block.Full;
                }
            }
        }

        /// <summary>
        /// Extract the XY-slice at the given z. The returned array has shape [Y, X]
        /// and slice[y, x] holds <c>this[x, y, z]</c>, mirroring <see cref="Big3DArray.GetXYSlice"/>.
        /// Implemented by iterating the blocks that intersect the plane and copying each
        /// block's bits in bulk (skipping empty blocks), rather than one indexer call per voxel.
        /// </summary>
        public bool[,] GetXYSlice(int z)
        {
            if ((uint)z >= (uint)_sizeZ)
                throw new IndexOutOfRangeException();
            var slice = new bool[_sizeY, _sizeX];

            var bz = z / BlockSize;
            var lz = z - bz * BlockSize;
            for (var by = 0; by < _blocksY; by++)
            {
                var y0 = by * BlockSize;
                var rows = Math.Min(BlockSize, _sizeY - y0);
                for (var bx = 0; bx < _blocksX; bx++)
                {
                    var x0 = bx * BlockSize;
                    var cols = Math.Min(BlockSize, _sizeX - x0);
                    var block = _array[bx, by, bz];
                    block?.CopyXYPlane(slice, lz, x0, y0, cols, rows);
                }
            }
            return slice;
        }

        /// <summary>
        /// Writes a whole XY-slice at the given z. <paramref name="values"/> must have the exact
        /// shape [Y, X] matching the map, with <c>values[y, x] → this[x, y, z]</c>, mirroring
        /// <see cref="GetXYSlice"/>. Implemented block-wise in bulk rather than one indexer call
        /// per voxel: empty blocks are created on demand, blocks that become empty are released,
        /// and fully-set blocks collapse to the shared full singleton.
        /// </summary>
        public void SetXYSlice(int z, bool[,] values)
        {
            if ((uint)z >= (uint)_sizeZ)
                throw new IndexOutOfRangeException();
            ArgumentNullException.ThrowIfNull(values);
            if (values.GetLength(0) != _sizeY || values.GetLength(1) != _sizeX)
                throw new ArgumentException(
                    $"values must have shape [{_sizeY}, {_sizeX}] to match the map, got [{values.GetLength(0)}, {values.GetLength(1)}].",
                    nameof(values));

            var bz = z / BlockSize;
            var lz = z - bz * BlockSize;
            for (var by = 0; by < _blocksY; by++)
            {
                var y0 = by * BlockSize;
                var blockRows = Math.Min(BlockSize, _sizeY - y0);
                for (var bx = 0; bx < _blocksX; bx++)
                {
                    var x0 = bx * BlockSize;
                    var blockCols = Math.Min(BlockSize, _sizeX - x0);
                    ApplySlicePatch(bx, by, bz, blockRows, blockCols, values, y0, x0, SlicePlane.XY, lz);
                }
            }
        }

        /// <summary>
        /// Extract the XZ-slice at the given y. The returned array has shape [Z, X]
        /// and slice[z, x] holds <c>this[x, y, z]</c>, mirroring <see cref="Big3DArray.GetXZSlice"/>.
        /// </summary>
        public bool[,] GetXZSlice(int y)
        {
            if ((uint)y >= (uint)_sizeY)
                throw new IndexOutOfRangeException();
            var slice = new bool[_sizeZ, _sizeX];

            var by = y / BlockSize;
            var ly = y - by * BlockSize;
            for (var bz = 0; bz < _blocksZ; bz++)
            {
                var z0 = bz * BlockSize;
                var rows = Math.Min(BlockSize, _sizeZ - z0);
                for (var bx = 0; bx < _blocksX; bx++)
                {
                    var x0 = bx * BlockSize;
                    var cols = Math.Min(BlockSize, _sizeX - x0);
                    var block = _array[bx, by, bz];
                    block?.CopyXZPlane(slice, ly, x0, z0, cols, rows);
                }
            }
            return slice;
        }

        /// <summary>
        /// Writes a whole XZ-slice at the given y. <paramref name="values"/> must have the exact
        /// shape [Z, X] matching the map, with <c>values[z, x] → this[x, y, z]</c>, mirroring
        /// <see cref="GetXZSlice"/>. Implemented block-wise in bulk rather than one indexer call
        /// per voxel: empty blocks are created on demand, blocks that become empty are released,
        /// and fully-set blocks collapse to the shared full singleton.
        /// </summary>
        public void SetXZSlice(int y, bool[,] values)
        {
            if ((uint)y >= (uint)_sizeY)
                throw new IndexOutOfRangeException();
            ArgumentNullException.ThrowIfNull(values);
            if (values.GetLength(0) != _sizeZ || values.GetLength(1) != _sizeX)
                throw new ArgumentException(
                    $"values must have shape [{_sizeZ}, {_sizeX}] to match the map, got [{values.GetLength(0)}, {values.GetLength(1)}].",
                    nameof(values));

            var by = y / BlockSize;
            var ly = y - by * BlockSize;
            for (var bz = 0; bz < _blocksZ; bz++)
            {
                var z0 = bz * BlockSize;
                var blockRows = Math.Min(BlockSize, _sizeZ - z0);
                for (var bx = 0; bx < _blocksX; bx++)
                {
                    var x0 = bx * BlockSize;
                    var blockCols = Math.Min(BlockSize, _sizeX - x0);
                    ApplySlicePatch(bx, by, bz, blockRows, blockCols, values, z0, x0, SlicePlane.XZ, ly);
                }
            }
        }
        
        /// <summary>
        /// Extract the YZ-slice at the given x. The returned array has shape [Z, Y]
        /// and slice[z, y] holds <c>this[x, y, z]</c>, mirroring <see cref="Big3DArray.GetYZSlice"/>.
        /// </summary>
        public bool[,] GetYZSlice(int x)
        {
            if ((uint)x >= (uint)_sizeX)
                throw new IndexOutOfRangeException();
            var slice = new bool[_sizeZ, _sizeY];

            var bx = x / BlockSize;
            var lx = x - bx * BlockSize;
            for (var bz = 0; bz < _blocksZ; bz++)
            {
                var z0 = bz * BlockSize;
                var rows = Math.Min(BlockSize, _sizeZ - z0);
                for (var by = 0; by < _blocksY; by++)
                {
                    var y0 = by * BlockSize;
                    var cols = Math.Min(BlockSize, _sizeY - y0);
                    var block = _array[bx, by, bz];
                    block?.CopyYZPlane(slice, lx, y0, z0, cols, rows);
                }
            }
            return slice;
        }

        /// <summary>
        /// Writes a whole YZ-slice at the given x. <paramref name="values"/> must have the exact
        /// shape [Z, Y] matching the map, with <c>values[z, y] → this[x, y, z]</c>, mirroring
        /// <see cref="GetYZSlice"/>. Implemented block-wise in bulk rather than one indexer call
        /// per voxel: empty blocks are created on demand, blocks that become empty are released,
        /// and fully-set blocks collapse to the shared full singleton.
        /// </summary>
        public void SetYZSlice(int x, bool[,] values)
        {
            if ((uint)x >= (uint)_sizeX)
                throw new IndexOutOfRangeException();
            ArgumentNullException.ThrowIfNull(values);
            if (values.GetLength(0) != _sizeZ || values.GetLength(1) != _sizeY)
                throw new ArgumentException(
                    $"values must have shape [{_sizeZ}, {_sizeY}] to match the map, got [{values.GetLength(0)}, {values.GetLength(1)}].",
                    nameof(values));

            var bx = x / BlockSize;
            var lx = x - bx * BlockSize;
            for (var bz = 0; bz < _blocksZ; bz++)
            {
                var z0 = bz * BlockSize;
                var blockRows = Math.Min(BlockSize, _sizeZ - z0);
                for (var by = 0; by < _blocksY; by++)
                {
                    var y0 = by * BlockSize;
                    var blockCols = Math.Min(BlockSize, _sizeY - y0);
                    ApplySlicePatch(bx, by, bz, blockRows, blockCols, values, z0, y0, SlicePlane.YZ, lx);
                }
            }
        }

        private enum SlicePlane
        {
            XY,
            XZ,
            YZ,
        }

        /// <summary>
        /// Shared block-patch writer for the three slice setters. <paramref name="values"/> is
        /// indexed at [row0 + r, col0 + c] for the in-volume patch of one block; the plane selects
        /// how (r, c, fixedLocal) maps onto block-local (lx, ly, lz). Empty blocks are created
        /// only when the patch has a set bit, full blocks are never mutated in place, and blocks
        /// collapse back to null / <see cref="Block.Full"/> after the write.
        /// </summary>
        private void ApplySlicePatch(
            int bx, int by, int bz, int blockRows, int blockCols,
            bool[,] values, int row0, int col0, SlicePlane plane, int fixedLocal)
        {
            GetValidExtents(bx, by, bz, out var validX, out var validY, out var validZ);
            var validCount = validX * validY * validZ;
            var block = _array[bx, by, bz];
            if (block == null)
            {
                if (!PatchHasAnySet(values, row0, col0, blockRows, blockCols))
                    return;
                block = Block.CreateEmpty();
                _array[bx, by, bz] = block;
            }
            else if (ReferenceEquals(block, Block.Full))
            {
                if (PatchIsAllSet(values, row0, col0, blockRows, blockCols))
                    return;
                block = Block.MaterializeFullExtent(validX, validY, validZ);
                _array[bx, by, bz] = block;
            }

            switch (plane)
            {
                case SlicePlane.XY:
                    for (var r = 0; r < blockRows; r++)
                    for (var c = 0; c < blockCols; c++)
                        block[c, r, fixedLocal] = values[row0 + r, col0 + c];
                    break;
                case SlicePlane.XZ:
                    for (var r = 0; r < blockRows; r++)
                    for (var c = 0; c < blockCols; c++)
                        block[c, fixedLocal, r] = values[row0 + r, col0 + c];
                    break;
                case SlicePlane.YZ:
                    for (var r = 0; r < blockRows; r++)
                    for (var c = 0; c < blockCols; c++)
                        block[fixedLocal, c, r] = values[row0 + r, col0 + c];
                    break;
            }

            if (block.IsAllZero) _array[bx, by, bz] = null;
            else if (block.IsAllOne || block.SetCount == validCount) _array[bx, by, bz] = Block.Full;
        }

        private void GetValidExtents(int blockX, int blockY, int blockZ, out int validX, out int validY, out int validZ)
        {
            validX = Math.Min(BlockSize, _sizeX - blockX * BlockSize);
            validY = Math.Min(BlockSize, _sizeY - blockY * BlockSize);
            validZ = Math.Min(BlockSize, _sizeZ - blockZ * BlockSize);
        }

        private static bool PatchHasAnySet(bool[,] values, int row0, int col0, int rows, int cols)
        {
            for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
                if (values[row0 + r, col0 + c])
                    return true;
            return false;
        }

        private static bool PatchIsAllSet(bool[,] values, int row0, int col0, int rows, int cols)
        {
            for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
                if (!values[row0 + r, col0 + c])
                    return false;
            return true;
        }

        private int CountNonNullBlocks()
        {
            var count = 0;
            for (var x = 0; x < _blocksX; x++)
            for (var y = 0; y < _blocksY; y++)
            for (var z = 0; z < _blocksZ; z++)
                if (_array[x, y, z] != null)
                    count++;
            return count;
        }

        private void ValidateCoords(int x, int y, int z)
        {
            if ((uint)x >= (uint)_sizeX || (uint)y >= (uint)_sizeY || (uint)z >= (uint)_sizeZ)
                throw new IndexOutOfRangeException();
        }

        /// <summary>
        /// Decompose a world coordinate into its block index (bx,by,bz) and
        /// in-block local offset (lx,ly,lz).
        /// </summary>
        private static void Localize(int x, int y, int z, out int bx, out int by, out int bz, out int lx, out int ly, out int lz)
        {
            bx = x >= 0 ? x / BlockSize : (x - (BlockSize - 1)) / BlockSize;
            by = y >= 0 ? y / BlockSize : (y - (BlockSize - 1)) / BlockSize;
            bz = z >= 0 ? z / BlockSize : (z - (BlockSize - 1)) / BlockSize;
            lx = x - bx * BlockSize;
            ly = y - by * BlockSize;
            lz = z - bz * BlockSize;
        }

        /// <summary>
        /// Bytes needed to store one packed block (one bit per element).
        /// </summary>
        private const int PackedBlockBytes = BlockVolume / 8;

        /// <summary>
        /// Marker that starts a compressed bitmap stream. A legacy (uncompressed) stream starts
        /// with the int32 X size instead, which can never equal this marker in practice.
        /// </summary>
        private static ReadOnlySpan<byte> CompressedMagic => "B3MC"u8;

        /// <summary>
        /// Serialise to <paramref name="stream"/>: a 4-byte marker followed by a gzip-compressed
        /// body (dimensions + block table). <see cref="LoadStream"/> still reads the legacy
        /// uncompressed layout, so older files stay loadable.
        /// </summary>
        public void SaveStream(Stream stream)
        {
            stream.Write(CompressedMagic);
            using (var gz = new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true))
                WriteBody(gz);
        }

        private void WriteBody(Stream stream)
        {
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(_sizeX);
            writer.Write(_sizeY);
            writer.Write(_sizeZ);
            var bytes = new byte[PackedBlockBytes];
            for (var x = 0; x < _blocksX; x++)
            for (var y = 0; y < _blocksY; y++)
            for (var z = 0; z < _blocksZ; z++)
            {
                var block = _array[x, y, z];
                if (block == null)
                {
                    writer.Write((byte)0); // all zero
                }
                else if (ReferenceEquals(block, Block.Full))
                {
                    writer.Write((byte)1); // all one
                }
                else
                {
                    writer.Write((byte)2); // normal
                    block.CopyPacked(bytes);
                    writer.Write(bytes);
                }
            }
        }

        public static Big3DBitMap LoadStream(Stream stream)
        {
            var (body, header, ownsBody) = OpenBody(stream);
            try
            {
                return ReadBody(body, header);
            }
            finally
            {
                if (ownsBody)
                    body.Dispose();
            }
        }

        /// <summary>
        /// Reads and validates the dimensions of a serialized bitmap stream without loading its
        /// blocks. Accepts both the compressed and legacy raw layouts. The caller keeps ownership
        /// of <paramref name="stream"/>.
        /// </summary>
        public static Big3DBitMapFileHeader PeekHeader(Stream stream)
        {
            var (body, header, ownsBody) = OpenBody(stream);
            try
            {
                var (sizeX, sizeY, sizeZ) = ReadDimensions(header);
                var blocksX = (int)((sizeX + (long)BlockSize - 1) / BlockSize);
                var blocksY = (int)((sizeY + (long)BlockSize - 1) / BlockSize);
                var blocksZ = (int)((sizeZ + (long)BlockSize - 1) / BlockSize);
                if (blocksX <= 0 || blocksY <= 0 || blocksZ <= 0 ||
                    (long)blocksX * blocksY > int.MaxValue / blocksZ)
                {
                    throw new InvalidDataException("Bitmap contains too many blocks.");
                }
                return new Big3DBitMapFileHeader(
                    sizeX, sizeY, sizeZ, blocksX, blocksY, blocksZ, ownsBody);
            }
            finally
            {
                if (ownsBody)
                    body.Dispose();
            }
        }

        private static (Stream Body, byte[] Header, bool OwnsBody) OpenBody(Stream stream)
        {
            // The first 4 bytes are either the compressed marker (the gzip stream follows) or the
            // start of a legacy uncompressed stream, whose remaining 8 header bytes follow.
            Span<byte> header = stackalloc byte[12];
            stream.ReadExactly(header[..4]);

            if (header[..4].SequenceEqual(CompressedMagic))
            {
                var gz = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
                try
                {
                    gz.ReadExactly(header);
                }
                catch
                {
                    gz.Dispose();
                    throw;
                }
                return (gz, header.ToArray(), true);
            }

            stream.ReadExactly(header[4..]);
            return (stream, header.ToArray(), false);
        }

        private static (int X, int Y, int Z) ReadDimensions(ReadOnlySpan<byte> header)
        {
            var sizeX = BinaryPrimitives.ReadInt32LittleEndian(header[..4]);
            var sizeY = BinaryPrimitives.ReadInt32LittleEndian(header[4..8]);
            var sizeZ = BinaryPrimitives.ReadInt32LittleEndian(header[8..12]);
            if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0)
                throw new InvalidDataException(
                    $"Invalid bitmap dimensions {sizeX}x{sizeY}x{sizeZ}; dimensions must be positive.");
            return (sizeX, sizeY, sizeZ);
        }

        private static Big3DBitMap ReadBody(Stream stream, ReadOnlySpan<byte> header)
        {
            var (sizeX, sizeY, sizeZ) = ReadDimensions(header);

            var bitmap = new Big3DBitMap(sizeX, sizeY, sizeZ);
            var payload = new byte[PackedBlockBytes];
            for (var x = 0; x < bitmap._blocksX; x++)
            for (var y = 0; y < bitmap._blocksY; y++)
            for (var z = 0; z < bitmap._blocksZ; z++)
            {
                var validX = Math.Min(BlockSize, bitmap._sizeX - x * BlockSize);
                var validY = Math.Min(BlockSize, bitmap._sizeY - y * BlockSize);
                var validZ = Math.Min(BlockSize, bitmap._sizeZ - z * BlockSize);
                switch (stream.ReadByte())
                {
                    case 0:
                        bitmap._array[x, y, z] = null;
                        break;
                    case 1:
                        bitmap._array[x, y, z] = Block.FromAllOnes(validX, validY, validZ);
                        break;
                    case 2:
                        stream.ReadExactly(payload);
                        bitmap._array[x, y, z] = Block.FromPackedBytes(payload, validX, validY, validZ);
                        break;
                    case -1:
                        throw new EndOfStreamException("Unexpected end of bitmap stream.");
                    default:
                        throw new InvalidDataException("Invalid block state in bitmap stream.");
                }
            }
            return bitmap;
        }

        // ----- Helper types -----
        private sealed class Block
        {
            // 0 = all zero, 1 = all one, 2 = normal
            private byte _state;
            private ulong[]? _words;
            private int _setCount;

            public bool IsAllZero => _state == 0;
            public bool IsAllOne => _state == 1;
            public int SetCount => _setCount;

            private Block(byte state, ulong[]? words, int setCount)
            {
                _state = state;
                _words = words;
                _setCount = setCount;
            }

            /// <summary>
            /// The shared, immutable "full" singleton. All-full blocks reference this one
            /// instance; it is never mutated in place (writes copy-on-write instead).
            /// </summary>
            public static readonly Block Full = new(1, null, BlockVolume);

            /// <summary>
            /// Create a private empty block (all-zero). Callers mutate it in place to
            /// populate it; it is not shared.
            /// </summary>
            public static Block CreateEmpty() => new(0, null, 0);

            /// <summary>
            /// Create a block from a value buffer laid out in z - y - x order
            /// (index = lz * 4096 + ly * 64 + lx). Returns <c>null</c> for all-zero and
            /// <see cref="Full"/> for all-one.
            /// </summary>
            public static Block? FromValues(ReadOnlySpan<bool> values) =>
                FromValues(values, BlockSize, BlockSize, BlockSize);

            /// <summary>
            /// Create a block from a value buffer laid out in z - y - x order, ignoring any
            /// out-of-volume padding positions and collapsing an in-bounds all-true block to
            /// <see cref="Full"/>.
            /// </summary>
            public static Block? FromValues(ReadOnlySpan<bool> values, int validX, int validY, int validZ)
            {
                var words = new ulong[BlockWordCount];

                for (var wordIndex = 0; wordIndex < BlockWordCount; wordIndex++)
                {
                    var baseBit = wordIndex << 6;
                    ulong word = 0;
                    for (var bit = 0; bit < 64; bit++)
                        if (values[baseBit + bit])
                            word |= 1UL << bit;

                    words[wordIndex] = word;
                }

                return FromWords(words, validX, validY, validZ);
            }

            /// <summary>
            /// Create a block from canonical packed words (word index <c>(lz &lt;&lt; 6) | ly</c>).
            /// The words are copied; returns <c>null</c> for all-zero and <see cref="Full"/> for all-one.
            /// </summary>
            public static Block? FromWords(ReadOnlySpan<ulong> values) =>
                FromWords(values, BlockSize, BlockSize, BlockSize);

            /// <summary>
            /// Create a block from canonical packed words after clearing every padding bit outside
            /// the in-volume extent (<paramref name="validX"/>, <paramref name="validY"/>,
            /// <paramref name="validZ"/>), so edge blocks never carry set bits outside the volume.
            /// </summary>
            public static Block? FromWords(ReadOnlySpan<ulong> values, int validX, int validY, int validZ)
            {
                var words = values.ToArray();
                if (validX != BlockSize || validY != BlockSize || validZ != BlockSize)
                    MaskPadding(words, validX, validY, validZ);

                var setCount = 0;
                foreach (var word in words)
                    setCount += BitOperations.PopCount(word);

                if (setCount == 0) return null;
                if (setCount == validX * validY * validZ) return Full;
                return new Block(2, words, setCount);
            }

            /// <summary>
            /// State 1 (all-one) represents a logically full block. It maps to the shared
            /// <see cref="Full"/> singleton, whose padding bits are treated as 1 internally;
            /// <see cref="Big3DBitMap.CopyBlockPacked"/> masks those padding bits out for edge
            /// blocks so callers only ever observe zero padding.
            /// </summary>
            public static Block FromAllOnes(int validX, int validY, int validZ) => Full;

            /// <summary>Clear every bit that lies outside the block's in-volume extent.</summary>
            public static void MaskPadding(Span<ulong> words, int validX, int validY, int validZ)
            {
                var xMask = validX >= BlockSize ? ulong.MaxValue : (1UL << validX) - 1;
                for (var lz = 0; lz < BlockSize; lz++)
                for (var ly = 0; ly < BlockSize; ly++)
                {
                    var wordIndex = (lz << 6) | ly;
                    if (lz >= validZ || ly >= validY)
                        words[wordIndex] = 0;
                    else if (xMask != ulong.MaxValue)
                        words[wordIndex] &= xMask;
                }
            }

            /// <summary>Copy this block's canonical packed words into <paramref name="destination"/>.</summary>
            public void CopyWordsTo(Span<ulong> destination)
            {
                if (_state == 0)
                {
                    destination.Clear();
                    return;
                }

                if (_state == 1)
                {
                    destination.Fill(ulong.MaxValue);
                    return;
                }

                _words.AsSpan().CopyTo(destination);
            }

            /// <summary>
            /// Create a block from its packed bit layout: bit <c>(lz &lt;&lt; 12) | (ly &lt;&lt; 6) | lx</c>
            /// of byte <c>index / 8</c> (least significant bit first), which is exactly what
            /// <see cref="Big3DBitMap.SaveStream"/> writes. Returns <c>null</c> for an all-zero
            /// block and <see cref="Full"/> for an all-one block. The buffer's contents are copied, so
            /// the caller may reuse <paramref name="packed"/>.
            /// </summary>
            public static Block? FromPackedBytes(byte[] packed, int validX, int validY, int validZ)
            {
                if (packed.Length != PackedBlockBytes)
                    throw new ArgumentException($"Packed block must hold {PackedBlockBytes} bytes.", nameof(packed));

                var words = new ulong[BlockWordCount];
                if (BitConverter.IsLittleEndian)
                {
                    MemoryMarshal.Cast<byte, ulong>(packed.AsSpan()).CopyTo(words);
                }
                else
                {
                    for (var i = 0; i < BlockWordCount; i++)
                        words[i] = BinaryPrimitives.ReadUInt64LittleEndian(packed.AsSpan(i * 8, 8));
                }

                return FromWords(words, validX, validY, validZ);
            }

            /// <summary>
            /// Write the block's bits into <paramref name="destination"/> in the packed layout used
            /// by <see cref="FromPackedBytes"/>. The layout is fixed (LSB-first bit index
            /// <c>(lz &lt;&lt; 12) | (ly &lt;&lt; 6) | lx</c>); it does not depend on the machine word size.
            /// </summary>
            public void CopyPacked(byte[] destination)
            {
                if (destination.Length != PackedBlockBytes)
                    throw new ArgumentException($"Destination must hold {PackedBlockBytes} bytes.", nameof(destination));

                if (_state == 0)
                {
                    Array.Clear(destination);
                    return;
                }

                if (_state == 1)
                {
                    Array.Fill(destination, (byte)0xFF);
                    return;
                }

                if (BitConverter.IsLittleEndian)
                {
                    MemoryMarshal.AsBytes(_words.AsSpan()).CopyTo(destination);
                    return;
                }

                for (var i = 0; i < BlockWordCount; i++)
                    BinaryPrimitives.WriteUInt64LittleEndian(destination.AsSpan(i * 8, 8), _words![i]);
            }

            /// <summary>
            /// Copy-on-write: materialize a private mutable block from the shared
            /// <see cref="Full"/> singleton, clearing the single cell at (lx,ly,lz).
            /// The result is a normal (state 2) private block the caller may mutate.
            /// </summary>
            public static Block MaterializeFromFull(int lx, int ly, int lz) =>
                MaterializeFromFull(lx, ly, lz, BlockSize, BlockSize, BlockSize);

            public static Block MaterializeFromFull(int lx, int ly, int lz, int validX, int validY, int validZ)
            {
                var words = new ulong[BlockWordCount];
                Array.Fill(words, ulong.MaxValue);
                if (validX != BlockSize || validY != BlockSize || validZ != BlockSize)
                    MaskPadding(words, validX, validY, validZ);
                words[(lz << 6) | ly] &= ~(1UL << lx);
                return new Block(2, words, validX * validY * validZ - 1);
            }

            /// <summary>
            /// Copy-on-write: a private mutable copy of the shared <see cref="Full"/> singleton
            /// with every bit set, for callers that subsequently clear selected bits.
            /// </summary>
            public static Block MaterializeFromFull() =>
                MaterializeFullExtent(BlockSize, BlockSize, BlockSize);

            public static Block MaterializeFullExtent(int validX, int validY, int validZ)
            {
                var words = new ulong[BlockWordCount];
                Array.Fill(words, ulong.MaxValue);
                if (validX != BlockSize || validY != BlockSize || validZ != BlockSize)
                    MaskPadding(words, validX, validY, validZ);
                return new Block(2, words, validX * validY * validZ);
            }

            public bool this[int lx, int ly, int lz]
            {
                get
                {
                    if (_state == 0) return false;
                    if (_state == 1) return true;
                    return (_words![(lz << 6) | ly] & (1UL << lx)) != 0;
                }

                set
                {
                    var wordIndex = (lz << 6) | ly;
                    var mask = 1UL << lx;

                    if (_state == 0)
                    {
                        if (!value) return;
                        _words = new ulong[BlockWordCount];
                        _words[wordIndex] = mask;
                        _setCount = 1;
                        _state = 2;
                        return;
                    }

                    if (_state == 1)
                    {
                        if (value) return; // already set everywhere

                        // Never mutate the shared full singleton: materialize a private copy first.
                        _words = new ulong[BlockWordCount];
                        Array.Fill(_words, ulong.MaxValue);
                        _setCount = BlockVolume;
                        _state = 2;
                    }

                    // normal
                    var old = (_words![wordIndex] & mask) != 0;
                    if (old == value) return;

                    if (value)
                        _words[wordIndex] |= mask;
                    else
                        _words[wordIndex] &= ~mask;

                    if (value)
                        _setCount++;
                    else
                        _setCount--;

                    if (_setCount == 0)
                    {
                        _words = null;
                        _state = 0;
                    }
                    else if (_setCount == BlockVolume)
                    {
                        _words = null;
                        _state = 1;
                    }
                }
            }

            /// <summary>
            /// Copy the 2D XY-plane of this block at local z = <paramref name="lz"/> into
            /// <paramref name="dest"/>, writing dest[y0 + ly, x0 + lx] = this[lx, ly, lz].
            /// </summary>
            public void CopyXYPlane(bool[,] dest, int lz, int x0, int y0, int cols, int rows)
            {
                if (_state == 0) return;                // all zero -> dest already false
                if (_state == 1)
                {
                    for (var ly = 0; ly < rows; ly++)
                    for (var lx = 0; lx < cols; lx++)
                        dest[y0 + ly, x0 + lx] = true;
                    return;
                }

                var lzBase = lz << 6;
                for (var ly = 0; ly < rows; ly++)
                {
                    var word = _words![lzBase | ly];
                    while (word != 0)
                    {
                        var lx = BitOperations.TrailingZeroCount(word);
                        if (lx >= cols)
                            break;

                        dest[y0 + ly, x0 + lx] = true;
                        word &= word - 1;
                    }
                }
            }

            /// <summary>
            /// Copy the 2D XZ-plane of this block at local y = <paramref name="ly"/> into
            /// <paramref name="dest"/>, writing dest[z0 + lz, x0 + lx] = this[lx, ly, lz].
            /// </summary>
            public void CopyXZPlane(bool[,] dest, int ly, int x0, int z0, int cols, int rows)
            {
                if (_state == 0) return;
                if (_state == 1)
                {
                    for (var lz = 0; lz < rows; lz++)
                    for (var lx = 0; lx < cols; lx++)
                        dest[z0 + lz, x0 + lx] = true;
                    return;
                }

                for (var lz = 0; lz < rows; lz++)
                {
                    var word = _words![(lz << 6) | ly];
                    while (word != 0)
                    {
                        var lx = BitOperations.TrailingZeroCount(word);
                        if (lx >= cols)
                            break;

                        dest[z0 + lz, x0 + lx] = true;
                        word &= word - 1;
                    }
                }
            }

            /// <summary>
            /// Copy the 2D YZ-plane of this block at local x = <paramref name="lx"/> into
            /// <paramref name="dest"/>, writing dest[z0 + lz, y0 + ly] = this[lx, ly, lz].
            /// </summary>
            public void CopyYZPlane(bool[,] dest, int lx, int y0, int z0, int cols, int rows)
            {
                if (_state == 0) return;
                if (_state == 1)
                {
                    for (var lz = 0; lz < rows; lz++)
                    for (var ly = 0; ly < cols; ly++)
                        dest[z0 + lz, y0 + ly] = true;
                    return;
                }

                var mask = 1UL << lx;
                for (var lz = 0; lz < rows; lz++)
                {
                    var wordBase = lz << 6;
                    for (var ly = 0; ly < cols; ly++)
                    {
                        if ((_words![wordBase | ly] & mask) != 0)
                            dest[z0 + lz, y0 + ly] = true;
                    }
                }
            }
        }
    }

    /// <summary>
    /// A one-scan summary of a <see cref="Big3DBitMap"/>'s occupied blocks. The bounds are inclusive
    /// block indices and are only meaningful when <see cref="HasOccupied"/> is true.
    /// </summary>
    public readonly record struct BlockStatistics(
        bool HasOccupied,
        int MinX,
        int MaxX,
        int MinY,
        int MaxY,
        int MinZ,
        int MaxZ,
        int TotalBlocks,
        int OccupiedBlocks,
        int FullBlocks);
}
