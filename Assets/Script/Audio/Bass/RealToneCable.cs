#nullable enable
using System;

namespace YARG.Audio.BASS
{
    /// <summary>
    /// The guitar cable (Rocksmith Real Tone Cable / "Rocksmith USB Guitar Adapter"). Real Guitar opens it itself,
    /// once, the way Rocksmith does; YARG's microphone handling leaves it alone entirely.
    /// </summary>
    public static class RealToneCable
    {
        public const string DisplayName = "Rocksmith USB Guitar Adapter";

        public static bool IsCable(string? deviceName) =>
            !string.IsNullOrEmpty(deviceName) &&
            (deviceName.IndexOf("Rocksmith", StringComparison.OrdinalIgnoreCase) >= 0 ||
             deviceName.IndexOf("Real Tone", StringComparison.OrdinalIgnoreCase) >= 0);
    }
}
