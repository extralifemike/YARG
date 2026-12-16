using System;
using System.Collections.Generic;
using System.Linq;
using YARG.Audio.BASS;
using YARG.Core.Chart.RealGuitar;
using YARG.Core.Engine.ProGuitar.Detection;
using YARG.Input;
using System.Reflection;
using UnityEngine;
using YARG.Core;
using YARG.Core.Audio;
using YARG.Core.Chart;
using YARG.Core.Engine.Guitar;
using YARG.Core.Game;
using YARG.Core.Engine.ProGuitar;
using YARG.Core.Engine.ProGuitar.Engines;
using YARG.Core.Input;
using YARG.Core.Logging;
using YARG.Settings;
using YARG.Core.Replays;
using YARG.Gameplay.HUD;
using YARG.Gameplay.Visuals;
using YARG.Helpers.Extensions;
using YARG.Player;

namespace YARG.Gameplay.Player
{
    /// <summary>
    /// Pro (real) guitar and bass: one highway lane per string, notes show their fret number.
    /// </summary>
    /// <remarks>
    /// Its prefab is a variant of the shared base visual (camera, highway, HUD, pools). Note visuals reuse the
    /// five-fret note prefab and theme models: at startup the five-fret note element on a copy of that prefab is
    /// swapped for a <see cref="ProGuitarNoteElement"/>, so no new art is needed.
    /// </remarks>
    public class ProGuitarPlayer : TrackPlayer<ProGuitarEngine, ProGuitarNote>
    {
        /// <summary>Lanes, from the lowest string (left) to the highest. Bass uses the first four.</summary>
        public const int MAX_STRINGS = ProGuitarEngine.STRING_COUNT;

        // Rock Band 3 pro guitar string colors, taken from the player's five-fret color profile so themes and
        // color profiles apply: low E red, A green, D orange, G blue, B yellow, high E purple.
        private static readonly int[] StringToFiveFretColor =
        {
            (int) FiveFretGuitarFret.Red,
            (int) FiveFretGuitarFret.Green,
            (int) FiveFretGuitarFret.Orange,
            (int) FiveFretGuitarFret.Blue,
            (int) FiveFretGuitarFret.Yellow,
            (int) FiveFretGuitarFret.Open,
        };

        private static float[] GuitarStarMultiplierThresholds => new[]
        {
            0.06f, 0.12f, 0.2f, 0.47f, 0.78f, 1.15f
        };

        private static float[] BassStarMultiplierThresholds => new[]
        {
            0.05f, 0.1f, 0.19f, 0.47f, 0.78f, 1.15f
        };

        public override bool ShouldUpdateInputsOnResume => true;

        protected override float[] StarMultiplierThresholds { get; set; } = GuitarStarMultiplierThresholds;

        public GuitarEngineParameters EngineParams { get; private set; }

        public bool IsBassPart => Player.Profile.CurrentInstrument is Instrument.ProBass_17Fret or Instrument.ProBass_22Fret;

        /// <summary>Number of string lanes on the highway (4 for bass, 6 for guitar).</summary>
        public int StringCount => IsBassPart ? 4 : 6;

        /// <summary>Seconds a note takes from the far end of the highway to the strings.</summary>
        public const float LOOK_AHEAD_SECONDS = 2.25f;

        /// <summary>Frets visible across the highway at once.</summary>
        public const int VISIBLE_FRETS = 7; // was 8: zoomed in a little so frets and their numbers read better

        /// <summary>
        /// How far the neck and notes are shifted sideways, so the camera looks along the neck from one side
        /// and back-to-back chords spread out instead of stacking. Negative puts the camera
        /// to the right of the hand.
        /// </summary>
        public const float SIDE_OFFSET = 0f; // Looks straight down the hand's lanes (was -0.45, side-on)

        /// <summary>The usual default puts the low E string on top. Set false to invert (tab order).</summary>
        public static bool LowStringOnTop = true;

        // The view: low and flat, looking along the strings toward the notes coming in
        // (chosen in the camera preview; was height 2.02, distance 1.45, tilt 21.4, field of view 46)
        private static readonly CameraPreset NeckCamera = new("Pro Guitar Neck", true)
        {
            FieldOfView = 56f,
            PositionY = 1.30f,
            PositionZ = 1.60f,
            Rotation = 8f,
            FadeLength = 1.25f,
            CurveFactor = 0f,
        };

        /// <summary>The strings, frets and hand window the notes are placed on.</summary>
        public ProGuitarNeck Neck { get; private set; }

        public double VisualTime => GameManager.VisualTime;

        // Zoom on the Hand: Rocksmith's view. Close to the strings and looking down the highway, with the neck turned
        // a little so the high frets come toward you and the highway runs off to the right. Matched to a Rocksmith
        // screenshot of the same moment: strings in the lower half, the far end of the highway near the top.
        private static readonly CameraPreset CloseNeckCamera = new("Pro Guitar Neck Rocksmith", true)
        {
            FieldOfView = 58f,
            PositionY = 1.55f,
            PositionZ = 2.75f,
            Rotation = 25f,
            FadeLength = 1.25f,
            CurveFactor = 0f,
        };

        /// <summary>With Zoom on the Hand: how far the neck is turned (degrees) and shifted sideways for Rocksmith's angle.</summary>
        private const float ROCKSMITH_YAW = 9f;
        private const float ROCKSMITH_SIDE_OFFSET = 0.38f;

        /// <summary>True when this song uses the turned, off-centre Rocksmith view.</summary>
        public bool UsesRocksmithView => ReferenceEquals(GetCameraPreset(), CloseNeckCamera);

        /// <summary>Chosen once per song (the camera is set up at the start), from Settings → Zoom on the Hand.</summary>
        private CameraPreset _cameraPreset;

        protected override CameraPreset GetCameraPreset() =>
            _cameraPreset ??= (SettingsManager.Settings?.RealGuitarZoomCamera?.Value ?? true) ? CloseNeckCamera : NeckCamera;

        // A long highway: notes are spread out further, so busy passages read more easily
        protected override float HighwayLengthScale => 2f;

        // Fixed look-ahead regardless of the profile's note speed: the visible highway runs from the strike
        // line to the zero-fade position
        protected override float BaseNoteSpeed
        {
            get
            {
                float far = ZeroFadePosition > 0f ? ZeroFadePosition : DEFAULT_ZERO_FADE_POS;
                return (far - STRIKE_LINE_POS) / LOOK_AHEAD_SECONDS;
            }
        }

        private SongStem _stem;
        private int _sustainCount;

        public override void Initialize(int index, YargPlayer player, SongChart chart, TrackView trackView,
            StemMixer mixer, int? currentHighScore)
        {
            _stem = player.Profile.CurrentInstrument.ToSongStems().First();
            if (_stem == SongStem.Bass && mixer[SongStem.Bass] == null)
            {
                _stem = SongStem.Rhythm;
            }

            // Real Guitar (Rhythm) uses the song's rhythm stem when it has one
            if (player.Profile.CurrentInstrument == Instrument.ProGuitar_17Fret && mixer[SongStem.Rhythm] != null)
            {
                _stem = SongStem.Rhythm;
            }

            // Must happen before base.Initialize, which themes the pool's note prefab
            PrepareNotePrefab();

            SetClunkVolume(MISS_CLUNK_VOLUME * MissVolumeSetting);
            _songMixer = mixer;

            base.Initialize(index, player, chart, trackView, mixer, currentHighScore);

            StartListening(chart);
        }

        // ------------------------------------------------------------------------------------------------
        // Listening to a real guitar

        /// <summary>Chart notes from this far behind to this far ahead are listened for.</summary>
        private const double LISTEN_BEHIND = 0.4;
        private const double LISTEN_AHEAD = 1.5;

        private static readonly int[] StandardGuitarMidi = { 40, 45, 50, 55, 59, 64 };
        private static readonly int[] StandardBassMidi = { 28, 33, 38, 43 };

        private RealGuitarListener _listener;
        private BassMicDevice _mic;
        private bool _wasListening;

        // Audio the input has recorded that nobody has read yet: the guitar is heard (and monitored) this late.
        // It builds up while the song loads, so it's dropped when listening starts and whenever it builds up again.
        private const double MAX_INPUT_BACKLOG_MS = 200;
        private float _nextBacklogCheck;
        private int _backlogStrikes;
        private float _nextCatchUpAllowed;
        private float _nextStatusLog;

        // How long notes take to be recognised, for the log
        private double _latencySum;
        private double _latencyMax;
        private int _latencyCount;
        private RealGuitarArrangement _arrangement;
        private readonly List<ExpectedChord> _expected = new();

        /// <summary>
        /// Starts listening to the player's guitar if their profile has an audio input (a "microphone")
        /// assigned. Bots and replays don't listen.
        /// </summary>
        // ON HOLD: the guitar input is switched off entirely, so Real Guitar never opens any audio device (no
        // tuner, no listening). Set to true to turn it back on.
        private const bool LISTENING_ENABLED = true;

        private void StartListening(SongChart chart)
        {
            if (!LISTENING_ENABLED || Player.Profile.IsBot || Player.IsReplay)
            {
                return;
            }

            var linked = chart.RealGuitar;
            _arrangement = Player.Profile.CurrentInstrument switch
            {
                Instrument.ProGuitar_22Fret => linked?.Guitar,
                Instrument.ProGuitar_17Fret => linked?.Rhythm,
                Instrument.ProBass_22Fret => linked?.Bass,
                _ => null,
            };

            try
            {
                // The guitar cable itself, opened directly (not through the profile's microphones)
                bool exclusive = SettingsManager.Settings.RealGuitarExclusive.Value;
                _listener = new RealGuitarListener(exclusive);
                YargLogger.LogFormatInfo("Real guitar: opening the guitar cable ({0})", exclusive ? "exclusive" : "shared");
            }
            catch (Exception exception)
            {
                YargLogger.LogException(exception, "Real guitar: couldn't start listening");
                _listener = null;
            }
        }

        /// <summary>A person playing (not a bot or replay), whose guitar should be heard.</summary>
        public bool WantsListening => LISTENING_ENABLED && !Player.Profile.IsBot && !Player.IsReplay;

        /// <summary>The guitar listener, or null if this player isn't heard (bot, replay or no input).</summary>
        public RealGuitarListener Listener => _listener;

        /// <summary>The audio input the guitar is heard on (for remembering what it was last tuned to).</summary>
        public string InputName => _listener?.DeviceName ?? string.Empty;

        /// <summary>Each open string's target pitch (MIDI, fractional), low to high: the chart's tuning and pitch.</summary>
        public double[] GetTuningTargets()
        {
            int count = StringCount;
            var targets = new double[count];
            for (int s = 0; s < count; s++)
            {
                targets[s] = _arrangement != null
                    ? _arrangement.GetOpenStringMidi(s) + _arrangement.CentOffset / 100.0
                    : (IsBassPart ? StandardBassMidi : StandardGuitarMidi)[s];
            }
            return targets;
        }

        /// <summary>"E standard", "Drop D" and so on.</summary>
        public string TuningName
        {
            get
            {
                var targets = GetTuningTargets();
                var standard = new double[targets.Length];
                for (int s = 0; s < standard.Length; s++)
                {
                    standard[s] = (IsBassPart ? StandardBassMidi : StandardGuitarMidi)[s];
                }
                string name = RealGuitarTuner.TuningName(targets, standard);
                if (_arrangement != null && Math.Abs(_arrangement.CentOffset) >= 5)
                {
                    name += $" ({_arrangement.CentOffset:+0;-0} cents)";
                }
                if (_arrangement != null && _arrangement.Capo > 0)
                {
                    name += $", capo {_arrangement.Capo}";
                }
                return name;
            }
        }

        private float _nextInputRefresh;

        /// <summary>
        /// Picks the guitar input up again if it was lost (unplugged and plugged back in, or freed by another
        /// program): YARG replaces the profile's input when it comes back, and the old one can't be read.
        /// Returns true if the listener was replaced.
        /// </summary>
        // Reopening the input runs off the game's thread: with a cable that's dropping out, Windows can take a very
        // long time to answer, and the game must keep running (and stay skippable) meanwhile
        private System.Threading.Tasks.Task<RealGuitarListener> _reopening;
        private bool _destroyed;
        private const bool REOPEN_INPUT = false;

        public bool RefreshInput()
        {
            if (_reopening != null)
            {
                if (!_reopening.IsCompleted)
                {
                    return false;
                }

                var finished = _reopening;
                _reopening = null;
                if (finished.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && finished.Result != null)
                {
                    _listener = finished.Result;
                    _wasListening = false;
                    YargLogger.LogFormatInfo("Real guitar: picked the input up again on {0}", _mic?.DisplayName);
                    return true;
                }
                if (finished.Exception != null)
                {
                    YargLogger.LogException(finished.Exception.GetBaseException(),
                        "Real guitar: couldn't pick the input up again");
                }
                return false;
            }

            // Off: reopening the input every few seconds kept poking a guitar adapter that had stopped responding,
            // which can hold up Windows' whole audio system. The input is opened once, when the song loads.
            if (!REOPEN_INPUT || !WantsListening || Time.unscaledTime < _nextInputRefresh)
            {
                return false;
            }
            _nextInputRefresh = Time.unscaledTime + 3f;

            if (_listener != null && !_listener.InputFailed)
            {
                return false;
            }
            if (Player.DeviceInfo.Microphone is not BassMicDevice mic || !mic.RawIsValid)
            {
                return false;
            }

            var old = _listener;
            _listener = null;
            _mic = mic;
            _reopening = System.Threading.Tasks.Task.Run(() =>
            {
                old?.Dispose();
                var listener = new RealGuitarListener(SettingsManager.Settings.RealGuitarExclusive.Value);
                if (_destroyed)
                {
                    listener.Dispose();
                    return null;
                }
                return listener;
            });
            return false;
        }

        /// <summary>After tuning: catch the input up again when the song starts moving.</summary>
        public void OnTuningFinished()
        {
            _wasListening = false;
            CatchUpInput("tuned", device: true);
        }

        /// <summary>Sounding pitch (MIDI, fractional for cent offsets) of a string and fret in this chart.</summary>
        private double ExpectedMidi(int stringIndex, int fret)
        {
            if (_arrangement != null)
            {
                return _arrangement.GetMidiNote(stringIndex, fret) + _arrangement.CentOffset / 100.0;
            }

            var open = IsBassPart ? StandardBassMidi : StandardGuitarMidi;
            return open[Math.Clamp(stringIndex, 0, open.Length - 1)] + Math.Max(0, fret);
        }

        /// <summary>
        /// How far the engine runs behind the song while listening to a real guitar. Hearing a note takes time
        /// (the audio input's own delay, plus enough of the note to tell its pitch, longer for low bass notes), and
        /// the engine can't take an input older than the time it has already reached. Running it this far behind
        /// lets each note be scored at the moment it was picked rather than the moment it was recognised.
        /// 100 ms: logs show notes recognised 20-40 ms after the pick on average. Lower than the old 150 ms so a
        /// miss (and its clunk) is noticed sooner; a note recognised later than this is moved to the engine's
        /// current time rather than lost (the log says "Engine was forced to move an input time").
        /// </summary>
        private const double LISTEN_DELAY = 0.10;

        protected override void UpdateInputs(double time)
        {
            RefreshInput();
            if (_listener == null)
            {
                base.UpdateInputs(time);
                return;
            }

            if (!IsActive)
            {
                return;
            }

            bool listening = GameManager.Started && !GameManager.Paused && !GameManager.Rewinding &&
                !GameManager.IsSeekingReplay && IsActive && !PlayerHasFailed;
            _listener.SetActive(listening);
            if (listening && !_wasListening)
            {
                // Already done by the tuner a moment ago, while the song was held
                CatchUpInput("listening started", device: Time.unscaledTime - _deviceCaughtUpAt > 5f);
            }
            _wasListening = listening;
            if (listening)
            {
                CheckInputBacklog();
            }

            // Always behind by the same amount, so the engine's time never jumps backwards when listening
            // stops and starts again (pausing, for example)
            double engineTime = Math.Max(BaseEngine.CurrentTime, time + InputCalibration - LISTEN_DELAY);
            if (listening)
            {
                PumpListener(engineTime);
            }
            else
            {
                _heardPending.Clear();
            }

            BaseEngine.Update(engineTime);
        }

        // Chords already shown as played (gem gone, flash) the moment they were heard, ahead of the delayed engine
        private readonly HashSet<int> _heardChords = new();

        // Heard notes waiting for the (delayed) engine to reach their time, oldest first
        private readonly List<DetectorOutput> _heardPending = new();

        /// <summary>
        /// The detector only reports a chord once it has heard that exact chord's notes, within its own (wider)
        /// timing window. The engine judges by a tighter window, so a heard chord picked early could flash as
        /// played and then count as a miss and an overstrum. Heard notes are moved just inside the engine's
        /// window for their chord, so what's shown and what's scored agree. (The log still shows real timing.)
        /// </summary>
        private DetectorOutput IntoHitWindow(DetectorOutput output)
        {
            var notes = Notes;
            if (output.ChordId < 0 || notes == null || output.ChordId >= notes.Count)
            {
                return output;
            }

            var window = EngineParams.HitWindow;
            // The smallest window the engine might use here, with a margin
            double front = window.GetFrontEnd(window.MinWindow) * 0.8; // negative: before the note
            double back = window.GetBackEnd(window.MinWindow) * 0.8;

            double noteTime = notes[output.ChordId].Time;
            double songTime = GameManager.GetInputTime(output.Time) + InputCalibration;
            double shift = 0;
            if (songTime < noteTime + front) shift = noteTime + front - songTime;
            else if (songTime > noteTime + back) shift = noteTime + back - songTime;
            if (shift == 0)
            {
                return output;
            }
            return new DetectorOutput(output.Time + shift, output.Type, output.String, output.Fret, output.ChordId);
        }

        private void PumpListener(double engineTime)
        {
            // The detector works in the input clock: convert chart times to it
            double inputNow = InputManager.CurrentInputTime;
            double songMinusInput = GameManager.GetInputTime(inputNow) + InputCalibration - inputNow;
            _listener.SetExpected(BuildExpected(GameManager.SongTime, songMinusInput));

            while (_listener.TryDequeue(out var output))
            {
                if (output.Type == DetectorOutput.Kind.Strike)
                {
                    LogRecognitionDelay(inputNow - output.Time);
                    LogPickTiming(output);
                    ShowHeard(output.ChordId);
                }

                output = IntoHitWindow(output);
                int at = _heardPending.Count;
                while (at > 0 && _heardPending[at - 1].Time > output.Time)
                {
                    at--;
                }
                _heardPending.Insert(at, output);
            }

            // Hand over what the engine has reached; the rest waits so no input lands ahead of the engine's time
            int released = 0;
            while (released < _heardPending.Count &&
                GameManager.GetInputTime(_heardPending[released].Time) + InputCalibration <= engineTime)
            {
                released++;
            }

            for (int i = 0; i < released; i++)
            {
                var heard = _heardPending[i];
                switch (heard.Type)
                {
                    case DetectorOutput.Kind.Fret:
                    {
                        var input = GameInput.Create(heard.Time, (ProGuitarAction) ((int) ProGuitarAction.String1_Fret + heard.String), heard.Fret);
                        OnGameInput(ref input);
                        break;
                    }
                    case DetectorOutput.Kind.Strike:
                    {
                        var action = (ProGuitarAction) ((int) ProGuitarAction.String1_Strum + heard.String);
                        var press = GameInput.Create(heard.Time, action, true);
                        OnGameInput(ref press);
                        var release = GameInput.Create(heard.Time, action, false);
                        OnGameInput(ref release);
                        break;
                    }
                }
            }
            _heardPending.RemoveRange(0, released);
        }

        /// <summary>
        /// Shows a chord as played the instant it's heard: the engine scores it a moment later (it runs behind to
        /// take each note at its pick time), and notes carrying on past the strings until then look missed.
        /// </summary>
        private void ShowHeard(int chordIndex)
        {
            var notes = Notes;
            if (notes == null || chordIndex < 0 || chordIndex >= notes.Count || !_heardChords.Add(chordIndex))
            {
                return;
            }

            foreach (var note in notes[chordIndex].AllNotes)
            {
                (NotePool.GetByKey(note) as ProGuitarNoteElement)?.ShowPlayed();
                Neck?.PlayHit(note.String, note.Fret);
            }
        }

        /// <summary>Drops any recorded audio still waiting to be read, so the guitar is heard live again.</summary>
        private float _deviceCaughtUpAt = float.NegativeInfinity;

        /// <param name="device">
        /// Also reset the input device itself, dropping audio built up between it and YARG (this is what clears
        /// the delay you hear and play against). It briefly pauses the recording, so it's done while the song is
        /// held by the tuner where possible.
        /// </param>
        private void CatchUpInput(string reason, bool device)
        {
            if (_listener == null)
            {
                return;
            }

            // The cable is read as it arrives: nothing builds up to drop
            double before = InputBacklogMs();
            _listener?.Reset();
            _heardPending.Clear();
            _backlogStrikes = 0;
            YargLogger.LogFormatInfo("Real guitar: caught up with the input ({0}; it was {1:0} ms behind)", reason, before);
        }

        private double InputBacklogMs()
        {
            return 0;
        }

        private void CheckInputBacklog()
        {
            if (Time.unscaledTime < _nextBacklogCheck)
            {
                return;
            }
            _nextBacklogCheck = Time.unscaledTime + 0.5f;

            double backlog = InputBacklogMs();
            if (Time.unscaledTime >= _nextStatusLog)
            {
                // What the input is doing, for the log: silence here means no audio is arriving at all
                _nextStatusLog = Time.unscaledTime + 5f;
                YargLogger.LogFormatInfo("Real guitar: input level {0:0} dB, backlog {1:0} ms", _listener.LevelDb, backlog);
            }

            // Behind for two seconds in a row, and not caught up in the last ten, so a hiccup doesn't cause a skip
            if (backlog > MAX_INPUT_BACKLOG_MS)
            {
                if (++_backlogStrikes >= 4 && Time.unscaledTime >= _nextCatchUpAllowed)
                {
                    _nextCatchUpAllowed = Time.unscaledTime + 10f;
                    CatchUpInput("the input fell behind", device: true);
                }
            }
            else
            {
                _backlogStrikes = 0;
            }
        }

        // How early or late picks land against the chart, for the log (negative: early)
        private double _offsetSum;
        private int _offsetCount;

        private void LogPickTiming(DetectorOutput output)
        {
            var notes = Notes;
            if (notes == null || output.ChordId < 0 || output.ChordId >= notes.Count)
            {
                return;
            }

            double pickSongTime = GameManager.GetInputTime(output.Time) + InputCalibration;
            _offsetSum += (pickSongTime - notes[output.ChordId].Time) * 1000.0;
            if (++_offsetCount < 10)
            {
                return;
            }

            YargLogger.LogFormatInfo<double, string>("Real guitar: last 10 picks were {0:0} ms {1} the chart on average",
                Math.Abs(_offsetSum / _offsetCount), _offsetSum < 0 ? "ahead of" : "behind");
            _offsetSum = 0;
            _offsetCount = 0;
        }

        private void LogRecognitionDelay(double seconds)
        {
            double ms = seconds * 1000.0;
            _latencySum += ms;
            _latencyMax = Math.Max(_latencyMax, ms);
            if (++_latencyCount < 10)
            {
                return;
            }

            YargLogger.LogFormatInfo("Real guitar: last 10 notes recognised {0:0} ms after the pick on average " +
                "(slowest {1:0} ms); input backlog {2:0} ms", _latencySum / _latencyCount, _latencyMax, InputBacklogMs());
            _latencySum = 0;
            _latencyMax = 0;
            _latencyCount = 0;
        }

        /// <summary>The chords to listen for now, with times in the input clock.</summary>
        private ExpectedChord[] BuildExpected(double songTime, double songMinusInput)
        {
            _expected.Clear();
            var notes = Notes;
            if (notes == null || notes.Count == 0)
            {
                return Array.Empty<ExpectedChord>();
            }

            int lo = 0, hi = notes.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (notes[mid].Time < songTime - LISTEN_BEHIND) lo = mid + 1; else hi = mid;
            }

            for (int i = lo; i < notes.Count && notes[i].Time <= songTime + LISTEN_AHEAD; i++)
            {
                var chord = notes[i];
                if (chord.WasHit || chord.WasMissed)
                {
                    continue;
                }

                var expectedNotes = new List<ExpectedNote>();
                double end = chord.Time;
                foreach (var note in chord.AllNotes)
                {
                    end = Math.Max(end, note.TimeEnd);
                    // Muted strings have no pitch to listen for
                    if (note.IsMuted)
                    {
                        continue;
                    }
                    expectedNotes.Add(new ExpectedNote(note.String, note.Fret, ExpectedMidi(note.String, note.Fret)));
                }
                if (expectedNotes.Count == 0)
                {
                    continue;
                }

                _expected.Add(new ExpectedChord
                {
                    Id = i,
                    Time = chord.Time - songMinusInput,
                    EndTime = end - songMinusInput,
                    NeedsNoAttack = chord.IsHopo || chord.IsTap,
                    Notes = expectedNotes.ToArray(),
                });
            }
            return _expected.ToArray();
        }

        /// <summary>
        /// Replaces the note pool's five-fret note prefab with an empty note whose
        /// <see cref="ProGuitarNoteElement"/> draws itself in code.
        /// </summary>
        private void PrepareNotePrefab()
        {
            var source = NotePool.Prefab;
            if (source != null && source.GetComponent<ProGuitarNoteElement>() != null)
            {
                return;
            }

            // Built under an inactive holder so Awake waits until the pool spawns copies
            var holder = new GameObject("Pro Guitar Note Template");
            holder.SetActive(false);
            holder.transform.SetParent(transform, false);

            var template = new GameObject("Pro Guitar Note");
            template.transform.SetParent(holder.transform, false);

            // Reuse the five-fret note's sustain line so sustains look like the rest of YARG's
            var fiveFret = source != null ? source.GetComponent<FiveFretGuitarNoteElement>() : null;
            var sustainSource = fiveFret != null
                ? typeof(FiveFretGuitarNoteElement)
                    .GetField("_normalSustainLine", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.GetValue(fiveFret) as SustainLine
                : null;
            if (sustainSource == null && source != null)
            {
                // Without reflection (some builds don't allow it): the five-fret note's plain sustain line is the
                // one that isn't for open notes or wildcards
                foreach (var line in source.GetComponentsInChildren<SustainLine>(true))
                {
                    string lineName = line.gameObject.name;
                    if (lineName.IndexOf("open", StringComparison.OrdinalIgnoreCase) < 0 &&
                        lineName.IndexOf("wild", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        sustainSource = line;
                        break;
                    }
                }
            }
            if (sustainSource != null)
            {
                var sustain = Instantiate(sustainSource.gameObject, template.transform);
                sustain.name = "Sustain Line";
                sustain.transform.localPosition = Vector3.zero;
                sustain.transform.localRotation = Quaternion.identity;
                sustain.SetActive(false);

                // A second copy, turned sideways across the hand, is how open strings are drawn
                var openLine = Instantiate(sustainSource.gameObject, template.transform);
                openLine.name = ProGuitarNoteElement.OPEN_LINE_NAME;
                openLine.SetActive(false);
            }
            else
            {
                YargLogger.LogFormatWarning("Five-fret sustain line not found (note prefab: {0}); pro guitar sustains use a plain bar.",
                    source != null ? source.name : "none");
            }

            template.AddComponent<ProGuitarNoteElement>();

            NotePool.SetPrefabAndReset(template);
        }

        protected override InstrumentDifficulty<ProGuitarNote> GetNotes(SongChart chart)
        {
            var track = chart.GetProGuitarTrack(Player.Profile.CurrentInstrument).Clone();
            return track.GetDifficulty(Player.Profile.CurrentDifficulty);
        }

        protected override ProGuitarEngine CreateEngine()
        {
            if (IsBassPart)
            {
                StarMultiplierThresholds = BassStarMultiplierThresholds;
            }

            // Pro guitar uses the five-fret guitar preset's timing windows
            if (!Player.IsReplay)
            {
                EngineParams = Player.EnginePreset.FiveFretGuitar.Create(StarMultiplierThresholds,
                    SoloBonusStarMultiplierThresholds, IsBassPart);
            }
            else
            {
                EngineParams = (GuitarEngineParameters) Player.EngineParameterOverride;
            }

            if (EngineContainer != null)
            {
                GameManager.EngineManager.Unregister(EngineContainer);
                EngineContainer = null;
            }

            var engine = new YargProGuitarEngine(NoteTrack, SyncTrack, EngineParams, Player.Profile.IsBot);
            EngineContainer = GameManager.EngineManager.Register(engine, NoteTrack, Chart, Player.RockMeterPreset);

            HitWindow = EngineParams.HitWindow;

            YargLogger.LogFormatDebug("Pro guitar note count: {0}", NoteTrack.Notes.Count);

            engine.OnNoteHit += OnNoteHit;
            engine.OnNoteMissed += OnNoteMissed;
            engine.OnOverstrum += OnOverhit;

            engine.OnSustainStart += OnSustainStart;
            engine.OnSustainEnd += OnSustainEnd;

            engine.OnSoloStart += OnSoloStart;
            engine.OnSoloEnd += OnSoloEnd;

            engine.OnCodaStart += OnCodaStart;
            engine.OnCodaEnd += OnCodaEnd;

            engine.OnStarPowerPhraseHit += OnStarPowerPhraseHit;
            engine.OnStarPowerPhraseMissed += OnStarPowerPhraseMissed;
            engine.OnStarPowerStatus += OnStarPowerStatus;
            engine.OnStarPowerReady += OnStarPowerReady;

            engine.OnCountdownChange += OnCountdownChange;

            EngineContainer.OnHappinessOverFail += OnHappinessOverFail;
            EngineContainer.OnHappinessNearFail += OnHappinessNearFail;

            return engine;
        }

        protected override void FinishInitialization()
        {
            LaneCount = StringCount;
            BRELanes = new LaneElement[LaneCount];
            LaneElement.DefineLaneScale(Player.Profile.CurrentInstrument, LaneCount);

            base.FinishInitialization();

            // A real guitar has no way to deploy star power, and the multiplier, star power bar and their glow
            // sit over the fret numbers, so pro guitar hides them
            foreach (var hidden in new Component[] { ComboMeter, StarpowerBar, SunburstEffects })
            {
                if (hidden != null)
                {
                    hidden.gameObject.SetActive(false);
                }
            }

            // The five-fret strike line (and its trim) runs through the fret numbers; the strings are the
            // strike line here
            foreach (var positioner in GetComponentsInChildren<StrikelinePositioner>(true))
            {
                foreach (var renderer in positioner.GetComponentsInChildren<Renderer>(true))
                {
                    renderer.enabled = false;
                }
            }

            CreateNeck();
        }

        private void CreateNeck()
        {
            if (Neck != null)
            {
                Destroy(Neck.gameObject);
            }

            // Shift everything on the highway (notes, beat lines, neck) sideways for the side-on view. The
            // camera itself can't be moved: its animations reset it.
            var pools = NotePool.transform.parent;
            if (pools != null && pools != transform)
            {
                float side = Player.Profile.LeftyFlip ? -1f : 1f;
                float offset = (UsesRocksmithView ? ROCKSMITH_SIDE_OFFSET : SIDE_OFFSET) * side;
                pools.localPosition = new Vector3(offset, pools.localPosition.y, pools.localPosition.z);
                if (UsesRocksmithView)
                {
                    // Turned so the high frets come toward the camera, as in Rocksmith (mirrored for lefty)
                    pools.localRotation = Quaternion.Euler(0f, ROCKSMITH_YAW * side, 0f);
                }
            }

            // YARG's own highway surface (its edges and pattern) stays, under the neck's lanes. It can't shift
            // or turn with the notes, so it's hidden for the side-on and Rocksmith views (the neck draws its own lane).
            bool moved = UsesRocksmithView || !Mathf.Approximately(SIDE_OFFSET, 0f);
            if (TrackMaterial != null && moved)
            {
                foreach (var renderer in TrackMaterial.GetComponentsInChildren<Renderer>(true))
                {
                    renderer.enabled = false;
                }
            }

            // A sibling of the note pool, so notes and neck share a space (the pool destroys its own children)
            var poolTransform = NotePool.transform;
            var neckObject = new GameObject("Pro Guitar Neck");
            neckObject.transform.SetParent(poolTransform.parent, false);
            neckObject.transform.localPosition = poolTransform.localPosition;
            neckObject.transform.localRotation = poolTransform.localRotation;
            neckObject.transform.localScale = poolTransform.localScale;

            Neck = neckObject.AddComponent<ProGuitarNeck>();
            Neck.VisibleFrets = VISIBLE_FRETS;
            Neck.LowStringOnTop = LowStringOnTop;
            Neck.Mirrored = Player.Profile.LeftyFlip;
            Neck.DarkLane = moved;
            Neck.Initialize(this, StringCount);
        }

        /// <summary>
        /// Where the fretting hand should be for the next note within <paramref name="lookAhead"/> seconds: the
        /// chart's anchor if it has one, otherwise four frets from the lowest fretted note coming up.
        /// Returns false if no note is coming up soon (keep the hand where it is).
        /// </summary>
        public bool TryGetHandPosition(double now, double lookAhead, out int fret, out int width) =>
            TryGetHandPosition(now, lookAhead, out fret, out width, out _);

        /// <summary>
        /// A note still ringing (or a chord shape still held) keeps the hand where it is, unless the next notes come
        /// sooner than this: then they win, since they still have to be played.
        /// </summary>
        private const double HOLD_RELEASE = 0.3;

        /// <summary>
        /// As above, also giving the time the hand has to be there by (now, while a note is still being played).
        /// The hand moves on to the next notes as soon as the last ones have passed and nothing is still ringing.
        /// </summary>
        public bool TryGetHandPosition(double now, double lookAhead, out int fret, out int width, out double arriveBy)
        {
            fret = 0;
            width = 0;
            arriveBy = now;

            var notes = Notes;
            if (notes == null || notes.Count == 0)
            {
                return false;
            }

            int lo = 0, hi = notes.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (notes[mid].Time < now - 0.05) lo = mid + 1; else hi = mid;
            }

            // Still being played: the latest note or chord shape that has started and hasn't ended yet
            double nextTime = lo < notes.Count ? notes[lo].Time : double.MaxValue;
            for (int j = lo - 1; j >= 0 && j >= lo - 8; j--)
            {
                var held = notes[j];
                double end = held.HandShapeEnd > held.Time ? held.HandShapeEnd : held.TimeEnd;
                foreach (var note in held.AllNotes)
                {
                    end = Math.Max(end, note.TimeEnd);
                }
                if (end <= now)
                {
                    continue;
                }
                if (nextTime - now > HOLD_RELEASE && TryGetChordHand(held, out fret, out width))
                {
                    arriveBy = now;
                    return true;
                }
                break;
            }

            for (int i = lo; i < notes.Count && notes[i].Time <= now + lookAhead; i++)
            {
                // Only open strings: look at the next note
                if (TryGetChordHand(notes[i], out fret, out width))
                {
                    arriveBy = notes[i].Time;
                    return true;
                }
            }

            return false;
        }

        /// <summary>The hand for one chord: the chart's anchor, or four frets from its lowest fretted note.</summary>
        private static bool TryGetChordHand(ProGuitarNote chord, out int fret, out int width)
        {
            if (chord.AnchorFret > 0 && chord.AnchorWidth > 0)
            {
                fret = chord.AnchorFret;
                width = chord.AnchorWidth;
                return true;
            }

            // No anchor in the chart: put the hand over the lowest fretted note
            int lowest = int.MaxValue;
            foreach (var note in chord.AllNotes)
            {
                if (note.Fret > 0) lowest = Mathf.Min(lowest, note.Fret);
            }
            fret = lowest == int.MaxValue ? 0 : lowest;
            width = lowest == int.MaxValue ? 0 : 4;
            return lowest != int.MaxValue;
        }

        /// <summary>
        /// True if this chord has the same strings and frets as the chord just before it. Repeats are drawn
        /// as a bare frame, without gems, so runs of the same chord don't pile up into a wall.
        /// </summary>
        public bool IsRepeatedChord(ProGuitarNote chord)
        {
            var notes = Notes;
            if (notes == null || chord == null || chord.ChildNotes.Count == 0)
            {
                return false;
            }

            int lo = 0, hi = notes.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (notes[mid].Time < chord.Time) lo = mid + 1; else hi = mid;
            }
            while (lo < notes.Count && !ReferenceEquals(notes[lo], chord) && notes[lo].Time <= chord.Time)
            {
                lo++;
            }
            if (lo <= 0 || lo >= notes.Count || !ReferenceEquals(notes[lo], chord))
            {
                return false;
            }

            var previous = notes[lo - 1];
            if (chord.Time - previous.Time > 3.0)
            {
                return false;
            }

            if (SettingsManager.Settings?.RealGuitarRepeatOutlines?.Value ?? true)
            {
                return IsSameShape(previous, chord);
            }

            if (previous.ChildNotes.Count != chord.ChildNotes.Count)
            {
                return false;
            }

            foreach (var note in chord.AllNotes)
            {
                bool found = false;
                foreach (var other in previous.AllNotes)
                {
                    if (other.String == note.String && other.Fret == note.Fret)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Rocksmith-style repeat: the same chord shape as the one before, even if this strum leaves out a string
        /// or mutes one. Every fretted string of this chord must be fretted the same way in the previous chord, the
        /// two must share at least two fretted strings, and if both are named, the names must match.
        /// </summary>
        private static bool IsSameShape(ProGuitarNote previous, ProGuitarNote chord)
        {
            if (previous.ChildNotes.Count == 0)
            {
                return false;
            }
            if (!string.IsNullOrEmpty(previous.ChordName) && !string.IsNullOrEmpty(chord.ChordName) &&
                previous.ChordName != chord.ChordName)
            {
                return false;
            }

            int shared = 0;
            foreach (var note in chord.AllNotes)
            {
                if (note.IsMuted || note.Fret <= 0)
                {
                    // Open and muted strings don't change the shape the hand holds
                    continue;
                }

                bool found = false;
                foreach (var other in previous.AllNotes)
                {
                    if (other.String == note.String && other.Fret == note.Fret && !other.IsMuted)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    return false;
                }
                shared++;
            }

            if (shared == 0)
            {
                // All open (or muted) strings: a repeat only if it's exactly the same strings
                foreach (var note in chord.AllNotes)
                {
                    bool found = false;
                    foreach (var other in previous.AllNotes)
                    {
                        if (other.String == note.String && other.Fret == note.Fret) { found = true; break; }
                    }
                    if (!found) return false;
                }
                return previous.ChildNotes.Count == chord.ChildNotes.Count;
            }
            return shared >= 2 || previous.ChildNotes.Count == chord.ChildNotes.Count;
        }

        /// <summary>
        /// Every note (chord notes included) starting in [from, to] that hasn't been hit or missed yet.
        /// </summary>
        /// <summary>A chord to show a hand shape for: two or more fretted notes.</summary>
        public static bool IsShapeChord(ProGuitarNote chord)
        {
            int fretted = 0;
            foreach (var note in chord.AllNotes)
            {
                if (note.Fret > 0) fretted++;
            }
            return fretted >= 2;
        }

        /// <summary>The first chord with a hand shape starting within [from, to], or null.</summary>
        public ProGuitarNote GetNextShapeChord(double from, double to)
        {
            var notes = Notes;
            if (notes == null || notes.Count == 0) return null;

            int lo = 0, hi = notes.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (notes[mid].Time < from) lo = mid + 1; else hi = mid;
            }
            for (int i = lo; i < notes.Count && notes[i].Time <= to; i++)
            {
                if (IsShapeChord(notes[i])) return notes[i];
            }
            return null;
        }

        /// <summary>The latest chord with a hand shape that started before <paramref name="time"/> (looking a few back), or null.</summary>
        public ProGuitarNote GetLastShapeChord(double time)
        {
            var notes = Notes;
            if (notes == null || notes.Count == 0) return null;

            int lo = 0, hi = notes.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (notes[mid].Time < time) lo = mid + 1; else hi = mid;
            }
            for (int i = lo - 1; i >= 0 && i >= lo - 16; i--)
            {
                if (IsShapeChord(notes[i])) return notes[i];
            }
            return null;
        }

        public void GetUpcomingNotes(double from, double to, List<ProGuitarNote> result)
        {
            result.Clear();

            var notes = Notes;
            if (notes == null || notes.Count == 0)
            {
                return;
            }

            int lo = 0, hi = notes.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (notes[mid].Time < from) lo = mid + 1; else hi = mid;
            }

            for (int i = lo; i < notes.Count && notes[i].Time <= to; i++)
            {
                if (notes[i].WasHit || notes[i].WasMissed)
                {
                    continue;
                }
                foreach (var note in notes[i].AllNotes)
                {
                    result.Add(note);
                }
            }
        }

        /// <summary>
        /// The lowest and highest fretted (non-open) frets among notes in [from, to], for placing the hand.
        /// </summary>
        public bool TryGetUpcomingFretRange(double from, double to, out int low, out int high)
        {
            low = int.MaxValue;
            high = int.MinValue;

            var notes = Notes;
            if (notes == null || notes.Count == 0)
            {
                return false;
            }

            // First note at or after 'from' (notes are sorted by time)
            int lo = 0, hi = notes.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (notes[mid].TimeEnd < from) lo = mid + 1; else hi = mid;
            }

            for (int i = lo; i < notes.Count && notes[i].Time <= to; i++)
            {
                foreach (var note in notes[i].AllNotes)
                {
                    if (note.Fret <= 0)
                    {
                        continue;
                    }
                    low = Mathf.Min(low, note.Fret);
                    high = Mathf.Max(high, note.Fret);
                }
            }

            return low != int.MaxValue;
        }

        protected override void ResetDifficulty(double time)
        {
            Engine.ReplaceChart(NoteTrack);
            base.ResetDifficulty(time);
        }

        /// <summary>Highway lane of a string (0 = leftmost), mirrored for lefty flip.</summary>
        public int GetLane(int stringIndex)
        {
            return Player.Profile.LeftyFlip ? StringCount - 1 - stringIndex : stringIndex;
        }

        public Color GetStringColor(int stringIndex, bool starPower)
        {
            if (!starPower)
            {
                // The player's chosen string colors (Settings › Real Guitar String Colors)
                return SettingsManager.SettingContainer.GetRealGuitarStringColor(stringIndex);
            }
            var colors = Player.ColorProfile.FiveFretGuitar;
            int fret = StringToFiveFretColor[Mathf.Clamp(stringIndex, 0, MAX_STRINGS - 1)];
            return colors.GetNoteStarPowerColor(fret).ToUnityColor();
        }

        public Color GetMissColor() => Player.ColorProfile.FiveFretGuitar.Miss.ToUnityColor();

        public Color GetMetalColor(bool starPower) =>
            Player.ColorProfile.FiveFretGuitar.GetMetalColor(starPower).ToUnityColor();

        protected override void InitializeSpawnedNote(IPoolable poolable, ProGuitarNote note)
        {
            ((ProGuitarNoteElement) poolable).NoteRef = note;
        }

        protected override void InitializeSpawnedLane(LaneElement lane, ProGuitarNote note)
        {
            lane.SetAppearance(Player.Profile.CurrentInstrument, note.LaneNote, GetLane(note.String), LaneCount,
                GetStringColor(note.String, false));
        }

        protected override void InitializeBRELane(LaneElement lane, int laneIndex)
        {
            int stringIndex = Player.Profile.LeftyFlip ? StringCount - 1 - laneIndex : laneIndex;
            lane.SetAppearance(Player.Profile.CurrentInstrument, stringIndex, laneIndex, LaneCount,
                GetStringColor(stringIndex, false));
        }

        protected override void RescaleLanesForBRE()
        {
            LaneElement.DefineLaneScale(Player.Profile.CurrentInstrument, LaneCount, true);
        }

        protected override void OnNoteHit(int index, ProGuitarNote chordParent)
        {
            base.OnNoteHit(index, chordParent);

            if (GameManager.Paused) return;

            // Already flashed when it was heard
            bool flashed = _heardChords.Contains(index);
            foreach (var note in chordParent.AllNotes)
            {
                (NotePool.GetByKey(note) as ProGuitarNoteElement)?.HitNote();
                if (!flashed)
                {
                    Neck?.PlayHit(note.String, note.Fret);
                }
            }
        }

        // A quiet string clunk on each miss (YARG's overstrum sounds, taken in turn), at most a few a second
        private const float MISS_CLUNK_GAP = 0.25f;
        private static readonly SfxSample[] MissClunks =
            { SfxSample.Overstrum1, SfxSample.Overstrum2, SfxSample.Overstrum3, SfxSample.Overstrum4 };
        private int _nextClunk;
        private float _lastClunkAt = float.NegativeInfinity;
        private int _clunksLogged;

        // YARG plays its overstrum sounds at 0.4 of the effects volume, too quiet to hear over a full band. While a
        // Real Guitar player is in the song they play at full effects volume (put back when the song ends).
        private const float MISS_CLUNK_VOLUME = 1f;
        private static float StockClunkVolume = -1f;

        private static void SetClunkVolume(float volume)
        {
            try
            {
                if (StockClunkVolume < 0f)
                {
                    StockClunkVolume = AudioHelpers.SfxSamples[(int) SfxSample.Overstrum1].Volume;
                }
                foreach (var clunk in MissClunks)
                {
                    AudioHelpers.SfxSamples[(int) clunk].Volume = volume;
                }
                // Sound effects take their volume when the effects volume is set: set it again to apply this
                GlobalAudioHandler.SetVolumeSetting(SongStem.Sfx, GlobalAudioHandler.GetVolumeSetting(SongStem.Sfx));
            }
            catch (Exception exception)
            {
                YargLogger.LogException(exception, "Real guitar: couldn't set the miss sound's volume");
            }
        }

        protected override void OnNoteMissed(int index, ProGuitarNote chordParent)
        {
            // Breaking a 10+ streak already plays YARG's bigger miss sound (in the base class)
            bool streakBreak = LastCombo >= 10;
            base.OnNoteMissed(index, chordParent);

            if (!streakBreak && !GameManager.IsSeekingReplay && Time.unscaledTime - _lastClunkAt >= MISS_CLUNK_GAP)
            {
                _lastClunkAt = Time.unscaledTime;
                PlayMissClunk(_nextClunk);
                _nextClunk = (_nextClunk + 1) % MissClunks.Length;
            }

            foreach (var note in chordParent.AllNotes)
            {
                (NotePool.GetByKey(note) as ProGuitarNoteElement)?.MissNote();
            }
        }

        private void OnSustainStart(ProGuitarNote note)
        {
            _sustainCount++;
            Neck?.SetHeld(note.String, true);
        }

        private void OnSustainEnd(ProGuitarNote note, double timeEnded, bool finished)
        {
            (NotePool.GetByKey(note) as ProGuitarNoteElement)?.SustainEnd(finished);
            Neck?.SetHeld(note.String, false);

            _sustainCount--;
            if (!finished && _sustainCount == 0)
            {
                SetStemMuteState(true);
            }
        }

        // The clunks play inside the song's own mixer, on the same path as the music, scheduled a moment ahead
        // (the way YARG plays crowd claps). YARG's separate sound-effect path wasn't audible during Real Guitar
        // songs. If the song mixer can't take them, they fall back to that path.
        private const double MISS_CLUNK_LEAD = 0.005;
        private StemMixer _songMixer;
        private BassOneShotChannel[] _clunkChannels;
        private List<double>[] _clunkTimes;
        private bool _clunkChannelsFailed;
        private bool _clunkVolumeHooked;

        private bool EnsureClunkChannels()
        {
            if (_clunkChannels != null) return true;
            if (_clunkChannelsFailed || _songMixer == null) return false;
            try
            {
                int channelId = SettingsManager.Settings.OutputChannelSfx.Value;
                if (channelId == -1) channelId = SettingsManager.Settings.OutputChannelDefault.Value;

                var channels = new BassOneShotChannel[MissClunks.Length];
                var times = new List<double>[MissClunks.Length];
                for (int i = 0; i < MissClunks.Length; i++)
                {
                    int stream = GlobalAudioHandler.CreateSoundEffectStream(MissClunks[i]);
                    if (stream == 0)
                    {
                        throw new InvalidOperationException($"no sample stream for {MissClunks[i]}");
                    }
                    times[i] = new List<double>();
                    var outputChannel = GlobalAudioHandler.CreateOutputChannel(channelId);
                    channels[i] = (BassOneShotChannel) _songMixer.CreateOneShotChannel(stream, times[i], 0, outputChannel);
                    channels[i].SetEnabled(true);
                }
                _clunkChannels = channels;
                _clunkTimes = times;
                ApplyClunkVolume();
                if (!_clunkVolumeHooked)
                {
                    SettingsManager.Settings.SfxVolume.OnChange += OnSfxVolumeChanged;
                    SettingsManager.Settings.RealGuitarMissVolume.OnChange += OnSfxVolumeChanged;
                    _clunkVolumeHooked = true;
                }
                YargLogger.LogFormatInfo("Real guitar: miss sounds go through the song mixer (sound effects volume {0:0.00})",
                    GlobalAudioHandler.GetTrueVolume(SongStem.Sfx));
                return true;
            }
            catch (Exception exception)
            {
                _clunkChannelsFailed = true;
                YargLogger.LogException(exception, "Real guitar: couldn't put the miss sounds in the song mixer; " +
                    "using YARG's sound effects instead");
                return false;
            }
        }

        private void OnSfxVolumeChanged(float _) => ApplyClunkVolume();

        /// <summary>Settings → Sound → Real Guitar Miss Sound Volume (1 = normal, up to 3).</summary>
        private static float MissVolumeSetting => SettingsManager.Settings?.RealGuitarMissVolume?.Value ?? 1f;

        private void ApplyClunkVolume()
        {
            if (_clunkChannels == null) return;
            double volume = GlobalAudioHandler.GetTrueVolume(SongStem.Sfx) * MISS_CLUNK_VOLUME * MissVolumeSetting;
            foreach (var channel in _clunkChannels) channel.SetVolume(volume);
        }

        private void PlayMissClunk(int which)
        {
            string path = "sound effects";
            if (EnsureClunkChannels())
            {
                // The song mixer works ahead of what you hear, and a play scheduled before where it has got to is
                // skipped: so never earlier than the mixer's own position
                double heard = GameManager.GetAudioPlaybackTime(GameManager.SongTime);
                double at = heard + MISS_CLUNK_LEAD;
                if (_clunkChannels[which].TryGetSchedulingPosition(out double mixerAt) && mixerAt + MISS_CLUNK_LEAD > at)
                {
                    if (_clunksLogged < 5)
                    {
                        YargLogger.LogFormatInfo("Real guitar: the song mixer is {0:0} ms ahead of what you hear; miss sound moved to match",
                            (mixerAt - heard) * 1000);
                    }
                    at = mixerAt + MISS_CLUNK_LEAD;
                }
                var times = _clunkTimes[which];
                // Plays already passed don't need keeping
                times.RemoveAll(t => t < at - 5);
                times.Add(at);
                _clunkChannels[which].UpdateSchedule(times);
                path = "song mixer";
            }
            else
            {
                GlobalAudioHandler.PlaySoundEffect(MissClunks[which]);
            }

            if (_clunksLogged < 5)
            {
                _clunksLogged++;
                YargLogger.LogFormatInfo("Real guitar: miss sound {0} played via {1} (sound effects volume {2:0.00}, miss sound volume {3:0.00})",
                    MissClunks[which], path, GlobalAudioHandler.GetTrueVolume(SongStem.Sfx), MissVolumeSetting);
            }
        }

        private void DisposeClunkChannels()
        {
            if (_clunkVolumeHooked)
            {
                SettingsManager.Settings.SfxVolume.OnChange -= OnSfxVolumeChanged;
                SettingsManager.Settings.RealGuitarMissVolume.OnChange -= OnSfxVolumeChanged;
                _clunkVolumeHooked = false;
            }
            if (_clunkChannels == null) return;
            foreach (var channel in _clunkChannels)
            {
                try { channel.Dispose(); }
                catch (Exception exception) { YargLogger.LogException(exception, "Real guitar: closing a miss sound"); }
            }
            _clunkChannels = null;
        }

        protected override void FinishDestruction()
        {
            DisposeClunkChannels();
            SetClunkVolume(StockClunkVolume);
            _destroyed = true;
            _reopening?.ContinueWith(task =>
            {
                if (task.Status == System.Threading.Tasks.TaskStatus.RanToCompletion) task.Result?.Dispose();
            });
            _reopening = null;
            // Closed right here (not in the background) so it's finished before the game shuts its audio down
            _listener?.Dispose();
            _listener = null;
            _mic = null;
            base.FinishDestruction();
        }

        protected override void ResetVisuals()
        {
            base.ResetVisuals();
            _listener?.Reset();
            _heardPending.Clear();
            _heardChords.Clear();
            _sustainCount = 0;
            Neck?.ResetHitFeedback();
        }

        public override void SetStemMuteState(bool muted)
        {
            // Real Guitar never mutes the band's audio on a miss: a song's guitar track often holds
            // every guitar part, so muting it silenced parts nobody was playing. Misses are heard as a clunk instead.
            muted = false;
            if (IsStemMuted != muted)
            {
                GameManager.ChangeStemMuteState(_stem, muted);
                IsStemMuted = muted;
            }
        }

        public override void SetStarPowerFX(bool active)
        {
            GameManager.ChangeStemReverbState(_stem, active);
        }

        protected override bool InterceptInput(ref GameInput input)
        {
            // Ignore star power in practice mode
            return input.GetAction<ProGuitarAction>() == ProGuitarAction.StarPower && GameManager.IsPractice;
        }

        public override (ReplayFrame Frame, ReplayStats Stats) ConstructReplayData()
        {
            var frame = new ReplayFrame(Player.Profile, EngineParams, Engine.EngineStats, ReplayInputs.ToArray());
            return (frame, Engine.EngineStats.ConstructReplayStats(Player.Profile.Name, Player.IsReplay));
        }
    }
}
