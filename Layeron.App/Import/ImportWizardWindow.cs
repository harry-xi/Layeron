using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Layeron.Localization;
using Layeron.Plugin;
using Layeron.Storage.Sqlite;

namespace Layeron.App.Import;

/// <summary>
/// Standalone guided window that imports a legacy split-file project (volume.b3d + .b3m masks)
/// into a verified SQLite .layeron project.
/// </summary>
public sealed class ImportWizardWindow : Window
{
    private enum WizardStep
    {
        Source,
        Review,
        Importing,
        Done,
    }

    private readonly Func<string, Task> _openProject;
    private readonly IPluginLog? _log;

    private readonly TextBlock _stepText = new() { FontSize = 11 };
    private readonly TextBlock _titleText = new() { FontSize = 18, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _descriptionText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _errorText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };

    private readonly TextBox _sourceBox = new();
    private readonly TextBox _targetBox = new();
    private readonly Button _browseSourceButton;
    private readonly Button _browseTargetButton;
    private readonly Button _backButton;
    private readonly Button _primaryButton;
    private readonly Button _cancelButton;

    private readonly StackPanel _sourcePanel;
    private readonly StackPanel _reviewPanel;
    private readonly StackPanel _importingPanel;
    private readonly StackPanel _donePanel;

    private readonly TextBlock _reviewSummary = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _maskListHeader = new() { FontSize = 13, FontWeight = FontWeight.SemiBold };
    private readonly StackPanel _maskList = new() { Orientation = Orientation.Vertical, Spacing = 8 };
    private readonly ProgressBar _progressBar = new() { Minimum = 0, Maximum = 100, Value = 0, Height = 8 };
    private readonly TextBlock _progressStage = new() { FontSize = 14, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _progressDetail = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _doneSummary = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };

    private WizardStep _step = WizardStep.Source;
    private LegacyProjectInfo? _projectInfo;
    private LegacyImportResult? _result;
    private CancellationTokenSource? _inspectCts;
    private CancellationTokenSource? _importCts;
    private string? _lastAutoTarget;
    private bool _isInspecting;
    private bool _isImporting;
    private bool _closed;
    private bool _forceClose;
    private bool _confirmingClose;

    public ImportWizardWindow(Window owner, Func<string, Task> openProject, IPluginLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _openProject = openProject ?? throw new ArgumentNullException(nameof(openProject));
        _log = log;

        Title = I18n.T("import.window.title", "Import Legacy Project");
        WindowSize = WindowSize.Resizable(720, 620, minWidth: 580, minHeight: 500);
        StartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Padding = new Thickness(0);
        if (owner.Icon is not null)
            Icon = owner.Icon;

        _stepText.WithTheme((theme, text) => text.Foreground = theme.Palette.Accent);

        _browseSourceButton = new Button().Content(I18n.T("import.action.browse", "Browse..."));
        _browseSourceButton.Padding = new Thickness(12, 4, 12, 4);
        _browseSourceButton.Click += OnBrowseSourceClicked;

        _browseTargetButton = new Button().Content(I18n.T("import.action.browse", "Browse..."));
        _browseTargetButton.Padding = new Thickness(12, 4, 12, 4);
        _browseTargetButton.Click += OnBrowseTargetClicked;

        _backButton = new Button().Content(I18n.T("import.action.back", "Back"));
        _backButton.MinWidth = 72;
        _backButton.Padding = new Thickness(12, 4, 12, 4);
        _backButton.Click += OnBackClicked;

        _cancelButton = new Button().Content(I18n.T("import.action.cancel", "Cancel"));
        _cancelButton.MinWidth = 84;
        _cancelButton.Padding = new Thickness(12, 4, 12, 4);
        _cancelButton.Click += OnCancelOrCloseClicked;

        _primaryButton = new Button().Content(I18n.T("import.action.next", "Next"));
        _primaryButton.MinWidth = 96;
        _primaryButton.Padding = new Thickness(12, 4, 12, 4);
        _primaryButton.Click += OnPrimaryClicked;

        _sourcePanel = BuildSourcePanel();
        _reviewPanel = BuildReviewPanel();
        _importingPanel = BuildImportingPanel();
        _donePanel = BuildDonePanel();

        var contentHost = new Grid();
        contentHost.Add(_sourcePanel);
        contentHost.Add(_reviewPanel);
        contentHost.Add(_importingPanel);
        contentHost.Add(_donePanel);
        contentHost.Margin = new Thickness(20, 16, 20, 12);

        var scroller = new ScrollViewer
        {
            VerticalScroll = ScrollMode.Auto,
            HorizontalScroll = ScrollMode.Disabled,
            Padding = new Thickness(0),
            Content = contentHost,
        };

        var header = BuildHeader();
        var footer = BuildFooter();

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Star });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Add(header);
        Grid.SetRow(scroller, 1);
        root.Add(scroller);
        Grid.SetRow(footer, 2);
        root.Add(footer);
        Content = root;

        Closing += OnClosing;
        Closed += OnClosed;
        SetStep(WizardStep.Source);
    }

    /// <summary>Closes the wizard immediately as part of the owner window's shutdown.</summary>
    public void CloseFromOwner()
    {
        _forceClose = true;
        _inspectCts?.Cancel();
        _importCts?.Cancel();
        Close();
    }

    private Border BuildHeader()
    {
        var text = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };
        text.Add(_stepText);
        text.Add(_titleText);
        text.Add(_descriptionText);

        var header = new Border
        {
            Child = text,
            Padding = new Thickness(20, 16, 20, 12),
            BorderThickness = 0,
            NonUniformBorderThickness = new Thickness(0, 0, 0, 1),
        };
        header.WithTheme((theme, border) =>
        {
            border.Background = theme.Palette.WindowBackground.Lerp(
                theme.Palette.ButtonFace,
                theme.IsDark ? 0.2 : 0.55);
            border.BorderBrush = theme.Palette.ControlBorder;
        });
        return header;
    }

    private Border BuildFooter()
    {
        _errorText.WithTheme((theme, text) => text.Foreground = theme.Palette.Error);

        var buttons = new Grid { Spacing = 12 };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _backButton.HorizontalAlignment = HorizontalAlignment.Left;
        _backButton.VerticalAlignment = VerticalAlignment.Center;
        buttons.Add(_backButton);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        right.Add(_cancelButton);
        right.Add(_primaryButton);
        Grid.SetColumn(right, 1);
        buttons.Add(right);

        var panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 8 };
        panel.Add(_errorText);
        panel.Add(buttons);

        var footer = new Border
        {
            Child = panel,
            Padding = new Thickness(20, 10, 20, 14),
            BorderThickness = 0,
            NonUniformBorderThickness = new Thickness(0, 1, 0, 0),
        };
        footer.WithTheme((theme, border) => border.BorderBrush = theme.Palette.ControlBorder);
        return footer;
    }

    private StackPanel BuildSourcePanel()
    {
        _sourceBox.Placeholder = I18n.T("import.source.placeholder", "Folder containing volume.b3d and .b3m masks");

        var sourceRow = new Grid { Spacing = 8 };
        sourceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        sourceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sourceRow.Add(_sourceBox);
        Grid.SetColumn(_browseSourceButton, 1);
        sourceRow.Add(_browseSourceButton);

        var hint = Muted(new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Text = I18n.T(
                "import.source.hint",
                "The folder root should contain volume.b3d. Mask files (.b3m) may also be in subfolders."),
        });

        var panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 10 };
        panel.Add(new TextBlock
        {
            Text = I18n.T("import.source.label", "Legacy project folder"),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        });
        panel.Add(sourceRow);
        panel.Add(hint);
        return panel;
    }

    private StackPanel BuildReviewPanel()
    {
        _targetBox.Placeholder = I18n.T("import.target.placeholder", "Output .layeron project path");

        var targetRow = new Grid { Spacing = 8 };
        targetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        targetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        targetRow.Add(_targetBox);
        Grid.SetColumn(_browseTargetButton, 1);
        targetRow.Add(_browseTargetButton);

        var maskScroller = new ScrollViewer
        {
            VerticalScroll = ScrollMode.Auto,
            HorizontalScroll = ScrollMode.Disabled,
            MaxHeight = 200,
            Padding = new Thickness(0),
            Content = _maskList,
        };

        var panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 10 };
        panel.Add(new TextBlock
        {
            Text = I18n.T("import.review.summaryLabel", "Detected content"),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        });
        panel.Add(Card(_reviewSummary));

        panel.Add(new TextBlock
        {
            Text = I18n.T("import.review.targetLabel", "Output project (.layeron)"),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        });
        panel.Add(targetRow);

        panel.Add(_maskListHeader);
        panel.Add(Card(maskScroller));
        return panel;
    }

    private StackPanel BuildImportingPanel()
    {
        var hint = Muted(new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Text = I18n.T(
                "import.progress.hint",
                "The project is written to a temporary file and then moved into place atomically."),
        });

        var panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 12 };
        panel.Add(_progressStage);
        panel.Add(_progressDetail);
        panel.Add(_progressBar);
        panel.Add(hint);
        return panel;
    }

    private StackPanel BuildDonePanel()
    {
        var hint = Muted(new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Text = I18n.T(
                "import.done.sourceHint",
                "The legacy source files were left untouched. You can open the new project now or close this window."),
        });

        var panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 12 };
        panel.Add(Card(_doneSummary));
        panel.Add(hint);
        return panel;
    }

    private static Border Card(UIElement child)
    {
        var border = new Border
        {
            Child = child,
            Padding = new Thickness(12),
            CornerRadius = 6,
            BorderThickness = 1,
        };
        border.WithTheme((theme, target) =>
        {
            target.Background = theme.Palette.ContainerBackground;
            target.BorderBrush = theme.Palette.ControlBorder;
        });
        return border;
    }

    private static TextBlock Muted(TextBlock text)
    {
        text.WithTheme((theme, target) => target.Foreground = theme.Palette.PlaceholderText);
        return text;
    }

    private void OnBrowseSourceClicked()
    {
        if (_closed || _isImporting || _isInspecting)
            return;

        var initial = GetExistingDirectory(_sourceBox.Text);
        var selected = FileDialog.SelectFolder(new FolderDialogOptions
        {
            Owner = this,
            Title = I18n.T("import.dialog.selectSource.title", "Select Legacy Project Folder"),
            InitialDirectory = initial,
            PreferNative = true,
        });
        if (string.IsNullOrWhiteSpace(selected))
            return;

        _sourceBox.Text = selected;
        UpdateAutoTarget(selected);
        SetError(null);
    }

    private async void OnBrowseTargetClicked()
    {
        if (_closed || _isImporting || _isInspecting)
            return;

        var source = _sourceBox.Text?.Trim();
        var initialDirectory = GetTargetInitialDirectory(source);
        var suggestedName = GetDefaultTargetFileName(source);
        var selected = await FileDialog.SaveFileAsync(new SaveFileDialogOptions
        {
            Owner = this,
            Title = I18n.T("import.dialog.selectTarget.title", "Save Imported Layeron Project"),
            InitialDirectory = initialDirectory,
            FileName = suggestedName,
            DefaultExtension = "layeron",
            Filters =
            [
                new FileFilter(I18n.T("import.dialog.targetFilter", "Layeron projects"), "*.layeron"),
                new FileFilter(I18n.T("app.dialog.openProject.allFilesFilter", "All files"), "*.*"),
            ],
            PreferNative = true,
        });
        if (string.IsNullOrWhiteSpace(selected) || _closed)
            return;

        _targetBox.Text = EnsureLayeronExtension(selected);
        SetError(null);
    }

    private async void OnPrimaryClicked()
    {
        if (_closed || _isInspecting || _isImporting)
            return;

        switch (_step)
        {
            case WizardStep.Source:
                await InspectSourceAsync();
                break;
            case WizardStep.Review:
                await StartImportAsync();
                break;
            case WizardStep.Done:
                await OpenImportedProjectAsync();
                break;
        }
    }

    private void OnBackClicked()
    {
        if (_closed || _isImporting || _isInspecting)
            return;
        if (_step != WizardStep.Review)
            return;

        SetError(null);
        SetStep(WizardStep.Source);
    }

    private void OnCancelOrCloseClicked()
    {
        if (_closed)
            return;

        if (_step == WizardStep.Importing)
        {
            CancelImport();
            return;
        }

        _inspectCts?.Cancel();
        Close();
    }

    private async Task InspectSourceAsync()
    {
        var source = _sourceBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(source))
        {
            SetError(I18n.T("import.error.sourceRequired", "Choose a legacy project folder first."));
            return;
        }

        SetError(null);
        UpdateAutoTarget(source);

        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        var cts = new CancellationTokenSource();
        _inspectCts = cts;
        _isInspecting = true;
        RefreshButtons();
        _primaryButton.Content(I18n.T("import.action.inspecting", "Inspecting..."));

        try
        {
            var info = await Task.Run(() => LegacyProjectInspector.Inspect(source, cts.Token), cts.Token);
            if (_closed || cts.IsCancellationRequested)
                return;

            _projectInfo = info;
            UpdateAutoTarget(info.SourcePath);
            PopulateReview(info);
            SetError(null);
            SetStep(WizardStep.Review);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _log?.Error($"Failed to inspect legacy project '{source}': {ex.Message}", ex);
                SetError(I18n.T("import.error.inspectFailed", "Could not read the legacy project: {0}", ex.Message));
            }
        }
        finally
        {
            if (ReferenceEquals(_inspectCts, cts))
            {
                _inspectCts = null;
                cts.Dispose();
            }

            _isInspecting = false;
            if (!_closed)
            {
                _primaryButton.Content(I18n.T("import.action.next", "Next"));
                RefreshButtons();
            }
        }
    }

    private async Task StartImportAsync()
    {
        if (_projectInfo is null || _isImporting)
            return;

        var targetText = _targetBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(targetText))
        {
            SetError(I18n.T("import.error.targetRequired", "Choose an output .layeron project path."));
            return;
        }

        string target;
        try
        {
            target = NormalizeTargetPath(targetText);
        }
        catch (Exception ex)
        {
            SetError(I18n.T("import.error.targetInvalid", "Invalid output project path: {0}", ex.Message));
            return;
        }

        _targetBox.Text = target;
        if (Directory.Exists(target))
        {
            SetError(I18n.T("import.error.targetIsDirectory", "The output path is a folder. Choose a .layeron file path."));
            return;
        }

        var targetExists = File.Exists(target);
        if (targetExists)
        {
            var overwrite = await MessageBox.AskYesNoAsync(
                I18n.T("import.confirmOverwrite.message", "The project file already exists:\n{0}\n\nOverwrite it?", target),
                icon: PromptIconKind.Warning,
                owner: this);
            if (!overwrite || _closed)
                return;
        }

        SetError(null);
        var info = _projectInfo;
        var cts = new CancellationTokenSource();
        _importCts = cts;
        _isImporting = true;
        SetStep(WizardStep.Importing);
        _progressBar.Value = 0;
        _progressStage.Text = I18n.T("import.progress.preparing", "Preparing import...");
        _progressDetail.Text = string.Empty;

        var progress = new CallbackProgress<LegacyImportProgress>(value => PostToUi(() => ApplyProgress(value)));

        try
        {
            var result = await Task.Run(
                () => LegacyProjectImporter.Import(
                    info, target, overwrite: targetExists, progress: progress, cancellationToken: cts.Token),
                cts.Token);
            if (_closed)
                return;

            _result = result;
            PopulateDone(result);
            SetError(null);
            SetStep(WizardStep.Done);
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
            {
                SetStep(WizardStep.Review);
                SetError(I18n.T("import.error.cancelled", "Import cancelled. No project file was changed."));
            }
        }
        catch (Exception ex)
        {
            _log?.Error($"Legacy project import failed: {ex.Message}", ex);
            if (!_closed)
            {
                SetStep(WizardStep.Review);
                SetError(I18n.T("import.error.failed", "Import failed: {0}", ex.Message));
            }
        }
        finally
        {
            _isImporting = false;
            if (ReferenceEquals(_importCts, cts))
            {
                _importCts = null;
                cts.Dispose();
            }

            if (!_closed)
                RefreshButtons();
        }
    }

    private async Task OpenImportedProjectAsync()
    {
        if (_result is null || _closed)
            return;

        var path = _result.TargetPath;
        try
        {
            await _openProject(path);
        }
        catch (Exception ex)
        {
            _log?.Error($"Failed to open imported project '{path}': {ex.Message}", ex);
            if (!_closed)
                SetError(I18n.T("import.error.openFailed", "Could not open the imported project: {0}", ex.Message));
            return;
        }

        if (_closed)
            return;
        _forceClose = true;
        Close();
    }

    private void CancelImport()
    {
        if (!_isImporting)
            return;

        _importCts?.Cancel();
        _progressStage.Text = I18n.T("import.progress.cancelling", "Cancelling import...");
        _progressDetail.Text = string.Empty;
    }

    private void PopulateReview(LegacyProjectInfo info)
    {
        var volume = info.Volume;
        var elementType = volume.ElementType == Layeron.Big3DArray.PixelElementType.Byte
            ? I18n.T("import.elementType.byte", "8-bit")
            : I18n.T("import.elementType.ushort", "16-bit");
        var encoding = volume.IsCompressed
            ? I18n.T("import.encoding.gzip", "GZip")
            : I18n.T("import.encoding.raw", "Raw");

        _reviewSummary.Text = string.Join(
            "\n",
            I18n.T(
                "import.review.volume",
                "Volume: {0} × {1} × {2} ({3})",
                volume.Width, volume.Height, volume.Depth, elementType),
            I18n.T(
                "import.review.volumeDetails",
                "Source file: {0}\nBlock grid: {1} × {2} × {3} ({4} blocks)\nEncoding: {5}",
                Path.GetFileName(volume.Path),
                volume.BlocksX, volume.BlocksY, volume.BlocksZ, volume.BlockCount, encoding));

        _maskListHeader.Text = I18n.T("import.review.masks", "Masks ({0})", info.Masks.Count);
        _maskList.Clear();
        if (info.Masks.Count == 0)
        {
            _maskList.Add(Muted(new TextBlock
            {
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Text = I18n.T(
                    "import.review.noMasks",
                    "No .b3m mask files were found. Only the volume will be imported."),
            }));
        }
        else
        {
            foreach (var mask in info.Masks)
                _maskList.Add(BuildMaskRow(mask));
        }
    }

    private static UIElement BuildMaskRow(LegacyMaskHeader mask)
    {
        var chip = new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = 2,
            BorderThickness = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Color.FromArgb(mask.A, mask.R, mask.G, mask.B),
        };
        chip.WithTheme((theme, border) => border.BorderBrush = theme.Palette.ControlBorder);

        var visibility = mask.Visible
            ? I18n.T("import.mask.visible", "Visible")
            : I18n.T("import.mask.hidden", "Hidden");
        var meta = Muted(new TextBlock
        {
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Text = I18n.T(
                "import.mask.meta",
                "{0} · {1} × {2} × {3} · {4}",
                Path.GetFileName(mask.Path), mask.Width, mask.Height, mask.Depth, visibility),
        });

        var text = new StackPanel { Orientation = Orientation.Vertical, Spacing = 1 };
        text.Add(new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = string.IsNullOrEmpty(mask.Name)
                ? Path.GetFileNameWithoutExtension(mask.Path)
                : mask.Name,
        });
        text.Add(meta);

        var row = new Grid { Spacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
        row.Add(chip);
        Grid.SetColumn(text, 1);
        row.Add(text);
        return row;
    }

    private void PopulateDone(LegacyImportResult result)
    {
        _doneSummary.Text = string.Join(
            "\n",
            I18n.T("import.done.target", "Project: {0}", result.TargetPath),
            I18n.T("import.done.volume", "Volume blocks: {0}", result.VolumeBlocks),
            I18n.T(
                "import.done.masks",
                "Masks imported: {0} ({1} stored blocks)",
                result.MaskCount, result.StoredMaskBlocks),
            I18n.T("import.done.elapsed", "Elapsed: {0:0.0} s", result.Elapsed.TotalSeconds));
    }

    private void ApplyProgress(LegacyImportProgress progress)
    {
        if (_closed)
            return;

        _progressBar.Value = Math.Clamp(progress.Fraction * 100.0, 0.0, 100.0);
        _progressStage.Text = progress.Stage switch
        {
            LegacyImportStage.Preparing => I18n.T("import.progress.preparing", "Preparing import..."),
            LegacyImportStage.WritingVolume => I18n.T("import.progress.writingVolume", "Writing volume..."),
            LegacyImportStage.WritingMasks => string.IsNullOrWhiteSpace(progress.LayerName)
                ? I18n.T("import.progress.writingMasks", "Writing masks...")
                : I18n.T("import.progress.writingMask", "Writing mask: {0}", progress.LayerName),
            LegacyImportStage.Finalizing => I18n.T("import.progress.finalizing", "Finalizing project..."),
            _ => string.Empty,
        };
        _progressDetail.Text = progress.TotalBlocks > 0
            ? I18n.T(
                "import.progress.blocks",
                "{0} / {1} blocks",
                progress.CompletedBlocks, progress.TotalBlocks)
            : string.Empty;
    }

    private void SetStep(WizardStep step)
    {
        _step = step;
        _sourcePanel.IsVisible = step == WizardStep.Source;
        _reviewPanel.IsVisible = step == WizardStep.Review;
        _importingPanel.IsVisible = step == WizardStep.Importing;
        _donePanel.IsVisible = step == WizardStep.Done;

        switch (step)
        {
            case WizardStep.Source:
                _stepText.Text = I18n.T("import.step.sourceIndicator", "Step 1 of 3");
                _titleText.Text = I18n.T("import.step.source.title", "Import Legacy Project");
                _descriptionText.Text = I18n.T(
                    "import.step.source.description",
                    "Choose a folder containing volume.b3d and its .b3m mask files. Nothing in the source folder is changed.");
                break;
            case WizardStep.Review:
                _stepText.Text = I18n.T("import.step.reviewIndicator", "Step 2 of 3");
                _titleText.Text = I18n.T("import.step.review.title", "Review Import");
                _descriptionText.Text = I18n.T(
                    "import.step.review.description",
                    "Check the detected volume and masks, choose the output project path, then start the import.");
                break;
            case WizardStep.Importing:
                _stepText.Text = I18n.T("import.step.reviewIndicator", "Step 2 of 3");
                _titleText.Text = I18n.T("import.step.importing.title", "Importing...");
                _descriptionText.Text = I18n.T(
                    "import.step.importing.description",
                    "Writing and verifying the new project. The source files are not modified.");
                break;
            case WizardStep.Done:
                _stepText.Text = I18n.T("import.step.doneIndicator", "Step 3 of 3");
                _titleText.Text = I18n.T("import.step.done.title", "Import Complete");
                _descriptionText.Text = I18n.T(
                    "import.step.done.description",
                    "The new Layeron project was created successfully.");
                break;
        }

        RefreshButtons();
    }

    private void RefreshButtons()
    {
        if (_closed)
            return;

        _backButton.IsVisible = _step == WizardStep.Review;
        _backButton.IsEnabled = !_isInspecting && !_isImporting;

        _primaryButton.IsVisible = _step != WizardStep.Importing;
        _primaryButton.IsEnabled = !_isInspecting && !_isImporting;

        _cancelButton.IsEnabled = true;

        switch (_step)
        {
            case WizardStep.Source:
                _primaryButton.Content(_isInspecting
                    ? I18n.T("import.action.inspecting", "Inspecting...")
                    : I18n.T("import.action.next", "Next"));
                _cancelButton.Content(I18n.T("import.action.cancel", "Cancel"));
                break;
            case WizardStep.Review:
                _primaryButton.Content(I18n.T("import.action.import", "Import"));
                _cancelButton.Content(I18n.T("import.action.cancel", "Cancel"));
                break;
            case WizardStep.Importing:
                _cancelButton.Content(I18n.T("import.action.cancelImport", "Cancel Import"));
                break;
            case WizardStep.Done:
                _primaryButton.Content(I18n.T("import.action.openProject", "Open Project"));
                _cancelButton.Content(I18n.T("import.action.close", "Close"));
                break;
        }

        _browseSourceButton.IsEnabled = !_isInspecting && !_isImporting;
        _browseTargetButton.IsEnabled = !_isInspecting && !_isImporting;
        _sourceBox.IsEnabled = !_isInspecting && !_isImporting;
        _targetBox.IsEnabled = !_isImporting;
    }

    private void SetError(string? message)
    {
        _errorText.Text = message ?? string.Empty;
        _errorText.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private void OnClosing(ClosingEventArgs e)
    {
        if (_closed || _forceClose || !_isImporting || _confirmingClose)
            return;

        e.Cancel = true;
        ConfirmCloseDuringImportAsync();
    }

    private async void ConfirmCloseDuringImportAsync()
    {
        if (_confirmingClose)
            return;
        _confirmingClose = true;
        try
        {
            var confirmed = await MessageBox.AskYesNoAsync(
                I18n.T("import.confirmCancel.message", "The import is still running. Cancel it and close this window?"),
                icon: PromptIconKind.Warning,
                owner: this);
            if (!confirmed || _closed)
                return;

            _importCts?.Cancel();
            _forceClose = true;
            Close();
        }
        finally
        {
            _confirmingClose = false;
        }
    }

    private void OnClosed()
    {
        if (_closed)
            return;
        _closed = true;
        _forceClose = true;
        _inspectCts?.Cancel();
        _importCts?.Cancel();
        Closing -= OnClosing;
        Closed -= OnClosed;
    }

    private void PostToUi(Action action)
    {
        if (_closed)
            return;

        var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
        if (dispatcher is null || dispatcher.IsOnUIThread)
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            if (!_closed)
                action();
        });
    }

    private void UpdateAutoTarget(string? sourcePath)
    {
        var autoTarget = ComputeAutoTarget(sourcePath);
        if (autoTarget is null)
            return;

        if (string.IsNullOrWhiteSpace(_targetBox.Text) ||
            string.Equals(_targetBox.Text, _lastAutoTarget, StringComparison.OrdinalIgnoreCase))
        {
            _targetBox.Text = autoTarget;
        }

        _lastAutoTarget = autoTarget;
    }

    private static string? ComputeAutoTarget(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return null;
        try
        {
            var full = Path.GetFullPath(sourcePath.Trim());
            string directory;
            if (File.Exists(full))
            {
                directory = Path.GetDirectoryName(full) ?? full;
            }
            else
            {
                directory = full;
            }

            var trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(trimmed);
            if (string.IsNullOrWhiteSpace(name))
                name = "imported";
            var parent = Path.GetDirectoryName(trimmed);
            if (string.IsNullOrWhiteSpace(parent))
                parent = directory;
            return Path.Combine(parent, name + ".layeron");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? GetExistingDirectory(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        try
        {
            var full = Path.GetFullPath(text.Trim());
            if (Directory.Exists(full))
                return full;
            if (File.Exists(full))
                return Path.GetDirectoryName(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
        return null;
    }

    private static string? GetTargetInitialDirectory(string? sourcePath)
    {
        var auto = ComputeAutoTarget(sourcePath);
        if (auto is not null)
        {
            var directory = Path.GetDirectoryName(auto);
            if (!string.IsNullOrWhiteSpace(directory))
                return directory;
        }
        return GetExistingDirectory(sourcePath);
    }

    private static string GetDefaultTargetFileName(string? sourcePath)
    {
        var auto = ComputeAutoTarget(sourcePath);
        return auto is null ? "imported.layeron" : Path.GetFileName(auto);
    }

    private static string NormalizeTargetPath(string text)
    {
        var full = Path.GetFullPath(text.Trim());
        return EnsureLayeronExtension(full);
    }

    private static string EnsureLayeronExtension(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        return full.EndsWith(".layeron", StringComparison.OrdinalIgnoreCase)
            ? full
            : full + ".layeron";
    }

    private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
