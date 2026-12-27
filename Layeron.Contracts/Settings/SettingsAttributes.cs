namespace Layeron.Contracts;

/// <summary>
/// Marks a class as a settings page definition. The page id is local to the owner: the host scopes
/// built-in pages with <c>app.</c> and plugin pages with <c>plugin.&lt;pluginId&gt;.</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class SettingsPageAttribute(string id) : Attribute
{
    /// <summary>Owner-local page id, also used as the default JSON section suffix.</summary>
    public string Id { get; } = id;

    /// <summary>
    /// Display title; defaults to the class name when omitted. Use a one-dimensional string array:
    /// <c>["key", "English text"]</c> for localization, or <c>["Literal text"]</c> for plain text.
    /// </summary>
    public string[]? Title { get; set; }

    /// <summary>
    /// Optional page description shown under the title: <c>["key", "English"]</c> or <c>["Literal"]</c>.
    /// </summary>
    public string[]? Description { get; set; }

    /// <summary>
    /// Navigation category; defaults to the localized Plugins category for plugin-registered pages.
    /// Use <c>["key", "English"]</c> or <c>["Literal"]</c>.
    /// </summary>
    public string[]? Category { get; set; }

    /// <summary>Sort key; smaller values appear first inside a category.</summary>
    public int Order { get; set; } = 100;
}

/// <summary>Preferred editor for a generated setting field.</summary>
public enum SettingControl
{
    /// <summary>Choose the default editor for the property type.</summary>
    Auto = 0,

    /// <summary>Boolean toggle switch.</summary>
    Toggle,

    /// <summary>Boolean check box.</summary>
    CheckBox,

    /// <summary>Numeric up/down box.</summary>
    Numeric,

    /// <summary>Numeric slider (requires a bounded range; unbounded fields fall back to 0..100).</summary>
    Slider,

    /// <summary>Single-line text box.</summary>
    TextBox,

    /// <summary>Password text box.</summary>
    PasswordBox,

    /// <summary>Multi-line text box.</summary>
    MultiLineTextBox,

    /// <summary>Path text box.</summary>
    Path,

    /// <summary>Color picker editing a <c>#RRGGBB</c> / <c>#AARRGGBB</c> string.</summary>
    ColorPicker,

    /// <summary>Horizontal row of radio buttons, one per enum option.</summary>
    RadioButtons,

    /// <summary>
    /// Horizontal row of round color swatches, one per enum option. Every enum member must carry a
    /// <see cref="SettingSwatchAttribute"/> so the renderer knows its light/dark color.
    /// </summary>
    ColorSwatches,
}

/// <summary>
/// Customizes a single public read/write property of a <see cref="SettingsPageAttribute"/> class.
/// Properties without this attribute are included automatically in declaration order.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class SettingAttribute : Attribute
{
    /// <summary>
    /// Display label; defaults to a humanized property name.
    /// Use <c>["key", "English text"]</c> for localization or <c>["Literal text"]</c>.
    /// </summary>
    public string[]? Title { get; set; }

    /// <summary>
    /// Optional helper text displayed under the label: <c>["key", "English"]</c> or <c>["Literal"]</c>.
    /// </summary>
    public string[]? Description { get; set; }

    /// <summary>
    /// Optional visual group heading within the page: <c>["key", "English"]</c> or <c>["Literal"]</c>.
    /// </summary>
    public string[]? Group { get; set; }

    /// <summary>Sort key inside the page; smaller values appear first.</summary>
    public int Order { get; set; } = int.MaxValue;

    /// <summary>Preferred editor; defaults to the editor for the property type.</summary>
    public SettingControl Control { get; set; } = SettingControl.Auto;

    /// <summary>Minimum value for numeric editors; NaN means unset.</summary>
    public double Minimum { get; set; } = double.NaN;

    /// <summary>Maximum value for numeric editors; NaN means unset.</summary>
    public double Maximum { get; set; } = double.NaN;

    /// <summary>Step for numeric editors; NaN means unset.</summary>
    public double Step { get; set; } = double.NaN;

    /// <summary>Optional numeric format string.</summary>
    public string? Format { get; set; }

    /// <summary>
    /// Optional text box placeholder: <c>["key", "English"]</c> or <c>["Literal"]</c>.
    /// </summary>
    public string[]? Placeholder { get; set; }

    /// <summary>
    /// Optional unit suffix appended to the label: <c>["key", "English"]</c> or <c>["Literal"]</c>.
    /// </summary>
    public string[]? Unit { get; set; }

    /// <summary>Excludes the property from the generated page.</summary>
    public bool Ignore { get; set; }

    /// <summary>Marks a string property as a secret (rendered with a password box).</summary>
    public bool Secret { get; set; }
}

/// <summary>
/// Declares an enum member's display label. With <c>params string[]</c>, callers pass either one
/// literal string or a two-element <c>(key, english)</c> pair.
/// </summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class SettingOptionAttribute(params string[] text) : Attribute
{
    public string[] Text { get; } = text;
}

/// <summary>
/// Declares the light/dark swatch colors of an enum member. Used by
/// <see cref="SettingControl.ColorSwatches"/> fields; colors are <c>#RRGGBB</c> or <c>#AARRGGBB</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class SettingSwatchAttribute(string light, string? dark = null) : Attribute
{
    public string Light { get; } = light;

    public string? Dark { get; } = dark ?? light;
}
