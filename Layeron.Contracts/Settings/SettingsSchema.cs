using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using Layeron.Localization;

namespace Layeron.Contracts;

/// <summary>
/// Builds a <see cref="SettingsPageDescriptor"/> from a settings class: public read/write properties
/// are included in declaration order, customizable with <see cref="SettingAttribute"/>.
/// </summary>
public static class SettingsSchema
{
    public static SettingsPageDescriptor Describe<T>(
        string? id = null,
        string? title = null,
        string? description = null,
        string? category = null,
        int? order = null) where T : class =>
        Describe(typeof(T), id, title, description, category, order);

    public static SettingsPageDescriptor Describe(
        Type settingsType,
        string? id = null,
        string? title = null,
        string? description = null,
        string? category = null,
        int? order = null)
    {
        ArgumentNullException.ThrowIfNull(settingsType);
        if (!settingsType.IsClass || settingsType.IsAbstract)
        {
            throw new InvalidOperationException(
                $"Settings page type '{settingsType.FullName}' must be a concrete class.");
        }

        var page = settingsType.GetCustomAttribute<SettingsPageAttribute>(inherit: false);
        string resolvedId;
        if (id is not null)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("A settings page id cannot be empty.");
            resolvedId = id.Trim();
        }
        else
        {
            resolvedId = FirstNonEmpty(page?.Id)
                ?? throw new InvalidOperationException(
                    $"Settings page type '{settingsType.FullName}' needs a [SettingsPage] id or an explicit page id.");
        }

        var resolvedTitle = FirstNonEmpty(title, Localize(page?.Title)) ?? Humanize(settingsType.Name);
        var resolvedDescription = description ?? Localize(page?.Description);
        var resolvedCategory = FirstNonEmpty(category, Localize(page?.Category)) ?? Resolve("category.plugins", "Plugins");
        var resolvedOrder = order ?? page?.Order ?? 100;

        var fields = new List<(SettingFieldDescriptor Field, int Order, int Index)>();

        foreach (var property in settingsType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length != 0)
                continue;

            if (property.GetMethod is not { IsPublic: true } || property.SetMethod is not { IsPublic: true })
                continue;

            if (property.GetCustomAttribute<JsonIgnoreAttribute>() is not null)
                continue;

            var setting = property.GetCustomAttribute<SettingAttribute>(inherit: true);
            if (setting?.Ignore == true)
                continue;

            var field = DescribeField(settingsType, property, setting);
            fields.Add((field, setting?.Order ?? int.MaxValue, fields.Count));
        }

        var orderedFields = fields
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Index)
            .ToList();

        var groups = new List<(string? Title, List<SettingFieldDescriptor> Fields)>();
        var groupIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (field, _, _) in orderedFields)
        {
            var groupTitle = field.Group;
            var lookup = groupTitle ?? string.Empty;
            if (!groupIndex.TryGetValue(lookup, out var index))
            {
                index = groups.Count;
                groupIndex[lookup] = index;
                groups.Add((groupTitle, []));
            }

            groups[index].Fields.Add(field);
        }

        var groupDescriptors = groups
            .Select(group => new SettingGroupDescriptor(group.Title, group.Fields))
            .ToArray();

        return new SettingsPageDescriptor(
            resolvedId,
            resolvedTitle,
            resolvedDescription,
            resolvedCategory,
            resolvedOrder,
            groupDescriptors);
    }

    private static SettingFieldDescriptor DescribeField(
        Type settingsType,
        PropertyInfo property,
        SettingAttribute? setting)
    {
        var propertyType = property.PropertyType;
        var control = setting?.Control ?? SettingControl.Auto;
        var displayTitle = Localize(setting?.Title) ?? Humanize(property.Name);
        var group = Localize(setting?.Group);
        var unit = Localize(setting?.Unit);
        var description = Localize(setting?.Description);
        var format = FirstNonEmpty(setting?.Format);
        var placeholder = Localize(setting?.Placeholder);

        SettingFieldKind kind;
        Type valueType = propertyType;
        SettingControl resolvedControl = control;
        IReadOnlyList<SettingOptionDescriptor> options = [];

        if (propertyType == typeof(bool))
        {
            kind = SettingFieldKind.Boolean;
            resolvedControl = control switch
            {
                SettingControl.Auto or SettingControl.Toggle => SettingControl.Toggle,
                SettingControl.CheckBox => SettingControl.CheckBox,
                _ => throw Incompatible(settingsType, property, control, "bool properties support Toggle or CheckBox.")
            };
        }
        else if (propertyType.IsEnum)
        {
            if (control is not (SettingControl.Auto or SettingControl.RadioButtons or SettingControl.ColorSwatches))
            {
                throw Incompatible(
                    settingsType,
                    property,
                    control,
                    "enum properties support Auto, RadioButtons or ColorSwatches.");
            }

            if (propertyType.GetCustomAttribute<FlagsAttribute>() is not null)
            {
                throw new InvalidOperationException(
                    $"Setting '{settingsType.Name}.{property.Name}' is a flags enum; flags enums are not supported by the generated page.");
            }

            kind = SettingFieldKind.Enum;
            resolvedControl = control;
            options = BuildEnumOptions(propertyType);

            if (resolvedControl == SettingControl.ColorSwatches &&
                options.Any(option => string.IsNullOrWhiteSpace(option.SwatchLightHex)))
            {
                throw new InvalidOperationException(
                    $"Setting '{settingsType.Name}.{property.Name}' renders as ColorSwatches, so every enum member " +
                    "must declare [SettingSwatch(light, dark)].");
            }
        }
        else if (IsIntegerType(propertyType))
        {
            kind = SettingFieldKind.Integer;
            resolvedControl = ResolveNumericControl(settingsType, property, control);
        }
        else if (IsFloatType(propertyType))
        {
            kind = SettingFieldKind.Number;
            resolvedControl = ResolveNumericControl(settingsType, property, control);
        }
        else if (propertyType == typeof(string))
        {
            var secret = setting?.Secret == true;
            resolvedControl = ResolveTextControl(settingsType, property, control, secret);
            kind = resolvedControl == SettingControl.ColorPicker
                ? SettingFieldKind.Color
                : SettingFieldKind.Text;
        }
        else
        {
            throw new InvalidOperationException(
                $"Setting '{settingsType.Name}.{property.Name}' has unsupported type '{propertyType.Name}'. " +
                "Supported types: bool, integer/floating types (except ulong), enum, string.");
        }

        var minimum = ToNullable(setting?.Minimum);
        var maximum = ToNullable(setting?.Maximum);
        var step = ToNullable(setting?.Step);

        if (step is <= 0)
        {
            throw new InvalidOperationException(
                $"Setting '{settingsType.Name}.{property.Name}' has a Step that must be greater than zero.");
        }

        if (minimum is not null && maximum is not null && minimum > maximum)
        {
            throw new InvalidOperationException(
                $"Setting '{settingsType.Name}.{property.Name}' has Minimum greater than Maximum.");
        }

        if (resolvedControl == SettingControl.Slider)
        {
            minimum ??= 0;
            maximum ??= 100;
            if (minimum >= maximum)
            {
                throw new InvalidOperationException(
                    $"Setting '{settingsType.Name}.{property.Name}' renders as a Slider and needs Minimum < Maximum.");
            }
            step ??= kind == SettingFieldKind.Integer ? 1 : (maximum - minimum) / 100d;
        }

        return new SettingFieldDescriptor(
            property.Name,
            displayTitle,
            description,
            group,
            unit,
            kind,
            resolvedControl,
            valueType,
            options,
            minimum,
            maximum,
            step,
            format,
            placeholder,
            setting?.Secret == true && resolvedControl == SettingControl.PasswordBox);
    }

    private static SettingControl ResolveNumericControl(Type settingsType, PropertyInfo property, SettingControl control) =>
        control switch
        {
            SettingControl.Auto or SettingControl.Numeric => SettingControl.Numeric,
            SettingControl.Slider => SettingControl.Slider,
            _ => throw Incompatible(settingsType, property, control, "numeric properties support Numeric or Slider.")
        };

    private static SettingControl ResolveTextControl(
        Type settingsType,
        PropertyInfo property,
        SettingControl control,
        bool secret)
    {
        if (secret && control is not (SettingControl.Auto or SettingControl.TextBox or SettingControl.PasswordBox))
        {
            throw Incompatible(settingsType, property, control, "Secret string properties must use PasswordBox.");
        }

        var resolved = control switch
        {
            SettingControl.Auto => secret ? SettingControl.PasswordBox : SettingControl.TextBox,
            SettingControl.TextBox => secret ? SettingControl.PasswordBox : SettingControl.TextBox,
            SettingControl.PasswordBox or SettingControl.MultiLineTextBox or SettingControl.Path or SettingControl.ColorPicker => control,
            _ => throw Incompatible(
                settingsType,
                property,
                control,
                "string properties support TextBox, PasswordBox, MultiLineTextBox, Path or ColorPicker.")
        };

        return resolved;
    }

    private static IReadOnlyList<SettingOptionDescriptor> BuildEnumOptions(Type enumType)
    {
        var values = Enum.GetValues(enumType);
        var options = new List<SettingOptionDescriptor>(values.Length);
        foreach (var value in values)
        {
            var name = value?.ToString() ?? string.Empty;
            var field = enumType.GetField(name, BindingFlags.Public | BindingFlags.Static);
            var option = field?.GetCustomAttribute<SettingOptionAttribute>(inherit: false);
            var label = field?.GetCustomAttribute<DescriptionAttribute>(inherit: false)?.Description;
            var swatch = field?.GetCustomAttribute<SettingSwatchAttribute>(inherit: false);
            options.Add(new SettingOptionDescriptor(
                value!,
                option is not null
                    ? Localize(option.Text) ?? option.Text.FirstOrDefault() ?? name
                    : FirstNonEmpty(label) ?? name,
                FirstNonEmpty(swatch?.Light),
                FirstNonEmpty(swatch?.Dark)));
        }

        return options;
    }

    private static bool IsIntegerType(Type type) =>
        type == typeof(sbyte) || type == typeof(byte) ||
        type == typeof(short) || type == typeof(ushort) ||
        type == typeof(int) || type == typeof(uint) ||
        type == typeof(long);

    private static bool IsFloatType(Type type) =>
        type == typeof(float) || type == typeof(double) || type == typeof(decimal);

    private static double? ToNullable(double? value) =>
        value is { } number && !double.IsNaN(number) ? number : null;

    private static string? Localize(string[]? values)
    {
        if (LocalizedText.TryParse(values, out var key, out var english))
            return Resolve(key, english);

        if (values is { Length: 1 } && !string.IsNullOrWhiteSpace(values[0]))
            return values[0].Trim();

        return null;
    }

    private static string Resolve(string key, string english) =>
        I18n.TryGet(key, out var translated) ? translated : english;

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }

    private static InvalidOperationException Incompatible(
        Type settingsType,
        PropertyInfo property,
        SettingControl control,
        string detail) =>
        new($"Setting '{settingsType.Name}.{property.Name}' cannot use Control = {control}. {detail}");

    private static string Humanize(string name)
    {
        if (string.IsNullOrEmpty(name))
            return name;

        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c == '_' || c == '-')
            {
                if (builder.Length > 0 && builder[^1] != ' ')
                    builder.Append(' ');
                continue;
            }

            if (i > 0 && char.IsUpper(c) &&
                (char.IsLower(name[i - 1]) ||
                 (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1]))))
            {
                if (builder.Length > 0 && builder[^1] != ' ')
                    builder.Append(' ');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }
}
