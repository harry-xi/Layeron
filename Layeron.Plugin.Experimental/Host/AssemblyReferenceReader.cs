using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Layeron.Plugin.Experimental;

/// <summary>
/// Reads a plugin assembly's referenced assembly simple names without loading it.
/// <para>
/// Grouping needs to know which deployed contracts a plugin is built against, and it has to know
/// that before any plugin code runs. <see cref="PEReader"/> answers it from the metadata tables, so
/// the host never creates a type identity just to inspect one.
/// </para>
/// </summary>
internal static class AssemblyReferenceReader
{
    /// <summary>Returns the referenced simple names, or an empty list when the file is unreadable.</summary>
    public static IReadOnlyList<string> TryRead(string assemblyPath)
    {
        try
        {
            using var stream = File.Open(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);

            if (!pe.HasMetadata)
                return [];

            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly)
                return [];

            var names = new List<string>();
            foreach (var handle in reader.AssemblyReferences)
            {
                var reference = reader.GetAssemblyReference(handle);
                names.Add(reader.GetString(reference.Name));
            }

            return names;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return [];
        }
    }
}
