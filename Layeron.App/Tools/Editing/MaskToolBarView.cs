using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.App.Controls;
using Layeron.Contracts;
using Layeron.Core.Masks;
using Layeron.Localization;

namespace Layeron.App.Tools.Editing;

/// <summary>Compact icon toolbar: one direct button per tool, undo/redo and the two window launchers.</summary>
public sealed class MaskToolBarView : UserControl
{
    private static readonly string[] ToolOrder =
    [
        "layeron.tools.brush",
        "layeron.tools.eraser",
        "layeron.tools.rectangle",
        "layeron.tools.ellipse",
        "layeron.tools.lasso",
        "layeron.tools.polygon",
        "layeron.tools.magneticlasso",
        "layeron.tools.regiongrow",
        "layeron.tools.magicwand",
        "layeron.tools.globalgrow",
    ];

    private readonly SliceToolHost _host;
    private readonly MaskEditingController _controller;
    private readonly Action _openThreshold;
    private readonly Action _openGlobalGrow;
    private readonly Dictionary<string, ToggleButton> _toolButtons = new(StringComparer.Ordinal);
    private readonly Button _undo;
    private readonly Button _redo;
    private readonly Button _threshold;
    private bool _syncing;
    private bool _disposed;

    public MaskToolBarView(
        SliceToolHost host,
        MaskEditingController controller,
        Action openThreshold,
        Action openGlobalGrow)
    {
        _host = host;
        _controller = controller;
        _openThreshold = openThreshold;
        _openGlobalGrow = openGlobalGrow;

        var root = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var descriptors = host.ToolDescriptors.ToDictionary(tool => tool.Id, StringComparer.Ordinal);
        foreach (var id in ToolOrder)
        {
            if (!descriptors.TryGetValue(id, out var descriptor))
                continue;
            var capturedId = id;
            var icon = IconFor(id).Build(new IconTemplateSize(16, 16));
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            var button = new ToggleButton
            {
                Width = 28,
                Height = 24,
                MinWidth = 28,
                MinHeight = 24,
                Padding = new Thickness(0),
                Content = icon,
                IsChecked = host.ActiveToolId == id,
            }.ToolTip(string.IsNullOrWhiteSpace(descriptor.Description)
                ? descriptor.DisplayName
                : $"{descriptor.DisplayName} — {descriptor.Description}");
            button.CheckedChanged += value =>
            {
                if (_syncing)
                    return;
                if (!value)
                {
                    if (_host.ActiveToolId == capturedId)
                        _host.DeactivateTool();
                    return;
                }

                if (capturedId == "layeron.tools.globalgrow")
                {
                    _host.ActivateTool(capturedId);
                    _openGlobalGrow();
                }
                else
                {
                    _host.ActivateTool(capturedId);
                }
            };
            _toolButtons[id] = button;
            root.Add(button);
        }

        root.Add(new TextBlock
        {
            Text = "|",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11,
            Margin = new Thickness(3, 0, 3, 0),
        });

        _undo = IconButton(AppIcons.Undo, I18n.T("tools.toolbar.undo", "撤销"));
        _undo.Click += async () => await _controller.UndoAsync().ConfigureAwait(true);
        _redo = IconButton(AppIcons.Redo, I18n.T("tools.toolbar.redo", "重做"));
        _redo.Click += async () => await _controller.RedoAsync().ConfigureAwait(true);
        _threshold = IconButton(AppIcons.Threshold, I18n.T("tools.toolbar.threshold", "阈值…"));
        _threshold.Click += () => _openThreshold();
        root.Add(_undo);
        root.Add(_redo);
        root.Add(new TextBlock
        {
            Text = "|",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11,
            Margin = new Thickness(3, 0, 3, 0),
        });
        root.Add(_threshold);
        Content = root;

        _host.ActiveToolChanged += OnHostChanged;
        _controller.HistoryChanged += OnControllerChanged;
        _controller.ActiveMaskChanged += OnControllerChanged;
        Sync();
    }

    public IReadOnlyDictionary<string, ToggleButton> ToolButtons => _toolButtons;

    public Button ThresholdButton => _threshold;

    public void Refresh() => Sync();

    private static Button IconButton(IconTemplate template, string tooltip)
    {
        var icon = template.Build(new IconTemplateSize(16, 16));
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        return new Button
        {
            Width = 28,
            Height = 24,
            MinWidth = 28,
            MinHeight = 24,
            Padding = new Thickness(0),
            Content = icon,
        }.ToolTip(tooltip);
    }

    private static IconTemplate IconFor(string toolId) => toolId switch
    {
        "layeron.tools.brush" => AppIcons.Brush,
        "layeron.tools.eraser" => AppIcons.Eraser,
        "layeron.tools.rectangle" => AppIcons.Rectangle,
        "layeron.tools.ellipse" => AppIcons.Ellipse,
        "layeron.tools.lasso" => AppIcons.Lasso,
        "layeron.tools.polygon" => AppIcons.Polygon,
        "layeron.tools.magneticlasso" => AppIcons.MagneticLasso,
        "layeron.tools.regiongrow" => AppIcons.MaskRegionGrow,
        "layeron.tools.magicwand" => AppIcons.LocalGrow,
        "layeron.tools.globalgrow" => AppIcons.GlobalGrow,
        _ => AppIcons.Brush,
    };

    private void OnHostChanged(object? sender, EventArgs e) => Sync();

    private void OnControllerChanged(object? sender, EventArgs e) => Sync();

    private void Sync()
    {
        if (_disposed)
            return;
        _syncing = true;
        try
        {
            var activeId = _host.ActiveToolId;
            foreach (var (id, button) in _toolButtons)
                button.IsChecked = string.Equals(id, activeId, StringComparison.Ordinal);
        }
        finally
        {
            _syncing = false;
        }
        _undo.IsEnabled = _controller.CanUndo;
        _redo.IsEnabled = _controller.CanRedo;
    }

    protected override void OnDispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _host.ActiveToolChanged -= OnHostChanged;
        _controller.HistoryChanged -= OnControllerChanged;
        _controller.ActiveMaskChanged -= OnControllerChanged;
        base.OnDispose();
    }
}

/// <summary>
/// Toolbar parameter band. Shared legacy options (erase mode, cross-slice auto-connect and max gap)
/// plus every option of the active tool are always inline, so no extra parameter window is needed.
/// </summary>
public sealed class MaskParametersView : UserControl
{
    private readonly SliceToolHost _host;
    private readonly ToggleButton _erase;
    private readonly ToggleButton _autoConnect;
    private readonly NumericUpDown _gap;
    private readonly StackPanel _toolParams;
    private string? _renderedToolId;
    private bool _syncing;
    private bool _disposed;

    public MaskParametersView(SliceToolHost host)
    {
        _host = host;
        _erase = new ToggleButton
        {
            Content = new TextBlock { Text = I18n.T("tools.shared.eraseMode", "擦除模式"), FontSize = 11 },
            IsChecked = host.WriteMode == MaskWriteMode.Clear,
        }.ToolTip(I18n.T("tools.shared.eraseMode.tooltip", "区域工具写入时擦除而不是添加"));
        _erase.CheckedChanged += value =>
        {
            if (_syncing)
                return;
            _host.WriteMode = value ? MaskWriteMode.Clear : MaskWriteMode.Set;
        };

        _autoConnect = new ToggleButton
        {
            Content = new TextBlock { Text = I18n.T("tools.shared.autoConnect", "跨层自动连接"), FontSize = 11 },
            IsChecked = host.AutoConnectEnabled,
        }.ToolTip(I18n.T("tools.shared.autoConnect.tooltip", "相邻两层区域提交时插值填充中间层"));
        _autoConnect.CheckedChanged += value =>
        {
            if (_syncing)
                return;
            _host.AutoConnectEnabled = value;
        };

        _gap = new NumericUpDown
        {
            Minimum = 2,
            Maximum = 1024,
            IsInteger = true,
            SmallChange = 1,
            Value = host.AutoConnectMaxGap,
            MinWidth = 60,
            MaxWidth = 72,
            Format = "0",
        }.ToolTip(I18n.T("tools.shared.autoConnectGap.tooltip", "自动连接允许的最大层间距"));
        _gap.ValueChanged += value =>
        {
            if (_syncing)
                return;
            _host.AutoConnectMaxGap = (int)Math.Round(value);
        };

        _toolParams = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var root = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        root.Add(_erase);
        root.Add(_autoConnect);
        root.Add(new TextBlock
        {
            Text = I18n.T("tools.shared.autoConnectGap", "连接层距上限"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        });
        root.Add(_gap);
        root.Add(_toolParams);
        Content = root;

        _host.ActiveToolChanged += OnActiveToolChanged;
        _host.OptionsChanged += OnOptionsChanged;
        RebuildToolParams();
        SyncShared();
    }

    public StackPanel ToolParameterPanel => _toolParams;

    internal static StackPanel BuildOptionControls(SliceToolHost host, SliceToolDescriptor descriptor)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (descriptor.Options is null)
            return panel;

        foreach (var option in descriptor.Options)
        {
            var label = new TextBlock
            {
                Text = option.Label,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            };
            switch (option.Kind)
            {
                case SliceToolOptionKind.Number:
                {
                    panel.Add(label);
                    var box = new NumericUpDown
                    {
                        Minimum = option.Min,
                        Maximum = option.Max,
                        SmallChange = Math.Max(0.01, option.Step),
                        IsInteger = Math.Abs(option.Step - Math.Round(option.Step)) < 1e-9 && Math.Abs(option.Min - Math.Round(option.Min)) < 1e-9,
                        Value = host.GetOptionNumber(descriptor.Id, option),
                        MinWidth = 56,
                        MaxWidth = 68,
                        Format = option.Step >= 1 ? "0" : "0.##",
                    };
                    box.ValueChanged += value => host.SetOption(descriptor.Id, option.Id, value);
                    panel.Add(box);
                    break;
                }
                case SliceToolOptionKind.Toggle:
                {
                    var toggle = new ToggleButton
                    {
                        Content = new TextBlock { Text = option.Label, FontSize = 11 },
                        IsChecked = host.GetOptionToggle(descriptor.Id, option),
                    };
                    toggle.CheckedChanged += value => host.SetOption(descriptor.Id, option.Id, value);
                    panel.Add(toggle);
                    break;
                }
                case SliceToolOptionKind.Choice:
                {
                    panel.Add(label);
                    var choices = option.Choices ?? [];
                    var combo = new ComboBox
                    {
                        ItemsSource = ItemsView.Create(choices.ToArray()),
                        SelectedIndex = Math.Clamp(host.GetOptionChoice(descriptor.Id, option), 0, Math.Max(0, choices.Count - 1)),
                        MinWidth = 74,
                        MaxWidth = 96,
                        Height = 24,
                        MinHeight = 24,
                        Padding = new Thickness(8, 3, 8, 3),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    combo.SelectionChanged += _ => host.SetOption(descriptor.Id, option.Id, combo.SelectedIndex);
                    panel.Add(combo);
                    break;
                }
            }
        }
        return panel;
    }

    private void OnActiveToolChanged(object? sender, EventArgs e) => RebuildToolParams();

    private void OnOptionsChanged(object? sender, EventArgs e) => SyncShared();

    private void SyncShared()
    {
        _syncing = true;
        try
        {
            _erase.IsChecked = _host.WriteMode == MaskWriteMode.Clear;
            _autoConnect.IsChecked = _host.AutoConnectEnabled;
            _gap.Value = _host.AutoConnectMaxGap;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void RebuildToolParams()
    {
        if (_disposed)
            return;
        var active = _host.ActiveTool;
        var activeId = active?.Descriptor.Id;
        if (string.Equals(activeId, _renderedToolId, StringComparison.Ordinal))
            return;
        _renderedToolId = activeId;

        _toolParams.Clear();
        if (active is null || active.Descriptor.Id == "layeron.tools.globalgrow")
            return;

        var descriptor = active.Descriptor;
        if (descriptor.Options is not { Count: > 0 })
            return;

        var panel = BuildOptionControls(_host, descriptor);
        while (panel.Children.Count > 0)
        {
            var child = panel.Children[0];
            panel.Remove(child);
            _toolParams.Add(child);
        }
    }

    protected override void OnDispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _host.ActiveToolChanged -= OnActiveToolChanged;
        _host.OptionsChanged -= OnOptionsChanged;
        base.OnDispose();
    }
}
