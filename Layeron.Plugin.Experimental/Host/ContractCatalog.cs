using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Layeron.Plugin.Experimental;

/// <summary>
/// One contract assembly as it currently sits on disk.
/// <para>
/// <see cref="Mvid"/> is read from the PE metadata, never by loading the assembly, so the host can
/// answer "did this contract change?" without executing plugin code and without creating a type
/// identity it would then have to keep alive.
/// </para>
/// </summary>
internal sealed record DeployedContract(string Name, string Path, string Mvid);

/// <summary>
/// The set of contract assemblies currently deployed to the shared contract directory.
/// <para>
/// A contract always exists because a plugin publishes it: nothing in this type decides what a
/// contract <em>is</em>, it only observes what is on disk. Ownership lives in
/// <see cref="PluginDescriptor.Contracts"/>, which is why this catalog can be refreshed at any time
/// without consulting the dependency graph.
/// </para>
/// <para>
/// <see cref="Refresh"/> is deliberately tolerant: a file being replaced is often briefly
/// unreadable or half-copied. In that case the previous entry is kept and a warning is logged, so a
/// deployment in progress can never make a loaded contract disappear from under a plugin.
/// </para>
/// </summary>
internal sealed class ContractCatalog
{
    private readonly Func<string?> _directory;
    private readonly Action<string>? _warn;
    private Dictionary<string, DeployedContract> _contracts = new(StringComparer.OrdinalIgnoreCase);

    public ContractCatalog(Func<string?> directory, Action<string>? warn = null)
    {
        _directory = directory;
        _warn = warn;
    }

    public string? Directory => _directory();

    /// <summary>Simple names of the deployed contracts, ordered for deterministic diagnostics.</summary>
    public IReadOnlyCollection<string> Names =>
        [.. _contracts.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)];

    public IReadOnlyDictionary<string, DeployedContract> Contracts => _contracts;

    public bool Contains(string? name) =>
        !string.IsNullOrEmpty(name) && _contracts.ContainsKey(name);

    public bool TryGet(string? name, out DeployedContract contract)
    {
        contract = null!;
        return !string.IsNullOrEmpty(name) && _contracts.TryGetValue(name, out contract!);
    }

    /// <summary>
    /// Rescans the deployment folder. Returns the names whose on-disk identity changed since the
    /// previous scan, which is the only signal the manager needs to decide that a contract group has
    /// to be rebuilt rather than reused.
    /// </summary>
    public IReadOnlyCollection<string> Refresh()
    {
        var directory = _directory();

        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
        {
            IReadOnlyCollection<string> removed = _contracts.Count > 0
                ? [.. _contracts.Keys]
                : [];
            _contracts = new Dictionary<string, DeployedContract>(StringComparer.OrdinalIgnoreCase);
            return removed;
        }

        IEnumerable<string> files;
        try
        {
            files = System.IO.Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                .OrderBy(file => file, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warn?.Invoke($"Could not scan shared contract directory '{directory}': {ex.Message}");
            return [];
        }

        var next = new Dictionary<string, DeployedContract>(StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();

        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var mvid = TryReadMvid(file);

            if (mvid is null)
            {
                // Mid-deployment or locked. Keep what we already had so a loaded contract is never
                // silently forgotten; the next refresh will pick up the readable file.
                if (_contracts.TryGetValue(name, out var previous))
                {
                    next[name] = previous;
                    _warn?.Invoke(
                        $"Shared contract '{name}' in '{directory}' is not readable right now; " +
                        "keeping the previously deployed copy.");
                    continue;
                }

                _warn?.Invoke(
                    $"Ignoring '{Path.GetFileName(file)}' in '{directory}': it is not a readable assembly.");
                continue;
            }

            if (next.TryGetValue(name, out var duplicate))
            {
                _warn?.Invoke(
                    $"Shared contract '{name}' from '{file}' is ignored because " +
                    $"'{duplicate.Path}' already provides it.");
                continue;
            }

            next[name] = new DeployedContract(name, file, mvid);

            if (!_contracts.TryGetValue(name, out var existing) ||
                !string.Equals(existing.Mvid, mvid, StringComparison.OrdinalIgnoreCase))
            {
                changed.Add(name);
            }
        }

        foreach (var name in _contracts.Keys)
        {
            if (!next.ContainsKey(name))
                changed.Add(name);
        }

        _contracts = next;
        return changed;
    }

    /// <summary>Reads the module version id without loading the assembly.</summary>
    public static string? TryReadMvid(string path)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);

            if (!pe.HasMetadata)
                return null;

            var reader = pe.GetMetadataReader();
            return reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString("N");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }
}
