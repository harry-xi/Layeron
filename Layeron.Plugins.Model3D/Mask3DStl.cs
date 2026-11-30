using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using Mask3DGeometry = Layeron.Plugins.Model3D.Mask3DGeometry;

namespace Layeron.Plugins.Model3D;

/// <summary>
/// Reads binary or ASCII STL into the same <see cref="Mask3DGeometry.SurfaceMesh"/> the mask
/// extractors produce, so an imported mesh follows the normal scene/list/colour path.
/// <para>
/// STL stores an unindexed triangle soup with a facet normal per face. The reader keeps that flat
/// shading by emitting three vertices per triangle; the facet normal is used only when the winding
/// is degenerate, because deriving it from winding keeps the file self-consistent even when a writer
/// left the stored normals zero or pointing the wrong way. Parsing runs off the UI thread.
/// </para>
/// </summary>
internal static class Mask3DStl
{
    /// <summary>Reads an STL file from disk.</summary>
    public static Mask3DGeometry.SurfaceMesh Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    /// <summary>Reads an STL stream. The stream is copied, so it may be forward-only.</summary>
    public static Mask3DGeometry.SurfaceMesh Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        return Parse(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
    }

    /// <summary>
    /// Detects the concrete layout. Binary files are identified by the triangle count at byte 80;
    /// ASCII files start with "solid". A binary file is allowed a header that starts with "solid"
    /// (several exporters do that), so an exact binary length wins over the keyword test.
    /// </summary>
    private static Mask3DGeometry.SurfaceMesh Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
            throw new InvalidDataException("STL 文件为空。");

        var startsWithSolid = StartsWithSolid(bytes);

        if (TryReadBinaryCount(bytes, out var count, out var exact) && (!startsWithSolid || exact))
            return ReadBinary(bytes, count);

        if (startsWithSolid)
        {
            try
            {
                return ReadAscii(bytes);
            }
            catch (InvalidDataException) when (TryReadBinaryCount(bytes, out count, out _))
            {
                // A binary file whose header happens to start with "solid" and carries trailing bytes.
                return ReadBinary(bytes, count);
            }
        }

        if (TryReadBinaryCount(bytes, out count, out _))
            return ReadBinary(bytes, count);

        return ReadAscii(bytes);
    }

    /// <summary>
    /// Reads the little-endian triangle count. The expected length is checked against the file, and
    /// <paramref name="exact"/> tells the caller whether this is the canonical 84 + 50n layout.
    /// </summary>
    private static bool TryReadBinaryCount(ReadOnlySpan<byte> bytes, out int count, out bool exact)
    {
        count = 0;
        exact = false;

        if (bytes.Length < 84)
            return false;

        var declared = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(80, 4));
        var expected = 84L + (long)declared * 50L;

        if (expected > bytes.Length)
            return false;

        // Three vertices per triangle must fit the list capacities and an uint vertex index.
        if (declared > int.MaxValue / 3)
            throw new InvalidDataException("STL 文件声明的三角面数量超出支持范围。");

        count = (int)declared;
        exact = expected == bytes.Length;
        return true;
    }

    /// <summary>Reads 50 bytes per facet: a normal, then three vertices.</summary>
    private static Mask3DGeometry.SurfaceMesh ReadBinary(ReadOnlySpan<byte> bytes, int count)
    {
        var soup = new TriangleSoup(count);
        var offset = 84;

        for (var i = 0; i < count; i++)
        {
            var facet = bytes.Slice(offset, 50);

            var storedNormal = new Vector3(
                ReadSingle(facet, 0),
                ReadSingle(facet, 4),
                ReadSingle(facet, 8));

            var a = new Vector3(
                ReadSingle(facet, 12),
                ReadSingle(facet, 16),
                ReadSingle(facet, 20));

            var b = new Vector3(
                ReadSingle(facet, 24),
                ReadSingle(facet, 28),
                ReadSingle(facet, 32));

            var c = new Vector3(
                ReadSingle(facet, 36),
                ReadSingle(facet, 40),
                ReadSingle(facet, 44));

            soup.Add(a, b, c, storedNormal);
            offset += 50;
        }

        return soup.Build();
    }

    /// <summary>
    /// Token scan for the ASCII form. Only "vertex x y z" matters; solid/facet/endloop structure is
    /// deliberately ignored so files with unusual formatting still load.
    /// </summary>
    private static Mask3DGeometry.SurfaceMesh ReadAscii(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.UTF8.GetString(bytes).AsSpan();
        var soup = new TriangleSoup();
        var position = 0;
        var pending = new Vector3[3];
        var pendingCount = 0;

        while (TryReadToken(text, ref position, out var token))
        {
            if (!token.Equals("vertex".AsSpan(), StringComparison.OrdinalIgnoreCase))
                continue;

            pending[pendingCount++] = new Vector3(
                ReadFloat(text, ref position),
                ReadFloat(text, ref position),
                ReadFloat(text, ref position));

            if (pendingCount == 3)
            {
                soup.Add(pending[0], pending[1], pending[2], default);
                pendingCount = 0;
            }
        }

        if (pendingCount != 0)
            throw new InvalidDataException("STL 文件中的顶点数量不是 3 的倍数。");

        return soup.Build();
    }

    private static bool StartsWithSolid(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> bom = [0xEF, 0xBB, 0xBF];
        if (bytes.StartsWith(bom))
            bytes = bytes[bom.Length..];

        var index = 0;
        while (index < bytes.Length && bytes[index] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            index++;

        ReadOnlySpan<byte> keyword = "solid"u8;
        if (bytes.Length - index < keyword.Length)
            return false;

        for (var i = 0; i < keyword.Length; i++)
        {
            if (ToLower(bytes[index + i]) != keyword[i])
                return false;
        }

        return true;
    }

    private static byte ToLower(byte value)
        => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;

    private static float ReadSingle(ReadOnlySpan<byte> facet, int offset)
        => BinaryPrimitives.ReadSingleLittleEndian(facet.Slice(offset, 4));

    private static bool TryReadToken(ReadOnlySpan<char> text, ref int position, out ReadOnlySpan<char> token)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position]))
            position++;

        var start = position;
        while (position < text.Length && !char.IsWhiteSpace(text[position]))
            position++;

        token = text[start..position];
        return position > start;
    }

    private static float ReadFloat(ReadOnlySpan<char> text, ref int position)
    {
        if (!TryReadToken(text, ref position, out var token))
            throw new InvalidDataException("STL 文件中的顶点坐标不完整。");

        if (!float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !float.IsFinite(value))
        {
            throw new InvalidDataException($"STL 文件中的顶点坐标无法解析：{token.ToString()}");
        }

        return value;
    }

    /// <summary>
    /// Accumulates a flat-shaded triangle soup. Each triangle gets its own three vertices, which is
    /// what preserves the per-face normals STL is made of.
    /// </summary>
    private sealed class TriangleSoup
    {
        private readonly List<Vector4> _vertices;
        private readonly List<Mask3DGeometry.VertexNormal> _normals;
        private readonly List<uint> _indices;

        private Vector3 _min = new(float.PositiveInfinity);
        private Vector3 _max = new(float.NegativeInfinity);

        public TriangleSoup(int triangles = 0)
        {
            var vertexCapacity = triangles > 0 ? checked(triangles * 3) : 0;
            _vertices = new List<Vector4>(vertexCapacity);
            _normals = new List<Mask3DGeometry.VertexNormal>(vertexCapacity);
            _indices = new List<uint>(vertexCapacity);
        }

        public void Add(Vector3 a, Vector3 b, Vector3 c, Vector3 storedNormal)
        {
            var normal = FaceNormal(a, b, c, storedNormal);
            var start = (uint)_vertices.Count;

            _vertices.Add(new Vector4(a, 1f));
            _vertices.Add(new Vector4(b, 1f));
            _vertices.Add(new Vector4(c, 1f));

            _normals.Add(new Mask3DGeometry.VertexNormal(normal));
            _normals.Add(new Mask3DGeometry.VertexNormal(normal));
            _normals.Add(new Mask3DGeometry.VertexNormal(normal));

            _indices.Add(start);
            _indices.Add(start + 1);
            _indices.Add(start + 2);

            _min = Vector3.Min(_min, Vector3.Min(a, Vector3.Min(b, c)));
            _max = Vector3.Max(_max, Vector3.Max(a, Vector3.Max(b, c)));
        }

        public Mask3DGeometry.SurfaceMesh Build()
        {
            if (_indices.Count == 0)
                throw new InvalidDataException("STL 文件没有可显示的三角面。");

            var size = _max - _min;
            return new Mask3DGeometry.SurfaceMesh(
                _vertices,
                _normals,
                _indices,
                (_min + _max) * 0.5f,
                size.Length() * 0.5f,
                0);
        }

        /// <summary>
        /// Winding-derived normal, with the stored facet normal as the fallback for zero-area
        /// triangles where the cross product carries no direction.
        /// </summary>
        private static Vector3 FaceNormal(Vector3 a, Vector3 b, Vector3 c, Vector3 stored)
        {
            var cross = Vector3.Cross(b - a, c - a);
            if (cross.LengthSquared() > 1e-20f)
                return Vector3.Normalize(cross);

            if (stored.LengthSquared() > 1e-20f)
                return Vector3.Normalize(stored);

            return Vector3.UnitY;
        }
    }
}
