using System.Globalization;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.Contracts;
using Layeron.Localization;

namespace Layeron.App.Settings;

/// <summary>
/// Renders a generated settings page from its schema. It owns only host controls and a single
/// subscription to the section; disposing the view detaches the subscription and disposes the root.
/// </summary>
public sealed class GeneratedSettingsPageView : IDisposable
{
    private readonly ISettingsSection _section;
    private readonly SettingsPageDescriptor _descriptor;
    private readonly Action<string>? _warn;
    private readonly List<Action> _syncActions = [];
    private readonly ScrollViewer _root;
    private bool _disposed;

    public GeneratedSettingsPageView(GeneratedSettingsPage page, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(page);
        _section = page.Section ?? throw new ArgumentException("The generated page has no section.", nameof(page));
        _descriptor = page.Descriptor ?? throw new ArgumentException("The generated page has no descriptor.", nameof(page));
        _warn = warn;

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 4, 8, 16),
        };

        var wroteAnyGroup = false;
        foreach (var group in _descriptor.Groups)
        {
            if (!string.IsNullOrWhiteSpace(group.Title))
            {
                stack.Add(new TextBlock
                {
                    Text = group.Title,
                    FontSize = 13,
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(0, wroteAnyGroup ? 16 : 4, 0, 6),
                });
                wroteAnyGroup = true;
            }

            foreach (var field in group.Fields)
                stack.Add(BuildFieldRow(field));
        }

        if (_descriptor.Groups.All(group => group.Fields.Count == 0))
        {
            stack.Add(new TextBlock
            {
                Text = I18n.T("settings.generated.empty", "This page has no configurable items."),
                FontSize = 12,
                Margin = new Thickness(0, 8, 0, 8),
            });
        }

        _root = new ScrollViewer
        {
            VerticalScroll = ScrollMode.Auto,
            HorizontalScroll = ScrollMode.Disabled,
            Padding = new Thickness(0),
            Content = stack,
        };

        _section.Changed += OnSectionChanged;
    }

    public UIElement Root => _root;

    private Grid BuildFieldRow(SettingFieldDescriptor field)
    {
        var row = new Grid
        {
            Margin = new Thickness(0, 6, 0, 6),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Pixels(250) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });

        var labels = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var title = string.IsNullOrWhiteSpace(field.Unit) ? field.Title : $"{field.Title} ({field.Unit})";
        labels.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        });

        if (!string.IsNullOrWhiteSpace(field.Description))
        {
            var description = new TextBlock
            {
                Text = field.Description,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            };
            description.WithTheme((theme, text) =>
                text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.35));
            labels.Add(description);
        }

        row.Add(labels);

        var (control, sync) = CreateControl(field);
        Grid.SetColumn(control, 1);
        control.VerticalAlignment = VerticalAlignment.Center;
        row.Add(control);
        _syncActions.Add(sync);
        sync();
        return row;
    }

    private (FrameworkElement Control, Action Sync) CreateControl(SettingFieldDescriptor field)
    {
        return field.Kind switch
        {
            SettingFieldKind.Boolean => CreateBoolean(field),
            SettingFieldKind.Integer or SettingFieldKind.Number => CreateNumeric(field),
            SettingFieldKind.Enum => CreateEnum(field),
            SettingFieldKind.Color => CreateColor(field),
            _ => CreateText(field),
        };
    }

    private (FrameworkElement, Action) CreateBoolean(SettingFieldDescriptor field)
    {
        var syncing = false;
        if (field.Control == SettingControl.CheckBox)
        {
            var checkBox = new CheckBox
            {
                IsChecked = false,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            checkBox.CheckedChanged += value =>
            {
                if (syncing)
                    return;
                SetFieldValue(field, value == true);
            };

            void SyncCheckBox()
            {
                var current = _section.GetValue(field.PropertyName) is bool value && value;
                if ((checkBox.IsChecked == true) == current)
                    return;

                syncing = true;
                checkBox.IsChecked = current;
                syncing = false;
            }

            return (checkBox, SyncCheckBox);
        }

        var toggle = new ToggleSwitch
        {
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        toggle.CheckedChanged += value =>
        {
            if (syncing)
                return;
            SetFieldValue(field, value);
        };

        void Sync()
        {
            var current = _section.GetValue(field.PropertyName) is bool value && value;
            if (toggle.IsChecked == current)
                return;

            syncing = true;
            toggle.IsChecked = current;
            syncing = false;
        }

        return (toggle, Sync);
    }

    private (FrameworkElement, Action) CreateNumeric(SettingFieldDescriptor field)
    {
        var isInteger = field.Kind == SettingFieldKind.Integer;
        var (minimum, maximum) = ResolveRange(field);
        var step = field.Step ?? (isInteger ? 1d : Math.Max((maximum - minimum) / 100d, 1e-6));
        var format = field.Format ?? (isInteger ? "0" : "0.###");

        if (field.Control == SettingControl.Slider)
        {
            var syncing = false;
            var slider = new Slider
            {
                Minimum = minimum,
                Maximum = maximum,
                SmallChange = step,
                LargeChange = Math.Max(step, (maximum - minimum) / 10d),
                Width = 240,
            };
            var valueText = new TextBlock
            {
                FontSize = 12,
                Width = 68,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            panel.Add(slider);
            panel.Add(valueText);

            void UpdateText(double value) =>
                valueText.Text = value.ToString(format, CultureInfo.InvariantCulture);

            slider.ValueChanged += value =>
            {
                if (syncing)
                    return;
                UpdateText(value);
                SetFieldValue(field, ConvertNumeric(value, field.ValueType, isInteger));
            };

            void Sync()
            {
                var current = ReadNumeric(field);
                syncing = true;
                slider.Value = Math.Clamp(current, minimum, maximum);
                syncing = false;
                UpdateText(slider.Value);
            }

            return (panel, Sync);
        }

        {
            var syncing = false;
            var box = new NumericUpDown
            {
                IsInteger = isInteger,
                Minimum = minimum,
                Maximum = maximum,
                SmallChange = step,
                LargeChange = step,
                Format = format,
                Width = 180,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            box.ValueChanged += value =>
            {
                if (syncing)
                    return;
                SetFieldValue(field, ConvertNumeric(value, field.ValueType, isInteger));
            };

            void Sync()
            {
                var current = ReadNumeric(field);
                var clamped = Math.Clamp(current, minimum, maximum);
                if (Math.Abs(box.Value - clamped) < double.Epsilon)
                    return;

                syncing = true;
                box.Value = clamped;
                syncing = false;
            }

            return (box, Sync);
        }
    }

    private (FrameworkElement, Action) CreateEnum(SettingFieldDescriptor field)
    {
        if (field.Control == SettingControl.RadioButtons)
            return CreateRadioButtons(field);
        if (field.Control == SettingControl.ColorSwatches)
            return CreateSwatches(field);

        var syncing = false;
        var labels = field.Options.Select(option => option.Label).ToArray();
        var combo = new ComboBox
        {
            ItemsSource = ItemsView.Create(labels),
            Width = 240,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        combo.SelectionChanged += _ =>
        {
            if (syncing)
                return;

            var index = combo.SelectedIndex;
            if (index >= 0 && index < field.Options.Count)
                SetFieldValue(field, field.Options[index].Value);
        };

        void Sync()
        {
            var current = _section.GetValue(field.PropertyName);
            var index = -1;
            for (var i = 0; i < field.Options.Count; i++)
            {
                if (Equals(field.Options[i].Value, current))
                {
                    index = i;
                    break;
                }
            }

            if (combo.SelectedIndex == index)
                return;

            syncing = true;
            combo.SelectedIndex = index;
            syncing = false;
        }

        return (combo, Sync);
    }

    private (FrameworkElement, Action) CreateRadioButtons(SettingFieldDescriptor field)
    {
        var syncing = false;
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 18,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var radios = new List<(RadioButton Radio, SettingOptionDescriptor Option)>();
        var groupName = $"setting-{_section.Key}-{field.PropertyName}";

        foreach (var option in field.Options)
        {
            var captured = option;
            var radio = new RadioButton
            {
                GroupName = groupName,
                Content = new TextBlock { Text = option.Label },
                VerticalAlignment = VerticalAlignment.Center,
            };
            radio.CheckedChanged += value =>
            {
                if (syncing || !value)
                    return;
                SetFieldValue(field, captured.Value);
            };
            radios.Add((radio, option));
            panel.Add(radio);
        }

        void Sync()
        {
            var current = _section.GetValue(field.PropertyName);
            syncing = true;
            foreach (var (radio, option) in radios)
                radio.IsChecked = Equals(option.Value, current);
            syncing = false;
        }

        return (panel, Sync);
    }

    private (FrameworkElement, Action) CreateSwatches(SettingFieldDescriptor field)
    {
        var syncing = false;
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var swatches = new List<(SettingOptionDescriptor Option, Action<bool> SetSelected)>();

        foreach (var option in field.Options)
        {
            var captured = option;
            var swatch = new Button
            {
                Width = 22,
                Height = 22,
                MinHeight = 22,
                CornerRadius = 11,
                BorderThickness = 0,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            swatch.WithTheme((theme, button) =>
                button.Background = ParseSwatchColor(captured, theme.IsDark));
            swatch.ToolTip(captured.Label);
            swatch.Click += () =>
            {
                if (syncing)
                    return;
                SetFieldValue(field, captured.Value);
            };

            // Keep the ring's thickness constant and only swap its brush: changing BorderThickness
            // between 0 and 2 alters the border's content box and makes the selected swatch appear
            // a pixel or two off-center relative to its unselected neighbours.
            var selected = false;
            Theme? currentTheme = null;
            var ring = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = 16,
                BorderThickness = 2,
                BorderBrush = Color.Transparent,
                Padding = new Thickness(3),
                Child = swatch,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            void ApplyRing() =>
                ring.BorderBrush = selected && currentTheme is { } theme
                    ? theme.Palette.WindowText
                    : Color.Transparent;
            ring.WithTheme((theme, _) =>
            {
                currentTheme = theme;
                ApplyRing();
            });

            swatches.Add((option, isSelected =>
            {
                selected = isSelected;
                ApplyRing();
            }));
            panel.Add(ring);
        }

        void Sync()
        {
            var current = _section.GetValue(field.PropertyName);
            foreach (var (option, setSelected) in swatches)
                setSelected(Equals(option.Value, current));
        }

        return (panel, Sync);
    }

    private (FrameworkElement, Action) CreateColor(SettingFieldDescriptor field)
    {
        var syncing = false;
        var picker = new ColorPicker
        {
            Width = 180,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        picker.SelectedColorChanged += color =>
        {
            if (syncing)
                return;
            SetFieldValue(field, FormatColor(color));
        };

        void Sync()
        {
            if (!TryParseColor(_section.GetValue(field.PropertyName) as string, out var color))
                color = Color.FromRgb(255, 255, 255);
            if (picker.SelectedColor == color)
                return;

            syncing = true;
            picker.SelectedColor = color;
            syncing = false;
        }

        return (picker, Sync);
    }

    private (FrameworkElement, Action) CreateText(SettingFieldDescriptor field)
    {
        var syncing = false;
        var initial = _section.GetValue(field.PropertyName) as string ?? string.Empty;

        if (field.Control == SettingControl.PasswordBox)
        {
            var box = new PasswordBox
            {
                Password = initial,
                Placeholder = field.Placeholder ?? string.Empty,
            };
            box.PasswordChanged += () =>
            {
                if (syncing)
                    return;
                SetFieldValue(field, box.Password);
            };

            void SyncPassword()
            {
                var current = _section.GetValue(field.PropertyName) as string ?? string.Empty;
                if (box.Password == current)
                    return;
                syncing = true;
                box.Password = current;
                syncing = false;
            }

            return (box, SyncPassword);
        }

        if (field.Control == SettingControl.MultiLineTextBox)
        {
            var box = new MultiLineTextBox
            {
                Text = initial,
                Placeholder = field.Placeholder ?? string.Empty,
                Wrap = true,
                Height = 96,
            };
            box.TextChanged += text =>
            {
                if (syncing)
                    return;
                SetFieldValue(field, text);
            };

            void SyncMultiLine()
            {
                var current = _section.GetValue(field.PropertyName) as string ?? string.Empty;
                if (box.Text == current)
                    return;
                syncing = true;
                box.Text = current;
                syncing = false;
            }

            return (box, SyncMultiLine);
        }

        {
            var placeholder = field.Placeholder ??
                (field.Control == SettingControl.Path
                    ? I18n.T("settings.generated.pathPlaceholder", "Path")
                    : string.Empty);
            var box = new TextBox
            {
                Text = initial,
                Placeholder = placeholder,
            };
            box.TextChanged += text =>
            {
                if (syncing)
                    return;
                SetFieldValue(field, text);
            };

            void SyncText()
            {
                var current = _section.GetValue(field.PropertyName) as string ?? string.Empty;
                if (box.Text == current)
                    return;
                syncing = true;
                box.Text = current;
                syncing = false;
            }

            return (box, SyncText);
        }
    }

    private double ReadNumeric(SettingFieldDescriptor field)
    {
        try
        {
            var raw = _section.GetValue(field.PropertyName);
            return raw is null ? 0d : Convert.ToDouble(raw, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            _warn?.Invoke($"Could not read setting '{_section.Key}.{field.PropertyName}': {ex.Message}");
            return 0d;
        }
    }

    private void SetFieldValue(SettingFieldDescriptor field, object? value)
    {
        if (_disposed)
            return;

        try
        {
            _section.SetValue(field.PropertyName, value);
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"Could not update setting '{_section.Key}.{field.PropertyName}': {ex.Message}");
        }
    }

    private void OnSectionChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        foreach (var sync in _syncActions)
        {
            try
            {
                sync();
            }
            catch (Exception ex)
            {
                _warn?.Invoke($"Could not refresh setting page '{_section.Key}': {ex.Message}");
            }
        }
    }

    private static (double Minimum, double Maximum) ResolveRange(SettingFieldDescriptor field)
    {
        var (typeMin, typeMax) = field.ValueType switch
        {
            Type t when t == typeof(sbyte) => (-128d, 127d),
            Type t when t == typeof(byte) => (0d, 255d),
            Type t when t == typeof(short) => (-32768d, 32767d),
            Type t when t == typeof(ushort) => (0d, 65535d),
            Type t when t == typeof(int) => ((double)int.MinValue, (double)int.MaxValue),
            Type t when t == typeof(uint) => (0d, (double)uint.MaxValue),
            Type t when t == typeof(long) => (-1e15, 1e15),
            _ => (-1e15, 1e15),
        };

        var minimum = field.Minimum ?? typeMin;
        var maximum = field.Maximum ?? typeMax;
        if (minimum > maximum)
            (minimum, maximum) = (maximum, minimum);
        if (minimum >= maximum)
            maximum = minimum + 1;
        return (minimum, maximum);
    }

    private static object ConvertNumeric(double value, Type targetType, bool isInteger)
    {
        if (isInteger)
        {
            var rounded = Math.Round(value, MidpointRounding.AwayFromZero);
            return Convert.ChangeType(rounded, targetType, CultureInfo.InvariantCulture);
        }

        return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
    }

    private static bool TryParseColor(string? hex, out Color color)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            color = default;
            return false;
        }

        try
        {
            color = Color.FromHex(hex.AsSpan());
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            color = default;
            return false;
        }
    }

    private static Color ParseColor(string? hex, Color fallback) =>
        TryParseColor(hex, out var color) ? color : fallback;

    private static Color ParseSwatchColor(SettingOptionDescriptor option, bool isDark)
    {
        var hex = isDark
            ? option.SwatchDarkHex ?? option.SwatchLightHex
            : option.SwatchLightHex ?? option.SwatchDarkHex;
        return ParseColor(hex, Color.FromRgb(128, 128, 128));
    }

    private static string FormatColor(Color color)
    {
        var argb = color.ToArgb();
        return color.A == 255
            ? $"#{color.R:X2}{color.G:X2}{color.B:X2}"
            : $"#{argb:X8}";
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _section.Changed -= OnSectionChanged;
        _syncActions.Clear();
        _root.Dispose();
    }
}
