using System.Threading;
using Aura3D.Core.Nodes;
using Aura3D.Core.Resources;
using Layeron.Plugin.Abstractions;
using Layeron.Plugins.Model3D;
using AuraGeometry = Aura3D.Core.Resources.Geometry;
using AuraMesh = Aura3D.Core.Nodes.Mesh;
using AuraModel = Aura3D.Core.Nodes.Model;

namespace Layeron.Plugin.Test;

/// <summary>
/// The session model list shared by the management panel and the 3D document. It is UI-free, so the
/// tests exercise ordering, naming, visibility and the single-reveal rule without a window.
/// </summary>
[TestClass]
public sealed class Mask3DModelManagerTests
{
    [TestMethod]
    public void AddSurface_AppendsAModelAndRaisesChanged()
    {
        var models = new Mask3DModelManager();
        var changes = 0;
        models.Changed += () => changes++;

        var model = models.AddSurface(SingleVoxel(), Rgb.FromBytes(200, 80, 60), "掩膜", "12 三角面");

        Assert.HasCount(1, models.Models);
        Assert.AreEqual(1, changes);
        Assert.AreSame(model, models.Models[0]);
        Assert.AreEqual("掩膜", model.Name);
        Assert.IsTrue(model.CanExport);
        Assert.IsTrue(model.CanLocateVoxel, "a mask surface is in volume coordinates");
        Assert.IsNotNull(model.Surface);
        Assert.AreEqual(12, model.Surface!.TriangleCount);
        Assert.AreEqual(0.5f, model.Center.X, 1e-4f, "surface coordinates are volume coordinates");
        Assert.AreEqual(0.5f, model.Center.Y, 1e-4f);
        Assert.AreEqual(0.5f, model.Center.Z, 1e-4f);
    }

    [TestMethod]
    public void AddImportedSurface_KeepsTheSurfaceAndLocatesByVolumeCoordinates()
    {
        var models = new Mask3DModelManager();
        var surface = SingleVoxel();

        var entry = models.AddImportedSurface(surface, "part", "STL · 12 三角面");

        Assert.AreSame(surface, entry.Surface, "the surface stays available to other plugins");
        Assert.IsFalse(entry.CanExport, "an imported STL already exists on disk");
        Assert.IsTrue(entry.CanLocateVoxel, "scene coordinates are volume coordinates");
        Assert.IsNotNull(entry.Color, "STL carries no material, so it needs a visible default colour");
        Assert.AreEqual("STL · 12 三角面", entry.Detail);
        Assert.AreEqual(12, entry.Surface!.TriangleCount);
    }

    [TestMethod]
    public void AddSurface_GivesDuplicateNamesASuffix()
    {
        var models = new Mask3DModelManager();

        var first = models.AddSurface(SingleVoxel(), Rgb.FromBytes(1, 1, 1), "掩膜", "");
        var second = models.AddSurface(SingleVoxel(), Rgb.FromBytes(1, 1, 1), "掩膜", "");
        var third = models.AddSurface(SingleVoxel(), Rgb.FromBytes(1, 1, 1), "掩膜", "");

        Assert.AreEqual("掩膜", first.Name);
        Assert.AreEqual("掩膜 (2)", second.Name);
        Assert.AreEqual("掩膜 (3)", third.Name);
    }

    [TestMethod]
    public void Visibility_IsForwardedThroughTheManager()
    {
        var models = new Mask3DModelManager();
        var model = models.AddSurface(SingleVoxel(), Rgb.FromBytes(1, 1, 1), "掩膜", "");

        var changes = 0;
        models.Changed += () => changes++;

        model.IsVisible = false;

        Assert.AreEqual(1, changes, "the document has to learn that a node was hidden");
        Assert.IsFalse(models.Models[0].IsVisible);

        model.IsVisible = false;
        Assert.AreEqual(1, changes, "setting the same value must not cause another redraw");
    }

    [TestMethod]
    public void Remove_DropsTheModelAndStopsListening()
    {
        var models = new Mask3DModelManager();
        var model = models.AddSurface(SingleVoxel(), Rgb.FromBytes(1, 1, 1), "掩膜", "");

        var changes = 0;
        models.Changed += () => changes++;

        Assert.IsTrue(models.Remove(model));
        Assert.HasCount(0, models.Models);
        Assert.AreEqual(1, changes);

        // A removed model no longer belongs to the scene, so toggling it must not raise Changed.
        model.IsVisible = false;
        Assert.AreEqual(1, changes);

        Assert.IsFalse(models.Remove(model), "removing twice is a no-op, not an error");
    }

    [TestMethod]
    public void Clear_EmptiesTheListOnce()
    {
        var models = new Mask3DModelManager();
        models.AddSurface(SingleVoxel(), Rgb.FromBytes(1, 1, 1), "a", "");
        models.AddSurface(SingleVoxel(), Rgb.FromBytes(1, 1, 1), "b", "");

        var changes = 0;
        models.Changed += () => changes++;

        models.Clear();
        Assert.HasCount(0, models.Models);
        Assert.AreEqual(1, changes);

        models.Clear();
        Assert.AreEqual(1, changes, "clearing an empty list is not a state change");
    }

    [TestMethod]
    public void RevealView_IsRequestedOnlyForTheFirstModel()
    {
        var models = new Mask3DModelManager();
        var reveals = 0;
        models.RevealView = () => reveals++;

        models.AddSurface(SingleVoxel(), Rgb.FromBytes(1, 1, 1), "first", "");
        Assert.AreEqual(1, reveals, "the first model should bring the empty document into view");

        models.AddSurface(SingleVoxel(), Rgb.FromBytes(1, 1, 1), "second", "");
        Assert.AreEqual(1, reveals, "later models must not steal focus from the panel");
    }

    [TestMethod]
    public void SetColor_RepaintsTheNodeAndRaisesChanged()
    {
        var models = new Mask3DModelManager();
        var model = models.AddSurface(SingleVoxel(), Rgb.FromBytes(200, 80, 60), "掩膜", "");

        var changes = 0;
        models.Changed += () => changes++;

        Assert.IsTrue(models.SetColor(model, Rgb.FromBytes(10, 200, 30)));
        Assert.AreEqual(1, changes, "the viewport has to redraw with the new material");
        Assert.AreEqual(Rgb.FromBytes(10, 200, 30), model.Color);

        var mesh = (AuraMesh)model.Content;
        var pixels = mesh.Material!.Channels.Single(channel => channel.Name == "BaseColor").Texture!.AsLdrData();
        Assert.AreEqual(10, pixels[0]);
        Assert.AreEqual(200, pixels[1]);
        Assert.AreEqual(30, pixels[2]);

        Assert.IsFalse(models.SetColor(model, Rgb.FromBytes(10, 200, 30)), "setting the same colour is a no-op");
        Assert.AreEqual(1, changes);
    }

    [TestMethod]
    public void SetColor_OnImportedModel_PaintsEveryMesh()
    {
        var model = ImportedModel();
        var models = new Mask3DModelManager();
        var entry = models.AddImported(model, "scan", "glTF · 2 个网格");

        Assert.IsNull(entry.Color, "an import starts with the material from its file");

        Assert.IsTrue(models.SetColor(entry, Rgb.FromBytes(1, 2, 3)));
        Assert.AreEqual(Rgb.FromBytes(1, 2, 3), entry.Color);

        foreach (var mesh in model.Meshes)
        {
            var pixels = mesh.Material!.GetTexture("BaseColor")!.AsLdrData();
            Assert.AreEqual(1, pixels[0]);
            Assert.AreEqual(2, pixels[1]);
            Assert.AreEqual(3, pixels[2]);
        }
    }

    [TestMethod]
    public void AddImported_UsesTheModelBoundsAndIsNotExportable()
    {
        var model = ImportedModel();

        var models = new Mask3DModelManager();
        var entry = models.AddImported(model, "scan", "glTF · 2 个网格");

        Assert.AreSame(model, entry.Content);
        Assert.IsFalse(entry.CanExport, "an imported file is already on disk");
        Assert.IsTrue(entry.CanLocateVoxel, "the scene's world space is the volume frame");
        Assert.IsNull(entry.Surface);
        Assert.AreEqual(1f, entry.Center.X, 1e-4f, "the model is centred on its own bounds");
        Assert.IsTrue(entry.Radius > 1f);

        // Import has to leave the mesh usable by the lighting shader, exactly like a mask surface.
        Assert.IsNotNull(model.Meshes[0].Geometry!
            .GetAttributeData(Aura3D.Core.Resources.BuildInVertexAttribute.Tangent));
    }

    /// <summary>
    /// A model another plugin contributes (e.g. a smoothing result) is merged into one exportable
    /// model and mirrored back through the public list, which is the write half of the contract.
    /// </summary>
    [TestMethod]
    public void AddContributed_MergesMeshesAndPublishesOneSnapshot()
    {
        var models = new Mask3DModelManager();
        var list = new Mask3DModelList(models);
        var changes = 0;
        list.Changed += () => changes++;

        var added = list.Add(
            "平滑结果",
            "Taubin · 2 三角面",
            [ContractTriangle(0f), ContractTriangle(10f)],
            new MaskColor(10, 20, 30));

        Assert.IsNotNull(added);
        Assert.AreEqual(1, changes, "adding a contributed model must notify list consumers");
        Assert.HasCount(1, list.Models);
        Assert.AreEqual(added!.Id, list.Models[0].Id);
        Assert.AreEqual("平滑结果", added.Name);
        Assert.AreEqual("Taubin · 2 三角面", added.Detail);
        Assert.AreEqual((byte)10, added.Color!.Value.R);
        Assert.AreEqual((byte)20, added.Color.Value.G);
        Assert.AreEqual((byte)30, added.Color.Value.B);
        Assert.HasCount(1, added.Meshes, "several input meshes become one model surface");
        Assert.AreEqual(2, added.Meshes[0].TriangleCount);

        var entry = models.Models.Single();
        Assert.IsTrue(entry.CanExport, "a contributed model is an extracted surface, so it can be exported");
        Assert.AreEqual(2, entry.Surface!.TriangleCount);

        Assert.IsTrue(list.Remove(added.Id));
        Assert.HasCount(0, list.Models);
        Assert.AreEqual(2, changes);
    }

    [TestMethod]
    public void AddContributed_WithoutTrianglesAddsNothing()
    {
        var models = new Mask3DModelManager();
        var list = new Mask3DModelList(models);

        var added = list.Add(
            "空网格",
            null,
            [new Model3DMesh { Name = "empty", Positions = [], Indices = [] }]);

        Assert.IsNull(added);
        Assert.HasCount(0, models.Models);
    }

    [TestMethod]
    public void Snapshots_TrackColourAndVisibility()
    {
        var models = new Mask3DModelManager();
        var list = new Mask3DModelList(models);
        var model = models.AddSurface(SingleVoxel(), Rgb.FromBytes(200, 80, 60), "掩膜", "");

        model.IsVisible = false;
        models.SetColor(model, Rgb.FromBytes(1, 2, 3));

        var snapshot = list.Models.Single();
        Assert.IsFalse(snapshot.IsVisible);
        Assert.AreEqual((byte)1, snapshot.Color!.Value.R);
        Assert.AreEqual((byte)2, snapshot.Color.Value.G);
        Assert.AreEqual((byte)3, snapshot.Color.Value.B);
    }

    private static Model3DMesh ContractTriangle(float offset) => new()
    {
        Name = "triangle",
        Positions = [offset, 0f, 0f, offset + 1f, 0f, 0f, offset, 1f, 0f],
        Normals = [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f],
        Indices = [0u, 1u, 2u],
    };

    /// <summary>Two meshes so a recolour can be checked against "every mesh", as an import may have many.</summary>
    private static AuraModel ImportedModel()
    {
        var geometry = new AuraGeometry { PrimitiveType = Aura3D.Core.Resources.PrimitiveType.Triangles };
        geometry.SetVertexAttribute(
            Aura3D.Core.Resources.BuildInVertexAttribute.Position, 3u,
            [0f, 0f, 0f, 0f, 0f, 2f, 2f, 0f, 0f]);
        geometry.SetVertexAttribute(
            Aura3D.Core.Resources.BuildInVertexAttribute.Normal, 3u,
            [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f]);
        geometry.SetIndices([0u, 1u, 2u]);

        var model = new AuraModel();
        model.AddChild(new AuraMesh { Geometry = geometry }, AttachToParentRule.KeepLocal);
        model.AddChild(new AuraMesh { Geometry = geometry }, AttachToParentRule.KeepLocal);
        return model;
    }

    private static Mask3DGeometry.SurfaceMesh SingleVoxel()
    {
        var grid = new bool[1, 1, 1];
        grid[0, 0, 0] = true;
        return Mask3DGeometry.BuildSurface(grid, Mask3DGeometry.ExtractionMethod.VoxelFaces, CancellationToken.None);
    }
}
