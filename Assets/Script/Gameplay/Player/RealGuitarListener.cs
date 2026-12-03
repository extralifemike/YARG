#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using ManagedBass;
using ManagedBass.Asio;
using ManagedBass.Wasapi;
using YARG.Audio.BASS;
using YARG.Core.Audio;
using YARG.Core.Engine.ProGuitar.Detection;
using YARG.Core.Logging;
using YARG.Input;
using YARG.Settings;

namespace YARG.Gameplay.Player
{
    /// <summary>
    /// Listens to the guitar input chosen in Settings → Sound → Input (Guitar Input): the Real Tone Cable found by
    /// name (automatic), any Windows input opened directly through WASAPI (exclusively by default, so nothing else can
    /// touch it), or an ASIO input channel. It opens the input once, gets audio every few milliseconds, and closes it
    /// when the song ends or the game quits. YARG's own microphone handling never touches the Real Tone Cable (see
    /// <see cref="RealToneCable"/>).
    /// </summary>
    /// <remarks>
    /// ASIO: if YARG's own sound already goes out through the same ASIO driver, the input is shared from YARG's
    /// driver (a driver can only be opened once); otherwise the driver is opened for input only.
    /// </remarks>
    /// <remarks>
    /// Opening happens in the background with a time limit, so a cable Windows isn't answering for can't freeze the
    /// game. There are no retries: if it doesn't open, the song plays without the guitar being heard.
    /// Times are in the input system's clock (<see cref="InputManager.CurrentInputTime"/>).
    /// </remarks>
    public sealed class RealGuitarListener : IDisposable
    {
        private const int OPEN_TIMEOUT_MS = 4000;
        private const float BUFFER_SECONDS = 0.01f;
        // Polled every 5 ms, so this is only headroom against missed polls (audio is passed on as soon as it's
        // polled; a larger buffer doesn't make it later). 20 ms was too tight: audio was lost between polls.
        private const float EXCLUSIVE_BUFFER_SECONDS = 0.05f;
        private const float EXCLUSIVE_PERIOD_SECONDS = 0.005f;
        private const double MONITOR_MAX_QUEUE = 0.03; // seconds of guitar waiting to play; more is dropped

        private bool _exclusive;
        private readonly RealGuitarInputs.Choice _choice;

        // ASIO opened for input only, by this listener
        private volatile int _asioDevice = -1;
        private AsioProcedure? _asioProc;
        // ASIO shared from YARG's own ASIO output (same driver)
        private BassMicDevice? _sharedMic;
        private Thread? _sharedPoll;

        // What the cable delivers in its first few seconds, for the log (and to fall back to shared mode once if an
        // exclusive opening delivers only silence)
        private const int CHECK_MS = 3000;
        private Timer? _check;
        private int _blocks;
        private long _samplesIn;
        private Timer? _rateLog;
        private long _lastSamples;
        private int _sampleRate = 48000;
        private float _peak;
        private bool _fellBack;
        private readonly ConcurrentQueue<DetectorOutput> _outputs = new();
        private readonly List<DetectorOutput> _callbackHeard = new();
        private readonly WasapiProcedure _proc;

        private RealGuitarNoteDetector? _detector;
        private volatile int _device = -1;
        private int _channels = 1;
        private float[] _interleaved = Array.Empty<float>();
        private float[] _mono = Array.Empty<float>();
        private int _monitorStream;          // fallback: through YARG's sound system
        private GuitarMonitor? _guitarMonitor; // preferred: its own low-delay connection to the speakers

        private volatile bool _stop;
        private volatile bool _active;
        private volatile bool _tuning;
        private volatile bool _resetRequested = true;
        private volatile bool _failed;
        private volatile bool _opened;
        private int _disposed;
        private bool _failureLogged;

        /// <summary>The input's name, once found.</summary>
        public string DeviceName { get; private set; } = RealToneCable.DisplayName;

        /// <summary>The input couldn't be opened (unplugged, or held by another program).</summary>
        public bool InputFailed => _failed;

        /// <summary>Still opening the cable in the background.</summary>
        public bool Opening => !_opened && !_failed;

        public double LevelDb => _detector?.CurrentLevelDb ?? double.NegativeInfinity;

        // Every open listener, so the cable is closed properly when the game quits
        private static readonly HashSet<RealGuitarListener> _live = new();
        private static bool _quitHooked;

        public RealGuitarListener(bool exclusive)
        {
            _exclusive = exclusive;
            _choice = RealGuitarInputs.Parse(SettingsManager.Settings?.RealGuitarInput?.Value);
            _proc = OnAudio;
            lock (_live)
            {
                _live.Add(this);
                if (!_quitHooked)
                {
                    _quitHooked = true;
                    UnityEngine.Application.quitting += CloseAllOnQuit;
                }
            }

            // Created here, on the game's thread, so it plays on YARG's output device
            if (_hearGuitar)
            {
                StartMonitor();
            }

            YargLogger.LogFormatInfo("Real guitar: guitar input setting is {0}",
                RealGuitarInputs.DisplayName(SettingsManager.Settings?.RealGuitarInput?.Value ?? RealGuitarInputs.AUTO));

            // Shared from YARG's own ASIO driver: set up here, on the game's thread, like YARG's microphones
            if (_choice.Kind == RealGuitarInputs.Kind.Asio && RealGuitarInputs.IsYargOutput(_choice.Device, OutputName))
            {
                OpenAsioShared();
                return;
            }

            var opening = Task.Run(Open);
            Task.Run(async () =>
            {
                if (await Task.WhenAny(opening, Task.Delay(OPEN_TIMEOUT_MS)) != opening)
                {
                    Fail("the guitar input's driver didn't answer within {0} s while opening it", OPEN_TIMEOUT_MS / 1000);
                }
            });
        }

        private static void CloseAllOnQuit()
        {
            RealGuitarListener[] live;
            lock (_live)
            {
                live = new RealGuitarListener[_live.Count];
                _live.CopyTo(live);
            }
            foreach (var listener in live)
            {
                listener.Dispose();
            }
            if (live.Length > 0)
            {
                YargLogger.LogFormatInfo("Real guitar: closed the guitar input on quit ({0})", live.Length);
            }
        }

        private void Open()
        {
            if (_choice.Kind == RealGuitarInputs.Kind.Asio)
            {
                OpenAsio();
                return;
            }

            try
            {
                int device;
                WasapiDeviceInfo info;
                if (_choice.Kind == RealGuitarInputs.Kind.Wasapi)
                {
                    device = FindWasapi(_choice.Device, out info);
                    if (device < 0)
                    {
                        Fail("The chosen guitar input wasn't found (is it plugged in?). Check Settings → Sound → Guitar Input");
                        return;
                    }
                }
                else
                {
                    device = FindCable(out info);
                    if (device < 0)
                    {
                        Fail("No Real Tone Cable found (is it plugged in?). Other inputs can be chosen in Settings → Sound → Guitar Input");
                        return;
                    }
                }
                DeviceName = info.Name;

                // Exclusive: polled every few milliseconds (older USB devices like this cable don't send WASAPI's
                // "block ready" events in exclusive mode, so event-driven capture stays silent). Shared: event-driven.
                // Both modes polled every 5 ms: event-driven shared capture delivered only ~73% of the audio from
                // this cable (heard as distortion, and the tuner read the wrong pitch)
                var flags = _exclusive
                    ? WasapiInitFlags.Exclusive | WasapiInitFlags.AutoFormat
                    : (WasapiInitFlags) 0;
                int frequency = info.MixFrequency > 0 ? info.MixFrequency : 48000;
                int channels = info.MixChannels > 0 ? info.MixChannels : 1;

                float buffer = EXCLUSIVE_BUFFER_SECONDS;
                float period = EXCLUSIVE_PERIOD_SECONDS;
                if (!BassWasapi.Init(device, frequency, channels, flags, buffer, period, _proc))
                {
                    Fail("Couldn't open {0}{1} ({2}); if another program is using it, close that program",
                        info.Name, _exclusive ? " exclusively" : "", Bass.LastError);
                    return;
                }
                _device = device;

                BassWasapi.CurrentDevice = device;
                if (BassWasapi.GetInfo(out var actual))
                {
                    frequency = actual.Frequency;
                    channels = actual.Channels;
                }
                _channels = Math.Max(1, channels);
                _detector = new RealGuitarNoteDetector(frequency);

                // Gave up on (timed out) or closed meanwhile: don't leave the cable open
                if (_stop || _failed || !BassWasapi.Start())
                {
                    if (!_stop && !_failed)
                    {
                        Fail("Couldn't start {0} ({1})", info.Name, Bass.LastError);
                    }
                    CloseDevice();
                    return;
                }

                Started(frequency, string.Format("{0} via Windows {1} ({2} Hz, {3} ch, {4:0} ms buffer)",
                    info.Name, _exclusive ? "exclusively" : "shared", frequency, _channels, buffer * 1000));
            }
            catch (Exception exception)
            {
                Fail("Couldn't open the guitar input: {0}", exception.Message);
                CloseDevice();
            }
        }

        /// <summary>The input is delivering audio: start playback (if wanted), detection and the delivery checks.</summary>
        private void Started(int frequency, string description)
        {
            if (_monitorStream != 0 && frequency != 48000)
            {
                Bass.ChannelSetAttribute(_monitorStream, ChannelAttribute.Frequency, frequency);
            }
            _openedFrequency = frequency;
            if ((_hearGuitar || _tuning) && _guitarMonitor == null)
            {
                OpenGuitarMonitor();
            }
            StartDetection();
            _opened = true;
            YargLogger.LogInfo("Real guitar: opened " + description);
            Interlocked.Exchange(ref _blocks, 0);
            _peak = 0f;
            _check?.Dispose();
            _check = new Timer(_ => CheckDelivery(), null, CHECK_MS, Timeout.Infinite);
            _sampleRate = frequency;
            _lastSamples = Interlocked.Read(ref _samplesIn);
            _rateLog?.Dispose();
            _rateLog = new Timer(_ => LogRate(), null, 5000, 5000);
        }

        // ------------------------------------------------------------------------------------------------
        // ASIO

        /// <summary>Opens an ASIO driver for input only (YARG's sound goes out some other way).</summary>
        private void OpenAsio()
        {
            string driver = _choice.Device;
            int channel = _choice.Channel;
            DeviceName = $"{driver} (ASIO input {channel + 1})";
            try
            {
                int index = RealGuitarInputs.FindAsioDriver(driver);
                if (index < 0)
                {
                    Fail("The ASIO driver \"{0}\" isn't installed (or its device is unplugged)", driver);
                    return;
                }

                // BASSASIO keeps a current device per thread; Thread runs this driver on its own thread
                if (!BassAsio.Init(index, AsioInitFlags.Thread))
                {
                    Fail("Couldn't open the ASIO driver \"{0}\" ({1}); if another program is using it, close that program",
                        driver, BassAsio.LastError);
                    return;
                }
                _asioDevice = index;
                BassAsio.CurrentDevice = index;

                var info = BassAsio.Info;
                YargLogger.LogFormatInfo("Real guitar: ASIO driver {0} has {1} inputs, {2} Hz, buffer {3} samples",
                    driver, info.Inputs, BassAsio.Rate, info.PreferredBufferLength);
                if (channel >= info.Inputs)
                {
                    Fail("The ASIO driver \"{0}\" has only {1} inputs; pick another in Settings → Sound → Guitar Input",
                        driver, info.Inputs);
                    CloseDevice();
                    return;
                }

                _asioProc = OnAsio;
                _channels = 1;
                if (!BassAsio.ChannelEnable(true, channel, _asioProc, IntPtr.Zero) ||
                    !BassAsio.ChannelSetFormat(true, channel, AsioSampleFormat.Float))
                {
                    Fail("Couldn't use input {0} of the ASIO driver \"{1}\" ({2})", channel + 1, driver, BassAsio.LastError);
                    CloseDevice();
                    return;
                }

                int frequency = (int) Math.Round(BassAsio.Rate);
                if (frequency <= 0)
                {
                    frequency = 48000;
                }
                _detector = new RealGuitarNoteDetector(frequency);

                // Gave up on (timed out) or closed meanwhile: don't leave the driver open
                if (_stop || _failed || !BassAsio.Start(0, 0))
                {
                    if (!_stop && !_failed)
                    {
                        Fail("Couldn't start the ASIO driver \"{0}\" ({1})", driver, BassAsio.LastError);
                    }
                    CloseDevice();
                    return;
                }

                string inputName = string.Empty;
                try
                {
                    inputName = BassAsio.ChannelGetInfo(true, channel).Name?.Trim() ?? string.Empty;
                }
                catch (Exception)
                {
                    // the name is only for the log
                }
                Started(frequency, string.Format("{0} via ASIO, input {1}{2} ({3} Hz, {4} sample buffer, {5:0.0} ms in)",
                    driver, channel + 1, inputName.Length > 0 ? $" \"{inputName}\"" : "", frequency,
                    info.PreferredBufferLength, BassAsio.GetLatency(true) * 1000.0 / frequency));
            }
            catch (Exception exception)
            {
                Fail("Couldn't open the ASIO input: {0}", exception.Message);
                CloseDevice();
            }
        }

        /// <summary>The ASIO driver's thread, with each new block of the input channel (32-bit float, mono).</summary>
        private int OnAsio(bool input, int channel, IntPtr buffer, int length, IntPtr user)
        {
            if (input && !_stop && length > 0)
            {
                Deliver(buffer, length);
            }
            return length;
        }

        /// <summary>Shares the input from YARG's own ASIO output, which already has the driver open.</summary>
        private void OpenAsioShared()
        {
            string driver = _choice.Device;
            int channel = _choice.Channel;
            DeviceName = $"{driver} (ASIO input {channel + 1})";
            try
            {
                string name = "ASIO: " + driver;
                InputDeviceInfo? match = null;
                var available = GlobalAudioHandler.GetAllInputDevices();
                foreach (var device in available)
                {
                    if (string.Equals(device.Name, name, StringComparison.OrdinalIgnoreCase) && device.Channel == channel)
                    {
                        match = device;
                        break;
                    }
                }
                if (match == null)
                {
                    Fail("YARG's ASIO output ({0}) has no input {1} ({2} ASIO inputs available)", driver, channel + 1,
                        CountAsio(available, name));
                    return;
                }

                if (GlobalAudioHandler.CreateInputDevice(match.Value) is not BassMicDevice mic)
                {
                    Fail("Couldn't use input {0} of YARG's ASIO output ({1}); it may already be used as a microphone",
                        channel + 1, driver);
                    return;
                }
                _sharedMic = mic;
                int frequency = mic.RawSampleRate > 0 ? mic.RawSampleRate : 48000;
                _channels = 1;
                _detector = new RealGuitarNoteDetector(frequency);
                mic.ResetRawToLive();

                _sharedPoll = new Thread(PollShared) { IsBackground = true, Name = "Real guitar ASIO input" };
                _sharedPoll.Start();
                Started(frequency, string.Format("{0} via ASIO (shared with YARG's sound output), input {1} ({2} Hz)",
                    driver, channel + 1, frequency));
            }
            catch (Exception exception)
            {
                Fail("Couldn't open the ASIO input: {0}", exception.Message);
                CloseDevice();
            }
        }

        private static int CountAsio(List<InputDeviceInfo> devices, string name)
        {
            int count = 0;
            foreach (var device in devices)
            {
                if (string.Equals(device.Name, name, StringComparison.OrdinalIgnoreCase)) count++;
            }
            return count;
        }

        /// <summary>Every 5 ms: takes whatever the shared ASIO input has received.</summary>
        private void PollShared()
        {
            var buffer = new float[8192];
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var sinceData = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while (!_stop)
                {
                    var mic = _sharedMic;
                    if (mic == null)
                    {
                        break;
                    }
                    int read = mic.ReadRaw(buffer);
                    if (read > 0)
                    {
                        // ReadRaw gives a count of samples (mono)
                        Deliver(handle.AddrOfPinnedObject(), read * sizeof(float));
                        sinceData.Restart();
                    }
                    else if (read < 0 && sinceData.ElapsedMilliseconds > 3000)
                    {
                        Fail("YARG's ASIO output stopped delivering the guitar input");
                        break;
                    }
                    if (read < buffer.Length)
                    {
                        Thread.Sleep(5);
                    }
                }
            }
            catch (Exception exception)
            {
                if (!_failureLogged)
                {
                    _failureLogged = true;
                    YargLogger.LogException(exception, "Real guitar: reading the ASIO input failed");
                }
            }
            finally
            {
                handle.Free();
            }
        }

        // Every 5 s: how much audio actually arrived. Less than the sample rate means gaps (heard as dropouts).
        private void LogRate()
        {
            if (_stop)
            {
                return;
            }
            long now = Interlocked.Read(ref _samplesIn);
            double perSecond = (now - _lastSamples) / 5.0;
            _lastSamples = now;
            double percent = perSecond * 100.0 / _sampleRate;
            int underruns = _guitarMonitor?.TakeUnderruns() ?? 0;
            int skips = _guitarMonitor?.TakeSkips() ?? 0;
            if (underruns > 0 || skips > 0)
            {
                YargLogger.LogFormatWarning("Real guitar: in the last 5 s the guitar playback ran empty {0} times and skipped ahead {1} times",
                    underruns, skips);
            }
            if (percent < 99.0)
            {
                YargLogger.LogFormatWarning("Real guitar: only {0:0.0}% of the input's audio arrived in the last 5 s (gaps)",
                    percent);
            }
            else
            {
                YargLogger.LogFormatInfo("Real guitar: input audio complete ({0:0.0}%)", percent);
            }
        }

        private void CheckDelivery()
        {
            if (_stop)
            {
                return;
            }

            int blocks = Volatile.Read(ref _blocks);
            double peakDb = _peak > 0 ? 20 * Math.Log10(_peak) : double.NegativeInfinity;
            string mode = _choice.Kind == RealGuitarInputs.Kind.Asio ? "ASIO" : _exclusive ? "exclusive" : "shared";
            YargLogger.LogFormatInfo<int, int, double, string>("Real guitar: the input delivered {0} blocks in {1} s (loudest {2:0} dB, {3})",
                blocks, CHECK_MS / 1000, peakDb, mode);
            if (blocks == 0)
            {
                YargLogger.LogWarning("Real guitar: the input delivered no audio at all in its first seconds");
            }
            else if (_peak == 0f)
            {
                YargLogger.LogWarning("Real guitar: the input delivered only exact silence (is the right input chosen?)");
            }

            // Exclusive but only exact silence (a live cable always has a little noise): reopen shared, once
            if (_choice.Kind != RealGuitarInputs.Kind.Asio && _exclusive && !_fellBack && (blocks == 0 || _peak == 0f))
            {
                _fellBack = true;
                YargLogger.LogWarning("Real guitar: exclusive mode delivered only silence; reopening the input shared");
                CloseDevice();
                _exclusive = false;
                _failed = false;
                _failureLogged = false;
                _opened = false;
                Task.Run(Open);
            }
        }

        private static int FindWasapi(string id, out WasapiDeviceInfo found)
        {
            found = default;
            for (int i = 0; BassWasapi.GetDeviceInfo(i, out var info); i++)
            {
                if (info.IsInput && info.IsEnabled && !info.IsLoopback && string.Equals(info.ID, id, StringComparison.Ordinal))
                {
                    found = info;
                    return i;
                }
            }
            return -1;
        }

        private static int FindCable(out WasapiDeviceInfo found)
        {
            found = default;
            for (int i = 0; BassWasapi.GetDeviceInfo(i, out var info); i++)
            {
                if (info.IsInput && info.IsEnabled && !info.IsLoopback && RealToneCable.IsCable(info.Name))
                {
                    found = info;
                    return i;
                }
            }
            return -1;
        }

        private void Fail(string format, params object[] args)
        {
            _failed = true;
            if (_failureLogged)
            {
                return;
            }
            _failureLogged = true;
            YargLogger.LogWarning("Real guitar: " + string.Format(format, args));
        }

        /// <summary>WASAPI's thread, every few milliseconds with the newest audio (32-bit float).</summary>
        private int OnAudio(IntPtr buffer, int length, IntPtr user)
        {
            if (_stop || length <= 0)
            {
                return length;
            }
            Deliver(buffer, length);
            return length;
        }

        /// <summary>
        /// A block of the input's audio (32-bit float, <see cref="_channels"/> interleaved), from whichever thread the
        /// input runs on: passed to playback and to note detection.
        /// </summary>
        private void Deliver(IntPtr buffer, int length)
        {
            try
            {
                Interlocked.Increment(ref _blocks);
                int samples = length / sizeof(float);
                Interlocked.Add(ref _samplesIn, samples / _channels);
                if (_interleaved.Length < samples) _interleaved = new float[samples];
                Marshal.Copy(buffer, _interleaved, 0, samples);
                for (int i = 0; i < samples; i++)
                {
                    float level = Math.Abs(_interleaved[i]);
                    if (level > _peak) _peak = level;
                }

                int frames = samples / _channels;
                if (_mono.Length < frames) _mono = new float[frames];
                for (int i = 0; i < frames; i++)
                {
                    _mono[i] = _interleaved[i * _channels];
                }

                var guitarMonitor = _guitarMonitor;
                if (guitarMonitor != null)
                {
                    // Heard all the time with Hear My Guitar on, otherwise only while tuning
                    if (_hearGuitar || _tuning)
                    {
                        guitarMonitor.Write(_mono, frames);
                    }
                }
                else if (_hearGuitar || _tuning)
                {
                    var routed = _routedMonitor;
                    if (routed != null)
                    {
                        PushRouted(routed, frames);
                    }
                    else
                    {
                        PushMonitor(frames);
                    }
                }

                // Note detection runs on its own thread: done here, a slow chord analysis held up the cable's
                // thread, so your guitar's sound arrived in bursts and parts were skipped (heard as dropouts)
                if (_detector != null && (_active || _tuning))
                {
                    var block = System.Buffers.ArrayPool<float>.Shared.Rent(frames);
                    Array.Copy(_mono, block, frames);
                    _pending.Enqueue((block, frames, InputManager.CurrentInputTime));
                    _pendingSignal.Set();
                }
            }
            catch (Exception exception)
            {
                if (!_failureLogged)
                {
                    _failureLogged = true;
                    YargLogger.LogException(exception, "Real guitar: listening failed");
                }
            }
        }

        private readonly ConcurrentQueue<(float[] Samples, int Count, double EndTime)> _pending = new();
        private readonly AutoResetEvent _pendingSignal = new(false);
        private Thread? _detectThread;

        private void StartDetection()
        {
            if (_detectThread != null)
            {
                return;
            }
            _detectThread = new Thread(DetectLoop) { IsBackground = true, Name = "Real guitar note detection" };
            _detectThread.Start();
        }

        private void DetectLoop()
        {
            while (!_stop)
            {
                if (!_pending.TryDequeue(out var block))
                {
                    _pendingSignal.WaitOne(20);
                    continue;
                }

                try
                {
                    var detector = _detector;
                    if (detector != null && (_active || _tuning))
                    {
                        if (_resetRequested)
                        {
                            _resetRequested = false;
                            detector.Reset();
                            while (_outputs.TryDequeue(out _)) { }
                        }

                        _callbackHeard.Clear();
                        detector.Process(block.Samples.AsSpan(0, block.Count), block.EndTime, _callbackHeard);
                        foreach (var output in _callbackHeard)
                        {
                            _outputs.Enqueue(output);
                        }
                    }
                }
                catch (Exception exception)
                {
                    if (!_failureLogged)
                    {
                        _failureLogged = true;
                        YargLogger.LogException(exception, "Real guitar: note detection failed");
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<float>.Shared.Return(block.Samples);
                }
            }
        }

        // Hearing yourself: the guitar is played back through YARG's output as it arrives
        private static float MonitorVolume => SettingsManager.Settings?.RealGuitarVolume?.Value ?? 0.8f;

        // "Hear My Guitar": off = the cable is only listened to for note detection, nothing is played back.
        // Read once when the cable opens, so changing it applies from the next song (or tuner) on.
        private readonly bool _hearGuitar = SettingsManager.Settings?.RealGuitarHearGuitar?.Value ?? false;

        private static string? OutputName => SettingsManager.Settings?.OutputDevice?.Value;

        private void StartMonitor()
        {
            try
            {
                // The cable records at 48 kHz on almost every system; BASS resamples if the output differs
                _monitorStream = Bass.CreateStream(48000, 1, BassFlags.Float, StreamProcedureType.Push);
                if (_monitorStream == 0)
                {
                    return;
                }
                Bass.ChannelSetAttribute(_monitorStream, ChannelAttribute.Buffer, 0);
                Bass.ChannelSetAttribute(_monitorStream, ChannelAttribute.Volume, MonitorVolume);
                Bass.ChannelPlay(_monitorStream);
            }
            catch (Exception exception)
            {
                YargLogger.LogException(exception, "Real guitar: couldn't start playing the guitar back");
                _monitorStream = 0;
            }
        }

        private void PushMonitor(int frames)
        {
            int stream = _monitorStream;
            if (stream == 0 || frames <= 0)
            {
                return;
            }
            int queued = Bass.StreamPutData(stream, IntPtr.Zero, 0);
            if (queued >= 0 && queued > MONITOR_MAX_QUEUE * (_detector?.SampleRate ?? 48000) * sizeof(float))
            {
                return; // behind: skip a block rather than let the delay grow
            }
            Bass.StreamPutData(stream, _mono, frames * sizeof(float));
        }

        public void SetActive(bool active)
        {
            if (active && !_active)
            {
                _resetRequested = true;
            }
            _active = active;
        }

        public void Reset() => _resetRequested = true;

        public void SetExpected(ExpectedChord[] chords) => _detector?.SetExpected(chords);

        public bool TryDequeue(out DetectorOutput output) => _outputs.TryDequeue(out output);

        private int _openedFrequency;
        private volatile bool _monitorFellBack;
        // Fallback playback: mixed into YARG's own sound output
        private volatile PushStream? _routedMonitor;

        private void CreateRoutedMonitor()
        {
            if (_stop || _routedMonitor != null || _openedFrequency <= 0)
            {
                return;
            }
            try
            {
                var stream = GlobalAudioHandler.CreatePushStream(_openedFrequency, 1);
                stream.SetVolume(MonitorVolume);
                _routedMonitor = stream;
                YargLogger.LogFormatInfo("Real guitar: playing the guitar back through YARG's own sound output ({0} Hz)",
                    _openedFrequency);
            }
            catch (Exception exception)
            {
                YargLogger.LogException(exception, "Real guitar: couldn't play the guitar back through YARG's sound either");
            }
        }

        private unsafe void PushRouted(PushStream stream, int frames)
        {
            int queued = Bass.StreamPutData(stream.Handle, IntPtr.Zero, 0);
            if (queued >= 0 && queued > MONITOR_MAX_QUEUE * _openedFrequency * sizeof(float))
            {
                return; // behind: skip a block rather than let the delay grow
            }
            fixed (float* samples = _mono)
            {
                stream.Push((IntPtr) samples, frames * sizeof(float));
            }
        }
        private readonly object _monitorLock = new();

        /// <summary>Opens the guitar's own low-delay connection to the speakers.</summary>
        private void OpenGuitarMonitor()
        {
            lock (_monitorLock)
            {
                // Not wanted any more (tuning ended before this ran), already open, or already fallen back
                if (_guitarMonitor != null || _monitorFellBack || _openedFrequency <= 0 || _stop || (!_hearGuitar && !_tuning))
                {
                    return;
                }
                _guitarMonitor = GuitarMonitor.Open(_openedFrequency, MonitorVolume, OutputName);
                if (_guitarMonitor == null)
                {
                    // Its own connection to the speakers couldn't be opened (for example the speakers are already
                    // held by YARG's sound): mix the guitar into YARG's own sound output instead (set up on the
                    // game's thread, like YARG's other sounds), and don't keep retrying
                    _monitorFellBack = true;
                    YARG.UnityMainThreadCallback.QueueEvent(CreateRoutedMonitor);
                    return;
                }
                if (_guitarMonitor != null && _monitorStream != 0)
                {
                    // Not needed: the guitar plays through its own connection
                    Bass.ChannelStop(_monitorStream);
                }
                if (_guitarMonitor != null && !_hearGuitar)
                {
                    YargLogger.LogInfo("Real guitar: playing the guitar back while tuning");
                }
            }
        }

        /// <summary>Closes the speakers connection when it was only open for tuning.</summary>
        private void CloseTuningMonitor()
        {
            if (_hearGuitar)
            {
                return;
            }
            // Drop what's still waiting to play, so nothing trails into the song
            _routedMonitor?.Clear();
            GuitarMonitor? monitor;
            lock (_monitorLock)
            {
                monitor = _guitarMonitor;
                _guitarMonitor = null;
            }
            monitor?.Dispose();
        }

        public void StartTuning(double targetMidi)
        {
            var detector = _detector;
            if (detector != null)
            {
                detector.SetExpected(Array.Empty<ExpectedChord>());
                detector.TunerTarget = targetMidi;
            }
            if (!_tuning)
            {
                _resetRequested = true;
                _tuning = true;
            }

            // Hear the guitar while tuning, even with Hear My Guitar off (if the input is open already; otherwise
            // it's opened with the input)
            if (_opened && _guitarMonitor == null)
            {
                Task.Run(OpenGuitarMonitor);
            }
        }

        public void StopTuning()
        {
            bool wasTuning = _tuning;
            _tuning = false;
            if (wasTuning)
            {
                Task.Run(CloseTuningMonitor);
            }
            if (_detector != null)
            {
                _detector.TunerTarget = double.NaN;
            }
            _resetRequested = true;
        }

        public double TunerMidi => _detector?.TunerMidi ?? double.NaN;

        private readonly object _closeLock = new();

        private void CloseDevice()
        {
            lock (_closeLock)
            {
                int asio = _asioDevice;
                if (asio >= 0)
                {
                    _asioDevice = -1;
                    try
                    {
                        BassAsio.CurrentDevice = asio;
                        BassAsio.Stop();
                        BassAsio.Free();
                        YargLogger.LogInfo("Real guitar: closed the ASIO driver");
                    }
                    catch (Exception exception)
                    {
                        YargLogger.LogException(exception, "Real guitar: couldn't close the ASIO driver");
                    }
                }

                var shared = _sharedMic;
                if (shared != null)
                {
                    _sharedMic = null;
                    try
                    {
                        _sharedPoll?.Join(200);
                        shared.Dispose();
                    }
                    catch (Exception exception)
                    {
                        YargLogger.LogException(exception, "Real guitar: couldn't release the shared ASIO input");
                    }
                }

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
                    YargLogger.LogException(exception, "Real guitar: couldn't close the guitar input");
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            lock (_live)
            {
                _live.Remove(this);
            }

            _stop = true;
            _check?.Dispose();
            _rateLog?.Dispose();
            CloseDevice();
            _guitarMonitor?.Dispose();
            _guitarMonitor = null;
            _routedMonitor?.Dispose();
            _routedMonitor = null;
            _pendingSignal.Set();
            _detectThread?.Join(500);
            if (_monitorStream != 0)
            {
                Bass.StreamFree(_monitorStream);
                _monitorStream = 0;
            }
        }
    }
}
