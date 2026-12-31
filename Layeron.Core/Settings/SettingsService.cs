using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Layeron.Contracts;

namespace Layeron.Core;

/// <summary>
/// Typed, lifetime-managed views over the JSON settings document. A section handle is owned by its
/// consumer (host page, plugin registration, or plugin code); when the last handle is disposed, the
/// typed instance, reflection data and event subscriptions are released while the JSON data stays.
/// </summary>
public sealed class SettingsService : ISettingsService, IDisposable
{
    internal static readonly JsonSerializerOptions ValueOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Lock _gate = new();
    private readonly JsonSettingsStore _store;
    private readonly Action<string>? _warn;
    private readonly Dictionary<string, SectionEntry> _sections = new(StringComparer.Ordinal);
    private bool _disposed;

    public SettingsService(string path, TimeSpan? saveDelay = null, Action<string>? warn = null)
        : this(new JsonSettingsStore(path, saveDelay, warn), warn)
    {
    }

    public SettingsService(JsonSettingsStore store, Action<string>? warn = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _warn = warn;
    }

    public event EventHandler<SettingsChangedEventArgs>? Changed;

    public ISettingsSection<T> GetSection<T>(string key, T? defaults = null) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        key = key.Trim();
        EnsureParameterlessConstructor<T>(key);

        var defaultInstance = defaults ?? Activator.CreateInstance<T>()
            ?? throw new InvalidOperationException($"Could not create defaults for settings section '{key}'.");
        var defaultClone = CloneTyped<T>(defaultInstance, key);

        SectionHandle<T> handle;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_sections.TryGetValue(key, out var existing))
            {
                if (existing.ValueType != typeof(T))
                {
                    throw new InvalidOperationException(
                        $"Settings section '{key}' is already open as '{existing.ValueType.FullName}' " +
                        $"and cannot also be opened as '{typeof(T).FullName}'.");
                }

                // Contract: while a section is already open, additional GetSection calls share the
                // existing entry and its defaults; the newly supplied defaults are intentionally
                // ignored (they do not reset or merge into the live value).
                handle = new SectionHandle<T>(this, existing);
                existing.Notifiers.Add(handle.Notify);
                return handle;
            }

            var raw = _store.GetSection(key) ?? new JsonObject();
            var value = CreateFromRaw(key, defaultClone, raw);
            var entry = new SectionEntry
            {
                Key = key,
                ValueType = typeof(T),
                Defaults = defaultClone,
                Value = value,
                Properties = BuildProperties(typeof(T)),
                Raw = raw,
            };

            handle = new SectionHandle<T>(this, entry);
            entry.Notifiers.Add(handle.Notify);
            _sections[key] = entry;
            return handle;
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        _store.Flush();
    }

    internal object? GetValue(SectionEntry entry, string propertyName)
    {
        lock (_gate)
        {
            EnsureActive(entry, propertyName);
            return entry.Properties[propertyName].Info.GetValue(entry.Value);
        }
    }

    internal bool SetValue(SectionEntry entry, string propertyName, object? value)
    {
        Action[]? notifiers = null;

        lock (_gate)
        {
            EnsureActive(entry, propertyName);
            if (!entry.Properties.TryGetValue(propertyName, out var property))
                throw new ArgumentException($"Settings section '{entry.Key}' has no property '{propertyName}'.", nameof(propertyName));

            var coerced = Coerce(entry, propertyName, value, property.Type);
            var current = property.Info.GetValue(entry.Value);
            if (Equals(current, coerced))
                return false;

            property.Info.SetValue(entry.Value, coerced);
            PersistUnsafe(entry);
            notifiers = [.. entry.Notifiers];
        }

        Notify(entry.Key, notifiers);
        return true;
    }

    internal void Reset(SectionEntry entry)
    {
        Action[] notifiers;

        lock (_gate)
        {
            EnsureActive(entry, null);
            foreach (var property in entry.Properties.Values)
            {
                var value = property.Info.GetValue(entry.Defaults);
                property.Info.SetValue(entry.Value, value);
            }

            PersistUnsafe(entry);
            notifiers = [.. entry.Notifiers];
        }

        Notify(entry.Key, notifiers);
    }

    internal void Update(SectionEntry entry, Action<object> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        Action[] notifiers;

        // The caller-supplied mutation callback runs outside _gate so plugin code can re-enter the
        // service without deadlocking or blocking other settings access. Re-check the entry after
        // the callback, then commit persistence and snapshot listeners under the lock.
        lock (_gate)
        {
            EnsureActive(entry, null);
        }

        update(entry.Value);

        lock (_gate)
        {
            EnsureActive(entry, null);
            PersistUnsafe(entry);
            notifiers = [.. entry.Notifiers];
        }

        Notify(entry.Key, notifiers);
    }

    internal void Release(SectionEntry entry, Action notifier)
    {
        lock (_gate)
        {
            if (!entry.Notifiers.Remove(notifier))
                return;

            if (entry.Notifiers.Count == 0 &&
                _sections.TryGetValue(entry.Key, out var current) &&
                ReferenceEquals(current, entry))
            {
                _sections.Remove(entry.Key);
                entry.Removed = true;
                entry.Raw = new JsonObject();
            }
        }
    }

    private void EnsureActive(SectionEntry entry, string? propertyName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (entry.Removed || !_sections.TryGetValue(entry.Key, out var current) || !ReferenceEquals(current, entry))
            throw new ObjectDisposedException(nameof(ISettingsSection));
    }

    private void PersistUnsafe(SectionEntry entry)
    {
        var merged = BuildSectionNode(entry);
        _store.SetSection(entry.Key, merged.Count == 0 ? null : merged);
        entry.Raw = (JsonObject)merged.DeepClone();
    }

    private JsonObject BuildSectionNode(SectionEntry entry)
    {
        var merged = entry.Raw.DeepClone() as JsonObject ?? new JsonObject();

        foreach (var property in entry.Properties.Values)
        {
            var existingKeys = merged
                .Select(pair => pair.Key)
                .Where(name => string.Equals(name, property.JsonName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (var key in existingKeys)
                merged.Remove(key);

            var current = property.Info.GetValue(entry.Value);
            var defaultValue = property.Info.GetValue(entry.Defaults);
            var currentNode = SerializeValue(current, property.Type);
            var defaultNode = SerializeValue(defaultValue, property.Type);

            if (!JsonNode.DeepEquals(currentNode, defaultNode))
                merged[property.JsonName] = currentNode?.DeepClone();
        }

        return merged;
    }

    private void Notify(string key, Action[] notifiers)
    {
        foreach (var notifier in notifiers)
        {
            try
            {
                notifier();
            }
            catch (Exception ex)
            {
                _warn?.Invoke($"A settings change listener failed for section '{key}': {ex.Message}");
            }
        }

        if (Changed is not { } changed)
            return;

        foreach (var handler in changed.GetInvocationList().Cast<EventHandler<SettingsChangedEventArgs>>())
        {
            try
            {
                handler(this, new SettingsChangedEventArgs(key));
            }
            catch (Exception ex)
            {
                _warn?.Invoke($"A settings service listener failed for section '{key}': {ex.Message}");
            }
        }
    }

    private object CreateFromRaw(string key, object defaults, JsonObject raw)
    {
        var value = CloneObject(defaults, key);
        var properties = BuildProperties(value.GetType());

        foreach (var property in properties.Values)
        {
            if (!TryGetProperty(raw, property.JsonName, out var node))
                continue;

            try
            {
                var parsed = node is null
                    ? null
                    : JsonSerializer.Deserialize(node.ToJsonString(), property.Type, ValueOptions);

                if (parsed is null && property.Type.IsValueType && Nullable.GetUnderlyingType(property.Type) is null)
                    continue;

                property.Info.SetValue(value, parsed);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                _warn?.Invoke(
                    $"Ignoring invalid persisted value for setting '{key}.{property.JsonName}': {ex.Message}");
            }
        }

        return value;
    }

    private object? Coerce(SectionEntry entry, string propertyName, object? value, Type targetType)
    {
        try
        {
            if (targetType == typeof(string))
                return value?.ToString() ?? string.Empty;

            if (targetType == typeof(bool))
            {
                if (value is null)
                    throw new InvalidOperationException("A boolean setting cannot be null.");
                return value is bool b ? b : Convert.ToBoolean(value, CultureInfo.InvariantCulture);
            }

            if (targetType.IsEnum)
            {
                if (value is null)
                    throw new InvalidOperationException("An enum setting cannot be null.");
                if (targetType.IsInstanceOfType(value))
                    return value;
                if (value is string text && Enum.TryParse(targetType, text, ignoreCase: true, out var parsed))
                    return parsed!;
                if (value is sbyte or byte or short or ushort or int or uint or long)
                    return Enum.ToObject(targetType, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                throw new InvalidOperationException($"Cannot convert '{value}' to enum '{targetType.Name}'.");
            }

            if (IsIntegerType(targetType))
            {
                if (value is null)
                    throw new InvalidOperationException("An integer setting cannot be null.");

                var number = value is string text
                    ? double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
                    : Convert.ToDouble(value, CultureInfo.InvariantCulture);
                var rounded = Math.Round(number, MidpointRounding.AwayFromZero);
                return Convert.ChangeType(rounded, targetType, CultureInfo.InvariantCulture);
            }

            if (IsFloatType(targetType))
            {
                if (value is null)
                    throw new InvalidOperationException("A numeric setting cannot be null.");
                return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture);
            }

            if (targetType.IsInstanceOfType(value))
                return value;

            throw new InvalidOperationException($"Unsupported settings value type '{targetType.Name}'.");
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"Value '{value}' is not valid for setting '{entry.Key}.{propertyName}' ({targetType.Name}): {ex.Message}",
                ex);
        }
    }

    private static bool IsIntegerType(Type type) =>
        type == typeof(sbyte) || type == typeof(byte) ||
        type == typeof(short) || type == typeof(ushort) ||
        type == typeof(int) || type == typeof(uint) ||
        type == typeof(long) || type == typeof(ulong);

    private static bool IsFloatType(Type type) =>
        type == typeof(float) || type == typeof(double) || type == typeof(decimal);

    private static JsonNode? SerializeValue(object? value, Type type) =>
        value is null ? null : JsonSerializer.SerializeToNode(value, type, ValueOptions);

    private static T CloneTyped<T>(T value, string key) where T : class
    {
        var node = JsonSerializer.SerializeToNode(value, typeof(T), ValueOptions)
            ?? throw new InvalidOperationException($"Could not serialize defaults for settings section '{key}'.");
        return JsonSerializer.Deserialize<T>(node.ToJsonString(), ValueOptions)
            ?? throw new InvalidOperationException($"Could not clone defaults for settings section '{key}'.");
    }

    private static object CloneObject(object value, string key)
    {
        var node = JsonSerializer.SerializeToNode(value, value.GetType(), ValueOptions)
            ?? throw new InvalidOperationException($"Could not serialize defaults for settings section '{key}'.");
        return JsonSerializer.Deserialize(node.ToJsonString(), value.GetType(), ValueOptions)
            ?? throw new InvalidOperationException($"Could not clone defaults for settings section '{key}'.");
    }

    private static void EnsureParameterlessConstructor<T>(string key) where T : class
    {
        if (typeof(T).GetConstructor(BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null) is null)
        {
            throw new InvalidOperationException(
                $"Settings section '{key}' uses type '{typeof(T).FullName}', which must have a public " +
                "parameterless constructor.");
        }
    }

    private static Dictionary<string, SectionProperty> BuildProperties(Type type)
    {
        var result = new Dictionary<string, SectionProperty>(StringComparer.Ordinal);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length != 0 ||
                property.GetMethod is not { IsPublic: true } ||
                property.SetMethod is not { IsPublic: true })
            {
                continue;
            }

            if (property.GetCustomAttribute<JsonIgnoreAttribute>() is not null)
                continue;

            var jsonName = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            result[property.Name] = new SectionProperty(property, jsonName);
        }

        return result;
    }

    private static bool TryGetProperty(JsonObject raw, string jsonName, out JsonNode? node)
    {
        foreach (var pair in raw)
        {
            if (string.Equals(pair.Key, jsonName, StringComparison.OrdinalIgnoreCase))
            {
                node = pair.Value;
                return true;
            }
        }

        node = null;
        return false;
    }

    internal sealed class SectionProperty(PropertyInfo info, string jsonName)
    {
        public PropertyInfo Info { get; } = info;

        public string JsonName { get; } = jsonName;

        public Type Type => Info.PropertyType;
    }

    internal sealed class SectionEntry
    {
        public required string Key { get; init; }

        public required Type ValueType { get; init; }

        public required object Defaults { get; init; }

        public required object Value { get; init; }

        public required Dictionary<string, SectionProperty> Properties { get; init; }

        public required JsonObject Raw { get; set; }

        public List<Action> Notifiers { get; } = [];

        public bool Removed { get; set; }
    }

    private abstract class SectionHandleBase : ISettingsSection
    {
        private readonly SettingsService _service;
        protected readonly SectionEntry Entry;
        private EventHandler? _changed;
        private bool _disposed;

        protected SectionHandleBase(SettingsService service, SectionEntry entry)
        {
            _service = service;
            Entry = entry;
        }

        public string Key => Entry.Key;

        public Type ValueType => Entry.ValueType;

        public object Value
        {
            get
            {
                ThrowIfDisposed();
                return Entry.Value;
            }
        }

        public event EventHandler? Changed
        {
            add
            {
                ThrowIfDisposed();
                _changed += value;
            }
            remove => _changed -= value;
        }

        internal void Notify()
        {
            if (_disposed || _changed is null)
                return;

            foreach (var handler in _changed.GetInvocationList().Cast<EventHandler>())
            {
                try
                {
                    handler(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    _service._warn?.Invoke($"A settings section listener failed for '{Entry.Key}': {ex.Message}");
                }
            }
        }

        public object? GetValue(string propertyName)
        {
            ThrowIfDisposed();
            return _service.GetValue(Entry, propertyName);
        }

        public bool SetValue(string propertyName, object? value)
        {
            ThrowIfDisposed();
            return _service.SetValue(Entry, propertyName, value);
        }

        public void Reset()
        {
            ThrowIfDisposed();
            _service.Reset(Entry);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _service.Release(Entry, Notify);
            _changed = null;
        }

        protected void ThrowIfDisposed() =>
            ObjectDisposedException.ThrowIf(_disposed, GetType().Name);
    }

    private sealed class SectionHandle<T> : SectionHandleBase, ISettingsSection<T> where T : class
    {
        private readonly SettingsService _service;

        public SectionHandle(SettingsService service, SectionEntry entry)
            : base(service, entry)
        {
            _service = service;
        }

        public new T Value
        {
            get
            {
                ThrowIfDisposed();
                return (T)Entry.Value;
            }
        }

        public void Update(Action<T> update)
        {
            ArgumentNullException.ThrowIfNull(update);
            ThrowIfDisposed();
            _service.Update(Entry, value => update((T)value));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _sections.Clear();
        }

        _store.Dispose();
    }
}
