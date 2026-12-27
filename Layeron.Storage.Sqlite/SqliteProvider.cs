using System.Runtime.InteropServices;

namespace Layeron.Storage.Sqlite;

/// <summary>
/// Installs the SQLite native provider once per process. The current path mirrors the validated
/// experiment: SQLitePCLRaw's plain "sqlite3" provider is redirected to Windows' winsqlite3.dll,
/// so no native package has to ship yet. Replacing this with a self-built vcpkg SQLite native
/// provider is expected later and should only change this file.
/// </summary>
internal static class SqliteProvider
{
    private static readonly Lock Gate = new();
    private static bool _initialized;

    public static void EnsureInitialized()
    {
        if (_initialized)
            return;

        lock (Gate)
        {
            if (_initialized)
                return;

            if (OperatingSystem.IsWindows())
                InstallWindowsResolver();

            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
            _initialized = true;
        }
    }

    private static void InstallWindowsResolver()
    {
        try
        {
            NativeLibrary.SetDllImportResolver(
                typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly,
                (name, _, _) =>
                {
                    if (name is "sqlite3" or "sqlite3.dll")
                    {
                        foreach (var candidate in new[]
                                 {
                                     Path.Combine(Environment.SystemDirectory, "winsqlite3.dll"),
                                     "winsqlite3.dll"
                                 })
                        {
                            if (NativeLibrary.TryLoad(candidate, out var handle))
                                return handle;
                        }
                    }

                    return IntPtr.Zero;
                });
        }
        catch (InvalidOperationException)
        {
            // A resolver was already installed for this assembly by the host; keep it.
        }
    }
}
