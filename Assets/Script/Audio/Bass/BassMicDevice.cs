#nullable enable
using System;
using YARG.Core.Audio;
using YARG.Core.Logging;
using YARG.Input;

namespace YARG.Audio.BASS
{
    /// <summary>
    ///     Unified player microphone device for both ASIO and Shared Audio backends.
    ///     Manages timed input frames for vocal gameplay scoring and coordinates live monitoring.
    /// </summary>
    public sealed class BassMicDevice : MicDevice
    {
        private readonly IBassMicSource  _source;
        private          BassMicAnalyzer _analyzer;
        private readonly object          _lifecycleLock = new();
        private          bool                 _disposed;

        internal BassMicDevice(IBassMicSource source) : base(source.DisplayName)
        {
            _source = source;
            _analyzer = CreateAnalyzer();
            _source.InputChanged += RecreateAnalyzer;
        }

        internal static BassMicDevice? Create(IBassMicSource source)
        {
            try
            {
                return new BassMicDevice(source);
            }
            catch (Exception exception)
            {
                YargLogger.LogException(exception, $"Failed to initialize microphone '{source.DisplayName}'");
                source.Dispose();
                return null;
            }
        }

        public bool TryCreateRecordingChannel(bool withEffects, out int handle, out int sampleRate)
            => _source.TryCreateRecordingChannel(withEffects, out handle, out sampleRate);

        public void ReleaseRecordingChannel(int handle) => _source.ReleaseRecordingChannel(handle);

        // Raw samples for listeners other than the vocal pitch tracker (a real guitar played into this input).
        // Only read them while IsRecordingOutput is false: the vocal analyser stays idle then.

        /// <summary>
        /// The recording device and channel behind this input, for a listener that records it directly (its own
        /// low-latency recording, independent of monitoring and the vocal analyser). False for ASIO inputs.
        /// </summary>
        public bool TryGetRecordDevice(out int deviceId, out int channel, out int channels)
        {
            if (_source is BassSharedMicSource shared)
            {
                deviceId = shared.DeviceId;
                channel = shared.Channel;
                channels = shared.CaptureChannels;
                return true;
            }

            deviceId = channel = channels = 0;
            return false;
        }

        /// <summary>Sample rate of <see cref="ReadRaw"/>.</summary>
        public int RawSampleRate => _source.SampleRate;

        public bool RawIsValid => _source.IsValid;

        /// <summary>Reads the newest mono samples; returns how many, or a negative number on failure.</summary>
        public int ReadRaw(Span<float> destination) => _source.Read(destination);

        /// <summary>Bytes of audio waiting to be read.</summary>
        public int GetRawBacklogBytes() => _source.GetBacklogBytes();

        /// <summary>Drops waiting audio so the next read is live.</summary>
        public bool ResetRawToLive() => _source.ResetToLive();

        private BassMicAnalyzer CreateAnalyzer() =>
            new(_source, () => IsRecordingOutput, () => InputManager.CurrentInputTime);

        private void RecreateAnalyzer()
        {
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }

                _analyzer.Dispose();
                try
                {
                    _analyzer = CreateAnalyzer();
                }
                catch (Exception exception)
                {
                    YargLogger.LogException(exception, $"Failed to recreate analyzer for '{DisplayName}'");
                    return;
                }
            }
        }

        public override int Reset()
        {
            lock (_lifecycleLock)
            {
                bool sourceReset = _source.Reset();
                bool analyzerReset = _analyzer.Reset();
                return sourceReset && analyzerReset ? 0 : -1;
            }
        }

        public override bool DequeueOutputFrame(out MicOutputFrame frame)
        {
            lock (_lifecycleLock)
            {
                return _analyzer.DequeueOutputFrame(out frame);
            }
        }

        public override void ClearOutputQueue()
        {
            lock (_lifecycleLock)
            {
                _analyzer.ClearOutputQueue();
            }
        }

        public override void SetMonitoringLevel(float volume) => _source.SetMonitoringLevel(volume);

        public override void SetReverbLevel(float wet) => _source.SetReverbLevel(wet);

        public override MicId Id => new(_source.BaseName, _source.Channel);

        public override SerializedMic Serialize() => new(Id);

        public override MicBufferInfo? GetBufferInfo() => _source.GetBufferInfo();

        protected override void DisposeUnmanagedResources()
        {
            BassMicAnalyzer analyzer;
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _source.InputChanged -= RecreateAnalyzer;
                analyzer = _analyzer;
            }

            analyzer.Dispose();
            _source.Dispose();
        }
    }
}
