using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;
using Layeron.App.Controls;
using Layeron.Contracts;
using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Tools;

/// <summary>
/// Persistent dock tool pane for managing the active project's masks: create, delete, rename,
/// show/hide and colour. Pixel loading happens on demand through <see cref="IMaskService"/>.
/// </summary>
public sealed class MaskManagerView : UserControl
{
    private const int DefaultColorArgb = unchecked((int)0x66FF0000);

    private readonly IMaskService _masks;
    private readonly IPluginLog? _log;
    private readonly StackPanel _rowsPanel = new()
    {
        Orientation = Orientation.Vertical,
        Spacing = 4,
        Margin = new Thickness(6),
    };
    private readonly Button _addButton;
    private readonly TextBlock _empty;
    private readonly Dictionary<long, MaskRow> _rows = [];
    private bool _disposed;

    public MaskManagerView(IMaskService masks, IPluginLog? log = null)
    {
        _masks = masks ?? throw new ArgumentNullException(nameof(masks));
        _log = log;

        _addButton = new Button().Content(I18n.T("maskManager.action.add", "New Mask"));
        _addButton.Padding = new Thickness(10, 3, 10, 3);
        _addButton.MinHeight = 24;
        _addButton.Click += () => CreateMask();

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(6, 6, 6, 2),
        };
        toolbar.Add(_addButton);

        _empty = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16),
            Text = I18n.T("maskManager.empty.noProject", "Open a project to manage masks."),
        };

        var scroller = new ScrollViewer
        {
            VerticalScroll = ScrollMode.Auto,
            HorizontalScroll = ScrollMode.Disabled,
            Padding = new Thickness(0),
            Content = _rowsPanel,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
        root.Add(toolbar);
        Grid.SetRow(scroller, 1);
        root.Add(scroller);
        Grid.SetRow(_empty, 1);
        root.Add(_empty);

        Content = root;
        _masks.Changed += OnMasksChanged;
        SyncRows();
    }

    private void OnMasksChanged(object? sender, EventArgs e) => PostToUi(SyncRows);

    private void PostToUi(Action action)
    {
        if (_disposed)
            return;

        var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
        if (dispatcher is null || dispatcher.IsOnUIThread)
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
                action();
        });
    }

    private void SyncRows()
    {
        if (_disposed)
            return;

        var masks = _masks.Masks;
        var liveIds = masks.Select(mask => mask.Id).ToHashSet();

        foreach (var id in _rows.Keys.Where(id => !liveIds.Contains(id)).ToArray())
        {
            var row = _rows[id];
            _rows.Remove(id);
            Detach(row);
        }

        foreach (var mask in masks)
        {
            if (!_rows.TryGetValue(mask.Id, out var row))
            {
                row = new MaskRow(mask);
                _rows.Add(mask.Id, row);
                _rowsPanel.Add(row.Root);
                row.BindHandlers(this);
            }

            row.SyncFrom(mask);
        }

        _addButton.IsEnabled = _masks.HasProject;
        _empty.IsVisible = masks.Count == 0;
        _empty.Text = _masks.HasProject
            ? I18n.T("maskManager.empty.noMasks", "No masks yet. Use New Mask to create one.")
            : I18n.T("maskManager.empty.noProject", "Open a project to manage masks.");
    }

    private void Detach(MaskRow row)
    {
        _rowsPanel.Remove(row.Root);
        row.UnbindHandlers(this);
        row.Dispose();
    }

    private void CreateMask()
    {
        if (_disposed || !_masks.HasProject)
            return;

        var names = _masks.Masks.Select(mask => mask.Name).ToHashSet(StringComparer.Ordinal);
        var index = 1;
        while (names.Contains($"Mask {index}"))
            index++;

        RunAsync(
            () => _masks.CreateAsync($"Mask {index}", DefaultColorArgb, visible: true),
            "Failed to create mask");
    }

    private async void CommitName(MaskRow row)
    {
        if (_disposed)
            return;
        var mask = _masks.Masks.FirstOrDefault(mask => mask.Id == row.Id);
        if (mask is null)
            return;

        var text = row.NameBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text) || string.Equals(text, mask.Name, StringComparison.Ordinal))
        {
            row.SyncName(mask.Name);
            return;
        }

        try
        {
            await _masks.RenameAsync(mask.Id, text);
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to rename mask {mask.Id}: {ex.Message}", ex);
            row.SyncName(mask.Name);
        }
    }

    private async void CommitVisible(MaskRow row, bool visible)
    {
        if (_disposed)
            return;

        try
        {
            await _masks.SetVisibleAsync(row.Id, visible);
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to change mask {row.Id} visibility: {ex.Message}", ex);
            SyncRows();
        }
    }

    private async void CommitColor(MaskRow row, Color color)
    {
        if (_disposed)
            return;

        try
        {
            await _masks.SetColorAsync(row.Id, unchecked((int)color.ToArgb()));
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to change mask {row.Id} colour: {ex.Message}", ex);
            SyncRows();
        }
    }

    private async void ConfirmDelete(MaskRow row)
    {
        if (_disposed)
            return;

        var name = _masks.Masks.FirstOrDefault(mask => mask.Id == row.Id)?.Name ?? row.Id.ToString();
        var owner = FindVisualRoot() as Window;
        var confirmed = await MessageBox.AskYesNoAsync(
            I18n.T("maskManager.confirmDelete.message", "Delete mask '{0}'?", name),
            icon: PromptIconKind.Warning,
            owner: owner);
        if (!confirmed || _disposed)
            return;

        try
        {
            await _masks.DeleteAsync(row.Id);
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to delete mask {row.Id}: {ex.Message}", ex);
        }
    }

    private async void RunAsync(Func<Task> action, string failureMessage)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            _log?.Error($"{failureMessage}: {ex.Message}", ex);
        }
    }

    protected override void OnDispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _masks.Changed -= OnMasksChanged;
        foreach (var row in _rows.Values)
        {
            row.UnbindHandlers(this);
            row.Dispose();
        }

        _rows.Clear();
        _rowsPanel.Dispose();
        base.OnDispose();
    }

    private sealed class MaskRow : IDisposable
    {
        private readonly ToggleButton _visibleToggle;
        private readonly Border _colorChip;
        private readonly TextBox _nameBox;
        private readonly Popup _colorPopup;
        private readonly ColorEditor _colorEditor;
        private readonly Border _root;
        private bool _syncing;
        private bool _disposed;
        private bool _handlersBound;
        private MaskManagerView? _owner;

        public MaskRow(IMask initial)
        {
            Id = initial.Id;

            _visibleToggle = new ToggleButton
            {
                Width = 24,
                Height = 24,
                MinWidth = 24,
                MinHeight = 24,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsChecked = initial.IsVisible,
            };
            _visibleToggle.Content = BuildIcon(initial.IsVisible ? AppIcons.Eye : AppIcons.EyeOff);
            _visibleToggle.ToolTip(I18n.T("maskManager.action.toggleVisible.tooltip", "Show or hide this mask"));

            _colorChip = new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = 3,
                BorderThickness = 1,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _colorChip.WithTheme((theme, border) => border.BorderBrush = theme.Palette.ControlBorder);
            var colorButton = new Button
            {
                Width = 24,
                Height = 24,
                MinWidth = 24,
                MinHeight = 24,
                Padding = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Content = _colorChip,
            }.ToolTip(I18n.T("maskManager.action.color.tooltip", "Change color"));

            _colorEditor = new ColorEditor
            {
                Width = 230,
                ShowAlpha = true,
                Kind = ColorPickerKind.Both,
            };
            _colorPopup = new Popup
            {
                Content = _colorEditor,
                PlacementTarget = colorButton,
                Placement = PopupAnchorSide.Below,
                VerticalOffset = 4,
            };
            colorButton.Click += () => _colorPopup.IsOpen = !_colorPopup.IsOpen;

            _nameBox = new TextBox
            {
                Placeholder = I18n.T("maskManager.field.namePlaceholder", "Mask name"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 32,
            };

            var deleteButton = new Button
            {
                Width = 24,
                Height = 24,
                MinWidth = 24,
                MinHeight = 24,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            }.Content(BuildIcon(AppIcons.Trash))
             .ToolTip(I18n.T("maskManager.action.delete.tooltip", "Delete this mask"));

            var colorCell = new Grid();
            colorCell.Add(colorButton);
            colorCell.Add(_colorPopup);

            var row = new Grid { Spacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Add(_visibleToggle);
            Grid.SetColumn(colorCell, 1);
            row.Add(colorCell);
            Grid.SetColumn(_nameBox, 2);
            row.Add(_nameBox);
            Grid.SetColumn(deleteButton, 3);
            row.Add(deleteButton);

            _root = new Border
            {
                Padding = new Thickness(4),
                CornerRadius = 6,
                BorderThickness = 1,
                Child = row,
            };
            _root.WithTheme((theme, border) =>
            {
                border.Background = theme.Palette.ContainerBackground;
                border.BorderBrush = theme.Palette.ControlBorder;
            });

            deleteButton.Click += () => OnDeleteClicked();
            _nameBox.LostFocus += OnNameLostFocus;
            _visibleToggle.CheckedChanged += OnVisibleChanged;
            _colorEditor.ColorChanged += OnColorChanged;
            SyncFrom(initial);
        }

        public long Id { get; }

        public Border Root => _root;

        public TextBox NameBox => _nameBox;

        public void BindHandlers(MaskManagerView owner)
        {
            if (_handlersBound)
                return;
            _handlersBound = true;
            _owner = owner;
        }

        public void UnbindHandlers(MaskManagerView owner)
        {
            if (!_handlersBound)
                return;
            _handlersBound = false;
            _owner = null;
        }

        public void SyncFrom(IMask mask)
        {
            if (_disposed)
                return;

            _syncing = true;
            try
            {
                SyncName(mask.Name);
                if (_visibleToggle.IsChecked != mask.IsVisible)
                    _visibleToggle.IsChecked = mask.IsVisible;
                UpdateVisibleIcon(mask.IsVisible);

                var color = ToColor(mask.ColorArgb);
                if (_colorEditor.Color != color)
                    _colorEditor.Color = color;
                UpdateColorChip(color);
            }
            finally
            {
                _syncing = false;
            }
        }

        public void SyncName(string name)
        {
            if (!_nameBox.IsFocused && !string.Equals(_nameBox.Text, name, StringComparison.Ordinal))
                _nameBox.Text = name;
        }

        private void OnDeleteClicked()
        {
            if (_owner is { } owner)
                owner.ConfirmDelete(this);
        }

        private void OnNameLostFocus()
        {
            if (!_syncing && _owner is { } owner)
                owner.CommitName(this);
        }

        private void OnVisibleChanged(bool value)
        {
            if (_disposed)
                return;
            var visible = value;
            UpdateVisibleIcon(visible);
            if (!_syncing && _owner is { } owner)
                owner.CommitVisible(this, visible);
        }

        private void OnColorChanged(Color color)
        {
            if (_disposed)
                return;
            UpdateColorChip(color);
            if (!_syncing && _owner is { } owner)
                owner.CommitColor(this, color);
        }

        private void UpdateVisibleIcon(bool visible)
        {
            var old = _visibleToggle.Content as FrameworkElement;
            _visibleToggle.Content = BuildIcon(visible ? AppIcons.Eye : AppIcons.EyeOff);
            old?.Dispose();
        }

        private void UpdateColorChip(Color color)
        {
            // The entry swatch is a plain opaque colour block; alpha lives only in the editor.
            _colorChip.Background = Color.FromRgb(color.R, color.G, color.B);
        }

        private static FrameworkElement BuildIcon(IconTemplate template)
        {
            var icon = template.Build(new IconTemplateSize(16, 16));
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            return icon;
        }

        private static Color ToColor(int? argb) =>
            argb is { } value ? Color.FromArgb(unchecked((uint)value)) : Color.FromArgb(0x66, 255, 0, 0);

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _owner = null;
            _colorEditor.ColorChanged -= OnColorChanged;
            _colorPopup.Close();
            _root.Dispose();
        }
    }
}

