using Layeron.Contracts.UI;
using Layeron.Localization;

namespace Layeron.App.Input;

/// <summary>Stable ids, defaults and localized hint text for the slice viewer's interaction context.</summary>
public static class SliceInput
{
    public const string Context = "layeron.slice";

    public const string Step = "layeron.slice.step";
    public const string Zoom = "layeron.slice.zoom";
    public const string Pan = "layeron.slice.pan";
    public const string Crosshair = "layeron.slice.crosshair";
    public const string PreviousSlice = "layeron.slice.previous";
    public const string NextSlice = "layeron.slice.next";

    public static void RegisterHostInteractions(InputBindingService bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        bindings.RegisterHostInteraction(new HostInteractionDefinition(
            Step,
            I18n.T("input.slice.step.title", "Wheel Slice Navigation"),
            I18n.T("input.category.view", "View Navigation"),
            Context,
            10,
            ["Wheel"],
            I18n.T("input.slice.step.description", "Scroll the wheel to switch to the adjacent slice")));

        bindings.RegisterHostInteraction(new HostInteractionDefinition(
            Zoom,
            I18n.T("input.slice.zoom.title", "Wheel Zoom"),
            I18n.T("input.category.view", "View Navigation"),
            Context,
            11,
            ["Shift+Wheel"],
            I18n.T("input.slice.zoom.description", "Hold the modifier key and scroll the wheel to zoom around the pointer")));
        bindings.RegisterHostInteraction(new HostInteractionDefinition(
            Pan,
            I18n.T("input.slice.pan.title", "Drag to Pan"),
            I18n.T("input.category.view", "View Navigation"),
            Context,
            12,
            ["LeftButton", "MiddleButton"],
            I18n.T("input.slice.pan.description", "Drag to pan the view; the middle button pans in any state")));

        bindings.RegisterHostInteraction(new HostInteractionDefinition(
            Crosshair,
            I18n.T("input.slice.crosshair.title", "Set Crosshair"),
            I18n.T("input.category.view", "View Navigation"),
            Context,
            14,
            ["RightButton"],
            I18n.T("input.slice.crosshair.description", "Click on a slice to set the crosshair position")));

        bindings.RegisterHostInteraction(new HostInteractionDefinition(
            PreviousSlice,
            I18n.T("input.slice.previous.title", "Previous Slice"),
            I18n.T("input.category.view", "View Navigation"),
            Context,
            15,
            ["PageUp"],
            I18n.T("input.slice.previous.description", "Press the key to switch to the previous slice in the current view")));

        bindings.RegisterHostInteraction(new HostInteractionDefinition(
            NextSlice,
            I18n.T("input.slice.next.title", "Next Slice"),
            I18n.T("input.category.view", "View Navigation"),
            Context,
            16,
            ["PageDown"],
            I18n.T("input.slice.next.description", "Press the key to switch to the next slice in the current view")));
    }

    public static IReadOnlyList<string> BuildHintLines(InputBindingService bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        var bindingsByAction = bindings.GetInteractionBindings(Context)
            .ToDictionary(info => info.ActionId, StringComparer.Ordinal);

        var hints = new (string Id, string Label)[]
        {
            (Step, I18n.T("input.slice.hint.step", "Slice")),
            (Zoom, I18n.T("input.slice.hint.zoom", "Zoom")),
            (Pan, I18n.T("input.slice.hint.pan", "Pan")),
            (Crosshair, I18n.T("input.slice.hint.crosshair", "Crosshair")),
            (PreviousSlice, I18n.T("input.slice.hint.previous", "Previous")),
            (NextSlice, I18n.T("input.slice.hint.next", "Next")),
        };

        var lines = new List<string>();
        foreach (var (id, label) in hints)
        {
            if (!bindingsByAction.TryGetValue(id, out var info))
                continue;
            var text = info.EffectiveGestures.Count == 0
                ? I18n.T("common.unbound", "Unbound")
                : string.Join(" / ", info.EffectiveGestures.Select(InputBindingService.FormatInteractionGesture));
            lines.Add($"{label}: {text}");
        }

        return lines;
    }
}
