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

Application.DispatcherUnhandledException += e =>
{
    Console.Error.WriteLine(e.Exception);
    e.Handled = true;
};

var log = new AppLog();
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

var app = new MainWindow(
    sessionService, volumeService, settingsService, inputBindings, state, plugins, log, localization, maskService,
    useCustomChrome: useCustomChrome);

if (openSettings)
    app.Window.Loaded += () => app.OpenSettings();
if (openCurveEditor)
    app.Window.Loaded += () => app.OpenCurveEditor();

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
    app.Window.Loaded += async () =>
    {
        if (openPath is not null)
            await app.OpenProjectAsync(openPath);
        new BrushStrokeBenchmark(app, maskService, benchBrushMoves).Run(app.Window.Close);
    };
}
else
{
    if (openPath is not null)
        app.Window.Loaded += async () => await app.OpenProjectAsync(openPath);

    if (benchFrames > 0)
    {
        new SliceFrameBenchmark(app.Window, app.State, benchFrames, randomJumps).Run(app.Window.Close);
    }
}

Application.Run(app.Window);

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
