using Aprillz.MewUI;
using Layeron.App;
using Layeron.App.Host;
using Layeron.App.Input;
using Layeron.App.ViewModels;
using Layeron.App.Settings;
using Layeron.Contracts;
using Layeron.Contracts.UI;
using Layeron.Core;
using Layeron.Core.Masks;
using Layeron.Localization;
using Layeron.Plugin;

// VS-like density: 32 DIP title bar and 32 DIP toolbar (BaseControlHeight 24 + toolbar paddings).
ThemeManager.DefaultMetrics = ThemeMetrics.Default with { BaseControlHeight = 24 };

// Windows is the supported target. Linux (X11) and macOS registration is experimental
// scaffolding only and has not been validated as an actively supported platform.
if (OperatingSystem.IsWindows())
{
    Win32Platform.Register();
    MewVGWin32Backend.Register();
}
else if (OperatingSystem.IsLinux())
{
    X11Platform.Register();
    MewVGX11Backend.Register();
}
else if (OperatingSystem.IsMacOS())
{
    MacOSPlatform.Register();
    MewVGMacOSBackend.Register();
}
else
{
    throw new PlatformNotSupportedException(
        "Layeron supports Windows; Linux (X11) and macOS registration is experimental and unverified.");
}

var log = new AppLog();
MainWindow? app = null;
var unhandledErrorShown = false;
Application.DispatcherUnhandledException += e =>
{
    log.Error("Unhandled UI exception.", e.Exception);
    if (!unhandledErrorShown && app is not null)
    {
        unhandledErrorShown = true;
        app.ShowStatusMessage(I18n.T("tools.status.failed", "操作失败: {0}", e.Exception.Message));
    }
    e.Handled = true;
};

var localization = LocalizationBootstrap.Create(log);
I18n.Use(localization);
var sessionService = new SessionService();
var volumeService = new VolumeService();
using var maskService = new MaskService();

var settingsPath = Environment.GetEnvironmentVariable("LAYERON_SETTINGS_PATH");
if (string.IsNullOrWhiteSpace(settingsPath))
{
    var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    settingsPath = Path.Combine(appData, "Layeron", "settings.json");
}

using var settingsService = new SettingsService(settingsPath, warn: log.Warn);
using (var languageSection = settingsService.GetSection<LanguageSettings>(SettingsKeys.Host(LanguageSettings.SectionId)))
{
    var requestedLanguage = languageSection.Value.Culture;
    if (!localization.SetLanguage(requestedLanguage))
    {
        log.Warn(
            $"Language '{requestedLanguage}' is unavailable; falling back to '{localization.CurrentCultureName}'.");
    }
}

MewUIStringLocalizer.Apply(localization);
using var plugins = new PluginManager(log);
plugins.DefineRootContract<ISessionService>(sessionService, displayName: "Session");
plugins.DefineRootContract<IVolumeService>(volumeService, displayName: "Volume");
plugins.DefineRootContract<IMaskService>(maskService, displayName: "Masks");
plugins.DefineRootContract<ISettingsService>(settingsService, displayName: "Settings");
plugins.Points.DefinePoint<SettingsPageContribution>(
    displayName: "Settings pages",
    cardinality: ExtensionPointCardinality.Many);
plugins.Points.DefinePoint<CommandContribution>(
    displayName: "Commands",
    cardinality: ExtensionPointCardinality.Many);
plugins.Points.DefinePoint<InteractionBindingContribution>(
    displayName: "Interaction actions",
    cardinality: ExtensionPointCardinality.Many);

using var inputBindings = new InputBindingService(settingsService, plugins, log);
plugins.DefineRootContract<IInputBindingsService>(inputBindings, displayName: "Input");

using var state = new SliceViewerState(volumeService);

string? openPath = null;
int benchFrames = 0;
int benchBrushMoves = 0;
bool randomJumps = false;
bool openSettings = false;
bool openCurveEditor = false;
bool useCustomChrome = true;

for (var i = 0; i < args.Length; i++)
{
    if (string.Equals(args[i], "--open", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
        openPath = args[++i];
    else if (string.Equals(args[i], "--bench-slices", StringComparison.OrdinalIgnoreCase))
    {
        if (i + 1 < args.Length && int.TryParse(args[i + 1], out var frames))
        {
            benchFrames = frames;
            i++;
        }
        else
        {
            benchFrames = 60;
        }
    }
    else if (string.Equals(args[i], "--bench-brush", StringComparison.OrdinalIgnoreCase))
    {
        if (i + 1 < args.Length && int.TryParse(args[i + 1], out var moves))
        {
            benchBrushMoves = moves;
            i++;
        }
        else
        {
            benchBrushMoves = 40;
        }
    }
    else if (string.Equals(args[i], "--random-jumps", StringComparison.OrdinalIgnoreCase))
    {
        randomJumps = true;
    }
    else if (string.Equals(args[i], "--open-settings", StringComparison.OrdinalIgnoreCase))
    {
        openSettings = true;
    }
    else if (string.Equals(args[i], "--open-curve-editor", StringComparison.OrdinalIgnoreCase))
    {
        openCurveEditor = true;
    }
    else if (string.Equals(args[i], "--no-custom-chrome", StringComparison.OrdinalIgnoreCase))
    {
        useCustomChrome = false;
    }
}

var mainWindow = new MainWindow(
    sessionService, volumeService, settingsService, inputBindings, state, plugins, log, localization, maskService,
    useCustomChrome: useCustomChrome);
app = mainWindow;

if (openSettings)
    mainWindow.Window.Loaded += () => mainWindow.OpenSettings();
if (openCurveEditor)
    mainWindow.Window.Loaded += () => mainWindow.OpenCurveEditor();

string? tempBenchRoot = null;
if (benchBrushMoves > 0 && openPath is not null)
{
    // Work on a private copy so repeated benchmark runs never mutate or lock the source project.
    tempBenchRoot = Path.Combine(Path.GetTempPath(), "layeron-bench-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempBenchRoot);
    var copyPath = Path.Combine(tempBenchRoot, Path.GetFileName(openPath));
    File.Copy(openPath, copyPath);
    openPath = copyPath;
}

// Open the project once the window event loop is running so project/mask UI events stay on the
// UI thread. Opening before Application.Run leaves RunOnUiAsync without a dispatcher and can make
// the open fail or mutate mask UI state from a worker thread.
if (benchBrushMoves > 0)
{
    mainWindow.Window.Loaded += async () =>
    {
        try
        {
            if (openPath is not null)
                await mainWindow.OpenProjectAsync(openPath);
        }
        catch (Exception ex)
        {
            log.Error($"Failed to open project '{openPath}': {ex.Message}", ex);
            mainWindow.ShowStatusMessage(I18n.T("app.status.openFailed", "Open failed: {0}", ex.Message));
        }
        new BrushStrokeBenchmark(mainWindow, maskService, benchBrushMoves).Run(mainWindow.Window.Close);
    };
}
else
{
    if (openPath is not null)
    {
        mainWindow.Window.Loaded += async () =>
        {
            try
            {
                await mainWindow.OpenProjectAsync(openPath);
            }
            catch (Exception ex)
            {
                log.Error($"Failed to open project '{openPath}': {ex.Message}", ex);
                mainWindow.ShowStatusMessage(I18n.T("app.status.openFailed", "Open failed: {0}", ex.Message));
            }
        };
    }

    if (benchFrames > 0)
    {
        new SliceFrameBenchmark(mainWindow.Window, mainWindow.State, benchFrames, randomJumps).Run(mainWindow.Window.Close);
    }
}

Application.Run(mainWindow.Window);

if (tempBenchRoot is not null)
{
    try
    {
        Directory.Delete(tempBenchRoot, recursive: true);
    }
    catch (IOException)
    {
    }
}
