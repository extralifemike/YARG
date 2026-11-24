using System.Linq;
using System.Reflection;
using UnityEngine;
using YARG.Core;
using YARG.Core.Audio;
using YARG.Core.Chart;
using YARG.Core.Engine.Guitar;
using YARG.Core.Engine.ProGuitar;
using YARG.Core.Engine.ProGuitar.Engines;
using YARG.Core.Input;
using YARG.Core.Logging;
using YARG.Core.Replays;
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

            // Must happen before base.Initialize, which themes the pool's note prefab
            PrepareNotePrefab();

            base.Initialize(index, player, chart, trackView, mixer, currentHighScore);
        }

        /// <summary>
        /// Replaces the note pool's five-fret note prefab with a copy whose note element is a
        /// <see cref="ProGuitarNoteElement"/>, keeping the prefab's sustain line.
        /// </summary>
        private void PrepareNotePrefab()
        {
            var source = NotePool.Prefab;
            if (source == null || source.GetComponent<ProGuitarNoteElement>() != null)
            {
                return;
            }

            // Instantiating under an inactive holder keeps Awake from running on the five-fret element
            var holder = new GameObject("Pro Guitar Note Template");
            holder.SetActive(false);
            holder.transform.SetParent(transform, false);

            var template = Instantiate(source, holder.transform);
            template.name = "Pro Guitar Note";

            var fiveFret = template.GetComponent<FiveFretGuitarNoteElement>();
            SustainLine sustainLine = null;
            if (fiveFret != null)
            {
                sustainLine = GetSustainLine(fiveFret, "_normalSustainLine");

                // Pro guitar has no open or wildcard notes; keep their sustain lines hidden
                foreach (var unused in new[] { "_openSustainLine", "_wildcardSustainLine" })
                {
                    var line = GetSustainLine(fiveFret, unused);
                    if (line != null)
                    {
                        line.gameObject.SetActive(false);
                    }
                }

                DestroyImmediate(fiveFret);
            }

            var element = template.AddComponent<ProGuitarNoteElement>();
            element.SetSustainLine(sustainLine);

            NotePool.SetPrefabAndReset(template);
        }

        private static SustainLine GetSustainLine(FiveFretGuitarNoteElement element, string fieldName)
        {
            return typeof(FiveFretGuitarNoteElement)
                .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(element) as SustainLine;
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
            var colors = Player.ColorProfile.FiveFretGuitar;
            int fret = StringToFiveFretColor[Mathf.Clamp(stringIndex, 0, MAX_STRINGS - 1)];
            return (starPower ? colors.GetNoteStarPowerColor(fret) : colors.GetNoteColor(fret)).ToUnityColor();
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

            foreach (var note in chordParent.AllNotes)
            {
                (NotePool.GetByKey(note) as ProGuitarNoteElement)?.HitNote();
            }
        }

        protected override void OnNoteMissed(int index, ProGuitarNote chordParent)
        {
            base.OnNoteMissed(index, chordParent);

            foreach (var note in chordParent.AllNotes)
            {
                (NotePool.GetByKey(note) as ProGuitarNoteElement)?.MissNote();
            }
        }

        private void OnSustainStart(ProGuitarNote note)
        {
            _sustainCount++;
        }

        private void OnSustainEnd(ProGuitarNote note, double timeEnded, bool finished)
        {
            (NotePool.GetByKey(note) as ProGuitarNoteElement)?.SustainEnd(finished);

            _sustainCount--;
            if (!finished && _sustainCount == 0)
            {
                SetStemMuteState(true);
            }
        }

        protected override void ResetVisuals()
        {
            base.ResetVisuals();
            _sustainCount = 0;
        }

        public override void SetStemMuteState(bool muted)
        {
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
