using System.Text;

namespace Layeron.Storage.Sqlite;

/// <summary>Container header stored in front of a legacy <c>.b3m</c> bitmap stream.</summary>
internal readonly record struct LegacyMaskPrefix(
    string Name,
    byte R,
    byte G,
    byte B,
    byte A,
    bool Visible);

/// <summary>
/// Reads the old split-file mask container prefix (name, RGBA, visibility). The bitmap body that
/// follows is parsed by <see cref="Layeron.Big3DArray.Big3DBitMap"/>, which owns that format.
/// </summary>
internal static class LegacyMaskFile
{
    private const int MaxLegacyStringBytes = 1024 * 1024;

    public static LegacyMaskPrefix ReadPrefix(Stream stream, string path)
    {
        var name = ReadLegacyString(stream, path);
        var r = ReadByte(stream, path, "mask red channel");
        var g = ReadByte(stream, path, "mask green channel");
        var b = ReadByte(stream, path, "mask blue channel");
        var a = ReadByte(stream, path, "mask alpha channel");
        var visibleByte = ReadByte(stream, path, "mask visibility");
        if (visibleByte > 1)
            throw Error(path, $"invalid mask visibility byte {visibleByte}.");
        return new LegacyMaskPrefix(name, r, g, b, a, visibleByte == 1);
    }

    private static string ReadLegacyString(Stream stream, string path)
    {
        var length = 0;
        var shift = 0;
        for (var i = 0; i < 5; i++)
        {
            var b = ReadByte(stream, path, "mask name length");
            length |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                if (length < 0 || length > MaxLegacyStringBytes)
                    throw Error(path, $"mask name is too long ({length} bytes).");
                var bytes = new byte[length];
                try
                {
                    stream.ReadExactly(bytes);
                }
                catch (EndOfStreamException ex)
                {
                    throw Error(path, "unexpected end of file while reading mask name.", ex);
                }
                return Encoding.UTF8.GetString(bytes);
            }

            shift += 7;
        }

        throw Error(path, "mask name has an invalid 7-bit length prefix.");
    }

    private static byte ReadByte(Stream stream, string path, string what)
    {
        int value;
        try
        {
            value = stream.ReadByte();
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
        {
            throw Error(path, $"unexpected end of file while reading {what}.", ex);
        }

        if (value < 0)
            throw Error(path, $"unexpected end of file while reading {what}.");
        return (byte)value;
    }

    private static InvalidDataException Error(string path, string message, Exception? inner = null) =>
        new($"Legacy mask file '{path}': {message}", inner);
}
