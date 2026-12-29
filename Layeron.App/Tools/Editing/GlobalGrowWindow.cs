using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.Localization;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Compact owned, non-modal window for multi-seed global region growing. It follows the same
/// visual density as the curve/threshold tool windows: one parameter row, the seed list, a small
/// status line and compact action buttons.
/// </summary>
public sealed class GlobalGrowWindow : Window
{
    private readonly GlobalGrowModel _model;
    private readonly StackPanel _seedList;
    private readonly TextBlock _status;
    private readonly TextBlock _summary;
    private readonly Button _confirm;
    private readonly Button _clear;
    private readonly NumericUpDown _tolerance;
    private readonly ComboBox _connectivity;
    private readonly List<Button> _removeButtons = [];
    private bool _syncing;
    private int _renderedSignature = -1;

    public GlobalGrowWindow(Window owner, GlobalGrowModel model)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _model = model ?? throw new ArgumentNullException(nameof(model));

        Title = I18n.T("globalGrow.window.title", "全局区域生长");
        WindowSize = WindowSize.Resizable(360, 260, minWidth: 300, minHeight: 260);
        IsToolWindow = true;
        // Activate on first show so the owned window reliably comes to the front on real desktops;
        // it remains non-modal and the main window stays fully interactive.
        ShowActivated = true;
        ShowInTaskbar = false;
        StartupLocation = WindowStartupLocation.CenterOwner;
        if (owner.Icon is not null)
            Icon = owner.Icon;

        _tolerance = new NumericUpDown
        {
            Minimum = 0,
            Maximum = 100,
            IsInteger = true,
            SmallChange = 1,
            Value = model.TolerancePercent,
            MinWidth = 58,
            MaxWidth = 68,
            Height = 24,
            MinHeight = 24,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _tolerance.ValueChanged += value =>
        {
            if (_syncing)
                return;
            _syncing = true;
            try
            {
                _model.TolerancePercent = Math.Round(value);
            }
            finally
            {
                _syncing = false;
            }
        };

        _connectivity = new ComboBox
        {
            ItemsSource = ItemsView.Create(new[]
            {
                I18n.T("tools.connectivity.6", "6 连通"),
                I18n.T("tools.connectivity.26", "26 连通"),
            }),
            SelectedIndex = model.Connect26 ? 1 : 0,
            MinWidth = 78,
            MaxWidth = 96,
            Height = 24,
            MinHeight = 24,
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _connectivity.SelectionChanged += _ =>
        {
            if (_syncing)
                return;
            _syncing = true;
            try
            {
                _model.Connect26 = _connectivity.SelectedIndex == 1;
            }
            finally
            {
                _syncing = false;
            }
        };

        var parameters = new Grid { Spacing = 6 };
        parameters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        parameters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        parameters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        parameters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        parameters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });

        parameters.Add(new TextBlock
        {
            Text = I18n.T("tools.option.tolerance", "容差 (%)"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(_tolerance, 1);
        parameters.Add(_tolerance);
        var connectivityLabel = new TextBlock
        {
            Text = I18n.T("tools.option.connectivity", "连通"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(connectivityLabel, 2);
        parameters.Add(connectivityLabel);
        Grid.SetColumn(_connectivity, 3);
        parameters.Add(_connectivity);

        _seedList = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2,
        };
        var seedScroller = new ScrollViewer
        {
            VerticalScroll = ScrollMode.Auto,
            HorizontalScroll = ScrollMode.Disabled,
            Padding = new Thickness(0),
            Content = _seedList,
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        _summary = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _summary.WithTheme((theme, text) => text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.3));

        _status = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        _status.WithTheme((theme, text) => text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.3));

        _clear = new Button().Content(I18n.T("globalGrow.action.clear", "清空种子"));
        _clear.Padding = new Thickness(8, 2, 8, 2);
        _clear.MinHeight = 24;
        _clear.MinWidth = 44;
        _clear.VerticalAlignment = VerticalAlignment.Center;
        _clear.Click += () => _model.ClearSeeds();

        var cancel = new Button().Content(I18n.T("common.cancel", "取消"));
        cancel.Padding = new Thickness(8, 2, 8, 2);
        cancel.MinHeight = 24;
        cancel.MinWidth = 44;
        cancel.VerticalAlignment = VerticalAlignment.Center;
        cancel.Click += () => Close();

        _confirm = new Button().Content(I18n.T("globalGrow.action.create", "创建掩膜"));
        _confirm.Padding = new Thickness(8, 2, 8, 2);
        _confirm.MinHeight = 24;
        _confirm.MinWidth = 44;
        _confirm.VerticalAlignment = VerticalAlignment.Center;
        _confirm.Click += async () =>
        {
            if (await _model.ConfirmAsync().ConfigureAwait(true))
                Close();
        };

        var statusRow = new Grid { Spacing = 6 };
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statusRow.Add(_status);
        Grid.SetColumn(_summary, 1);
        statusRow.Add(_summary);

        var buttons = new Grid { Spacing = 6 };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.Add(_clear);
        Grid.SetColumn(cancel, 2);
        buttons.Add(cancel);
        Grid.SetColumn(_confirm, 3);
        buttons.Add(_confirm);

        var root = new Grid { Margin = new Thickness(6), Spacing = 6 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Add(parameters);
        Grid.SetRow(seedScroller, 1);
        root.Add(seedScroller);
        Grid.SetRow(statusRow, 2);
        root.Add(statusRow);
        Grid.SetRow(buttons, 3);
        root.Add(buttons);

        Content = root;
        _model.Changed += OnModelChanged;
        Closed += () =>
        {
            _model.Changed -= OnModelChanged;
            _model.ResetSession();
        };
        SyncAll();
    }

    public NumericUpDown ToleranceInput => _tolerance;

    public ComboBox ConnectivityInput => _connectivity;

    public Button ConfirmButton => _confirm;

    private void OnModelChanged(object? sender, EventArgs e) => SyncAll();

    private void SyncAll()
    {
        _syncing = true;
        try
        {
            _tolerance.Value = _model.TolerancePercent;
            _connectivity.SelectedIndex = _model.Connect26 ? 1 : 0;
        }
        finally
        {
            _syncing = false;
        }

        var seeds = _model.Seeds;
        var signature = HashCode.Combine(
            seeds.Count,
            seeds.Count > 0 ? seeds[^1].Id : 0,
            _model.IsBusy);
        if (signature != _renderedSignature)
        {
            _renderedSignature = signature;
            RebuildSeedList();
        }

        _summary.Text = I18n.T("globalGrow.summary", "种子: {0}", seeds.Count);
        _status.Text = _model.Status;
        _clear.IsEnabled = seeds.Count > 0 && !_model.IsBusy;
        _confirm.IsEnabled = _model.CanConfirm;
    }

    private void RebuildSeedList()
    {
        _seedList.Clear();
        _removeButtons.Clear();
        var index = 1;
        foreach (var seed in _model.Seeds)
        {
            var captured = seed;
            var text = new TextBlock
            {
                Text = I18n.T(
                    "globalGrow.seed.row",
                    "#{0}  ({1}, {2}, {3})  I={4}",
                    index,
                    seed.X,
                    seed.Y,
                    seed.Z,
                    seed.Value.ToString("0.##")),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11,
            };
            var remove = new Button().Content("×");
            remove.Padding = new Thickness(0);
            remove.Width = 22;
            remove.Height = 20;
            remove.MinWidth = 22;
            remove.MinHeight = 20;
            remove.VerticalAlignment = VerticalAlignment.Center;
            remove.IsEnabled = !_model.IsBusy;
            remove.ToolTip(I18n.T("globalGrow.action.remove", "移除"));
            remove.Click += () => _model.RemoveSeed(captured);
            _removeButtons.Add(remove);

            var row = new Grid { Spacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Add(text);
            Grid.SetColumn(remove, 1);
            row.Add(remove);
            _seedList.Add(row);
            index++;
        }
    }
}
