#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ManagedBass;
using ManagedBass.Asio;
using ManagedBass.Wasapi;
using YARG.Core.Logging;

namespace YARG.Audio.BASS
{
    /// <summary>
    /// The inputs Real Guitar can listen to: Windows (WASAPI) inputs, and the input channels of ASIO drivers.
    /// A choice is stored as a short string: "" for automatic (the Real Tone Cable), "wasapi:&lt;device id&gt;",
    /// or "asio:&lt;driver name&gt;|&lt;channel&gt;".
    /// </summary>
    public static class RealGuitarInputs
    {
        public const string AUTO = "";
        private const string WASAPI = "wasapi:";
        private const string ASIO = "asio:";

        public enum Kind
        {
            Auto,
            Wasapi,
            Asio,
        }

        public readonly struct Choice
        {
            public readonly Kind Kind;
            /// <summary>WASAPI endpoint ID, or ASIO driver name.</summary>
            public readonly string Device;
            /// <summary>ASIO input channel (0-based).</summary>
            public readonly int Channel;

            public Choice(Kind kind, string device, int channel)
            {
                Kind = kind;
                Device = device;
                Channel = channel;
            }
        }

        public static string Wasapi(string id) => WASAPI + id;
        public static string Asio(string driver, int channel) => $"{ASIO}{driver}|{channel}";

        public static Choice Parse(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return new Choice(Kind.Auto, string.Empty, 0);
            }
            if (value!.StartsWith(WASAPI, StringComparison.Ordinal))
            {
                return new Choice(Kind.Wasapi, value.Substring(WASAPI.Length), 0);
            }
            if (value.StartsWith(ASIO, StringComparison.Ordinal))
            {
                string rest = value.Substring(ASIO.Length);
                int bar = rest.LastIndexOf('|');
                if (bar > 0 && int.TryParse(rest.Substring(bar + 1), out int channel))
                {
                    return new Choice(Kind.Asio, rest.Substring(0, bar), Math.Max(0, channel));
                }
                return new Choice(Kind.Asio, rest, 0);
            }
            return new Choice(Kind.Auto, string.Empty, 0);
        }

        // ------------------------------------------------------------------------------------------------
        // Names

        private static readonly object _lock = new();
        private static readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
        // Input channel names per ASIO driver, once a driver has been looked at
        private static readonly Dictionary<string, string[]> _asioChannels = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>What a choice is shown as in the settings.</summary>
        public static string DisplayName(string value)
        {
            var choice = Parse(value);
            if (choice.Kind == Kind.Auto)
            {
                return "Automatic (Real Tone Cable)";
            }
            lock (_lock)
            {
                if (_names.TryGetValue(value, out string? name))
                {
                    return name;
                }
            }
            return choice.Kind == Kind.Asio
                ? $"ASIO: {choice.Device} - Input {choice.Channel + 1} (not found)"
                : "Windows input (not found)";
        }

        // ------------------------------------------------------------------------------------------------
        // Listing

        /// <summary>
        /// Every input Real Guitar can use, as setting values. ASIO drivers are listed with the channels found the
        /// last time they were looked at (see <see cref="ProbeAsioDrivers"/>), or "Input 1" and "Input 2" until then.
        /// </summary>
        public static List<string> List()
        {
            var values = new List<string> { AUTO };
            lock (_lock)
            {
                _names.Clear();
            }

            try
            {
                for (int i = 0; BassWasapi.GetDeviceInfo(i, out var info); i++)
                {
                    if (!info.IsInput || info.IsLoopback || !info.IsEnabled || string.IsNullOrEmpty(info.ID))
                    {
                        continue;
                    }
                    string value = Wasapi(info.ID);
                    if (values.Contains(value))
                    {
                        continue;
                    }
                    values.Add(value);
                    lock (_lock)
                    {
                        _names[value] = info.Name;
                    }
                }
            }
            catch (Exception exception)
            {
                YargLogger.LogException(exception, "Real guitar: couldn't list Windows inputs");
            }

            foreach (string driver in AsioDriverNames())
            {
                string[]? channels;
                lock (_lock)
                {
                    _asioChannels.TryGetValue(driver, out channels);
                }
                channels ??= new[] { "Input 1", "Input 2" };
                for (int ch = 0; ch < channels.Length; ch++)
                {
                    string value = Asio(driver, ch);
                    values.Add(value);
                    lock (_lock)
                    {
                        _names[value] = $"ASIO: {driver} - {channels[ch]}";
                    }
                }
            }
            return values;
        }

        public static List<string> AsioDriverNames()
        {
            var drivers = new List<string>();
            try
            {
                for (int i = 0; i < BassAsio.DeviceCount; i++)
                {
                    string name = BassAsio.GetDeviceInfo(i).Name;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        drivers.Add(name);
                    }
                }
            }
            catch (Exception exception)
            {
                YargLogger.LogException(exception, "Real guitar: couldn't list ASIO drivers");
            }
            return drivers;
        }

        public static int FindAsioDriver(string name)
        {
            try
            {
                for (int i = 0; i < BassAsio.DeviceCount; i++)
                {
                    if (string.Equals(BassAsio.GetDeviceInfo(i).Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
            }
            catch (Exception exception)
            {
                YargLogger.LogException(exception, "Real guitar: couldn't list ASIO drivers");
            }
            return -1;
        }

        /// <summary>Whether YARG's own sound output is currently this ASIO driver.</summary>
        public static bool IsYargOutput(string driver, string? outputDevice) =>
            outputDevice != null && outputDevice.StartsWith("ASIO: ", StringComparison.Ordinal) &&
            string.Equals(outputDevice.Substring("ASIO: ".Length), driver, StringComparison.OrdinalIgnoreCase);

        private static Task? _probing;

        /// <summary>
        /// Looks at each ASIO driver to find its input channels and their names, in the background with a time limit
        /// per driver, and logs what it found. A driver YARG is already using for its sound is left alone.
        /// </summary>
        public static Task ProbeAsioDrivers(string? yargOutputDevice, Action? done = null)
        {
            lock (_lock)
            {
                if (_probing != null && !_probing.IsCompleted)
                {
                    return _probing;
                }
                _probing = Task.Run(() => Probe(yargOutputDevice, done));
                return _probing;
            }
        }

        private static async Task Probe(string? yargOutputDevice, Action? done)
        {
            var log = new StringBuilder("Real guitar: inputs found\n");
            try
            {
                for (int i = 0; BassWasapi.GetDeviceInfo(i, out var info); i++)
                {
                    if (info.IsInput && !info.IsLoopback)
                    {
                        log.AppendFormat("  Windows: {0} ({1}, {2} Hz, {3} ch){4}\n", info.Name,
                            info.IsEnabled ? "enabled" : "disabled", info.MixFrequency, info.MixChannels,
                            RealToneCable.IsCable(info.Name) ? " [Real Tone Cable]" : "");
                    }
                }
            }
            catch (Exception exception)
            {
                log.AppendFormat("  Windows inputs couldn't be listed: {0}\n", exception.Message);
            }

            var drivers = AsioDriverNames();
            if (drivers.Count == 0)
            {
                log.Append("  ASIO: no ASIO drivers installed\n");
            }
            for (int index = 0; index < drivers.Count; index++)
            {
                string driver = drivers[index];
                if (IsYargOutput(driver, yargOutputDevice))
                {
                    log.AppendFormat("  ASIO: {0} (in use for YARG's sound; its inputs are shared from there)\n", driver);
                    continue;
                }

                int driverIndex = index;
                var look = Task.Run(() => LookAtDriver(driverIndex));
                if (await Task.WhenAny(look, Task.Delay(3000)) != look)
                {
                    log.AppendFormat("  ASIO: {0} didn't answer within 3 s; skipped\n", driver);
                    continue;
                }
                var (channels, rate, error) = look.Result;
                if (channels == null)
                {
                    log.AppendFormat("  ASIO: {0} couldn't be opened ({1})\n", driver, error);
                    continue;
                }
                lock (_lock)
                {
                    _asioChannels[driver] = channels;
                }
                log.AppendFormat("  ASIO: {0}, {1} Hz, inputs: {2}\n", driver, rate,
                    channels.Length == 0 ? "none" : string.Join(", ", channels));
            }
            YargLogger.LogInfo(log.ToString().TrimEnd());
            done?.Invoke();
        }

        private static (string[]? Channels, double Rate, string Error) LookAtDriver(int index)
        {
            // Each ASIO driver is opened on its own thread (BASSASIO keeps one current device per thread)
            if (!BassAsio.Init(index, AsioInitFlags.Thread))
            {
                return (null, 0, BassAsio.LastError.ToString());
            }
            try
            {
                BassAsio.CurrentDevice = index;
                var info = BassAsio.Info;
                var names = new List<string>();
                for (int ch = 0; ch < info.Inputs; ch++)
                {
                    string name;
                    try
                    {
                        name = BassAsio.ChannelGetInfo(true, ch).Name;
                    }
                    catch (Exception)
                    {
                        name = string.Empty;
                    }
                    names.Add(string.IsNullOrWhiteSpace(name) ? $"Input {ch + 1}" : $"Input {ch + 1} ({name.Trim()})");
                }
                return (names.ToArray(), BassAsio.Rate, string.Empty);
            }
            finally
            {
                BassAsio.CurrentDevice = index;
                BassAsio.Free();
            }
        }
    }
}
