#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;
using ManagedBass;
using ManagedBass.Wasapi;
using YARG.Core.Logging;

namespace YARG.Gameplay.Player
{
    /// <summary>
    /// Plays the guitar back to you through its own low-delay connection to the speakers/headphones YARG uses
    /// (WASAPI shared, event-driven), separate from YARG's sound system and its larger buffer.
    /// </summary>
    /// <remarks>
    /// The cable's audio goes into a small ring buffer; the speaker side takes from it every few milliseconds,
    /// keeping a steady cushion of a few milliseconds so it never runs empty mid-note and never piles up. Nothing
    /// is thrown away unless playback has really fallen behind (then it jumps forward to the cushion, once).
    /// </remarks>
    public sealed class GuitarMonitor : IDisposable
    {
        private const float OUTPUT_BUFFER_SECONDS = 0.01f;
        private const double CUSHION_SECONDS = 0.006;   // kept waiting before playing (smooths the cable's bursts)
        private const double MAX_BEHIND_SECONDS = 0.05; // more than this waiting: jump forward to the cushion

        private readonly float[] _ring = new float[1 << 16]; // ~1.3 s at 48 kHz, mono
        private const int RING_MASK = (1 << 16) - 1;
        private long _written; // producer (cable thread)
        private long _read;    // consumer (speaker thread)
        private double _readFraction; // for resampling when the speakers run at another rate

        private readonly int _inRate;
        private readonly WasapiProcedure _proc;
        private int _device = -1;
        private int _outRate;
        private int _outChannels;
        private double _step = 1.0;
        private int _cushion;
        private int _maxBehind;
        private bool _primed;
        private float[] _block = Array.Empty<float>();
        private volatile float _volume;
        private int _underruns;
        private int _skips;

        public bool IsOpen => _device >= 0;

        private GuitarMonitor(int inRate, float volume)
        {
            _inRate = inRate;
            _volume = volume;
            _proc = OnOutput;
        }

        /// <summary>
        /// Opens the monitor on the named output (YARG's Output Device), or on the Windows default when that is
        /// "Default" or isn't found; returns null on failure (then the caller uses its fallback).
        /// </summary>
        public static GuitarMonitor? Open(int inRate, float volume, string? outputName)
        {
            var monitor = new GuitarMonitor(inRate, volume);
            return monitor.TryOpen(outputName) ? monitor : null;
        }

        public float Volume
        {
            get => _volume;
            set => _volume = value;
        }

        private bool TryOpen(string? outputName)
        {
            try
            {
                int device = -1;
                WasapiDeviceInfo info = default;

                // The same speakers as YARG's sound, when a particular device is picked in its settings
                if (!string.IsNullOrEmpty(outputName) && outputName != "Default")
                {
                    for (int i = 0; BassWasapi.GetDeviceInfo(i, out var candidate); i++)
                    {
                        if (!candidate.IsInput && !candidate.IsLoopback && candidate.IsEnabled &&
                            candidate.Name == outputName)
                        {
                            device = i;
                            info = candidate;
                            break;
                        }
                    }
                }

                if (device < 0)
                {
                    for (int i = 0; BassWasapi.GetDeviceInfo(i, out var candidate); i++)
                    {
                        if (!candidate.IsInput && !candidate.IsLoopback && candidate.IsEnabled && candidate.IsDefault)
                        {
                            device = i;
                            info = candidate;
                            break;
                        }
                    }
                }
                if (device < 0)
                {
                    YargLogger.LogWarning("Real guitar: no default speakers/headphones found for playing the guitar back");
                    return false;
                }

                // Shared, at the speakers' own rate and channels (no conversion inside Windows)
                if (!BassWasapi.Init(device, 0, 0, WasapiInitFlags.EventDriven, OUTPUT_BUFFER_SECONDS, 0, _proc))
                {
                    YargLogger.LogFormatWarning("Real guitar: couldn't open {0} for playing the guitar back ({1})",
                        info.Name, Bass.LastError);
                    return false;
                }
                _device = device;

                BassWasapi.CurrentDevice = device;
                if (!BassWasapi.GetInfo(out var actual) || actual.Frequency <= 0 || actual.Channels <= 0)
                {
                    Close();
                    return false;
                }
                _outRate = actual.Frequency;
                _outChannels = actual.Channels;
                _step = _inRate / (double) _outRate;
                _cushion = (int) (_inRate * CUSHION_SECONDS);
                _maxBehind = (int) (_inRate * MAX_BEHIND_SECONDS);

                if (!BassWasapi.Start())
                {
                    YargLogger.LogFormatWarning("Real guitar: couldn't start playing the guitar back ({0})", Bass.LastError);
                    Close();
                    return false;
                }

                YargLogger.LogFormatInfo("Real guitar: playing the guitar back on {0} ({1} Hz, {2} ch, {3:0} ms)",
                    info.Name, _outRate, _outChannels, OUTPUT_BUFFER_SECONDS * 1000);
                return true;
            }
            catch (Exception exception)
            {
                YargLogger.LogException(exception, "Real guitar: couldn't start playing the guitar back");
                Close();
                return false;
            }
        }

        /// <summary>The cable's thread: mono samples just recorded.</summary>
        public void Write(float[] samples, int count)
        {
            long written = Interlocked.Read(ref _written);
            for (int i = 0; i < count; i++)
            {
                _ring[(written + i) & RING_MASK] = samples[i];
            }
            Interlocked.Exchange(ref _written, written + count);
        }

        /// <summary>The speakers' thread: fill <paramref name="length"/> bytes of 32-bit float output.</summary>
        private int OnOutput(IntPtr buffer, int length, IntPtr user)
        {
            int frames = length / (sizeof(float) * _outChannels);
            int samples = frames * _outChannels;
            if (_block.Length < samples) _block = new float[samples];

            long written = Interlocked.Read(ref _written);
            long read = _read;
            long waiting = written - read;

            if (waiting > _maxBehind)
            {
                // Fallen behind (a stall): jump forward so the delay can't grow
                read = written - _cushion;
                _readFraction = 0;
                waiting = _cushion;
                _skips++;
            }

            if (!_primed && waiting >= _cushion)
            {
                _primed = true;
            }

            float volume = _volume;
            for (int f = 0; f < frames; f++)
            {
                float sample = 0f;
                if (_primed)
                {
                    if (written - read >= 2)
                    {
                        float a = _ring[read & RING_MASK];
                        float b = _ring[(read + 1) & RING_MASK];
                        sample = (a + (b - a) * (float) _readFraction) * volume;
                        _readFraction += _step;
                        int whole = (int) _readFraction;
                        read += whole;
                        _readFraction -= whole;
                    }
                    else
                    {
                        // Ran empty: wait for the cushion to build up again before playing on
                        _primed = false;
                        _underruns++;
                    }
                }

                for (int c = 0; c < _outChannels; c++)
                {
                    _block[f * _outChannels + c] = sample;
                }
            }

            _read = read;
            Marshal.Copy(_block, 0, buffer, samples);
            return length;
        }

        /// <summary>How often playback ran empty since the last call (for the log).</summary>
        public int TakeUnderruns() => Interlocked.Exchange(ref _underruns, 0);

        /// <summary>How often playback had fallen behind and jumped forward (audio skipped) since the last call.</summary>
        public int TakeSkips() => Interlocked.Exchange(ref _skips, 0);

        private readonly object _closeLock = new();

        private void Close()
        {
            lock (_closeLock)
            {
                int device = _device;
                if (device < 0)
                {
                    return;
                }
                _device = -1;
                try
                {
                    BassWasapi.CurrentDevice = device;
                    BassWasapi.Stop(true);
                    BassWasapi.Free();
                }
                catch (Exception exception)
                {
                    YargLogger.LogException(exception, "Real guitar: couldn't close the guitar playback");
                }
            }
        }

        public void Dispose() => Close();
    }
}
