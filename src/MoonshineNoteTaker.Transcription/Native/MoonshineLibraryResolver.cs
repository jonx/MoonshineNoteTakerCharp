using System.Reflection;
using System.Runtime.InteropServices;

namespace MoonshineNoteTaker.Transcription.Native;

/// <summary>
/// Resolves the native moonshine library at runtime.
/// Searches: app directory, moonshine_voice Python package, PATH.
/// Call <see cref="Register"/> once at startup.
/// </summary>
public static class MoonshineLibraryResolver
{
    private static bool _registered;

    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        NativeLibrary.SetDllImportResolver(typeof(MoonshineNativeApi).Assembly, Resolve);
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != "moonshine")
            return IntPtr.Zero;

        // Try default resolution first
        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var handle))
            return handle;

        // Platform-specific library filename
        string libFile = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "moonshine.dll"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libmoonshine.dylib"
            : "libmoonshine.so";

        foreach (var dir in GetSearchPaths())
        {
            var fullPath = Path.Combine(dir, libFile);
            if (File.Exists(fullPath) && NativeLibrary.TryLoad(fullPath, out handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    private static IEnumerable<string> GetSearchPaths()
    {
        // 1. App base directory
        yield return AppContext.BaseDirectory;

        // 2. moonshine_voice Python package (common pip install locations)
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            // pip install --user
            foreach (var pyVer in new[] { "Python313", "Python312", "Python311", "Python310" })
            {
                yield return Path.Combine(appData, "Python", pyVer, "site-packages", "moonshine_voice");
            }
            // Global pip
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var pyVer in new[] { "Python313", "Python312", "Python311", "Python310" })
            {
                yield return Path.Combine(localAppData, "Programs", "Python", pyVer, "Lib", "site-packages", "moonshine_voice");
            }
        }
        else
        {
            // Linux/macOS: common site-packages locations
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return Path.Combine(home, ".local", "lib", "python3.13", "site-packages", "moonshine_voice");
            yield return Path.Combine(home, ".local", "lib", "python3.12", "site-packages", "moonshine_voice");
            yield return Path.Combine(home, ".local", "lib", "python3.11", "site-packages", "moonshine_voice");
            yield return "/usr/local/lib";
            yield return "/usr/lib";
        }
    }
}
