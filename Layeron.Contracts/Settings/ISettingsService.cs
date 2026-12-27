namespace Layeron.Contracts;

/// <summary>Event args for a section-level settings change.</summary>
public sealed class SettingsChangedEventArgs(string key) : EventArgs
{
    public string Key { get; } = key;
}

/// <summary>
/// Host-provided settings service. Sections are typed views over the JSON settings document;
/// mutations apply immediately and are persisted asynchronously by the store.
/// </summary>
public interface ISettingsService
{
    /// <summary>
    /// Opens a typed handle to the section named <paramref name="key"/>. The handle shares the live
    /// section with every other handle for the same key and must be disposed when its owner goes away.
    /// </summary>
    ISettingsSection<T> GetSection<T>(string key, T? defaults = null) where T : class;

    /// <summary>Forces pending changes to be written to disk.</summary>
    void Flush();

    /// <summary>Raised after any section changes.</summary>
    event EventHandler<SettingsChangedEventArgs>? Changed;
}

/// <summary>
/// Non-generic section surface used by the generated page renderer so the host never needs to name a
/// plugin settings type.
/// </summary>
public interface ISettingsSection : IDisposable
{
    string Key { get; }

    Type ValueType { get; }

    object Value { get; }

    event EventHandler? Changed;

    object? GetValue(string propertyName);

    /// <summary>Sets a property by CLR name; returns false when the value did not change.</summary>
    bool SetValue(string propertyName, object? value);

    /// <summary>Restores every property to the defaults captured when the section was opened.</summary>
    void Reset();
}

/// <summary>Typed handle to a settings section.</summary>
public interface ISettingsSection<T> : ISettingsSection where T : class
{
    new T Value { get; }

    /// <summary>Applies a mutation to the live value, notifies listeners and persists the result.</summary>
    void Update(Action<T> update);
}
