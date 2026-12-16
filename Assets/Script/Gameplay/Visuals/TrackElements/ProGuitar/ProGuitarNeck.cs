using System.Collections.Generic;
using TMPro;
using UnityEngine;
using YARG.Core.Chart;
using YARG.Gameplay.Player;
using YARG.Settings;

namespace YARG.Gameplay.Visuals
{
    /// <summary>
    /// The neck for pro guitar: strings across the strike line, frets along the width, and a
    /// window of a few frets that follows where the upcoming notes are played.
    /// </summary>
    /// <remarks>
    /// Coordinates are the player's local space. Frets are measured in "fret positions": fret n spans
    /// [n - 1, n], so the nut is at 0. Only <see cref="VisibleFrets"/> frets fit across the highway at a time;
    /// the window pans (and briefly widens for wide chords) as the hand moves.
    /// </remarks>
    public class ProGuitarNeck : MonoBehaviour
    {
        public const int MAX_FRET = 24;

        /// <summary>World width the visible frets are spread over.</summary>
        public const float WINDOW_WIDTH = TrackPlayer.TRACK_WIDTH;

        /// <summary>Height of the lowest-drawn string above the board, and the gap between strings.</summary>
        public const float STRING_BASE = 0.06f;
        public const float STRING_GAP = 0.16f;

        /// <summary>How far ahead (seconds) notes are looked at to decide where the hand should be.</summary>
        private const float HAND_LOOK_AHEAD = 1.5f;

        /// <summary>Space (in frets) kept between the notes and the window's edges.</summary>
        private const float HAND_MARGIN = 0.35f;

        /// <summary>
        /// The window glides to the hand (eased in and out) so it arrives a little before the notes that need it:
        /// it takes about this share of the time left, between the shortest and longest glide below.
        /// </summary>
        private const float GLIDE_SHARE = 0.35f;
        private const float GLIDE_SHORTEST = 0.06f;
        private const float GLIDE_LONGEST = 0.3f;

        // Default string colors, low E to high E
        private static readonly Color[] StringColors =
        {
            new Color32(0xE8, 0x41, 0x4B, 0xFF), // E  red
            new Color32(0xF2, 0xC2, 0x30, 0xFF), // A  yellow
            new Color32(0x3D, 0x8F, 0xF2, 0xFF), // D  blue
            new Color32(0xF2, 0x8A, 0x2E, 0xFF), // G  orange
            new Color32(0x3F, 0xBF, 0x5F, 0xFF), // B  green
            new Color32(0xA8, 0x65, 0xF0, 0xFF), // e  purple
        };

        private static readonly Color HandNumberColor = new(1f, 0.78f, 0.25f, 1f);
        private static readonly Color OtherNumberColor = new(0.45f, 0.85f, 0.85f, 0.85f);
        private const float FRET_NUMBER_SIZE = 1.9f; // was 1.2

        private static readonly int[] InlayFrets = { 3, 5, 7, 9, 12, 15, 17, 19, 21, 24 };

        /// <summary>Frets shown across the highway (the window widens if a chord needs more).</summary>
        public int VisibleFrets = 6;

        /// <summary>The usual default draws the low E string on top; tab readers often prefer it at the bottom.</summary>
        public bool LowStringOnTop = true;

        /// <summary>Lefty flip: frets run right to left.</summary>
        public bool Mirrored;

        /// <summary>
        /// YARG's highway surface is hidden (Rocksmith view): with Hand Position Lane on, the hand's frets get a dark
        /// blue road up the highway between the glowing edges.
        /// </summary>
        public bool DarkLane;
        private static readonly Color DarkLaneColor = new(0.03f, 0.13f, 0.3f, 0.5f);

        private ProGuitarPlayer _player;
        private int _stringCount;
        private float _centre = 3f;
        private float _span = 6f;
        private float _targetCentre = 3f;
        private float _handLow = 0f;
        private float _handHigh = 4f;
        private float _targetHandLow = 0f;
        private float _targetHandHigh = 4f;
        private float _targetSpan = 6f;
        private double _arriveBy;
        private float _centreSpeed, _spanSpeed, _lowSpeed, _highSpeed;

        private readonly Dictionary<Color32, Material> _materials = new();
        private Shader _shader;

        private Transform[] _strings;
        private Transform[] _fretWires;
        private Transform[] _laneLines;
        private TextMeshPro[] _fretNumbers;
        private Transform[] _inlays;
        private Transform _handHighlight;
        private MeshRenderer[] _laneRenderers;

        // The hand's lanes are a lit blue road with bright edges, everything else faint
        private static readonly Color HandLaneColor = new(0.35f, 0.85f, 1f, 0.9f);
        private static readonly Color OtherLaneColor = new(0.3f, 0.7f, 0.85f, 0.16f);
        private static readonly Color HandWireColor = new(0.85f, 0.66f, 0.32f, 0.9f);
        private static readonly Color OtherWireColor = new(0.55f, 0.5f, 0.42f, 0.3f);
        private MeshRenderer[] _wireRenderers;

        // Hit feedback
        private const float FLASH_TIME = 0.28f;
        private const float STRING_GLOW_TIME = 0.35f;
        private static readonly int ColorId = Shader.PropertyToID("_Color");

        private class Flash
        {
            public Transform Box;
            public MeshRenderer Renderer;
            public float Age;
            public int String;
            public int Fret;
            public bool Active;
        }

        private readonly List<Flash> _flashes = new();

        // Guides: an outline on the strings where each upcoming note will be played, and the
        // string about to be played lighting up as its note approaches
        private const float OUTLINE_LOOK_AHEAD = 1.4f;
        private const float STRING_CUE_LOOK_AHEAD = 0.7f;
        private const int MAX_OUTLINES = 24;
        private const float OUTLINE_THICKNESS = 0.007f;

        private class Outline
        {
            public Transform[] Sides;
            public MeshRenderer[] Renderers;
            // Fills the outline in as its note arrives, solid at the moment to play
            public Transform Fill;
            public MeshRenderer FillRenderer;
        }

        private readonly List<Outline> _outlines = new();
        private readonly List<ProGuitarNote> _upcoming = new();
        private float[] _stringCue;

        // Frets with notes coming up: their lane on the board lights up and their number below the strings
        // brightens, so a note's fret reads from the board instead of from a number on the note
        private readonly float[] _fretCue = new float[MAX_FRET + 1];
        private readonly Color[] _fretCueColor = new Color[MAX_FRET + 1];
        private Transform[] _fretCueLanes;
        private MeshRenderer[] _fretCueRenderers;
        private MeshRenderer[] _stringRenderers;
        private float[] _stringGlow;
        private int[] _stringHeld;
        private MaterialPropertyBlock _block;

        public float FretWidth => WINDOW_WIDTH / _span;

        // Settings → Sound → Real Guitar Highway (each on by default; off gives the older look to compare)
        public static bool ClearChords => SettingsManager.Settings?.RealGuitarClearChords?.Value ?? true;
        public static bool HandLaneOn => SettingsManager.Settings?.RealGuitarHandLane?.Value ?? true;
        public static bool ZoomOn => SettingsManager.Settings?.RealGuitarZoomCamera?.Value ?? true;
        public static bool OneChordNumber => SettingsManager.Settings?.RealGuitarOneChordNumber?.Value ?? true;

        /// <summary>With Zoom on the Hand: the fewest frets across the highway, and the room kept beside the hand.</summary>
        private const float ZOOM_MIN_SPAN = 4.6f;
        private const float ZOOM_EXTRA = 0.5f;

        /// <summary>Two notes this close together (seconds) count as the same chord for the strike-line targets.</summary>
        private const float SAME_CHORD_TIME = 0.03f;
        private const float OPEN_TARGET_HEIGHT = 0.018f;

        // Hand position lane: a bright edge on each side of the hand's frets, with a soft glow around it
        private static readonly Color HandEdgeColor = new(0.3f, 0.95f, 1f, 0.95f);
        private static readonly Color HandGlowColor = new(0.3f, 0.9f, 1f, 0.22f);
        private const float HAND_EDGE_WIDTH = 0.022f;
        private const float HAND_GLOW_WIDTH = 0.09f;
        private Transform[] _handEdges;
        private MeshRenderer[] _handEdgeRenderers;

        /// <summary>Lowest and highest fret position currently in the hand window.</summary>
        public float HandLow => _handLow;
        public float HandHigh => _handHigh;

        public float StrikeZ => TrackPlayer.STRIKE_LINE_POS;
        public float FarZ => _player != null ? _player.ZeroFadePosition : 3f;

        public float TopStringY => STRING_BASE + (_stringCount - 1) * STRING_GAP;

        public void Initialize(ProGuitarPlayer player, int stringCount)
        {
            _player = player;
            _stringCount = stringCount;
            // Must use YARG's highway transform, since every highway is drawn through one shared camera
            // Loaded from a Resources folder so it's packed into builds: Shader.Find only sees shaders a build
            // already includes, and nothing else references this one
            _shader = Resources.Load<Shader>("RealGuitarNeck");
            if (_shader == null)
            {
                _shader = Shader.Find("YARG/Real Guitar Neck");
            }
            if (_shader == null)
            {
                YARG.Core.Logging.YargLogger.LogError("Pro guitar neck shader not found; the neck will not draw correctly.");
                _shader = Shader.Find("Sprites/Default");
            }

            _block = new MaterialPropertyBlock();
            _stringGlow = new float[_stringCount];
            _stringHeld = new int[_stringCount];
            _stringCue = new float[_stringCount];

            BuildStrings();
            BuildFrets();
            BuildHandHighlight();

            _fretCueLanes = new Transform[MAX_FRET + 1];
            _fretCueRenderers = new MeshRenderer[MAX_FRET + 1];
            for (int f = 1; f <= MAX_FRET; f++)
            {
                _fretCueLanes[f] = CreateBox($"Fret Cue {f}", transform, Color.white);
                _fretCueRenderers[f] = _fretCueLanes[f].GetComponent<MeshRenderer>();
                _fretCueLanes[f].gameObject.SetActive(false);
            }

            SnapToHand();
        }

        // ------------------------------------------------------------------------------------------------
        // Mapping

        /// <summary>X of a fret position (fret n's right-hand fret wire is at n).</summary>
        public float FretToX(float fretPosition) => (fretPosition - _centre) * FretWidth * (Mirrored ? -1f : 1f);

        /// <summary>X of the middle of a fret, where its notes sit.</summary>
        public float NoteX(int fret) => FretToX(fret - 0.5f);

        public float StringY(int stringIndex)
        {
            int rank = LowStringOnTop ? _stringCount - 1 - stringIndex : stringIndex;
            return STRING_BASE + rank * STRING_GAP;
        }

        // The player's chosen colors (Settings › Real Guitar String Colors)
        public Color StringColor(int stringIndex) => SettingsManager.SettingContainer.GetRealGuitarStringColor(stringIndex);

        // ------------------------------------------------------------------------------------------------
        // Following the hand

        public void SnapToHand()
        {
            UpdateTarget();
            _centre = _targetCentre;
            _span = _targetSpan;
            _handLow = _targetHandLow;
            _handHigh = _targetHandHigh;
            Layout();
        }

        private void LateUpdate()
        {
            if (_player == null)
            {
                return;
            }

            UpdateTarget();

            // Starts as soon as the target changes (the last notes have passed and nothing is still ringing), and
            // eases in and out, arriving before the next notes
            float timeLeft = (float) (_arriveBy - _player.VisualTime);
            float glide = Mathf.Clamp(timeLeft * GLIDE_SHARE, GLIDE_SHORTEST, GLIDE_LONGEST);
            _centre = Mathf.SmoothDamp(_centre, _targetCentre, ref _centreSpeed, glide);
            _span = Mathf.SmoothDamp(_span, _targetSpan, ref _spanSpeed, glide);
            _handLow = Mathf.SmoothDamp(_handLow, _targetHandLow, ref _lowSpeed, glide);
            _handHigh = Mathf.SmoothDamp(_handHigh, _targetHandHigh, ref _highSpeed, glide);

            Layout();
            UpdateGuides();
            UpdateChordShape();
            UpdateHitFeedback(Time.deltaTime);
        }

        private Outline GetOutline(int index)
        {
            while (_outlines.Count <= index)
            {
                var outline = new Outline { Sides = new Transform[4], Renderers = new MeshRenderer[4] };
                for (int i = 0; i < 4; i++)
                {
                    outline.Sides[i] = CreateBox("Target Outline", transform, Color.white);
                    outline.Renderers[i] = outline.Sides[i].GetComponent<MeshRenderer>();
                }
                outline.Fill = CreateBox("Target Fill", transform, Color.white);
                outline.FillRenderer = outline.Fill.GetComponent<MeshRenderer>();
                _outlines.Add(outline);
            }
            return _outlines[index];
        }

        private void UpdateGuides()
        {
            for (int s = 0; s < _stringCount; s++)
            {
                _stringCue[s] = 0f;
            }
            for (int f = 0; f <= MAX_FRET; f++)
            {
                _fretCue[f] = 0f;
            }

            double now = _player.VisualTime;
            _player.GetUpcomingNotes(now, now + OUTLINE_LOOK_AHEAD, _upcoming);

            // Clear Chords: only the next chord (everything starting with the first upcoming note) gets a target
            bool clear = ClearChords;
            double nextTime = double.MaxValue;
            foreach (var note in _upcoming)
            {
                if (note.Time < nextTime) nextTime = note.Time;
            }

            int used = 0;
            foreach (var note in _upcoming)
            {
                float timeUntil = (float) (note.Time - now);
                bool target = !clear || note.Time - nextTime <= SAME_CHORD_TIME;
                float approach = 1f - Mathf.Clamp01(timeUntil / OUTLINE_LOOK_AHEAD); // 0 far, 1 at the strings

                if (timeUntil < STRING_CUE_LOOK_AHEAD && note.String >= 0 && note.String < _stringCount)
                {
                    float cue = 1f - Mathf.Clamp01(timeUntil / STRING_CUE_LOOK_AHEAD);
                    _stringCue[note.String] = Mathf.Max(_stringCue[note.String], cue);
                }

                if (note.Fret > 0 && note.Fret <= MAX_FRET && approach > _fretCue[note.Fret])
                {
                    _fretCue[note.Fret] = approach;
                    _fretCueColor[note.Fret] = StringColor(note.String);
                }

                if (used >= MAX_OUTLINES || !target)
                {
                    continue;
                }

                float x, width;
                if (note.Fret > 0)
                {
                    x = NoteX(note.Fret);
                    width = FretWidth * 0.8f;
                }
                else
                {
                    float low = Mathf.Max(0f, HandLow) + 0.1f, high = HandHigh - 0.1f;
                    x = (FretToX(low) + FretToX(high)) / 2f;
                    width = (high - low) * FretWidth;
                }

                var outline = GetOutline(used++);
                float y = StringY(note.String);
                // Tall enough to read at a glance; with Clear Chords an open string is just a thin line on its string
                bool openLine = clear && note.Fret <= 0;
                float height = openLine ? OPEN_TARGET_HEIGHT : 0.12f;
                float z = StrikeZ - 0.005f;

                SetOutlineSide(outline, 0, new Vector3(x, y + height / 2f, z), new Vector3(width, OUTLINE_THICKNESS, OUTLINE_THICKNESS));
                SetOutlineSide(outline, 1, new Vector3(x, y - height / 2f, z), new Vector3(width, OUTLINE_THICKNESS, OUTLINE_THICKNESS));
                SetOutlineSide(outline, 2, new Vector3(x - width / 2f, y, z), new Vector3(OUTLINE_THICKNESS, height, OUTLINE_THICKNESS));
                SetOutlineSide(outline, 3, new Vector3(x + width / 2f, y, z), new Vector3(OUTLINE_THICKNESS, height, OUTLINE_THICKNESS));

                var color = StringColor(note.String);
                color.a = 0.15f + 0.75f * approach * approach;
                foreach (var renderer in outline.Renderers)
                {
                    SetColor(renderer, color);
                }

                // The inside fills in from the middle as the note comes down, completely at the moment to play
                float fill = approach * approach;
                outline.Fill.gameObject.SetActive(fill > 0.02f);
                outline.Fill.localScale = openLine
                    ? new Vector3(width * fill, height, 0.001f)
                    : new Vector3(width * fill, height * fill, 0.001f);
                outline.Fill.localPosition = new Vector3(x, y, z + 0.002f);
                var fillColor = StringColor(note.String);
                // Clear Chords: a light tint, so the fret (and the ring on it) still shows through
                fillColor.a = clear ? (openLine ? 0.35f + 0.5f * fill : 0.1f + 0.25f * fill) : 0.25f + 0.55f * fill;
                SetColor(outline.FillRenderer, fillColor);
                if (openLine)
                {
                    // No box around an open string: the line itself is the target
                    foreach (var side in outline.Sides) side.gameObject.SetActive(false);
                }
            }

            ApplyFretCues();

            for (int i = used; i < _outlines.Count; i++)
            {
                foreach (var side in _outlines[i].Sides)
                {
                    side.gameObject.SetActive(false);
                }
                _outlines[i].Fill.gameObject.SetActive(false);
            }
        }

        private void ApplyFretCues()
        {
            // The number of each fret about to be played grows and brightens
            for (int f = 1; f <= MAX_FRET; f++)
            {
                float cue = _fretCue[f];
                _fretCueLanes[f].gameObject.SetActive(false);

                var number = _fretNumbers[f];
                if (number != null && number.gameObject.activeSelf && cue > 0f)
                {
                    number.color = Color.Lerp(number.color, Color.white, 0.5f * cue);
                    float scale = Mathf.Clamp(FretWidth / 0.33f, 0.5f, 1.5f) * (1f + 0.5f * cue);
                    number.transform.localScale = new Vector3(scale, scale, scale);
                }
            }
        }

        private static void SetOutlineSide(Outline outline, int index, Vector3 position, Vector3 scale)
        {
            var side = outline.Sides[index];
            side.gameObject.SetActive(true);
            side.localPosition = position;
            side.localScale = scale;
        }

        // ------------------------------------------------------------------------------------------------
        // Hit feedback

        /// <summary>Flashes where a note was played and lights up its string.</summary>
        public void PlayHit(int stringIndex, int fret)
        {
            if (stringIndex < 0 || stringIndex >= _stringCount)
            {
                return;
            }

            _stringGlow[stringIndex] = 1f;

            Flash flash = null;
            foreach (var candidate in _flashes)
            {
                if (!candidate.Active)
                {
                    flash = candidate;
                    break;
                }
            }

            if (flash == null)
            {
                var box = CreateBox("Hit Flash", transform, Color.white);
                flash = new Flash { Box = box, Renderer = box.GetComponent<MeshRenderer>() };
                _flashes.Add(flash);
            }

            flash.Active = true;
            flash.Age = 0f;
            flash.String = stringIndex;
            flash.Fret = fret;
            flash.Box.gameObject.SetActive(true);
        }

        /// <summary>Keeps a string lit while a sustained note on it is held.</summary>
        public void SetHeld(int stringIndex, bool held)
        {
            if (stringIndex < 0 || stringIndex >= _stringCount)
            {
                return;
            }
            _stringHeld[stringIndex] = Mathf.Max(0, _stringHeld[stringIndex] + (held ? 1 : -1));
        }

        public void ResetHitFeedback()
        {
            for (int s = 0; s < _stringCount; s++)
            {
                _stringGlow[s] = 0f;
                _stringHeld[s] = 0;
            }
            foreach (var flash in _flashes)
            {
                flash.Active = false;
                flash.Box.gameObject.SetActive(false);
            }
        }

        private void SetColor(Renderer target, Color color)
        {
            _block.SetColor(ColorId, color);
            target.SetPropertyBlock(_block);
        }

        private void UpdateHitFeedback(float deltaTime)
        {
            // Strings: brighten and thicken while glowing or held
            for (int s = 0; s < _stringCount; s++)
            {
                if (_stringHeld[s] > 0)
                {
                    _stringGlow[s] = Mathf.Max(_stringGlow[s], 0.6f);
                }
                else
                {
                    _stringGlow[s] = Mathf.Max(0f, _stringGlow[s] - deltaTime / STRING_GLOW_TIME);
                }

                float glow = _stringGlow[s];
                float cue = _stringCue[s];
                // Strings with nothing coming up are dimmed so the ones to play stand out
                var baseColor = StringColor(s) * Mathf.Lerp(0.55f, 1f, Mathf.Max(cue, glow));
                var color = Color.Lerp(baseColor, Color.white, Mathf.Max(glow * 0.6f, cue * 0.25f));
                // See-through, so notes landing on a string stay visible; strings about to be played are more solid
                color.a = Mathf.Lerp(0.55f, 0.95f, Mathf.Max(cue, glow));
                SetStringColor(s, color);

                float thickness = StringThickness(s) * (1f + Mathf.Max(glow * 0.8f, cue * 0.4f));
                var line = _strings[s];
                line.localScale = new Vector3(line.localScale.x, thickness, 1f);
                line.localPosition = new Vector3(0f, StringY(s), StrikeZ);
            }

            // Flashes: a burst at the note's fret that grows and fades
            foreach (var flash in _flashes)
            {
                if (!flash.Active)
                {
                    continue;
                }

                flash.Age += deltaTime;
                float t = flash.Age / FLASH_TIME;
                if (t >= 1f)
                {
                    flash.Active = false;
                    flash.Box.gameObject.SetActive(false);
                    continue;
                }

                float width;
                float x;
                if (flash.Fret > 0)
                {
                    x = NoteX(flash.Fret);
                    width = FretWidth * 0.8f;
                }
                else
                {
                    // Open string: flash across the hand window
                    float low = Mathf.Max(0f, HandLow), high = HandHigh;
                    x = (FretToX(low) + FretToX(high)) / 2f;
                    width = (high - low) * FretWidth;
                }

                float grow = 1f + t * 0.6f;
                flash.Box.localScale = new Vector3(width * grow, 0.07f * grow, 0.02f);
                flash.Box.localPosition = new Vector3(x, StringY(flash.String), StrikeZ - 0.01f);

                var color = Color.Lerp(Color.white, StringColor(flash.String), t);
                color.a = 1f - t;
                SetColor(flash.Renderer, color);
            }
        }

        /// <summary>
        /// The hand position comes from the chart's anchors (other charts give one per note), or, for charts
        /// without them, from the next notes. The view keeps the hand centred and widens only for notes that
        /// reach outside it. Anchors change only between phrases, so the view moves rarely and smoothly.
        /// </summary>
        private void UpdateTarget()
        {
            double now = _player.VisualTime;

            _arriveBy = now + 1.0; // nothing coming: drift gently
            if (_player.TryGetHandPosition(now, HAND_LOOK_AHEAD, out int handFret, out int handWidth, out double arriveBy))
            {
                _arriveBy = arriveBy;
                _targetHandLow = handFret - 1f;
                _targetHandHigh = handFret - 1f + handWidth;
            }

            float handCentre = (_targetHandLow + _targetHandHigh) / 2f;
            float low = _targetHandLow - HAND_MARGIN;
            float high = _targetHandHigh + HAND_MARGIN;

            // Notes outside the hand (stretches, slides) still have to be on screen
            if (_player.TryGetUpcomingFretRange(now, now + HAND_LOOK_AHEAD, out int noteLow, out int noteHigh))
            {
                low = Mathf.Min(low, noteLow - 1f - HAND_MARGIN);
                high = Mathf.Max(high, noteHigh + HAND_MARGIN);
            }

            // Zoom on the Hand: just wide enough for the hand (and any notes outside it), so the frets in use fill
            // the highway. Off: the number of frets on screen stays fixed. Either way, centre on the hand, then slide
            // just enough to fit notes outside it, if they fit at all.
            _targetSpan = ZoomOn
                ? Mathf.Clamp(Mathf.Max(_targetHandHigh - _targetHandLow + 2f * HAND_MARGIN + ZOOM_EXTRA, high - low),
                    ZOOM_MIN_SPAN, VisibleFrets)
                : VisibleFrets;
            float centre = handCentre;
            float half = _targetSpan / 2f;
            if (high - low <= _targetSpan)
            {
                if (low < centre - half) centre = low + half;
                if (high > centre + half) centre = high - half;
            }
            _targetCentre = Mathf.Max(half, centre);
        }

        // ------------------------------------------------------------------------------------------------
        // Building

        public Material GetMaterial(Color color)
        {
            Color32 key = color;
            if (!_materials.TryGetValue(key, out var material))
            {
                material = new Material(_shader) { color = color };
                _materials[key] = material;
            }
            return material;
        }

        /// <summary>A plain box with no collider, for strings, frets, notes and frames.</summary>
        public Transform CreateBox(string name, Transform parent, Color color)
        {
            var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
            box.name = name;
            Destroy(box.GetComponent<Collider>());
            box.transform.SetParent(parent, false);
            box.GetComponent<MeshFilter>().sharedMesh = GetWhiteCube(box.GetComponent<MeshFilter>().sharedMesh);
            var renderer = box.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = GetMaterial(color);
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            return box.transform;
        }

        private static Mesh _whiteCube;

        /// <summary>
        /// The built-in cube has no vertex colors, and the neck shader multiplies by them, which draws it black.
        /// This copy has white vertex colors so the material color shows.
        /// </summary>
        private static Mesh GetWhiteCube(Mesh source)
        {
            if (_whiteCube == null)
            {
                _whiteCube = Instantiate(source);
                _whiteCube.name = "Pro Guitar Cube";
                var colors = new Color32[_whiteCube.vertexCount];
                for (int i = 0; i < colors.Length; i++)
                {
                    colors[i] = new Color32(255, 255, 255, 255);
                }
                _whiteCube.colors32 = colors;
            }
            return _whiteCube;
        }

        public static TextMeshPro CreateText(string name, Transform parent, float fontSize, Color color)
        {
            var textObject = new GameObject(name);
            textObject.transform.SetParent(parent, false);
            var text = textObject.AddComponent<TextMeshPro>();
            text.alignment = TextAlignmentOptions.Center;
            text.fontStyle = FontStyles.Bold;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.rectTransform.sizeDelta = new Vector2(2f, 0.5f);
            text.fontSize = fontSize;
            text.color = color;
            return text;
        }

        // ------------------------------------------------------------------------------------------------
        // Strings: a lit cylinder look (bright highlight, dark edges), with the spiral of winding on wound strings

        /// <summary>Length of one turn of winding along a wound string, in world units.</summary>
        private const float WINDING_PITCH = 0.028f;

        private static Texture2D _plainStringTexture;
        private static Texture2D _woundStringTexture;
        private Mesh _stringMesh;
        private MaterialPropertyBlock[] _stringBlocks;
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");

        /// <summary>Wound strings: the low three on guitar (E A D), all of them on bass.</summary>
        private bool IsWound(int stringIndex) => _stringCount <= 5 || stringIndex <= 2;

        /// <summary>Drawn thickness of each string, low strings thicker.</summary>
        private float StringThickness(int stringIndex)
        {
            if (_stringCount <= 5)
            {
                return 0.03f - stringIndex * 0.003f;
            }
            float[] guitar = { 0.024f, 0.021f, 0.018f, 0.014f, 0.011f, 0.009f };
            return guitar[Mathf.Clamp(stringIndex, 0, guitar.Length - 1)];
        }

        private static Texture2D MakeStringTexture(bool wound)
        {
            const int width = 32, height = 32;
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, true)
            {
                name = wound ? "Wound String" : "Plain String",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 4,
            };
            var pixels = new Color[width * height];
            for (int y = 0; y < height; y++)
            {
                float v = (y + 0.5f) / height;           // across the string, 0 bottom to 1 top
                float across = v * 2f - 1f;               // -1..1
                float round = Mathf.Sqrt(Mathf.Max(0f, 1f - across * across));
                float shade = 0.35f + 0.65f * round;      // darker towards the edges, like a cylinder
                float highlight = Mathf.Exp(-Mathf.Pow((v - 0.68f) / 0.09f, 2f)) * 0.55f;
                float alpha = Mathf.Clamp01((1f - Mathf.Abs(across)) * 6f); // soft edges

                for (int x = 0; x < width; x++)
                {
                    float u = (x + 0.5f) / width;
                    float brightness = shade;
                    if (wound)
                    {
                        // One slanted turn of winding per tile, dark at the gap between turns
                        float phase = Mathf.Repeat(u + v * 0.35f, 1f);
                        float gap = Mathf.SmoothStep(0f, 1f, Mathf.Abs(phase - 0.5f) * 2f);
                        brightness *= Mathf.Lerp(1f, 0.45f, Mathf.Pow(gap, 3f));
                    }
                    float value = Mathf.Clamp01(brightness + highlight);
                    pixels[y * width + x] = new Color(value, value, value, alpha);
                }
            }
            texture.SetPixels(pixels);
            texture.Apply(true, true);
            return texture;
        }

        /// <summary>
        /// A strip facing the player, one unit square, its U repeating along the length, fading out over the last
        /// <paramref name="fade"/> of each end (so it doesn't run hard into the highways beside this one).
        /// </summary>
        private static Mesh MakeStringMesh(float uRepeats, float fade)
        {
            var mesh = new Mesh { name = "Guitar String" };
            float[] xs = { -0.5f, -0.5f + fade, 0.5f - fade, 0.5f };
            byte[] alpha = { 0, 255, 255, 0 };
            var vertices = new Vector3[8];
            var uv = new Vector2[8];
            var colors = new Color32[8];
            for (int i = 0; i < 4; i++)
            {
                float u = (xs[i] + 0.5f) * uRepeats;
                vertices[i] = new Vector3(xs[i], -0.5f, 0f);
                vertices[i + 4] = new Vector3(xs[i], 0.5f, 0f);
                uv[i] = new Vector2(u, 0f);
                uv[i + 4] = new Vector2(u, 1f);
                colors[i] = colors[i + 4] = new Color32(255, 255, 255, alpha[i]);
            }
            mesh.vertices = vertices;
            mesh.uv = uv;
            mesh.colors32 = colors;
            mesh.triangles = new[]
            {
                0, 4, 1, 4, 5, 1,
                1, 5, 2, 5, 6, 2,
                2, 6, 3, 6, 7, 3,
            };
            mesh.RecalculateBounds();
            return mesh;
        }

        private void BuildStrings()
        {
            if (_plainStringTexture == null) _plainStringTexture = MakeStringTexture(false);
            if (_woundStringTexture == null) _woundStringTexture = MakeStringTexture(true);

            // Only a little past this highway's own width, fading out, so the strings stay behind (not across)
            // the highways next to it
            float length = WINDOW_WIDTH * 1.2f;
            _stringMesh = MakeStringMesh(length / WINDING_PITCH, 0.15f);

            _strings = new Transform[_stringCount];
            _stringRenderers = new MeshRenderer[_stringCount];
            _stringBlocks = new MaterialPropertyBlock[_stringCount];
            for (int s = 0; s < _stringCount; s++)
            {
                var line = CreateBox($"String {s + 1}", transform, Color.white);
                line.GetComponent<MeshFilter>().sharedMesh = _stringMesh;
                line.localScale = new Vector3(length, StringThickness(s), 1f);
                line.localPosition = new Vector3(0f, StringY(s), StrikeZ);
                _strings[s] = line;
                _stringRenderers[s] = line.GetComponent<MeshRenderer>();

                var block = new MaterialPropertyBlock();
                block.SetTexture(MainTexId, IsWound(s) ? _woundStringTexture : _plainStringTexture);
                _stringBlocks[s] = block;
            }
        }

        private void SetStringColor(int stringIndex, Color color)
        {
            var block = _stringBlocks[stringIndex];
            block.SetColor(ColorId, color);
            _stringRenderers[stringIndex].SetPropertyBlock(block);
        }

        private void BuildFrets()
        {
            _fretWires = new Transform[MAX_FRET + 1];
            _wireRenderers = new MeshRenderer[MAX_FRET + 1];
            _laneLines = new Transform[MAX_FRET + 1];
            _laneRenderers = new MeshRenderer[MAX_FRET + 1];
            _fretNumbers = new TextMeshPro[MAX_FRET + 1];
            _inlays = new Transform[InlayFrets.Length];

            var wireColor = new Color(0.75f, 0.77f, 0.83f, 0.75f);
            var laneColor = new Color(0.6f, 0.63f, 0.75f, 0.22f);

            for (int f = 0; f <= MAX_FRET; f++)
            {
                _fretWires[f] = CreateBox($"Fret Wire {f}", transform, f == 0 ? Color.white : wireColor);
                _wireRenderers[f] = _fretWires[f].GetComponent<MeshRenderer>();
                _laneLines[f] = CreateBox($"Fret Lane {f}", transform, laneColor);
                _laneRenderers[f] = _laneLines[f].GetComponent<MeshRenderer>();

                if (f > 0)
                {
                    var number = CreateText($"Fret Number {f}", transform, FRET_NUMBER_SIZE, Color.white);
                    number.text = f.ToString();
                    number.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
                    _fretNumbers[f] = number;
                }
            }

            var inlayColor = new Color(0.25f, 0.65f, 0.6f, 0.55f);
            for (int i = 0; i < InlayFrets.Length; i++)
            {
                _inlays[i] = CreateBox($"Inlay {InlayFrets[i]}", transform, inlayColor);
            }
        }

        private Transform _board;

        private void BuildHandHighlight()
        {
            _board = CreateBox("Board", transform, new Color(0.035f, 0.06f, 0.11f, 0.92f));
            // Drawn before everything else on the neck so lanes and notes always land on top of it
            _board.GetComponent<MeshRenderer>().sharedMaterial.renderQueue = 2990;
            _handHighlight = CreateBox("Hand Position", transform, new Color(0.04f, 0.2f, 0.45f, 0.14f));
            _handHighlight.GetComponent<MeshRenderer>().sharedMaterial.renderQueue = 2990;

            // Hand position lane: 0 and 1 are the bright edges, 2 and 3 the glow around them
            _handEdges = new Transform[4];
            _handEdgeRenderers = new MeshRenderer[4];
            for (int i = 0; i < 4; i++)
            {
                _handEdges[i] = CreateBox(i < 2 ? "Hand Lane Edge" : "Hand Lane Glow", transform, Color.white);
                _handEdgeRenderers[i] = _handEdges[i].GetComponent<MeshRenderer>();
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Layout (every frame, as the window pans)

        private void Layout()
        {
            float strikeZ = StrikeZ;
            float farZ = FarZ;
            float laneLength = Mathf.Max(0.1f, farZ - strikeZ);
            float laneMidZ = (farZ + strikeZ) / 2f;
            float topY = TopStringY + 0.04f;
            float halfWindow = WINDOW_WIDTH * 0.8f;

            for (int f = 0; f <= MAX_FRET; f++)
            {
                float x = FretToX(f);
                bool onScreen = Mathf.Abs(x) <= halfWindow;

                var wire = _fretWires[f];
                wire.gameObject.SetActive(onScreen);
                if (onScreen)
                {
                    bool handWire = f >= HandLow - 0.5f && f <= HandHigh + 0.5f;
                    float width = f == 0 ? 0.02f : handWire ? 0.009f : 0.006f;
                    wire.localScale = new Vector3(width, topY, width);
                    wire.localPosition = new Vector3(x, topY / 2f, strikeZ);
                    SetColor(_wireRenderers[f], f == 0 ? Color.white : handWire ? HandWireColor : OtherWireColor);
                }

                // The lane lines up the highway are off: they flickered against YARG's track surface and the hand band
                // already shows where to play
                var lane = _laneLines[f];
                lane.gameObject.SetActive(false);
                if (false)
                {
                    // Marks the hand's frets with bright lane lines rather than a filled area
                    bool handEdge = f >= HandLow - 0.5f && f <= HandHigh + 0.5f;
                    float width = f == 0 ? 0.012f : handEdge ? 0.011f : 0.005f;
                    lane.localScale = new Vector3(width, 0.001f, laneLength);
                    lane.localPosition = new Vector3(x, 0.002f, laneMidZ);
                    SetColor(_laneRenderers[f], handEdge ? HandLaneColor : OtherLaneColor);
                }

                var number = _fretNumbers[f];
                if (number != null)
                {
                    float nx = FretToX(f - 0.5f);
                    bool show = Mathf.Abs(nx) <= halfWindow;
                    number.gameObject.SetActive(show);
                    if (show)
                    {
                        // The hand's frets in yellow, the rest dim teal
                        bool inHand = f > HandLow + 0.5f && f < HandHigh + 0.5f;
                        number.color = inHand ? HandNumberColor : OtherNumberColor;
                        ScaleWithFret(number, FretWidth / 0.33f);
                        number.transform.localPosition = new Vector3(nx, 0.003f, strikeZ - 0.16f);
                    }
                }
            }

            for (int i = 0; i < InlayFrets.Length; i++)
            {
                float x = FretToX(InlayFrets[i] - 0.5f);
                bool show = Mathf.Abs(x) <= halfWindow;
                _inlays[i].gameObject.SetActive(show);
                if (show)
                {
                    // Dots on the fretboard itself, between the middle strings
                    float size = Mathf.Min(0.07f, FretWidth * 0.2f);
                    _inlays[i].localScale = new Vector3(size, size, 0.001f);
                    _inlays[i].localPosition = new Vector3(x, (STRING_BASE + TopStringY) / 2f, strikeZ + 0.01f);
                }
            }

            // Dark board under the visible frets, from just in front of the strings to the far end
            float boardLow = FretToX(Mathf.Max(0f, _centre - _span * 0.8f));
            float boardHigh = FretToX(_centre + _span * 0.8f);
            float boardFront = strikeZ - 0.35f;
            // No board outside the hand's lanes: only the lit road shows
            _board.gameObject.SetActive(false);
            _board.localScale = new Vector3(Mathf.Abs(boardHigh - boardLow), 0.001f, farZ - boardFront);
            _board.localPosition = new Vector3((boardLow + boardHigh) / 2f, -0.003f, (farZ + boardFront) / 2f);

            // The hand's frets were tinted blue on the highway; now left clear (the yellow fret numbers show the hand)
            _handHighlight.gameObject.SetActive(DarkLane && HandLaneOn);
            float handLow = Mathf.Max(0f, HandLow);
            float handHigh = HandHigh;
            _handHighlight.localScale = new Vector3((handHigh - handLow) * FretWidth, 0.001f, laneLength);
            _handHighlight.localPosition = new Vector3((FretToX(handLow) + FretToX(handHigh)) / 2f, 0.001f, laneMidZ);
            if (DarkLane && HandLaneOn)
            {
                SetColor(_handHighlight.GetComponent<MeshRenderer>(), DarkLaneColor);
            }

            // Hand position lane: glowing edges on both sides of the hand's frets, from a little in front of the
            // strings to the far end. Raised off the track surface so they don't flicker against it.
            bool showLane = HandLaneOn;
            float laneFront = strikeZ - 0.25f;
            float edgeLength = farZ - laneFront;
            float edgeMidZ = (farZ + laneFront) / 2f;
            for (int i = 0; i < _handEdges.Length; i++)
            {
                var edge = _handEdges[i];
                edge.gameObject.SetActive(showLane);
                if (!showLane) continue;
                bool glow = i >= 2;
                float ex = FretToX(i % 2 == 0 ? handLow : handHigh);
                float width = glow ? HAND_GLOW_WIDTH : HAND_EDGE_WIDTH;
                edge.localScale = new Vector3(width, glow ? 0.004f : 0.008f, edgeLength);
                edge.localPosition = new Vector3(ex, glow ? 0.008f : 0.012f, edgeMidZ);
                SetColor(_handEdgeRenderers[i], glow ? HandGlowColor : HandEdgeColor);
            }
        }

        /// <summary>Scales a label with the fret width so numbers stay inside their fret when zoomed.</summary>
        private static void ScaleWithFret(TextMeshPro text, float scale)
        {
            float s = Mathf.Clamp(scale, 0.5f, 1.5f);
            text.transform.localScale = new Vector3(s, s, s);
        }

        // ------------------------------------------------------------------------------------------------
        // Chord shape preview: ghost rings on the neck show where each finger goes for the current chord (a
        // capsule for a barre), with suggested finger numbers. They appear about three seconds before a chord,
        // stay through it and its repeats, and switch to the next chord's shape once the current one has been
        // played and has stopped ringing. With no chord coming up, the strings stay clear.

        /// <summary>A chord still ringing keeps its shape up unless the next chord comes sooner than this.</summary>
        private const float SHAPE_SWITCH_EARLY = 0.3f;
        /// <summary>How long before a chord its shape appears.</summary>
        private const float SHAPE_SEARCH = 3f;
        private const float RING_SIZE = 0.145f;
        private const float FINGER_NUMBER_SIZE = 1.1f;

        private class ShapeMark
        {
            public Transform Transform;
            public MeshRenderer Renderer;
            public MaterialPropertyBlock Block;
            public TextMeshPro Finger;
        }

        private readonly List<ShapeMark> _rings = new();
        private ShapeMark _barre;
        private readonly List<ProGuitarNote> _shapeNotes = new();
        private static Texture2D _ringTexture;
        private static Texture2D _capsuleTexture;
        private static Mesh _quadMesh;

        private void UpdateChordShape()
        {
            double now = _player.VisualTime;
            var next = _player.GetNextShapeChord(now - 0.02, now + SHAPE_SEARCH);
            var last = _player.GetLastShapeChord(now - 0.02);

            // The chord just played keeps its shape while it rings (unless the next chord is about to come)
            ProGuitarNote shown = next;
            if (last != null)
            {
                double end = last.Time;
                foreach (var note in last.AllNotes)
                {
                    end = System.Math.Max(end, note.TimeEnd);
                }
                bool ringing = now < end;
                bool nextSoon = next != null && next.Time - now <= SHAPE_SWITCH_EARLY;
                if (ringing && !nextSoon)
                {
                    shown = last;
                }
            }

            if (shown == null)
            {
                HideShape();
                return;
            }
            DrawShape(shown, 1f);
        }

        private void DrawShape(ProGuitarNote chord, float alpha)
        {
            _shapeNotes.Clear();
            foreach (var note in chord.AllNotes)
            {
                if (note.String >= 0 && note.String < _stringCount) _shapeNotes.Add(note);
            }

            var strings = new int[_shapeNotes.Count];
            var frets = new int[_shapeNotes.Count];
            for (int i = 0; i < _shapeNotes.Count; i++)
            {
                strings[i] = _shapeNotes[i].String;
                frets[i] = _shapeNotes[i].Fret;
            }
            var fingers = ChordFingering.Assign(strings, frets, out int barreFret, out int barreLow, out int barreHigh);

            float z = StrikeZ - 0.03f;
            float ring = Mathf.Min(RING_SIZE, FretWidth * 0.62f);

            // The barre: one capsule across the strings the index finger lies on
            if (barreFret > 0)
            {
                _barre ??= CreateShapeMark("Shape Barre", CapsuleTexture);
                float y1 = StringY(barreLow), y2 = StringY(barreHigh);
                float height = Mathf.Abs(y2 - y1) + ring;
                _barre.Transform.gameObject.SetActive(true);
                _barre.Transform.localPosition = new Vector3(NoteX(barreFret), (y1 + y2) / 2f, z);
                _barre.Transform.localScale = new Vector3(ring * 0.95f, height, 1f);
                SetMarkColor(_barre, new Color(1f, 1f, 1f, 0.95f * alpha));
                _barre.Finger.gameObject.SetActive(true);
                _barre.Finger.text = "1";
                _barre.Finger.transform.localPosition = new Vector3(NoteX(barreFret), (y1 + y2) / 2f, z - 0.01f);
                _barre.Finger.color = new Color(1f, 1f, 1f, alpha);
            }
            else if (_barre != null)
            {
                _barre.Transform.gameObject.SetActive(false);
                _barre.Finger.gameObject.SetActive(false);
            }

            int used = 0;
            for (int i = 0; i < _shapeNotes.Count; i++)
            {
                var note = _shapeNotes[i];
                if (note.Fret <= 0) continue; // open strings: nothing to press
                bool underBarre = barreFret > 0 && note.Fret == barreFret &&
                    note.String >= Mathf.Min(barreLow, barreHigh) && note.String <= Mathf.Max(barreLow, barreHigh);
                if (underBarre) continue;

                while (_rings.Count <= used) _rings.Add(CreateShapeMark("Shape Ring", RingTexture));
                var mark = _rings[used++];
                float x = NoteX(note.Fret), y = StringY(note.String);
                mark.Transform.gameObject.SetActive(true);
                mark.Transform.localPosition = new Vector3(x, y, z);
                mark.Transform.localScale = new Vector3(ring, ring, 1f);
                var color = StringColor(note.String);
                color.a = alpha;
                SetMarkColor(mark, color);

                int finger = fingers[i];
                mark.Finger.gameObject.SetActive(finger > 0);
                if (finger > 0)
                {
                    mark.Finger.text = finger.ToString();
                    mark.Finger.transform.localPosition = new Vector3(x, y, z - 0.01f);
                    mark.Finger.color = new Color(1f, 1f, 1f, alpha);
                }
            }
            for (int i = used; i < _rings.Count; i++)
            {
                _rings[i].Transform.gameObject.SetActive(false);
                _rings[i].Finger.gameObject.SetActive(false);
            }
        }

        private void HideShape()
        {
            foreach (var mark in _rings)
            {
                mark.Transform.gameObject.SetActive(false);
                mark.Finger.gameObject.SetActive(false);
            }
            if (_barre != null)
            {
                _barre.Transform.gameObject.SetActive(false);
                _barre.Finger.gameObject.SetActive(false);
            }
        }

        private ShapeMark CreateShapeMark(string name, Texture2D texture)
        {
            var mark = new ShapeMark();
            var go = new GameObject(name);
            go.transform.SetParent(transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = QuadMesh;
            mark.Renderer = go.AddComponent<MeshRenderer>();
            mark.Renderer.sharedMaterial = GetMaterial(Color.white);
            mark.Renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mark.Renderer.receiveShadows = false;
            mark.Block = new MaterialPropertyBlock();
            mark.Block.SetTexture(MainTexId, texture);
            mark.Transform = go.transform;
            mark.Finger = CreateText(name + " Finger", transform, FINGER_NUMBER_SIZE, Color.white);
            mark.Finger.outlineWidth = 0.25f;
            mark.Finger.outlineColor = new Color32(0, 0, 0, 255);
            return mark;
        }

        private static void SetMarkColor(ShapeMark mark, Color color)
        {
            mark.Block.SetColor(ColorId, color);
            mark.Renderer.SetPropertyBlock(mark.Block);
        }

        /// <summary>A flat square facing the camera, both sides, with UVs and white vertex colors.</summary>
        private static Mesh QuadMesh
        {
            get
            {
                if (_quadMesh != null) return _quadMesh;
                _quadMesh = new Mesh { name = "Shape Quad" };
                _quadMesh.vertices = new[]
                {
                    new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f),
                    new Vector3(0.5f, 0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f),
                };
                _quadMesh.uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
                _quadMesh.colors32 = new[]
                {
                    new Color32(255, 255, 255, 255), new Color32(255, 255, 255, 255),
                    new Color32(255, 255, 255, 255), new Color32(255, 255, 255, 255),
                };
                _quadMesh.triangles = new[] { 0, 2, 1, 0, 3, 2, 0, 1, 2, 0, 2, 3 };
                _quadMesh.RecalculateBounds();
                return _quadMesh;
            }
        }

        /// <summary>A ring: a bright edge with a faint inside.</summary>
        private static Texture2D RingTexture
        {
            get
            {
                if (_ringTexture != null) return _ringTexture;
                const int size = 128;
                _ringTexture = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
                var pixels = new Color32[size * size];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float dx = (x + 0.5f) / size * 2f - 1f, dy = (y + 0.5f) / size * 2f - 1f;
                        float r = Mathf.Sqrt(dx * dx + dy * dy);
                        float edge = Mathf.Clamp01(1f - Mathf.Abs(r - 0.82f) / 0.12f);
                        float inside = r < 0.82f ? 0.22f : 0f;
                        float a = Mathf.Clamp01(Mathf.Max(edge * 1.6f, inside)) * (r > 0.97f ? 0f : 1f);
                        pixels[y * size + x] = new Color32(255, 255, 255, (byte) (a * 255));
                    }
                }
                _ringTexture.SetPixels32(pixels);
                _ringTexture.Apply();
                return _ringTexture;
            }
        }

        /// <summary>A tall capsule outline for a barre: stretched along the strings, it keeps round ends.</summary>
        private static Texture2D CapsuleTexture
        {
            get
            {
                if (_capsuleTexture != null) return _capsuleTexture;
                const int w = 64, h = 512;
                _capsuleTexture = new Texture2D(w, h, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
                var pixels = new Color32[w * h];
                float radius = w / 2f;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        float px = x + 0.5f - radius;
                        float py = Mathf.Clamp(y + 0.5f, radius, h - radius);
                        float dy = y + 0.5f - py;
                        float r = Mathf.Sqrt(px * px + dy * dy) / radius;
                        float edge = Mathf.Clamp01(1f - Mathf.Abs(r - 0.8f) / 0.14f);
                        float inside = r < 0.8f ? 0.2f : 0f;
                        float a = Mathf.Clamp01(Mathf.Max(edge * 1.6f, inside)) * (r > 0.97f ? 0f : 1f);
                        pixels[y * w + x] = new Color32(255, 255, 255, (byte) (a * 255));
                    }
                }
                _capsuleTexture.SetPixels32(pixels);
                _capsuleTexture.Apply();
                return _capsuleTexture;
            }
        }

        private void OnDestroy()
        {
            foreach (var material in _materials.Values)
            {
                Destroy(material);
            }
            _materials.Clear();
            if (_stringMesh != null)
            {
                Destroy(_stringMesh);
            }
        }
    }

    /// <summary>
    /// Suggests fingers for a chord shape (tabs rarely say). A barre when three or more strings (or two far apart)
    /// share the lowest fret and other notes sit above it (or four or more strings share it), with no open string
    /// under it; the other
    /// fingers follow the frets, one finger per fret from the lowest, never reusing a finger.
    /// </summary>
    public static class ChordFingering
    {
        /// <returns>The finger (1 index .. 4 little) for each note, 0 for open strings or when no fingering fits.</returns>
        public static int[] Assign(int[] strings, int[] frets, out int barreFret, out int barreLow, out int barreHigh)
        {
            int n = frets.Length;
            var fingers = new int[n];
            barreFret = 0;
            barreLow = barreHigh = -1;

            int minFret = int.MaxValue, maxFret = 0, fretted = 0;
            for (int i = 0; i < n; i++)
            {
                if (frets[i] <= 0) continue;
                fretted++;
                minFret = System.Math.Min(minFret, frets[i]);
                maxFret = System.Math.Max(maxFret, frets[i]);
            }
            if (fretted == 0) return fingers;

            // A barre at the lowest fret
            int atMin = 0, low = int.MaxValue, high = -1;
            for (int i = 0; i < n; i++)
            {
                if (frets[i] != minFret) continue;
                atMin++;
                low = System.Math.Min(low, strings[i]);
                high = System.Math.Max(high, strings[i]);
            }
            // Two strings make a barre only far apart (Bm's A and e strings), not across one note (D's G and e)
            bool barre = (atMin >= 3 || (atMin == 2 && high - low >= 3)) && (maxFret > minFret || atMin >= 4);
            if (barre)
            {
                for (int i = 0; i < n; i++)
                {
                    if (frets[i] == 0 && strings[i] > low && strings[i] < high) { barre = false; break; }
                }
            }
            if (barre)
            {
                barreFret = minFret;
                barreLow = low;
                barreHigh = high;
            }

            if (maxFret - minFret >= 4) return fingers; // a stretch: no suggestion

            // The rest, lowest fret first, then lowest string
            var order = new List<int>();
            for (int i = 0; i < n; i++)
            {
                if (frets[i] <= 0) continue;
                if (barre && frets[i] == minFret && strings[i] >= low && strings[i] <= high)
                {
                    fingers[i] = 1;
                    continue;
                }
                order.Add(i);
            }
            order.Sort((a, b) => frets[a] != frets[b] ? frets[a].CompareTo(frets[b]) : strings[a].CompareTo(strings[b]));

            int previous = barre ? 1 : 0;
            foreach (int i in order)
            {
                int finger = System.Math.Max(frets[i] - minFret + 1, previous + 1);
                if (finger > 4)
                {
                    // More notes than fingers: leave the numbers out
                    for (int k = 0; k < n; k++) fingers[k] = 0;
                    return fingers;
                }
                fingers[i] = finger;
                previous = finger;
            }
            return fingers;
        }
    }
}
