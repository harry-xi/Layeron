using System.ComponentModel;
using System.Text.Json.Serialization;
using Layeron.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.Contracts.Test;

public enum SchemaDemoMode
{
    [System.ComponentModel.Description("自动")]
    Auto,

    [System.ComponentModel.Description("手动")]
    Manual,
}

public enum SchemaSwatchMode
{
    [System.ComponentModel.Description("第一色")]
    [SettingSwatch("#112233", "#445566")]
    First,

    [System.ComponentModel.Description("第二色")]
    [SettingSwatch("#778899", "#AABBCC")]
    Second,
}

[SettingsPage("demo", Title = ["演示"], Description = ["演示说明"], Category = ["测试"], Order = 7)]
public sealed class SchemaDemoSettings
{
    [Setting(Order = 2, Title = ["启用"], Description = ["启用说明"])]
    public bool Enabled { get; set; } = true;

    public string Name { get; set; } = "x";

    [Setting(Order = 1, Group = ["数值"], Minimum = 0, Maximum = 10, Step = 2)]
    public int Count { get; set; } = 3;

    public SchemaDemoMode Mode { get; set; } = SchemaDemoMode.Auto;

    [Setting(Control = SettingControl.Slider, Minimum = 0, Maximum = 1, Step = 0.1, Unit = ["mm"])]
    public double Level { get; set; } = 0.5;

    [Setting(Control = SettingControl.RadioButtons)]
    public SchemaDemoMode RadioMode { get; set; } = SchemaDemoMode.Manual;

    [Setting(Control = SettingControl.ColorSwatches)]
    public SchemaSwatchMode Color { get; set; } = SchemaSwatchMode.First;

    [Setting(Ignore = true)]
    public string Hidden { get; set; } = "";

    public string ReadOnly => "r";

    [JsonIgnore]
    public int IgnoredByJson { get; set; }
}

public sealed class SchemaUnsupportedSettings
{
    public List<int> Items { get; set; } = [];
}

public enum SchemaNoSwatch
{
    One,
    Two,
}

public sealed class SchemaMissingSwatchSettings
{
    [Setting(Control = SettingControl.ColorSwatches)]
    public SchemaNoSwatch Value { get; set; }
}

public sealed class SchemaBadControlSettings
{
    [Setting(Control = SettingControl.Slider)]
    public string Text { get; set; } = "";
}

public sealed class SchemaFlagsSettings
{
    [Flags]
    public enum Flags
    {
        None = 0,
        A = 1,
        B = 2,
    }

    public Flags Value { get; set; }
}

[TestClass]
public sealed class SettingsSchemaTests
{
    [TestMethod]
    public void Describes_page_groups_order_options_and_controls()
    {
        var descriptor = SettingsSchema.Describe<SchemaDemoSettings>();

        Assert.AreEqual("demo", descriptor.Id);
        Assert.AreEqual("演示", descriptor.Title);
        Assert.AreEqual("演示说明", descriptor.Description);
        Assert.AreEqual("测试", descriptor.Category);
        Assert.AreEqual(7, descriptor.Order);
        Assert.AreEqual(2, descriptor.Groups.Count);

        var numeric = descriptor.Groups[0];
        Assert.AreEqual("数值", numeric.Title);
        Assert.AreEqual(1, numeric.Fields.Count);
        var count = numeric.Fields[0];
        Assert.AreEqual(nameof(SchemaDemoSettings.Count), count.PropertyName);
        Assert.AreEqual(SettingFieldKind.Integer, count.Kind);
        Assert.AreEqual(SettingControl.Numeric, count.Control);
        Assert.AreEqual(0, count.Minimum);
        Assert.AreEqual(10, count.Maximum);
        Assert.AreEqual(2, count.Step);

        var general = descriptor.Groups[1];
        Assert.IsNull(general.Title);
        CollectionAssert.AreEqual(
            new[]
            {
                nameof(SchemaDemoSettings.Enabled),
                nameof(SchemaDemoSettings.Name),
                nameof(SchemaDemoSettings.Mode),
                nameof(SchemaDemoSettings.Level),
                nameof(SchemaDemoSettings.RadioMode),
                nameof(SchemaDemoSettings.Color),
            },
            general.Fields.Select(field => field.PropertyName).ToArray());

        var enabled = general.Fields[0];
        Assert.AreEqual("启用", enabled.Title);
        Assert.AreEqual("启用说明", enabled.Description);
        Assert.AreEqual(SettingFieldKind.Boolean, enabled.Kind);
        Assert.AreEqual(SettingControl.Toggle, enabled.Control);

        var name = general.Fields[1];
        Assert.AreEqual("Name", name.Title);
        Assert.AreEqual(SettingFieldKind.Text, name.Kind);
        Assert.AreEqual(SettingControl.TextBox, name.Control);

        var mode = general.Fields[2];
        Assert.AreEqual(SettingFieldKind.Enum, mode.Kind);
        Assert.AreEqual(SettingControl.Auto, mode.Control);
        CollectionAssert.AreEqual(new[] { "自动", "手动" }, mode.Options.Select(option => option.Label).ToArray());
        Assert.AreEqual(SchemaDemoMode.Manual, mode.Options[1].Value);

        var level = general.Fields[3];
        Assert.AreEqual("Level (mm)", $"{level.Title} ({level.Unit})");
        Assert.AreEqual(SettingFieldKind.Number, level.Kind);
        Assert.AreEqual(SettingControl.Slider, level.Control);
        Assert.AreEqual(0.1, level.Step);

        var radio = general.Fields[4];
        Assert.AreEqual(SettingControl.RadioButtons, radio.Control);
        Assert.AreEqual(2, radio.Options.Count);

        var color = general.Fields[5];
        Assert.AreEqual(SettingFieldKind.Enum, color.Kind);
        Assert.AreEqual(SettingControl.ColorSwatches, color.Control);
        CollectionAssert.AreEqual(new[] { "第一色", "第二色" }, color.Options.Select(option => option.Label).ToArray());
        Assert.AreEqual("#112233", color.Options[0].SwatchLightHex);
        Assert.AreEqual("#445566", color.Options[0].SwatchDarkHex);
        Assert.AreEqual("#778899", color.Options[1].SwatchLightHex);
        Assert.AreEqual("#AABBCC", color.Options[1].SwatchDarkHex);
    }

    [TestMethod]
    public void Explicit_id_and_title_fallback_work_without_page_attribute()
    {
        var descriptor = SettingsSchema.Describe(typeof(SchemaSimpleSettings), id: "custom");

        Assert.AreEqual("custom", descriptor.Id);
        Assert.AreEqual("Schema Simple Settings", descriptor.Title);
        Assert.AreEqual("Plugins", descriptor.Category);
        Assert.AreEqual(100, descriptor.Order);
        Assert.AreEqual(1, descriptor.Groups.Count);
        Assert.AreEqual(SettingFieldKind.Integer, descriptor.Groups[0].Fields[0].Kind);
    }

    [TestMethod]
    public void Unsupported_or_misconfigured_fields_throw_clear_errors()
    {
        Assert.Throws<InvalidOperationException>(() =>
            SettingsSchema.Describe(typeof(SchemaUnsupportedSettings), id: "bad"));
        Assert.Throws<InvalidOperationException>(() =>
            SettingsSchema.Describe(typeof(SchemaMissingSwatchSettings), id: "bad"));
        Assert.Throws<InvalidOperationException>(() =>
            SettingsSchema.Describe(typeof(SchemaBadControlSettings), id: "bad"));
        Assert.Throws<InvalidOperationException>(() =>
            SettingsSchema.Describe(typeof(SchemaFlagsSettings), id: "bad"));
        Assert.Throws<InvalidOperationException>(() =>
            SettingsSchema.Describe(typeof(SchemaDemoSettings), id: "  "));
    }

    [TestMethod]
    public void Runs_on_custom_controls_and_humanizes_names()
    {
        var descriptor = SettingsSchema.Describe(typeof(SchemaHumanizeSettings), id: "human");

        Assert.AreEqual("Enable Cache", descriptor.Groups[0].Fields[0].Title);
        Assert.AreEqual(SettingControl.CheckBox, descriptor.Groups[0].Fields[1].Control);
        Assert.AreEqual(SettingControl.PasswordBox, descriptor.Groups[0].Fields[2].Control);
        Assert.IsTrue(descriptor.Groups[0].Fields[2].IsSecret);
        Assert.AreEqual(SettingControl.ColorPicker, descriptor.Groups[0].Fields[3].Control);
        Assert.AreEqual(SettingFieldKind.Color, descriptor.Groups[0].Fields[3].Kind);
    }
}

public sealed class SchemaSimpleSettings
{
    public int Value { get; set; }
}

public sealed class SchemaHumanizeSettings
{
    public bool EnableCache { get; set; }

    [Setting(Control = SettingControl.CheckBox)]
    public bool AnotherOption { get; set; }

    [Setting(Secret = true)]
    public string ApiKey { get; set; } = "";

    [Setting(Control = SettingControl.ColorPicker)]
    public string AccentHex { get; set; } = "#337AFF";
}
