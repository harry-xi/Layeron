using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.App.Controls;
using Layeron.Localization;

namespace Layeron.App.Tools.Editing;

/// <summary>
/// Compact threshold tool window styled like the grayscale curve editor: one control row, the range
/// histogram, and a small status line. Owned, non-modal, with always-on current-slice preview.
/// </summary>
public sealed class ThresholdWindow : Window
{
    private readonly ThresholdModel _model;
    private readonly RangeHistogramControl _histogram;
    private readonly NumericUpDown _lowBox;
    private readonly NumericUpDown _highBox;
    private readonly TextBlock _status;
    private readonly Button _confirm;
    private readonly Button _cancel;
    private bool _syncing;

    public ThresholdWindow(Window owner, ThresholdModel model)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _model = model ?? throw new ArgumentNullException(nameof(model));

        Title = I18n.T("threshold.window.title", "阈值分割");
        WindowSize = WindowSize.Resizable(360, 240, minWidth: 300, minHeight: 240);
        IsToolWindow = true;
        // Activate on first show so the owned window reliably comes to the front on real desktops;
        // it remains non-modal and the main window stays fully interactive.
        ShowActivated = true;
        ShowInTaskbar = false;
        StartupLocation = WindowStartupLocation.CenterOwner;
        if (owner.Icon is not null)
            Icon = owner.Icon;

        _histogram = new RangeHistogramControl
        {
            MaxValue = model.MaxValue,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _histogram.WithTheme((theme, control) =>
        {
            var palette = theme.Palette;
            control.PlotBackground = palette.ControlBackground;
            control.PlotBorder = palette.ControlBorder;
            control.GridColor = palette.ControlBorder.Lerp(palette.ControlBackground, 0.35);
            control.HistogramBaseColor = palette.Accent.WithAlpha(48);
            control.HistogramHighlightColor = palette.Accent.WithAlpha(220);
            control.HandleColor = palette.WindowText;
            control.TextColor = palette.WindowText.Lerp(palette.ControlBackground, 0.25);
        });
        _histogram.RangeChanged += (low, high) =>
        {
            if (_syncing)
                return;
            _syncing = true;
            try
            {
                _model.SetRange(low, high);
                SyncFields();
            }
            finally
            {
                _syncing = false;
            }
        };

        _lowBox = new NumericUpDown
        {
            Minimum = 0,
            Maximum = model.MaxValue,
            IsInteger = true,
            SmallChange = 1,
            Value = model.Low,
            MinWidth = 64,
            MaxWidth = 72,
            Height = 24,
            MinHeight = 24,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _highBox = new NumericUpDown
        {
            Minimum = 0,
            Maximum = model.MaxValue,
            IsInteger = true,
            SmallChange = 1,
            Value = model.High,
            MinWidth = 64,
            MaxWidth = 72,
            Height = 24,
            MinHeight = 24,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _lowBox.ValueChanged += _ =>
        {
            if (_syncing)
                return;
            _syncing = true;
            try
            {
                _model.SetLow((int)Math.Round(_lowBox.Value));
                SyncFields();
            }
            finally
            {
                _syncing = false;
            }
        };
        _highBox.ValueChanged += _ =>
        {
            if (_syncing)
                return;
            _syncing = true;
            try
            {
                _model.SetHigh((int)Math.Round(_highBox.Value));
                SyncFields();
            }
            finally
            {
                _syncing = false;
            }
        };

        _status = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        _status.WithTheme((theme, text) => text.Foreground = theme.Palette.WindowText.Lerp(theme.Palette.WindowBackground, 0.3));

        _confirm = new Button().Content(I18n.T("threshold.action.create", "创建掩膜"));
        _confirm.Padding = new Thickness(8, 2, 8, 2);
        _confirm.MinHeight = 24;
        _confirm.MinWidth = 44;
        _confirm.VerticalAlignment = VerticalAlignment.Center;
        _confirm.Click += async () =>
        {
            if (await _model.ConfirmAsync().ConfigureAwait(true))
                Close();
        };
        _cancel = new Button().Content(I18n.T("common.cancel", "取消"));
        _cancel.Padding = new Thickness(8, 2, 8, 2);
        _cancel.MinHeight = 24;
        _cancel.MinWidth = 44;
        _cancel.VerticalAlignment = VerticalAlignment.Center;
        _cancel.Click += () => Close();

        var controls = new Grid { Spacing = 6 };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lowLabel = new TextBlock { Text = I18n.T("threshold.field.low", "下限"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        controls.Add(lowLabel);
        Grid.SetColumn(_lowBox, 1);
        controls.Add(_lowBox);
        var highLabel = new TextBlock { Text = I18n.T("threshold.field.high", "上限"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(highLabel, 2);
        controls.Add(highLabel);
        Grid.SetColumn(_highBox, 3);
        controls.Add(_highBox);
        Grid.SetColumn(_cancel, 5);
        controls.Add(_cancel);
        Grid.SetColumn(_confirm, 6);
        controls.Add(_confirm);

        var root = new Grid { Margin = new Thickness(6), Spacing = 6 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Add(controls);
        Grid.SetRow(_histogram, 1);
        root.Add(_histogram);
        Grid.SetRow(_status, 2);
        root.Add(_status);

        Content = root;
        _model.Changed += OnModelChanged;
        Closed += () =>
        {
            _model.Changed -= OnModelChanged;
            _model.ResetSession();
        };
        SyncFields();
        SyncState();
    }

    public RangeHistogramControl HistogramControl => _histogram;

    public NumericUpDown LowInput => _lowBox;

    public NumericUpDown HighInput => _highBox;

    private void OnModelChanged(object? sender, EventArgs e)
    {
        if (!_syncing)
        {
            _syncing = true;
            try
            {
                _histogram.Histogram = _model.Histogram;
                _histogram.SetRange(_model.Low, _model.High);
                SyncFields();
            }
            finally
            {
                _syncing = false;
            }
        }
        SyncState();
    }

    private void SyncFields()
    {
        _lowBox.Value = _model.Low;
        _highBox.Value = _model.High;
        _histogram.SetRange(_model.Low, _model.High);
    }

    private void SyncState()
    {
        _status.Text = _model.Status;
        _confirm.IsEnabled = _model.CanConfirm;
    }
}
