using MoonshineNoteTaker.Transcription.Native;

namespace MoonshineNoteTaker.Transcription;

/// <summary>
/// Public surface for querying Moonshine native library version info.
/// </summary>
public static class MoonshineInfo
{
    public const int HeaderVersion = MoonshineNativeApi.MOONSHINE_HEADER_VERSION;

    /// <summary>
    /// Tries to load the native library and return its runtime version.
    /// Returns null if the library cannot be loaded.
    /// </summary>
    public static int? GetNativeVersion()
    {
        try
        {
            MoonshineLibraryResolver.Register();
            return MoonshineNativeApi.GetVersion();
        }
        catch
        {
            return null;
        }
    }
}
