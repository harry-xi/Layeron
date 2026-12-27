namespace Layeron.Storage.Sqlite;

public static class ProjectSchema
{
    public const int UserVersion = 1;
    public const string FormatVersion = "1";
    public const string VolumeMetadataKey = "volume.metadata";
    public const string FormatVersionKey = "format_version";
    public const int BlockEdge = 64;
    public const int MaskBlockBytes = BlockEdge * BlockEdge * BlockEdge / 8;
}
