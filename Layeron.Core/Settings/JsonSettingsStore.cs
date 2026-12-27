using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Layeron.Core;

/// <summary>
/// Owns the user settings JSON document. Sections are stored as opaque JSON objects so the store
/// never holds plugin types; saves are debounced, coalesced and written atomically.
/// </summary>
public sealed class JsonSettingsStore : IDisposable
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private readonly string _path;
    private readonly TimeSpan _saveDelay;
    private readonly Action<string>? _warn;
    private readonly Timer _timer;
    private JsonObject _root;
    private bool _dirty;
    private bool _disposed;

    public JsonSettingsStore(
        string path,
        TimeSpan? saveDelay = null,
        Action<string>? warn = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = System.IO.Path.GetFullPath(path);
        _saveDelay = saveDelay ?? TimeSpan.FromMilliseconds(300);
        if (_saveDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(saveDelay));
        _warn = warn;

        _root = LoadDocument();
        _timer = new Timer(_ => SaveFromTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public string Path => _path;

    public JsonObject? GetSection(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (GetSectionsUnsafe().TryGetPropertyValue(key, out var node) && node is JsonObject section)
                return (JsonObject)section.DeepClone();
            return null;
        }
    }

    /// <summary>Replaces one section; a null or empty section removes the key.</summary>
    public void SetSection(string key, JsonObject? section)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var saveImmediately = false;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var sections = GetSectionsUnsafe();
            if (section is null || section.Count == 0)
                sections.Remove(key);
            else
                sections[key] = section.DeepClone();

            _dirty = true;
            if (_saveDelay == TimeSpan.Zero)
            {
                saveImmediately = true;
            }
            else
            {
                _timer.Change(_saveDelay, Timeout.InfiniteTimeSpan);
            }
        }

        if (saveImmediately)
            SaveNow();
    }

    public void Flush() => SaveNow();

    private JsonObject LoadDocument()
    {
        var empty = CreateEmptyDocument();
        if (!File.Exists(_path))
            return empty;

        try
        {
            var json = File.ReadAllText(_path);
            var parsed = JsonNode.Parse(json, documentOptions: ReadOptions);
            if (parsed is JsonObject root && root["sections"] is JsonObject)
                return root;

            BackupCorruptFile("root is not a JSON object with a 'sections' object");
            return empty;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            BackupCorruptFile(ex.Message);
            return empty;
        }
    }

    private void BackupCorruptFile(string reason)
    {
        _warn?.Invoke($"Settings file '{_path}' is unreadable ({reason}); starting with defaults.");
        try
        {
            var backup = _path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6] + ".json";
            File.Move(_path, backup);
            _warn?.Invoke($"Moved corrupt settings file to '{backup}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"Could not back up corrupt settings file '{_path}': {ex.Message}");
        }
    }

    private void SaveFromTimer()
    {
        try
        {
            SaveNow();
        }
        catch (Exception ex)
        {
            _warn?.Invoke($"Unexpected settings save failure: {ex.Message}");
        }
    }

    private void SaveNow()
    {
        lock (_writeGate)
        {
            string json;
            lock (_gate)
            {
                if (_disposed || !_dirty)
                    return;

                _dirty = false;
                json = _root.ToJsonString(WriteOptions);
            }

            var tempPath = _path + ".tmp-" + Environment.ProcessId;
            try
            {
                var directory = System.IO.Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                lock (_gate)
                {
                    _dirty = true;
                }

                _warn?.Invoke($"Failed to save settings to '{_path}': {ex.Message}");
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    // Best effort only.
                }
            }
        }
    }

    private JsonObject GetSectionsUnsafe()
    {
        if (_root["sections"] is not JsonObject sections)
        {
            sections = new JsonObject();
            _root["sections"] = sections;
        }

        return sections;
    }

    private static JsonObject CreateEmptyDocument() => new()
    {
        ["version"] = 1,
        ["sections"] = new JsonObject(),
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        // Flush before marking disposed so SaveNow still sees pending work.
        SaveNow();

        lock (_gate)
        {
            _disposed = true;
        }

        _timer.Dispose();
    }
}
