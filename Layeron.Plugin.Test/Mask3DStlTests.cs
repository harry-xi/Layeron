using System;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using Layeron.Plugins.Model3D;

namespace Layeron.Plugin.Test;

/// <summary>
/// STL import: binary and ASCII both become the same flat-shaded surface the mask extractors produce.
/// The exporter is used as a writer for the binary cases, so the reader is checked against files this
/// plugin can actually produce as well as the standard ASCII form.
/// </summary>
[TestClass]
public sealed class Mask3DStlTests
{
    [TestMethod]
    public void Binary_RoundTripsThroughTheExporter()
    {
        var surface = SingleVoxel();
        using var stream = new MemoryStream();
        Mask3DExport.WriteStl(stream, surface);
        stream.Position = 0;

        var imported = Mask3DStl.Read(stream);

        Assert.AreEqual(surface.TriangleCount, imported.TriangleCount);
        Assert.AreEqual(surface.TriangleCount * 3, imported.Vertices.Count,
            "a flat-shaded facet gets its own three vertices");

        for (var i = 0; i < imported.Indices.Count; i++)
        {
            var expected = Position(surface, (int)surface.Indices[i]);
            var actual = imported.Vertices[i];
            Assert.AreEqual(expected.X, actual.X, 1e-5f);
            Assert.AreEqual(expected.Y, actual.Y, 1e-5f);
            Assert.AreEqual(expected.Z, actual.Z, 1e-5f);
        }

        // Every vertex of a facet carries the winding-derived facet normal.
        for (var i = 0; i < imported.TriangleCount; i++)
        {
            var a = Position(imported, i * 3);
            var b = Position(imported, i * 3 + 1);
            var c = Position(imported, i * 3 + 2);
            var expected = Vector3.Normalize(Vector3.Cross(b - a, c - a));

            for (var vertex = 0; vertex < 3; vertex++)
            {
                var normal = imported.VertexProps[i * 3 + vertex].Normal;
                Assert.IsTrue(Vector3.Dot(expected, normal) > 0.999f,
                    "the flat normal must agree with the triangle's winding");
            }
        }
    }

    [TestMethod]
    public void Binary_WithASolidHeader_IsStillDetectedAsBinary()
    {
        var surface = SingleVoxel();
        using var written = new MemoryStream();
        Mask3DExport.WriteStl(written, surface);

        var bytes = written.ToArray();
        Encoding.ASCII.GetBytes("solid").CopyTo(bytes, 0);

        using var stream = new MemoryStream(bytes);
        var imported = Mask3DStl.Read(stream);

        Assert.AreEqual(surface.TriangleCount, imported.TriangleCount,
            "an exact binary length wins over the ASCII keyword in the header");
    }

    [TestMethod]
    public void Ascii_ReadsEveryFacet()
    {
        const string ascii = """
            solid sample
              facet normal 0 0 1
                outer loop
                  vertex 0 0 0
                  vertex 1 0 0
                  vertex 0 1 0
                endloop
              endfacet
              facet normal 1 0 0
                outer loop
                  vertex 0 0 0
                  vertex 0 1 0
                  vertex 0 0 1
                endloop
              endfacet
            endsolid sample
            """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ascii));
        var imported = Mask3DStl.Read(stream);

        Assert.AreEqual(2, imported.TriangleCount);
        Assert.AreEqual(new Vector3(0f, 0f, 1f), imported.VertexProps[0].Normal);
        Assert.AreEqual(new Vector3(1f, 0f, 0f), imported.VertexProps[3].Normal);
        Assert.AreEqual(new Vector3(0.5f, 0.5f, 0.5f), imported.Center);
    }

    [TestMethod]
    public void EmptyOrTruncatedFiles_AreRejected()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => Mask3DStl.Read(new MemoryStream()));

        // A binary header that declares one facet but carries none of its 50 bytes.
        var bytes = new byte[84];
        BitConverter.GetBytes(1u).CopyTo(bytes, 80);
        Assert.ThrowsExactly<InvalidDataException>(() => Mask3DStl.Read(new MemoryStream(bytes)));
    }

    private static Vector3 Position(Mask3DGeometry.SurfaceMesh surface, int index)
    {
        var vertex = surface.Vertices[index];
        return new Vector3(vertex.X, vertex.Y, vertex.Z);
    }

    private static Mask3DGeometry.SurfaceMesh SingleVoxel()
    {
        var grid = new bool[1, 1, 1];
        grid[0, 0, 0] = true;
        return Mask3DGeometry.BuildSurface(grid, Mask3DGeometry.ExtractionMethod.VoxelFaces, CancellationToken.None);
    }
}
