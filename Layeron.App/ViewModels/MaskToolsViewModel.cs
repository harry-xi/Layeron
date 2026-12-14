using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using Dock.Model.ReactiveUI.Controls;
using Layeron.App.Layout;
using Layeron.App.Logging;
using Layeron.App.Masks;
using Layeron.App.Models;
using Layeron.App.Session;
using Layeron.App.Tools;
using Layeron.Big3DArray;
using Layeron.Plugin.Abstractions;
using ReactiveUI;
using RxVoid = ReactiveUI.Primitives.RxVoid;

namespace Layeron.App.ViewModels;

/// <summary>
/// The mask tools panel: the batch operations that act on whole mask layers rather than on a slice
/// gesture - boolean combinations of two layers, clipping against an axis-aligned box, and region
/// growing from a seed picked on a slice.
/// <para>
/// Every operation follows the same shape: snapshot the inputs on the UI thread, compute on the
/// thread pool against that stable input, then publish a new layer and refresh the views. Nothing
/// mutates an existing layer, so a failed or cancelled operation cannot leave a mask half-changed.
/// All three operations finish in tens to a few hundred milliseconds on a 1361³ mask, so the panel
/// only shows a busy note while one runs; a bar appears after half a second and a real percentage
/// after a second and a half, for slow disks and much larger volumes.
/// </para>
/// </summary>
public sealed class MaskToolsViewModel : Tool, IDockableIdentity, IDisposable
{
    private const string GrowToolId = "layeron.tools.regiongrow";

    /// <summary>Delay before a running note becomes a visible busy bar.</summary>
    private static readonly TimeSpan WaitingThreshold = TimeSpan.FromMilliseconds(500);

    /// <summary>Delay before the busy bar shows the real percentage.</summary>
    private static readonly TimeSpan ProgressThreshold = TimeSpan.FromMilliseconds(1500);

    private readonly ISessionManager _sessions;
    private readonly IDisposable _sessionSubscription;
    private readonly DispatcherTimer _stageTimer;
    private MaskManagerViewModel? _masks;
    private SharedDataSourceViewModel? _shared;
    private SliceToolService? _tools;

    private CancellationTokenSource? _work;
    private long _jobStartTicks;
    private int _generation;
    private bool _busy;
    private bool _disposed;
    private bool _showWaiting;
    private bool _showProgress;
    private double _progressValue;
    private string _status = "就绪";

    private MaskLayer? _selectedLeft;
    private MaskLayer? _selectedRight;
    private MaskLayer? _selectedClip;
    private MaskLayer? _selectedGrow;
    private MaskOperationChoice _selectedOperation;
    private int _selectedClipMode;
    private int _selectedConnectivity = 1;
    private double _boxMinX, _boxMinY, _boxMinZ, _boxMaxX, _boxMaxY, _boxMaxZ;
    private double _boxSize = 128;
    private double _seedX, _seedY, _seedZ;
    private int _selectedSection;

    public MaskToolsViewModel(ISessionManager sessions)
    {
        _sessions = sessions;
        Title = "掩膜工具";
        Id = DockableIds.MaskTools;
        CanClose = true;
        CanDockAsDocument = false;

        _selectedOperation = Operations[0];

        BooleanCommand = ReactiveCommand.Create(RunBoolean);
        ClipCommand = ReactiveCommand.Create(RunClip);
        GrowCommand = ReactiveCommand.Create(RunGrow);
        CancelCommand = ReactiveCommand.Create(Cancel);
        ShowBooleanCommand = ReactiveCommand.Create(() => { SelectedSection = BooleanSection; });
        ShowClipCommand = ReactiveCommand.Create(() => { SelectedSection = ClipSection; });
        ShowGrowCommand = ReactiveCommand.Create(() => { SelectedSection = GrowSection; });
        UseCrosshairSeedCommand = ReactiveCommand.Create(SeedFromCrosshair);
        ActivateSeedToolCommand = ReactiveCommand.Create(ActivateSeedTool);
        WholeVolumeCommand = ReactiveCommand.Create(WholeVolume);
        CenterBoxCommand = ReactiveCommand.Create(CenterBoxOnCrosshair);

        _stageTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _stageTimer.Tick += OnStageTick;

        _sessionSubscription = _sessions.CurrentSession.Subscribe(AttachSession);
    }

    public string TypeId => DockableIds.MaskTools;

    // ── Shared state ──────────────────────────────────────────────────

    /// <summary>Mask layers of the current session, in display order.</summary>
    public ObservableCollection<MaskLayer> Layers { get; } = [];

    /// <summary>Boolean operations offered by the panel.</summary>
    public IReadOnlyList<MaskOperationChoice> Operations { get; } =
    [
        new(MaskBooleanOperation.Union, "并集 A ∪ B"),
        new(MaskBooleanOperation.Intersect, "交集 A ∩ B"),
        new(MaskBooleanOperation.Subtract, "差集 A − B"),
        new(MaskBooleanOperation.ExclusiveOr, "对称差 A △ B")
    ];

    /// <summary>What a box clip does with the voxels inside the box.</summary>
    public IReadOnlyList<string> ClipModes { get; } = ["保留盒内（盒外清空）", "移除盒内（盒外保留）"];

    /// <summary>Connectivity of the region grow.</summary>
    public IReadOnlyList<string> Connectivities { get; } = ["6 连通", "26 连通"];

    public bool HasLayers => Layers.Count > 0;

    public bool HasVolume => _shared?.Array != null;

    public int VolumeX => _shared?.Array?.X ?? 0;
    public int VolumeY => _shared?.Array?.Y ?? 0;
    public int VolumeZ => _shared?.Array?.Z ?? 0;

    /// <summary>Highest valid voxel index per axis, used as the upper bound of the input boxes.</summary>
    public double MaxX => Math.Max(0, VolumeX - 1);
    public double MaxY => Math.Max(0, VolumeY - 1);
    public double MaxZ => Math.Max(0, VolumeZ - 1);

    // ── Selections ────────────────────────────────────────────────────

    public MaskLayer? SelectedLeft
    {
        get => _selectedLeft;
        set => this.RaiseAndSetIfChanged(ref _selectedLeft, value);
    }

    public MaskLayer? SelectedRight
    {
        get => _selectedRight;
        set => this.RaiseAndSetIfChanged(ref _selectedRight, value);
    }

    public MaskLayer? SelectedClip
    {
        get => _selectedClip;
        set => this.RaiseAndSetIfChanged(ref _selectedClip, value);
    }

    public MaskLayer? SelectedGrow
    {
        get => _selectedGrow;
        set => this.RaiseAndSetIfChanged(ref _selectedGrow, value);
    }

    public MaskOperationChoice SelectedOperation
    {
        get => _selectedOperation;
        set => this.RaiseAndSetIfChanged(ref _selectedOperation, value ?? Operations[0]);
    }

    public int SelectedClipMode
    {
        get => _selectedClipMode;
        set => this.RaiseAndSetIfChanged(ref _selectedClipMode, Math.Clamp(value, 0, ClipModes.Count - 1));
    }

    public int SelectedConnectivity
    {
        get => _selectedConnectivity;
        set => this.RaiseAndSetIfChanged(ref _selectedConnectivity, Math.Clamp(value, 0, 1));
    }

    // ── Box bounds (inclusive voxel indices) ──────────────────────────

    public double BoxMinX
    {
        get => _boxMinX;
        set => this.RaiseAndSetIfChanged(ref _boxMinX, Math.Clamp(value, 0, MaxX));
    }

    public double BoxMinY
    {
        get => _boxMinY;
        set => this.RaiseAndSetIfChanged(ref _boxMinY, Math.Clamp(value, 0, MaxY));
    }

    public double BoxMinZ
    {
        get => _boxMinZ;
        set => this.RaiseAndSetIfChanged(ref _boxMinZ, Math.Clamp(value, 0, MaxZ));
    }

    public double BoxMaxX
    {
        get => _boxMaxX;
        set => this.RaiseAndSetIfChanged(ref _boxMaxX, Math.Clamp(value, 0, MaxX));
    }

    public double BoxMaxY
    {
        get => _boxMaxY;
        set => this.RaiseAndSetIfChanged(ref _boxMaxY, Math.Clamp(value, 0, MaxY));
    }

    public double BoxMaxZ
    {
        get => _boxMaxZ;
        set => this.RaiseAndSetIfChanged(ref _boxMaxZ, Math.Clamp(value, 0, MaxZ));
    }

    /// <summary>Side length used by "以十字线取盒": a cube centred on the crosshair.</summary>
    public double BoxSize
    {
        get => _boxSize;
        set => this.RaiseAndSetIfChanged(ref _boxSize, Math.Clamp(value, 1, 8192));
    }

    // ── Section selection ─────────────────────────────────────────────

    /// <summary>Index of the boolean operation section in the panel's vertical tabs.</summary>
    public const int BooleanSection = 0;

    /// <summary>Index of the box clip section.</summary>
    public const int ClipSection = 1;

    /// <summary>Index of the region grow section.</summary>
    public const int GrowSection = 2;

    /// <summary>
    /// Which operation the panel shows. The three operations live behind a narrow vertical rail
    /// inside the tool window (which is itself a dock tab, so a horizontal strip would read as tabs
    /// inside tabs). The index lives here so the panel can switch itself to the grow section when a
    /// seed is picked on a slice.
    /// </summary>
    public int SelectedSection
    {
        get => _selectedSection;
        set
        {
            var clamped = Math.Clamp(value, BooleanSection, GrowSection);
            if (_selectedSection == clamped)
                return;

            _selectedSection = clamped;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(IsBooleanSelected));
            this.RaisePropertyChanged(nameof(IsClipSelected));
            this.RaisePropertyChanged(nameof(IsGrowSelected));
        }
    }

    public bool IsBooleanSelected => _selectedSection == BooleanSection;

    public bool IsClipSelected => _selectedSection == ClipSection;

    public bool IsGrowSelected => _selectedSection == GrowSection;

    // ── Region grow seed ──────────────────────────────────────────────

    public bool HasSeed => _tools?.Seed != null;

    public string SeedText
    {
        get
        {
            if (_tools?.Seed is not { } seed)
                return "尚未选择种子：选择「区域生长」工具后，在切片上单击掩膜体素（Esc 清除）。";

            return $"种子 ({seed.X}, {seed.Y}, {seed.Z}) ← {seed.Layer.Name}";
        }
    }

    public double SeedX
    {
        get => _seedX;
        set => this.RaiseAndSetIfChanged(ref _seedX, Math.Clamp(value, 0, MaxX));
    }

    public double SeedY
    {
        get => _seedY;
        set => this.RaiseAndSetIfChanged(ref _seedY, Math.Clamp(value, 0, MaxY));
    }

    public double SeedZ
    {
        get => _seedZ;
        set => this.RaiseAndSetIfChanged(ref _seedZ, Math.Clamp(value, 0, MaxZ));
    }

    // ── Busy state ────────────────────────────────────────────────────

    public bool IsBusy => _busy;

    /// <summary>True once the job has run for half a second; shows the busy bar.</summary>
    public bool ShowWaiting => _showWaiting;

    /// <summary>True once the job has run long enough for a real percentage.</summary>
    public bool ShowProgress => _showProgress;

    public bool ShowBusyBar => _busy && (_showWaiting || _showProgress);

    public bool IsProgressIndeterminate => !_showProgress;

    /// <summary>Percentage in [0, 100] of the running job.</summary>
    public double ProgressValue
    {
        get => _progressValue;
        private set => this.RaiseAndSetIfChanged(ref _progressValue, value);
    }

    public string StatusText
    {
        get => _status;
        private set => this.RaiseAndSetIfChanged(ref _status, value);
    }

    // ── Commands ──────────────────────────────────────────────────────

    public ReactiveCommand<RxVoid, RxVoid> BooleanCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> ClipCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> GrowCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> CancelCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> ShowBooleanCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> ShowClipCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> ShowGrowCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> UseCrosshairSeedCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> ActivateSeedToolCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> WholeVolumeCommand { get; }
    public ReactiveCommand<RxVoid, RxVoid> CenterBoxCommand { get; }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _sessionSubscription.Dispose();
        _stageTimer.Stop();
        Cancel();
        DetachSession();
    }

    // ── Session binding ───────────────────────────────────────────────

    private void AttachSession(ISession? session)
    {
        DetachSession();

        // A job belongs to the session it was started for. Switching sessions (or closing the old
        // one) must not let its result land in the new session's masks.
        if (_busy)
        {
            ++_generation;
            _work?.Cancel();
            _work?.Dispose();
            _work = null;
            StopJob();
        }

        _masks = session?.MaskManager;
        _shared = session?.SharedData;
        _tools = session?.ToolService;

        if (_masks != null)
            _masks.MasksCollectionChanged += OnMasksChanged;

        if (_shared != null)
            _shared.PropertyChanged += OnSharedDataChanged;

        if (_tools != null)
            _tools.SeedChanged += OnSeedChanged;

        RebuildLayers();
        WholeVolume();
        AdoptSeed(_tools?.Seed);
        this.RaisePropertyChanged(nameof(HasVolume));
        this.RaisePropertyChanged(nameof(VolumeX));
        this.RaisePropertyChanged(nameof(VolumeY));
        this.RaisePropertyChanged(nameof(VolumeZ));
        this.RaisePropertyChanged(nameof(MaxX));
        this.RaisePropertyChanged(nameof(MaxY));
        this.RaisePropertyChanged(nameof(MaxZ));
    }

    private void DetachSession()
    {
        if (_masks != null)
            _masks.MasksCollectionChanged -= OnMasksChanged;

        if (_shared != null)
            _shared.PropertyChanged -= OnSharedDataChanged;

        if (_tools != null)
            _tools.SeedChanged -= OnSeedChanged;

        _masks = null;
        _shared = null;
        _tools = null;
    }

    private void OnMasksChanged() => RebuildLayers();

    private void OnSharedDataChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SharedDataSourceViewModel.Array))
            return;

        this.RaisePropertyChanged(nameof(HasVolume));
        this.RaisePropertyChanged(nameof(VolumeX));
        this.RaisePropertyChanged(nameof(VolumeY));
        this.RaisePropertyChanged(nameof(VolumeZ));
        this.RaisePropertyChanged(nameof(MaxX));
        this.RaisePropertyChanged(nameof(MaxY));
        this.RaisePropertyChanged(nameof(MaxZ));
        WholeVolume();
        RebuildLayers();
    }

    private void RebuildLayers()
    {
        if (_disposed)
            return;

        var previousLeft = SelectedLeft;
        var previousRight = SelectedRight;
        var previousClip = SelectedClip;
        var previousGrow = SelectedGrow;

        Layers.Clear();
        if (_masks != null)
        {
            foreach (var layer in _masks.Masks)
                Layers.Add(layer);
        }

        SelectedLeft = Pick(previousLeft);
        SelectedRight = Pick(previousRight) ?? Layers.FirstOrDefault(layer => !ReferenceEquals(layer, SelectedLeft));
        SelectedClip = Pick(previousClip);

        var active = _masks?.ActiveMask;
        SelectedGrow = Pick(previousGrow) ?? (active != null && Layers.Contains(active) ? active : null);

        this.RaisePropertyChanged(nameof(HasLayers));
        this.RaisePropertyChanged(nameof(SeedText));

        MaskLayer? Pick(MaskLayer? preferred) =>
            preferred != null && Layers.Contains(preferred) ? preferred : null;
    }

    private void OnSeedChanged() => AdoptSeed(_tools?.Seed);

    private void AdoptSeed(MaskSeed? seed)
    {
        if (seed is { } value)
        {
            // The seed carries the layer it was clicked in, so the panel follows the click: a user
            // who picks a seed in layer B must not grow layer A by accident.
            SelectedGrow = Layers.Contains(value.Layer) ? value.Layer : SelectedGrow;
            SeedX = value.X;
            SeedY = value.Y;
            SeedZ = value.Z;
            // The click happened on a slice, so switch to the section holding the grow button -
            // otherwise the seed would be stored out of sight.
            SelectedSection = GrowSection;
            StatusText = $"已选择种子 ({value.X}, {value.Y}, {value.Z})，点击「生长」生成新图层。";
        }

        this.RaisePropertyChanged(nameof(HasSeed));
        this.RaisePropertyChanged(nameof(SeedText));
    }

    // ── Operations ────────────────────────────────────────────────────

    private void RunBoolean()
    {
        var left = SelectedLeft;
        var right = SelectedRight;
        if (left?.Bitmap is not { } leftBitmap || right?.Bitmap is not { } rightBitmap)
        {
            StatusText = "请选择两个掩膜图层。";
            return;
        }

        if (!leftBitmap.MatchesDimensions(rightBitmap.SizeX, rightBitmap.SizeY, rightBitmap.SizeZ))
        {
            StatusText = "两个掩膜的尺寸不一致，无法运算。";
            return;
        }

        var operation = SelectedOperation.Operation;
        if (!TryBeginJob(BuildBooleanStatus(operation, left.Name, right.Name)))
            return;

        var ct = _work!.Token;
        var generation = _generation;

        Big3DBitMap leftInput;
        Big3DBitMap rightInput;
        try
        {
            leftInput = StableInput(left, ct);
            rightInput = StableInput(right, ct);
        }
        catch (OperationCanceledException)
        {
            EndJobCancelled();
            return;
        }
        catch (Exception ex)
        {
            EndJobFailed("读取源掩膜失败", ex);
            return;
        }

        Task.Run(
                () => MaskBooleanOps.Apply(leftInput, rightInput, operation, ct, fraction => PostProgress(generation, fraction)),
                ct)
            .ContinueWith(
                task => Dispatcher.UIThread.Post(() => FinishBoolean(task, generation, left, right, operation)),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
    }

    private void FinishBoolean(
        Task<Big3DBitMap> task,
        int generation,
        MaskLayer left,
        MaskLayer right,
        MaskBooleanOperation operation)
    {
        if (generation != _generation)
            return;

        if (!EndJob(task, out var result))
            return;

        var name = $"{MaskOperationChoice.Verb(operation)} {left.Name} {MaskOperationChoice.Operator(operation)} {right.Name}";
        PublishLayer(result!, name, left.Color);
        StatusText = $"已生成「{name}」（{MaskOperationChoice.Verb(operation)}）。";
        Log.Info("Masks", "Boolean {Operation} of '{Left}' and '{Right}' finished in {Elapsed} ms",
            operation, left.Name, right.Name, ElapsedMs());
    }

    private void RunClip()
    {
        var layer = SelectedClip;
        if (layer?.Bitmap is not { } bitmap)
        {
            StatusText = "请选择要裁剪的掩膜图层。";
            return;
        }

        var box = new MaskBox(
            (int)Math.Round(Math.Min(BoxMinX, BoxMaxX)),
            (int)Math.Round(Math.Min(BoxMinY, BoxMaxY)),
            (int)Math.Round(Math.Min(BoxMinZ, BoxMaxZ)),
            (int)Math.Round(Math.Max(BoxMinX, BoxMaxX)),
            (int)Math.Round(Math.Max(BoxMinY, BoxMaxY)),
            (int)Math.Round(Math.Max(BoxMinZ, BoxMaxZ)));

        var mode = SelectedClipMode == 0 ? MaskBoxClipMode.KeepInside : MaskBoxClipMode.RemoveInside;
        var label = mode == MaskBoxClipMode.KeepInside ? "盒内裁剪" : "盒外裁剪";

        if (!TryBeginJob($"正在{label}「{layer.Name}」…（可取消）"))
            return;

        var ct = _work!.Token;
        var generation = _generation;

        Big3DBitMap input;
        try
        {
            input = StableInput(layer, ct);
        }
        catch (OperationCanceledException)
        {
            EndJobCancelled();
            return;
        }
        catch (Exception ex)
        {
            EndJobFailed("读取源掩膜失败", ex);
            return;
        }

        Task.Run(
                () => MaskBoxClip.Clip(input, box, mode, ct, fraction => PostProgress(generation, fraction)),
                ct)
            .ContinueWith(
                task => Dispatcher.UIThread.Post(() => FinishClip(task, generation, layer, box, mode, label)),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);

        Log.Info("Masks", "Clipping '{Layer}' to box [{MinX}..{MaxX}, {MinY}..{MaxY}, {MinZ}..{MaxZ}] ({Mode})",
            layer.Name, box.MinX, box.MaxX, box.MinY, box.MaxY, box.MinZ, box.MaxZ, mode);
    }

    private void FinishClip(
        Task<Big3DBitMap> task,
        int generation,
        MaskLayer layer,
        MaskBox box,
        MaskBoxClipMode mode,
        string label)
    {
        if (generation != _generation)
            return;

        if (!EndJob(task, out var result))
            return;

        var name = $"{label} ← {layer.Name}";
        PublishLayer(result!, name, layer.Color);
        StatusText = $"已生成「{name}」（盒子 {box.MinX}–{box.MaxX}, {box.MinY}–{box.MaxY}, {box.MinZ}–{box.MaxZ}）。";
        Log.Info("Masks", "Box clip of '{Layer}' finished in {Elapsed} ms", layer.Name, ElapsedMs());
    }

    private void RunGrow()
    {
        var layer = SelectedGrow;
        if (layer?.Bitmap is not { } bitmap)
        {
            StatusText = "请选择要生长的掩膜图层。";
            return;
        }

        var connectivity26 = SelectedConnectivity == 1;

        // The seed comes from the slice tool; the coordinate fields are the manual fallback (and
        // what "用十字线" fills), so a user can grow without leaving the panel.
        var seedX = (int)Math.Round(SeedX);
        var seedY = (int)Math.Round(SeedY);
        var seedZ = (int)Math.Round(SeedZ);

        if ((uint)seedX >= (uint)bitmap.SizeX || (uint)seedY >= (uint)bitmap.SizeY || (uint)seedZ >= (uint)bitmap.SizeZ)
        {
            StatusText = "种子坐标超出掩膜范围。";
            return;
        }

        if (!bitmap[seedX, seedY, seedZ])
        {
            StatusText = $"种子 ({seedX}, {seedY}, {seedZ}) 在「{layer.Name}」中未设置。";
            return;
        }

        if (!TryBeginJob($"正在生长「{layer.Name}」· 种子 ({seedX}, {seedY}, {seedZ})…"))
            return;

        var ct = _work!.Token;
        var generation = _generation;

        // The grow reads one stable picture: the layer can be painted while it runs, and a
        // background thread must never read a bitmap the UI thread mutates.
        Big3DBitMap snapshot;
        try
        {
            snapshot = StableInput(layer, ct);
        }
        catch (OperationCanceledException)
        {
            EndJobCancelled();
            return;
        }
        catch (Exception ex)
        {
            EndJobFailed("读取源掩膜失败", ex);
            return;
        }

        Task.Run(
                () => MaskRegionGrow.Grow(
                    snapshot,
                    seedX, seedY, seedZ,
                    connectivity26,
                    ct),
                ct)
            .ContinueWith(
                task => Dispatcher.UIThread.Post(() => FinishGrow(task, generation, layer, seedX, seedY, seedZ)),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
    }

    private void FinishGrow(Task<Big3DBitMap> task, int generation, MaskLayer layer, int seedX, int seedY, int seedZ)
    {
        if (generation != _generation)
            return;

        if (!EndJob(task, out var result))
            return;

        if (result!.OccupiedBlockCount == 0)
        {
            StatusText = "生长结果为空（种子所在体素没有连通区域）。";
            return;
        }

        var name = $"区域生长 ← {layer.Name}";
        PublishLayer(result, name, layer.Color);
        StatusText = $"已生成「{name}」· 种子 ({seedX}, {seedY}, {seedZ})。";
        Log.Info("Masks", "Region grow of '{Layer}' from ({X}, {Y}, {Z}) finished in {Elapsed} ms",
            layer.Name, seedX, seedY, seedZ, ElapsedMs());
    }

    /// <summary>
    /// The bitmap a background operation may read. Only the active layer can be painted, so an
    /// inactive layer is safe to read directly; the active one is snapshotted on the UI thread
    /// first (a block copy, a few milliseconds even for a 100-million-voxel mask).
    /// </summary>
    private Big3DBitMap StableInput(MaskLayer layer, CancellationToken ct)
    {
        var bitmap = layer.Bitmap ?? throw new InvalidOperationException("The mask layer has no bitmap.");
        return ReferenceEquals(layer, _masks?.ActiveMask) ? MaskBlockOps.Clone(bitmap, ct) : bitmap;
    }

    private void PublishLayer(Big3DBitMap bitmap, string name, Avalonia.Media.Color color)
    {
        if (_masks == null)
            return;

        var layer = new MaskLayer
        {
            Name = name,
            Color = color,
            IsVisible = true,
            Bitmap = bitmap
        };

        _masks.AddLayer(layer);
        _masks.RaiseMasksContentChanged();
    }

    // ── Seed helpers ──────────────────────────────────────────────────

    private void ActivateSeedTool()
    {
        if (_tools == null)
            return;

        _tools.ActivateTool(GrowToolId);
        StatusText = "在切片上单击掩膜体素选择种子；Esc 清除种子。";
    }

    private void SeedFromCrosshair()
    {
        if (_shared?.Array == null)
            return;

        SeedX = _shared.CurrentX;
        SeedY = _shared.CurrentY;
        SeedZ = _shared.CurrentZ;
        StatusText = $"种子取自十字线 ({_shared.CurrentX}, {_shared.CurrentY}, {_shared.CurrentZ})。";
    }

    private void WholeVolume()
    {
        BoxMinX = 0;
        BoxMinY = 0;
        BoxMinZ = 0;
        BoxMaxX = MaxX;
        BoxMaxY = MaxY;
        BoxMaxZ = MaxZ;
    }

    private void CenterBoxOnCrosshair()
    {
        if (_shared?.Array == null)
            return;

        var box = MaskBox.Centered(_shared.CurrentX, _shared.CurrentY, _shared.CurrentZ, (int)Math.Round(BoxSize));
        var clamped = box.Clamp(VolumeX, VolumeY, VolumeZ);
        BoxMinX = clamped.MinX;
        BoxMinY = clamped.MinY;
        BoxMinZ = clamped.MinZ;
        BoxMaxX = clamped.MaxX;
        BoxMaxY = clamped.MaxY;
        BoxMaxZ = clamped.MaxZ;
    }

    // ── Job plumbing ──────────────────────────────────────────────────

    private bool TryBeginJob(string status)
    {
        if (_busy || _disposed)
        {
            StatusText = "已有运算在进行，请等待完成或点击取消。";
            return false;
        }

        _work?.Dispose();
        _work = new CancellationTokenSource();
        ++_generation;

        _busy = true;
        _showWaiting = false;
        _showProgress = false;
        ProgressValue = 0;
        StatusText = status;
        _jobStartTicks = Stopwatch.GetTimestamp();
        _stageTimer.Start();

        this.RaisePropertyChanged(nameof(IsBusy));
        this.RaisePropertyChanged(nameof(ShowWaiting));
        this.RaisePropertyChanged(nameof(ShowProgress));
        this.RaisePropertyChanged(nameof(ShowBusyBar));
        this.RaisePropertyChanged(nameof(IsProgressIndeterminate));
        return true;
    }

    /// <summary>Unwraps a finished job; reports cancellation and faults and returns the result.</summary>
    private bool EndJob(Task<Big3DBitMap> task, out Big3DBitMap? result)
    {
        result = null;

        if (task.IsCanceled)
        {
            EndJobCancelled();
            return false;
        }

        if (task.IsFaulted)
        {
            EndJobFailed("运算失败", task.Exception?.GetBaseException());
            return false;
        }

        result = task.Result;
        EndJobCompleted();
        return true;
    }

    private void EndJobCompleted()
    {
        _work?.Dispose();
        _work = null;
        StopJob();
    }

    private void EndJobCancelled()
    {
        _work?.Dispose();
        _work = null;
        StopJob();
        StatusText = "已取消。";
    }

    private void EndJobFailed(string what, Exception? exception)
    {
        _work?.Dispose();
        _work = null;
        StopJob();
        StatusText = $"{(what)}：{exception?.Message ?? "未知错误"}";
        if (exception != null)
            Log.Error("Masks", exception, "{What}", what);
    }

    private void StopJob()
    {
        _busy = false;
        _showWaiting = false;
        _showProgress = false;
        _stageTimer.Stop();
        ProgressValue = 0;
        this.RaisePropertyChanged(nameof(IsBusy));
        this.RaisePropertyChanged(nameof(ShowWaiting));
        this.RaisePropertyChanged(nameof(ShowProgress));
        this.RaisePropertyChanged(nameof(ShowBusyBar));
        this.RaisePropertyChanged(nameof(IsProgressIndeterminate));
    }

    private void Cancel()
    {
        if (_busy)
        {
            _work?.Cancel();
            StatusText = "正在取消…";
        }
    }

    private void OnStageTick(object? sender, EventArgs e)
    {
        if (!_busy)
        {
            _stageTimer.Stop();
            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(_jobStartTicks);

        if (!_showWaiting && elapsed >= WaitingThreshold)
        {
            _showWaiting = true;
            this.RaisePropertyChanged(nameof(ShowWaiting));
            this.RaisePropertyChanged(nameof(ShowBusyBar));
            this.RaisePropertyChanged(nameof(IsProgressIndeterminate));
        }

        if (!_showProgress && elapsed >= ProgressThreshold)
        {
            _showProgress = true;
            this.RaisePropertyChanged(nameof(ShowProgress));
            this.RaisePropertyChanged(nameof(ShowBusyBar));
            this.RaisePropertyChanged(nameof(IsProgressIndeterminate));
        }

        if (_showWaiting && _showProgress)
            _stageTimer.Stop();
    }

    private void PostProgress(int generation, double fraction) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _generation || !_busy)
                return;
            ProgressValue = Math.Clamp(fraction, 0, 1) * 100;
        });

    private long ElapsedMs() =>
        (long)Stopwatch.GetElapsedTime(_jobStartTicks).TotalMilliseconds;

    private static string BuildBooleanStatus(MaskBooleanOperation operation, string left, string right) =>
        $"正在计算 {MaskOperationChoice.Verb(operation)}「{left}」与「{right}」…（可取消）";
}

/// <summary>One entry of the boolean operation picker.</summary>
public sealed class MaskOperationChoice(MaskBooleanOperation operation, string label)
{
    public MaskBooleanOperation Operation { get; } = operation;

    public string Label { get; } = label;

    public override string ToString() => Label;

    /// <summary>Short name used in the status line and the result layer name.</summary>
    public static string Verb(MaskBooleanOperation operation) => operation switch
    {
        MaskBooleanOperation.Union => "并集",
        MaskBooleanOperation.Intersect => "交集",
        MaskBooleanOperation.Subtract => "差集",
        _ => "对称差"
    };

    /// <summary>Set operator rendered between the operand names.</summary>
    public static string Operator(MaskBooleanOperation operation) => operation switch
    {
        MaskBooleanOperation.Union => "∪",
        MaskBooleanOperation.Intersect => "∩",
        MaskBooleanOperation.Subtract => "−",
        _ => "△"
    };
}
