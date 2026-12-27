using Layeron.Contracts;

namespace Layeron.App.Settings;

/// <summary>Built-in slice view display options, generated through the settings schema pipeline.</summary>
[SettingsPage(
    "view",
    Title = ["settings.view.title", "View"],
    Description =
    [
        "settings.view.description",
        "Display options for slice views. Changes apply immediately and are saved automatically.",
    ],
    Category = ["category.general", "General"],
    Order = 1)]
public sealed class ViewSettings
{
    [Setting(
        Title = ["settings.view.smooth.title", "Smooth Interpolation"],
        Description =
        [
            "settings.view.smooth.description",
            "When enabled, zooming uses smooth interpolation; when disabled, nearest-neighbor sampling shows crisp original pixels.",
        ],
        Order = 0)]
    public bool SmoothInterpolation { get; set; } = true;

    [Setting(
        Title = ["settings.view.mappingCurve.title", "Mapping Curve"],
        Description =
        [
            "settings.view.mappingCurve.description",
            "When enabled, slice views apply the grayscale mapping curve; when disabled, voxel values map linearly.",
        ],
        Order = 1)]
    public bool MappingCurveEnabled { get; set; } = true;

    [Setting(
        Title = ["settings.view.physicalScale.title", "Physical Scale"],
        Description =
        [
            "settings.view.physicalScale.description",
            "When enabled, slice views use voxel spacing to preserve physical proportions; when disabled, pixels are shown isometrically.",
        ],
        Order = 2)]
    public bool PhysicalScaleEnabled { get; set; } = true;
}
