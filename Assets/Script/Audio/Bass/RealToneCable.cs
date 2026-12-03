#nullable enable
using System;

namespace YARG.Audio.BASS
{
    /// <summary>
    /// The guitar cable (the Real Tone Cable, a USB guitar interface). Real Guitar opens it itself, once;
    /// YARG's microphone handling leaves it alone entirely.
    /// </summary>
    public static class RealToneCable
    {
        public const string DisplayName = "Guitar cable";

        // Matched against the name Windows gives the cable's device (keep these words as they are)
        public static bool IsCable(string? deviceName) =>
            !string.IsNullOrEmpty(deviceName) &&
            (deviceName.IndexOf("Rocksmith", StringComparison.OrdinalIgnoreCase) >= 0 ||
             deviceName.IndexOf("Real Tone", StringComparison.OrdinalIgnoreCase) >= 0);
    }
}
