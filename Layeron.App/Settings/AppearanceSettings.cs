using Layeron.Contracts;

namespace Layeron.App.Settings;

public enum AppearanceMode
{
    [SettingOption("app.theme.mode.system", "Follow system")]
    System,

    [SettingOption("app.theme.mode.light", "Light")]
    Light,

    [SettingOption("app.theme.mode.dark", "Dark")]
    Dark,
}

public enum AppearanceAccent
{
    [SettingOption("app.theme.accent.blue", "Blue")]
    [SettingSwatch("#337AFF", "#3E8DFF")]
    Blue,

    [SettingOption("app.theme.accent.purple", "Purple")]
    [SettingSwatch("#8F54DB", "#9E65E8")]
    Purple,

    [SettingOption("app.theme.accent.pink", "Pink")]
    [SettingSwatch("#EC5AA1", "#F470AE")]
    Pink,

    [SettingOption("app.theme.accent.red", "Red")]
    [SettingSwatch("#EC5C56", "#F46E68")]
    Red,

    [SettingOption("app.theme.accent.orange", "Orange")]
    [SettingSwatch("#F08C38", "#F89C4A")]
    Orange,

    [SettingOption("app.theme.accent.yellow", "Yellow")]
    [SettingSwatch("#FFC94C", "#FAD65A")]
    Yellow,

    [SettingOption("app.theme.accent.green", "Green")]
    [SettingSwatch("#84C04F", "#96CC62")]
    Green,

    [SettingOption("app.theme.accent.mint", "Mint")]
    [SettingSwatch("#00C7BE", "#66D4CF")]
    Mint,

    [SettingOption("app.theme.accent.gray", "Gray")]
    [SettingSwatch("#969696", "#A5A5A5")]
    Gray,
}

/// <summary>Built-in appearance settings; this class is the first consumer of the generated page pipeline.</summary>
[SettingsPage(
    "appearance",
    Title = ["settings.appearance.title", "Appearance"],
    Description =
    [
        "settings.appearance.description",
        "Customize Layeron's theme mode and accent color. Changes apply immediately and are saved automatically.",
    ],
    Category = ["category.general", "General"],
    Order = 0)]
public sealed class AppearanceSettings
{
    [Setting(
        Title = ["settings.appearance.mode.title", "Theme Mode"],
        Description =
        [
            "settings.appearance.mode.description",
            "Follow the system appearance, or force the light or dark theme.",
        ],
        Order = 0,
        Control = SettingControl.RadioButtons)]
    public AppearanceMode Mode { get; set; } = AppearanceMode.System;

    [Setting(
        Title = ["settings.appearance.accent.title", "Accent Color"],
        Description =
        [
            "settings.appearance.accent.description",
            "Primary accent color used for controls, selection, and focus.",
        ],
        Order = 1,
        Control = SettingControl.ColorSwatches)]
    public AppearanceAccent Accent { get; set; } = AppearanceAccent.Blue;
}
