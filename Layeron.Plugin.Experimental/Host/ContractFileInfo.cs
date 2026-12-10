using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Layeron.Plugin.Experimental;

/// <summary>
/// Reads the identity of a deployed contract assembly without loading it.
/// <para>
/// A host that watches a deployment folder needs to answer "did this contract change?" without
/// creating a type identity it would then have to keep alive, so the answer comes from the PE
/// metadata (the module version id) and nothing is executed.
/// </para>
/// </summary>
public static class ContractFileInfo
{
    /// <summary>
    /// The module version id of the assembly at <paramref name="path"/>, or null when the file is
    /// missing, unreadable (mid-deployment) or not an assembly.
    /// </summary>
    public static string? TryReadModuleVersion(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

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
