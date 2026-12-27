using Layeron.Localization;
using Layeron.Plugin;

namespace Layeron.App.Host;

/// <summary>
/// Builds the application localization service from pure JSON language files in the application
/// locales folder, the user locales folder, or directories supplied through
/// <c>LAYERON_LOCALES_PATH</c>. English is the built-in default and needs no file.
/// </summary>
public static class LocalizationBootstrap
{
    public const string LocalesPathEnvironmentVariable = "LAYERON_LOCALES_PATH";

    public static LocalizationService Create(IPluginLog log) =>
        Create(log, ResolveDirectories());

    public static LocalizationService Create(IPluginLog log, IEnumerable<string> localeDirectories)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(localeDirectories);

        var options = new LocalizationOptions
        {
            DefaultCulture = LocalizationService.DefaultCultureCode,
            Warn = log.Warn,
        };

        foreach (var directory in localeDirectories
                     .Where(path => !string.IsNullOrWhiteSpace(path))
                     .Select(Path.GetFullPath)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            options.Sources.Add(new JsonLanguageFileSource(directory, warn: log.Warn));
        }

        return new LocalizationService(options);
    }

    /// <summary>
    /// Resolves locale directories. <c>LAYERON_LOCALES_PATH</c> replaces the defaults when set and
    /// may contain multiple paths separated by <see cref="Path.PathSeparator"/>.
    /// </summary>
    public static IReadOnlyList<string> ResolveDirectories(string? baseDirectory = null)
    {
        var overrideValue = Environment.GetEnvironmentVariable(LocalesPathEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overrideValue))
        {
            return overrideValue
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        var appDirectory = Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        List<string> directories = [Path.Combine(appDirectory, "locales")];
        if (!string.IsNullOrWhiteSpace(appData))
            directories.Add(Path.Combine(appData, "Layeron", "locales"));

        return directories.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
