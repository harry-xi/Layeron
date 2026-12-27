using Aprillz.MewUI;
using Layeron.Contracts;

namespace Layeron.App.Settings;

/// <summary>
/// Applies the persisted appearance section to MewUI. The toolbar theme menu and the generated
/// settings page both write to the same section; this applier is the single place that talks to the
/// theme API.
/// </summary>
public sealed class AppearanceApplier : IDisposable
{
    private readonly ISettingsSection<AppearanceSettings> _section;
    private bool _disposed;

    public AppearanceApplier(ISettingsSection<AppearanceSettings> section)
    {
        _section = section ?? throw new ArgumentNullException(nameof(section));
        _section.Changed += OnSectionChanged;
    }

    public void Apply()
    {
        if (_disposed || !Application.IsRunning)
            return;

        var value = _section.Value;
        var application = Application.Current;

        application.SetThemeMode(value.Mode switch
        {
            AppearanceMode.Light => ThemeVariant.Light,
            AppearanceMode.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.System,
        });

        application.SetAccent(value.Accent switch
        {
            AppearanceAccent.Purple => Accent.Purple,
            AppearanceAccent.Pink => Accent.Pink,
            AppearanceAccent.Red => Accent.Red,
            AppearanceAccent.Orange => Accent.Orange,
            AppearanceAccent.Yellow => Accent.Yellow,
            AppearanceAccent.Green => Accent.Green,
            AppearanceAccent.Mint => Accent.Mint,
            AppearanceAccent.Gray => Accent.Gray,
            _ => Accent.Blue,
        });
    }

    private void OnSectionChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        if (Application.IsRunning)
        {
            var dispatcher = Application.Current.Dispatcher;
            if (dispatcher is { IsOnUIThread: false })
            {
                dispatcher.BeginInvoke(Apply);
                return;
            }
        }

        Apply();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _section.Changed -= OnSectionChanged;
    }
}
