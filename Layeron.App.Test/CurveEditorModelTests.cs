using Layeron.App.ViewModels;
using Layeron.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

[TestClass]
public sealed class CurveEditorModelTests
{
    [TestMethod]
    public void Constructor_exposes_a_matching_curve_snapshot()
    {
        var model = new CurveEditorModel(DisplayCurve.Default);

        Assert.AreEqual(DisplayCurve.Default.Points.Count, model.Points.Count);
        Assert.AreEqual(DisplayCurve.Default.Evaluate(0.45), model.Curve.Evaluate(0.45), 1e-12);
        Assert.AreEqual(-1, model.SelectedIndex);
        Assert.IsFalse(model.IsDragging);

        Assert.ThrowsExactly<ArgumentNullException>(() => _ = new CurveEditorModel(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => model.Load(null!));
    }

    [TestMethod]
    public void Adding_a_point_keeps_the_existing_mapping_and_selects_it()
    {
        var model = new CurveEditorModel(DisplayCurve.Default);
        var before = new[] { 0.0, 0.1, 0.25, 0.45, 0.65, 0.9, 1.0 }
            .Select(x => DisplayCurve.Default.Evaluate(x))
            .ToArray();
        var changed = 0;
        var selectionChanged = 0;
        model.Changed += (_, _) => changed++;
        model.SelectionChanged += (_, _) => selectionChanged++;

        var index = model.AddPoint(0.45);

        Assert.AreEqual(3, index);
        Assert.AreEqual(7, model.Points.Count);
        Assert.AreEqual(0.45, model.Points[index].X, 1e-12);
        Assert.AreEqual(DisplayCurve.Default.Evaluate(0.45), model.Points[index].Y, 1e-12);
        Assert.AreEqual(index, model.SelectedIndex);
        Assert.AreEqual(1, changed);
        Assert.AreEqual(1, selectionChanged);

        var samples = new[] { 0.0, 0.1, 0.25, 0.45, 0.65, 0.9, 1.0 };
        for (var i = 0; i < samples.Length; i++)
            Assert.AreEqual(before[i], model.Curve.Evaluate(samples[i]), 1e-12, $"sample {samples[i]}");
    }

    [TestMethod]
    public void Adding_rejects_invalid_positions_gaps_and_excess_points()
    {
        var model = new CurveEditorModel(DisplayCurve.Linear);
        Assert.AreEqual(-1, model.AddPoint(double.NaN));
        Assert.AreEqual(-1, model.AddPoint(-0.2));
        Assert.AreEqual(-1, model.AddPoint(0.0));
        Assert.AreEqual(-1, model.AddPoint(1.0));
        Assert.AreEqual(-1, model.AddPoint(0.995));

        var index = model.AddPoint(0.5);
        Assert.AreEqual(1, index);
        // Too close to the point just inserted.
        Assert.AreEqual(-1, model.AddPoint(0.505));

        for (var x = 0.05; x < 0.99 && model.Points.Count < CurveEditorModel.MaxPoints; x += 0.03)
            model.AddPoint(x);

        Assert.AreEqual(CurveEditorModel.MaxPoints, model.Points.Count);
        Assert.AreEqual(-1, model.AddPoint(0.31));
    }

    [TestMethod]
    public void Moving_points_clamps_to_domain_and_neighbor_gaps()
    {
        var model = new CurveEditorModel(new DisplayCurve(
        [
            new DisplayCurvePoint(0.0, 0.0),
            new DisplayCurvePoint(0.5, 0.5),
            new DisplayCurvePoint(1.0, 1.0),
        ]));
        var changed = 0;
        model.Changed += (_, _) => changed++;

        Assert.IsTrue(model.MovePoint(1, -2.0, 3.0));
        Assert.AreEqual(CurveEditorModel.MinPointGap, model.Points[1].X, 1e-12);
        Assert.AreEqual(1.0, model.Points[1].Y, 1e-12);

        Assert.IsTrue(model.MovePoint(1, 2.0, -0.5));
        Assert.AreEqual(1.0 - CurveEditorModel.MinPointGap, model.Points[1].X, 1e-12);
        Assert.AreEqual(0.0, model.Points[1].Y, 1e-12);

        // Endpoints stay normalized but may move inward to clip the low/high end.
        Assert.IsTrue(model.MovePoint(0, 0.4, -1.0));
        Assert.AreEqual(0.4, model.Points[0].X, 1e-12);
        Assert.AreEqual(0.0, model.Points[0].Y, 1e-12);
        Assert.IsTrue(model.MovePoint(2, 0.45, 2.0));
        Assert.AreEqual(1.0, model.Points[2].Y, 1e-12);

        var snapshot = model.Curve;
        var last = model.Points[2];
        Assert.AreEqual(4, changed);
        Assert.IsFalse(model.MovePoint(1, double.NaN, 0.2));
        Assert.IsFalse(model.MovePoint(2, last.X, last.Y));
        Assert.AreSame(snapshot, model.Curve);
        Assert.IsTrue(model.Points[0].X < model.Points[1].X && model.Points[1].X < model.Points[2].X);
    }

    [TestMethod]
    public void Moving_points_keeps_output_values_monotonic_between_neighbors()
    {
        var model = new CurveEditorModel(DisplayCurve.Default);

        // Point 2 sits between Y=0.02 (point 1) and Y=0.62 (point 3); dragging beyond either bound
        // flattens against the neighbor instead of making the mapping decrease.
        Assert.IsTrue(model.MovePoint(2, 0.5, 0.99));
        Assert.AreEqual(0.62, model.Points[2].Y, 1e-12);
        Assert.IsTrue(model.MovePoint(2, 0.5, -0.5));
        Assert.AreEqual(0.02, model.Points[2].Y, 1e-12);

        // Endpoints are bounded by the adjacent point on the inside and the domain on the outside.
        Assert.IsTrue(model.MovePoint(0, 0.0, 0.8));
        Assert.AreEqual(0.02, model.Points[0].Y, 1e-12);
        Assert.IsTrue(model.MovePoint(0, 0.0, -0.4));
        Assert.AreEqual(0.0, model.Points[0].Y, 1e-12);
        Assert.IsTrue(model.MovePoint(model.Points.Count - 1, 1.0, 0.1));
        Assert.AreEqual(0.92, model.Points[^1].Y, 1e-12);

        var points = model.Points;
        for (var i = 1; i < points.Count; i++)
            Assert.IsTrue(points[i].Y >= points[i - 1].Y, $"Y decreased at point {i}");

        // A flat curve is valid; decreasing output is rejected by the underlying curve model.
        var flat = new CurveEditorModel(new DisplayCurve(
        [
            new DisplayCurvePoint(0.0, 0.0),
            new DisplayCurvePoint(0.5, 0.3),
            new DisplayCurvePoint(1.0, 0.3),
        ]));
        Assert.IsTrue(flat.MovePoint(1, 0.5, -0.5));
        Assert.AreEqual(0.0, flat.Points[1].Y, 1e-12);
        Assert.IsTrue(flat.MovePoint(1, 0.5, 0.9));
        Assert.AreEqual(0.3, flat.Points[1].Y, 1e-12);
        Assert.Throws<ArgumentException>(() => _ = new DisplayCurve(
        [
            new DisplayCurvePoint(0.0, 0.0),
            new DisplayCurvePoint(0.5, 0.8),
            new DisplayCurvePoint(1.0, 0.7),
        ]));
    }

    [TestMethod]
    public void Tight_loaded_curves_can_still_be_dragged_without_crossing_neighbors()
    {
        var model = new CurveEditorModel(new DisplayCurve(
        [
            new DisplayCurvePoint(0.0, 0.0),
            new DisplayCurvePoint(0.005, 0.25),
            new DisplayCurvePoint(1.0, 1.0),
        ]));

        Assert.IsTrue(model.MovePoint(1, 0.9, 0.6));

        var moved = model.Points[1];
        Assert.IsTrue(moved.X > 0.0 && moved.X < 1.0);
        Assert.AreEqual(0.6, moved.Y, 1e-12);
        Assert.IsTrue(model.Points[0].X < moved.X && moved.X < model.Points[2].X);
    }

    [TestMethod]
    public void Drag_cancel_restores_the_original_curve_and_end_commits()
    {
        var model = new CurveEditorModel(DisplayCurve.Default);
        var original = model.Points.ToArray();
        var changes = 0;
        var selectionChanges = 0;
        model.Changed += (_, _) => changes++;
        model.SelectionChanged += (_, _) => selectionChanges++;

        Assert.IsTrue(model.BeginDrag(2));
        Assert.IsTrue(model.IsDragging);
        Assert.AreEqual(2, model.DraggingIndex);
        Assert.AreEqual(2, model.SelectedIndex);
        Assert.AreEqual(1, selectionChanges);
        Assert.AreEqual(0, changes);

        Assert.IsTrue(model.DragTo(0.5, 0.5));
        Assert.AreEqual(0.5, model.Points[2].Y, 1e-12);
        Assert.AreEqual(1, changes);
        Assert.IsFalse(ReferenceEquals(model.Curve, DisplayCurve.Default));

        Assert.IsTrue(model.CancelDrag());
        Assert.IsFalse(model.IsDragging);
        Assert.AreEqual(2, selectionChanges);
        CollectionAssert.AreEqual(original.ToList(), model.Points.ToList());
        Assert.AreEqual(original[2].Y, model.Curve.Evaluate(original[2].X), 1e-12);
        Assert.AreEqual(2, changes);

        Assert.IsFalse(model.CancelDrag());
        Assert.IsTrue(model.BeginDrag(3));
        Assert.IsTrue(model.DragTo(0.65, 0.7));
        model.EndDrag();
        Assert.IsFalse(model.IsDragging);
        Assert.AreEqual(0.65, model.Points[3].X, 1e-12);
        Assert.AreEqual(0.7, model.Points[3].Y, 1e-12);

        // Dragging after release is ignored until a new gesture starts.
        Assert.IsFalse(model.DragTo(0.2, 0.2));
        Assert.AreEqual(0.65, model.Points[3].X, 1e-12);
        Assert.IsFalse(model.BeginDrag(-1));
        Assert.IsFalse(model.BeginDrag(model.Points.Count));
    }

    [TestMethod]
    public void Removing_keeps_endpoints_and_selects_a_neighbor()
    {
        var model = new CurveEditorModel(DisplayCurve.Default);
        var changes = 0;
        var selectionChanges = 0;
        model.Changed += (_, _) => changes++;
        model.SelectionChanged += (_, _) => selectionChanges++;

        Assert.IsFalse(model.RemovePoint(0));
        Assert.IsFalse(model.RemovePoint(model.Points.Count - 1));
        Assert.AreEqual(0, changes);

        model.Select(2);
        Assert.AreEqual(1, selectionChanges);
        Assert.IsTrue(model.RemovePoint(2));
        Assert.AreEqual(5, model.Points.Count);
        Assert.AreEqual(2, model.SelectedIndex);
        Assert.AreEqual(1, changes);
        Assert.AreEqual(2, selectionChanges);

        // Removing the right-most interior point falls back to the last interior point.
        Assert.IsTrue(model.RemovePoint(3));
        Assert.AreEqual(4, model.Points.Count);
        Assert.AreEqual(2, model.SelectedIndex);

        // With only the two endpoints left there is no interior selection.
        Assert.IsTrue(model.RemovePoint(1));
        Assert.IsTrue(model.RemovePoint(1));
        Assert.AreEqual(2, model.Points.Count);
        Assert.AreEqual(-1, model.SelectedIndex);
    }

    [TestMethod]
    public void Selection_changes_do_not_publish_a_new_curve_and_nudging_moves_selected_point()
    {
        var model = new CurveEditorModel(DisplayCurve.Default);
        var curve = model.Curve;
        var changes = 0;
        model.Changed += (_, _) => changes++;

        model.Select(2);
        Assert.AreSame(curve, model.Curve);
        Assert.AreEqual(0, changes);
        model.Select(2);
        model.Select(99);
        Assert.AreEqual(-1, model.SelectedIndex);

        model.Select(2);
        var before = model.Points[2];
        Assert.IsTrue(model.NudgeSelected(0.01, -0.02));
        Assert.AreEqual(before.X + 0.01, model.Points[2].X, 1e-12);
        Assert.AreEqual(before.Y - 0.02, model.Points[2].Y, 1e-12);
        Assert.IsFalse(ReferenceEquals(curve, model.Curve));
        Assert.IsFalse(model.NudgeSelected(double.NaN, 0));
    }

    [TestMethod]
    public void Loading_replaces_points_and_clears_selection_and_drag()
    {
        var model = new CurveEditorModel(DisplayCurve.Default);
        model.BeginDrag(1);
        model.DragTo(0.1, 0.9);
        var changes = 0;
        var selectionChanges = 0;
        model.Changed += (_, _) => changes++;
        model.SelectionChanged += (_, _) => selectionChanges++;

        model.Load(DisplayCurve.Linear);

        Assert.AreEqual(2, model.Points.Count);
        Assert.AreEqual(0.0, model.Points[0].X);
        Assert.AreEqual(1.0, model.Points[1].X);
        Assert.AreEqual(-1, model.SelectedIndex);
        Assert.IsFalse(model.IsDragging);
        Assert.AreEqual(1, changes);
        Assert.AreEqual(1, selectionChanges);
        Assert.AreEqual(0.3, model.Curve.Evaluate(0.3), 1e-12);
    }
}
