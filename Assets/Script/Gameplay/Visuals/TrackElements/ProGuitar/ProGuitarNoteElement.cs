using System.Collections.Generic;
using TMPro;
using UnityEngine;
using YARG.Core.Chart;
using YARG.Gameplay.Player;
using YARG.Settings;
using YARG.Themes;

namespace YARG.Gameplay.Visuals
{
    /// <summary>
    /// A pro guitar note: the theme's guitar gem, tilted to face the player, in its string's color at
    /// its string's height and over its fret, with the fret number on it. Open strings use the theme's open note
    /// stretched across the hand window. The first note of a chord also draws the chord's frame and name.
    /// Positions follow <see cref="ProGuitarNeck"/> as it pans.
    /// </summary>
    public sealed class ProGuitarNoteElement : NoteElement<ProGuitarNote, ProGuitarPlayer>
    {
        private enum NoteType
        {
            Strum    = 0,
            HOPO     = 1,
            Tap      = 2,
            Open     = 3,
            OpenHOPO = 4,

            Count
        }

        // Sizes in world units
        private const float NOTE_WIDTH_OF_FRET = 0.8f;
        private const float GEM_TILT = -70f; // the gem lies flat on the highway; tilt its face toward the camera

        // Gems approach leaning back and swing up to stand straight, facing the player, exactly when they should
        // be played, speeding up as they go so the moment they're upright is the moment to play
        private const float GEM_UPRIGHT = -90f;
        private const float GEM_LEANING_BACK = -35f;
        private const double LAND_TIME = 0.5;
        private const float FALLBACK_HEIGHT = 0.06f;
        private const float OPEN_BAR_HEIGHT = 0.045f;
        private const float SUSTAIN_HEIGHT = 0.02f;
        private const float STEM_WIDTH = 0.008f;
        private const float FRAME_THICKNESS = 0.008f;
        private const float FRAME_PADDING = 0.05f;
        private const float NUMBER_SIZE = 2.2f; // was 1.7

        /// <summary>Distance over which notes fade in at the far end of the highway.</summary>
        private const float FADE_IN_LENGTH = 1.2f;

        private static readonly Color MissColor = new(0.35f, 0.35f, 0.38f, 1f);
        private static readonly int ColorId = Shader.PropertyToID("_Color");

        // Width of the theme's gem models at scale 1, measured once
        private static float _gemWidth = -1f;
        private static float _openWidth = -1f;

        private static Material _numberMaterial;

        private Transform _gemHolder;
        private Transform _fallbackHead;
        private MeshRenderer _fallbackRenderer;
        private TextMeshPro _number;
        private TextMeshPro _tag;
        private Transform _sustain;
        private MeshRenderer _sustainRenderer;
        private SustainLine _sustainLine;
        private SustainLine _openLine;

        /// <summary>Name of the sideways sustain line that draws open strings (set up by the player).</summary>
        public const string OPEN_LINE_NAME = "Open String Line";

        /// <summary>Open strings are a sustain line turned across the hand, if the prefab has one.</summary>
        private bool UsesOpenLine => IsOpen && _openLine != null && !_thinOpen;

        /// <summary>
        /// Clear Chords: an open string in a chord is a thin line in its string's color across the frame (as in
        /// Rocksmith), not a thick bar that hides the gems.
        /// </summary>
        private bool _thinOpen;
        private const float THIN_OPEN_HEIGHT = 0.016f;
        private Transform _slide;
        private MeshRenderer _slideRenderer;
        private Transform _slideEnd;
        private MeshRenderer _slideEndRenderer;
        private Transform _stem;
        private Transform _holdFill;
        private MeshRenderer _holdFillRenderer;
        private readonly Transform[] _holdRails = new Transform[2];
        private readonly MeshRenderer[] _holdRailRenderers = new MeshRenderer[2];
        private readonly Transform[] _holdBars = new Transform[ProGuitarPlayer.MAX_STRINGS];
        // A held chord's strings drawn as real YARG sustain lines (copies of this note's line), when it has one
        private SustainLine[] _holdLines;
        private float _holdLineLength = -1f;
        private readonly MeshRenderer[] _holdBarRenderers = new MeshRenderer[ProGuitarPlayer.MAX_STRINGS];
        private MeshRenderer _stemRenderer;
        private Transform[] _frame;
        private MeshRenderer[] _frameRenderers;
        private TextMeshPro _chordName;

        // Chord box: spans the hand's frets from the board up past the top string, with a tinted
        // fill the first time a chord comes up (repeats are the bare frame), and each fret's number at its foot
        private Transform _frameFill;
        private MeshRenderer _frameFillRenderer;
        private TextMeshPro[] _chordNumbers;
        // White frames with a light blue fill: the first chord shows its notes through it, repeats are the short
        // bare frame (filled a little more, since they're small and have nothing else in them)
        private static readonly Color FrameColor = new(1f, 1f, 1f, 0.9f);
        private static readonly Color RepeatFrameColor = new(1f, 1f, 1f, 0.6f);
        private static readonly Color FrameFillColor = new(0.25f, 0.6f, 1f, 0.15f);
        private static readonly Color RepeatFrameFillColor = new(0.25f, 0.6f, 1f, 0.25f);
        // Smaller Repeated Chords: a short box with a blue tint inside a solid white outline
        private static readonly Color RepeatBlueFill = new(0.2f, 0.55f, 1f, 0.38f);
        private static readonly Color HoldEdgeColor = new(1f, 1f, 1f, 0.8f);
        private static readonly Color ChordNumberColor = new(1f, 0.72f, 0.2f, 1f);     // the chord's own frets
        private static readonly Color HandMarkerColor = new(0.6f, 0.85f, 1f, 1f);      // fret markers in the hand
        private static readonly Color OtherMarkerColor = new(0.1f, 0.55f, 0.55f, 0.9f); // fret markers outside it
        private static readonly int[] MarkerFrets = { 3, 5, 7, 9, 12, 15, 17, 19, 21, 24 };
        private bool _built;
        private float _openLineLength = -1f;

        private MaterialPropertyBlock _block;
        private Color _noteColor = Color.white;
        private float _fade = 1f;

        private bool HasGems => NoteGroups != null && NoteGroups.Length == (int) NoteType.Count && NoteGroups[0] != null;
        private bool IsOpen => NoteRef.Fret == 0;

        /// <summary>Fretted notes use the theme's gem; open strings use a bar across the hand.</summary>
        private bool UsesGem => HasGems && !IsOpen;
        private bool IsSlide => NoteRef.SlideToFret >= 0 && NoteRef.SlideToFret != NoteRef.Fret;
        private bool IsChordFrameOwner => NoteRef.IsParent && NoteRef.ChildNotes.Count > 0;

        /// <summary>A chord the same as the one before it: drawn as just its frame.</summary>
        private bool _repeatChord;

        /// <summary>A lone fretted note: its fret number sits at the foot of its stem.</summary>
        private bool ShowsFretNumber => !_repeatChord && !NoteRef.IsMuted && NoteRef.Fret > 0 &&
            NoteRef.ParentOrSelf.ChildNotes.Count == 0;

        protected override float RemovePointOffset =>
            (float) System.Math.Max(NoteRef.TimeLength, HoldTime) * Player.NoteSpeed;

        /// <summary>How long a chord's shape is held (the chart's hand shape); 0 for other notes.</summary>
        private double HoldTime => IsChordFrameOwner && NoteRef.HandShapeEnd > NoteRef.Time + 0.1
            ? NoteRef.HandShapeEnd - NoteRef.Time
            : 0;

        private bool HasHold => HoldTime > 0;

        public override void SetThemeModels(
            Dictionary<ThemeNoteType, GameObject> models,
            Dictionary<ThemeNoteType, GameObject> starPowerModels)
        {
            // Pro guitar uses the five-fret guitar theme's gems
            CreateNoteGroupArrays((int) NoteType.Count);

            AssignNoteGroup(models, starPowerModels, (int) NoteType.Strum,    ThemeNoteType.Normal);
            AssignNoteGroup(models, starPowerModels, (int) NoteType.HOPO,     ThemeNoteType.HOPO);
            AssignNoteGroup(models, starPowerModels, (int) NoteType.Tap,      ThemeNoteType.Tap);
            AssignNoteGroup(models, starPowerModels, (int) NoteType.Open,     ThemeNoteType.Open);
            AssignNoteGroup(models, starPowerModels, (int) NoteType.OpenHOPO, ThemeNoteType.OpenHOPO);
        }

        private void Build()
        {
            if (_built || Player == null || Player.Neck == null)
            {
                return;
            }

            var neck = Player.Neck;
            _block = new MaterialPropertyBlock();

            if (HasGems)
            {
                // Gather the gem models under one holder that is tilted and scaled as a whole
                _gemHolder = new GameObject("Gems").transform;
                _gemHolder.SetParent(transform, false);
                foreach (var group in NoteGroups)
                {
                    group.transform.SetParent(_gemHolder, false);
                }
                foreach (var group in StarPowerNoteGroups)
                {
                    if (group != null) group.transform.SetParent(_gemHolder, false);
                }
                _gemHolder.localRotation = Quaternion.Euler(GEM_TILT, 0f, 0f);
                MeasureGems();
            }

            // A plain bar in the string's color: open strings (across the hand), and every
            // note if the theme has no gems
            _fallbackHead = neck.CreateBox("Note", transform, Color.white);
            _fallbackRenderer = _fallbackHead.GetComponent<MeshRenderer>();

            _number = ProGuitarNeck.CreateText("Fret", transform, NUMBER_SIZE, Color.white);
            _number.fontSharedMaterial = GetNumberMaterial(_number.fontSharedMaterial);

            _tag = ProGuitarNeck.CreateText("Technique", transform, 0.8f, Color.white);
            _tag.fontSharedMaterial = _number.fontSharedMaterial;

            // The five-fret sustain line, if the player copied one into this note; otherwise a plain bar
            foreach (var line in GetComponentsInChildren<SustainLine>(true))
            {
                if (line.name == OPEN_LINE_NAME) _openLine = line;
                else if (_sustainLine == null) _sustainLine = line;
            }
            if (_sustainLine == null)
            {
                _sustain = neck.CreateBox("Sustain", transform, Color.white);
                _sustainRenderer = _sustain.GetComponent<MeshRenderer>();
            }

            _slide = neck.CreateBox("Slide", transform, Color.white);
            _slideRenderer = _slide.GetComponent<MeshRenderer>();
            _slideEnd = neck.CreateBox("Slide End", transform, Color.white);
            _slideEndRenderer = _slideEnd.GetComponent<MeshRenderer>();

            // Held chord shape: the chord's frets tinted on the board with bright edges, and a thin colored
            // line per fretted string
            _holdFill = neck.CreateBox("Chord Hold", transform, Color.white);
            _holdFillRenderer = _holdFill.GetComponent<MeshRenderer>();
            for (int i = 0; i < _holdRails.Length; i++)
            {
                _holdRails[i] = neck.CreateBox("Chord Hold Edge", transform, Color.white);
                _holdRailRenderers[i] = _holdRails[i].GetComponent<MeshRenderer>();
            }
            for (int i = 0; i < _holdBars.Length; i++)
            {
                _holdBars[i] = neck.CreateBox("Chord Hold String", transform, Color.white);
                _holdBarRenderers[i] = _holdBars[i].GetComponent<MeshRenderer>();
            }
            if (_sustainLine != null)
            {
                _holdLines = new SustainLine[_holdBars.Length];
                for (int i = 0; i < _holdLines.Length; i++)
                {
                    _holdLines[i] = Instantiate(_sustainLine, transform);
                    _holdLines[i].name = "Chord Hold Line";
                    _holdLines[i].gameObject.SetActive(false);
                }
            }

            _stem = neck.CreateBox("Stem", transform, Color.white);
            _stemRenderer = _stem.GetComponent<MeshRenderer>();

            _frame = new Transform[4];
            _frameRenderers = new MeshRenderer[4];
            for (int i = 0; i < 4; i++)
            {
                _frame[i] = neck.CreateBox("Chord Frame", transform, Color.white);
                _frameRenderers[i] = _frame[i].GetComponent<MeshRenderer>();
            }

            _chordName = ProGuitarNeck.CreateText("Chord Name", transform, 1.0f, Color.white);
            _chordName.fontSharedMaterial = _number.fontSharedMaterial;

            _frameFill = neck.CreateBox("Chord Box Fill", transform, Color.white);
            _frameFillRenderer = _frameFill.GetComponent<MeshRenderer>();
            _chordNumbers = new TextMeshPro[12];
            for (int i = 0; i < _chordNumbers.Length; i++)
            {
                _chordNumbers[i] = ProGuitarNeck.CreateText("Chord Fret", transform, NUMBER_SIZE * 0.85f, ChordNumberColor);
                _chordNumbers[i].fontSharedMaterial = _number.fontSharedMaterial;
            }

            _built = true;
        }

        /// <summary>White numbers with a thick dark outline, so they read on any gem color.</summary>
        private static Material GetNumberMaterial(Material source)
        {
            if (_numberMaterial == null)
            {
                _numberMaterial = new Material(source) { name = "Pro Guitar Number" };
                _numberMaterial.EnableKeyword("OUTLINE_ON");
                _numberMaterial.SetFloat("_OutlineWidth", 0.3f);
                _numberMaterial.SetColor("_OutlineColor", new Color(0.02f, 0.02f, 0.04f, 1f));
                _numberMaterial.SetFloat("_FaceDilate", 0.15f);
            }
            return _numberMaterial;
        }

        /// <summary>Measures the theme's gem widths once, so gems can be sized to a fret.</summary>
        private void MeasureGems()
        {
            if (_gemWidth > 0f && _openWidth > 0f)
            {
                return;
            }

            _gemWidth = MeasureWidth(NoteGroups[(int) NoteType.Strum], 0.38f);
            _openWidth = MeasureWidth(NoteGroups[(int) NoteType.Open], TrackPlayer.TRACK_WIDTH);
        }

        private float MeasureWidth(NoteGroup group, float fallback)
        {
            bool wasActive = group.gameObject.activeSelf;
            group.gameObject.SetActive(true);

            var saved = _gemHolder.localScale;
            _gemHolder.localScale = Vector3.one;

            bool any = false;
            var bounds = new Bounds();
            foreach (var renderer in group.GetComponentsInChildren<Renderer>())
            {
                if (!any) { bounds = renderer.bounds; any = true; }
                else bounds.Encapsulate(renderer.bounds);
            }

            _gemHolder.localScale = saved;
            group.gameObject.SetActive(wasActive);

            float width = any ? bounds.size.x / Mathf.Max(0.0001f, transform.lossyScale.x) : 0f;
            return width > 0.01f ? width : fallback;
        }

        protected override void InitializeElement()
        {
            base.InitializeElement();

            // The base class squashes the note to the highway's note height; this note sizes its own parts
            transform.localScale = Vector3.one;

            Build();
            if (!_built)
            {
                return;
            }

            _repeatChord = Player.IsRepeatedChord(NoteRef.ParentOrSelf);
            _thinOpen = IsOpen && ProGuitarNeck.ClearChords && NoteRef.ParentOrSelf.ChildNotes.Count > 0;

            if (HasGems)
            {
                HideNotes();
                var groups = IsStarPowerVisible ? StarPowerNoteGroups : NoteGroups;
                NoteGroup = groups[(int) GetNoteType()];
                if (UsesGem)
                {
                    NoteGroup.SetActive(true);
                    NoteGroup.Initialize();
                }
            }
            _fallbackHead.gameObject.SetActive(!UsesGem && !UsesOpenLine);
            if (_openLine != null)
            {
                _openLine.gameObject.SetActive(UsesOpenLine);
            }

            // The fret reads from the board, and HOPOs and taps use the theme's own gems (as on YARG guitar),
            // so only muted notes get a mark
            _number.gameObject.SetActive(NoteRef.IsMuted || ShowsFretNumber);
            _number.text = NoteRef.IsMuted ? "X" : NoteRef.Fret.ToString();

            string tags = TechniqueTags();
            _tag.gameObject.SetActive(tags.Length > 0);
            _tag.text = tags;

            // Slides are drawn as the note's sustain line, bending across to the target fret
            bool slideAsSustain = IsSlide && _sustainLine != null;
            _slide.gameObject.SetActive(IsSlide && !slideAsSustain);
            _slideEnd.gameObject.SetActive(IsSlide && !slideAsSustain);

            if (_sustainLine != null)
            {
                _sustainLine.gameObject.SetActive(NoteRef.IsSustain || IsSlide);
                _sustainLine.SetPath(null, null);
                if (NoteRef.IsSustain || IsSlide)
                {
                    _sustainLine.Initialize(IsSlide ? SlideLineLength : (float) NoteRef.TimeLength * Player.NoteSpeed);
                }
                _slidePathDx = float.NaN;
            }
            else
            {
                _sustain.gameObject.SetActive(NoteRef.IsSustain && !IsSlide);
            }
            _stem.gameObject.SetActive(true);

            _holdFill.gameObject.SetActive(false); // no blue fill on the highway
            foreach (var rail in _holdRails) rail.gameObject.SetActive(HasHold);
            for (int i = 0; i < _holdBars.Length; i++)
            {
                _holdBars[i].gameObject.SetActive(_holdLines == null && HasHold && i < NoteRef.ChildNotes.Count + 1);
                if (_holdLines != null) _holdLines[i].gameObject.SetActive(false);
            }
            _holdLineLength = -1f;

            bool frame = IsChordFrameOwner;
            foreach (var side in _frame)
            {
                side.gameObject.SetActive(frame);
            }

            if (_repeatChord)
            {
                // Just the frame: no gems, stems, labels or chord name
                if (HasGems)
                {
                    HideNotes();
                }
                _fallbackHead.gameObject.SetActive(false);
                if (_openLine != null)
                {
                    _openLine.gameObject.SetActive(false);
                }
                _number.gameObject.SetActive(false);
                _tag.gameObject.SetActive(false);
                _stem.gameObject.SetActive(false);
            }
            _chordName.gameObject.SetActive(frame && !_repeatChord && !string.IsNullOrEmpty(NoteRef.ChordName));
            _chordName.text = NoteRef.ChordName;
            _frameFill.gameObject.SetActive(frame); // light blue fill inside the frame

            foreach (var number in _chordNumbers)
            {
                number.gameObject.SetActive(false);
            }

            _fade = -1f; // forces the first Place to apply colors
            UpdateColor();
            Place();
        }

        private NoteType GetNoteType()
        {
            if (IsOpen)
            {
                return NoteRef.IsHopo || NoteRef.IsTap ? NoteType.OpenHOPO : NoteType.Open;
            }
            if (NoteRef.IsTap) return NoteType.Tap;
            if (NoteRef.IsHopo) return NoteType.HOPO;
            return NoteType.Strum;
        }

        private string TechniqueTags()
        {
            var tags = new List<string>(3);
            // Plain ASCII: the default font has no arrow glyphs. Slides are drawn, not labelled.
            if (NoteRef.IsBend) tags.Add("^" + (Mathf.Approximately(NoteRef.BendSteps, 0.5f) ? "1/2" : NoteRef.BendSteps.ToString("0.#")));
            if (NoteRef.IsVibrato) tags.Add("~");
            if (NoteRef.IsPalmMuted) tags.Add("PM");
            return string.Join(" ", tags);
        }

        protected override void UpdateElement()
        {
            base.UpdateElement();
            if (_built)
            {
                Place();
                if (_sustainLine != null && (NoteRef.IsSustain || IsSlide))
                {
                    _sustainLine.UpdateSustainLine();
                }
                if (_holdLines != null && HasHold)
                {
                    foreach (var line in _holdLines)
                    {
                        if (line.gameObject.activeSelf) line.UpdateSustainLine();
                    }
                }
            }
        }

        /// <summary>The gem's tilt now: leaning back until <see cref="LAND_TIME"/> before the note, upright from the note on.</summary>
        private float LandingTilt()
        {
            double until = ElementTime - GameManager.VisualTime;
            if (until >= LAND_TIME)
            {
                return GEM_LEANING_BACK;
            }
            if (until <= 0)
            {
                return GEM_UPRIGHT;
            }

            float progress = 1f - (float) (until / LAND_TIME);
            return Mathf.Lerp(GEM_LEANING_BACK, GEM_UPRIGHT, progress * progress);
        }

        /// <summary>Positions the note on its string and fret; runs every frame because the neck pans.</summary>
        private void Place()
        {
            var neck = Player.Neck;

            float y = neck.StringY(NoteRef.String);
            float x, width;
            if (IsOpen)
            {
                float low = Mathf.Max(0f, neck.HandLow) + 0.1f;
                float high = neck.HandHigh - 0.1f;
                x = (neck.FretToX(low) + neck.FretToX(high)) / 2f;
                width = (high - low) * neck.FretWidth;
            }
            else
            {
                x = neck.NoteX(NoteRef.Fret);
                width = neck.FretWidth * NOTE_WIDTH_OF_FRET;
            }

            float z = transform.localPosition.z;
            transform.localPosition = new Vector3(x, y, z);

            float fade = Mathf.Clamp01((neck.FarZ - z) / FADE_IN_LENGTH);
            if (!Mathf.Approximately(fade, _fade))
            {
                _fade = fade;
                ApplyColors();
            }

            float faceZ;
            float height;
            if (UsesGem)
            {
                float scale = width / _gemWidth;
                // Full theme height, like the other instruments' notes; only the width fits the fret
                float thickness = 1f;
                _gemHolder.localScale = new Vector3(scale, thickness, thickness);
                _gemHolder.localRotation = Quaternion.Euler(LandingTilt(), 0f, 0f);
                height = 0.12f * thickness / 0.6f;
                faceZ = -0.06f * thickness / 0.6f - 0.01f;
            }
            else if (UsesOpenLine)
            {
                // The sustain line runs along its local Z and lies flat; turn it to run across the frets with its
                // face toward the camera, starting at the left end
                var faceCamera = new Vector3(0f, Mathf.Sin(70f * Mathf.Deg2Rad), -Mathf.Cos(70f * Mathf.Deg2Rad));
                _openLine.transform.localRotation = Quaternion.LookRotation(Vector3.right, faceCamera);
                _openLine.transform.localPosition = new Vector3(-width / 2f, 0f, 0f);
                if (!Mathf.Approximately(_openLineLength, width))
                {
                    _openLineLength = width;
                    _openLine.Initialize(width);
                }
                height = OPEN_BAR_HEIGHT;
                faceZ = -0.02f;
            }
            else
            {
                _fallbackHead.localScale = _thinOpen
                    ? new Vector3(width, THIN_OPEN_HEIGHT, 0.02f)
                    : new Vector3(width, IsOpen ? OPEN_BAR_HEIGHT : FALLBACK_HEIGHT, 0.05f);
                height = _thinOpen ? THIN_OPEN_HEIGHT : FALLBACK_HEIGHT;
                faceZ = -0.03f;
            }

            float textScale = Mathf.Clamp(neck.FretWidth / 0.33f, 0.6f, 1.4f);
            _number.transform.localPosition = ShowsFretNumber
                ? new Vector3(0f, -y + 0.06f, 0f) // at the foot of the stem, on the lane
                : new Vector3(0f, 0f, faceZ);
            _number.transform.localScale = Vector3.one * textScale;

            _tag.transform.localPosition = new Vector3(0f, height / 2f + 0.05f, faceZ);
            _tag.transform.localScale = Vector3.one * textScale;

            // A thin line down to the board helps judge where the note is in depth
            _stem.localScale = new Vector3(STEM_WIDTH, y, STEM_WIDTH);
            _stem.localPosition = new Vector3(0f, -y / 2f, 0f);

            if (IsSlide)
            {
                if (_sustainLine != null)
                {
                    PlaceSlideLine(neck, x);
                }
                else
                {
                    PlaceSlide(neck, x, z, width);
                }
            }

            if (NoteRef.IsSustain && _sustainLine == null && !IsSlide)
            {
                float length = (float) NoteRef.TimeLength * Player.NoteSpeed;
                _sustain.localScale = new Vector3(Mathf.Min(width, neck.FretWidth * 0.45f), SUSTAIN_HEIGHT, length);
                _sustain.localPosition = new Vector3(0f, 0f, length / 2f);
            }

            if (IsChordFrameOwner)
            {
                PlaceChordFrame(neck, x, y, faceZ);
            }

            if (HasHold)
            {
                PlaceHold(neck, x, y, z);
            }
        }

        private void PlaceHold(ProGuitarNeck neck, float x, float y, float z)
        {
            float length = (float) HoldTime * Player.NoteSpeed;

            // Once played, the part that has passed the strings is cut off
            float start = NoteRef.WasHit ? Mathf.Clamp(neck.StrikeZ - z, 0f, length) : 0f;
            float visible = length - start;
            float midZ = start + visible / 2f;
            bool show = visible > 0.01f;

            float minX = float.MaxValue, maxX = float.MinValue;
            int i = 0;
            foreach (var note in NoteRef.AllNotes)
            {
                if (i >= _holdBars.Length) break;
                var bar = _holdBars[i++];

                // Open strings are covered by the shape on the board; only fretted strings get a line. A string
                // that slides draws its own bending line, so it gets no straight one here
                bool slides = note.SlideToFret >= 0 && note.SlideToFret != note.Fret;
                if (note.Fret <= 0 || slides)
                {
                    bar.gameObject.SetActive(false);
                    if (_holdLines != null && i - 1 < _holdLines.Length)
                    {
                        _holdLines[i - 1].gameObject.SetActive(false);
                    }
                    continue;
                }

                float a = neck.FretToX(note.Fret - 1) - x, b = neck.FretToX(note.Fret) - x;
                minX = Mathf.Min(minX, Mathf.Min(a, b));
                maxX = Mathf.Max(maxX, Mathf.Max(a, b));

                if (_holdLines != null)
                {
                    // A real sustain line from the note to the end of the hold; it trims itself at the strings
                    // while held, like any YARG sustain
                    bar.gameObject.SetActive(false);
                    var line = _holdLines[i - 1];
                    line.gameObject.SetActive(true);
                    line.transform.localPosition = new Vector3(neck.NoteX(note.Fret) - x,
                        neck.StringY(note.String) - y, 0f);
                    if (!Mathf.Approximately(_holdLineLength, length))
                    {
                        line.Initialize(length);
                    }
                    continue;
                }

                bar.gameObject.SetActive(show);
                bar.localScale = new Vector3(Mathf.Min(0.035f, neck.FretWidth * 0.15f), 0.01f, visible);
                bar.localPosition = new Vector3(neck.NoteX(note.Fret) - x, neck.StringY(note.String) - y, midZ);
            }

            if (_holdLines != null)
            {
                _holdLineLength = length;
            }

            if (minX == float.MaxValue)
            {
                float a = neck.FretToX(Mathf.Max(0f, neck.HandLow)) - x, b = neck.FretToX(neck.HandHigh) - x;
                minX = Mathf.Min(a, b);
                maxX = Mathf.Max(a, b);
            }

            // The shape's frets, tinted on the board, with bright edges
            float floorY = -y + 0.003f;
            _holdFill.gameObject.SetActive(false); // no blue fill on the highway, just the white edges
            _holdFill.localScale = new Vector3(maxX - minX, 0.001f, visible);
            _holdFill.localPosition = new Vector3((minX + maxX) / 2f, floorY, midZ);

            for (int r = 0; r < _holdRails.Length; r++)
            {
                _holdRails[r].gameObject.SetActive(show);
                _holdRails[r].localScale = new Vector3(0.012f, 0.004f, visible);
                _holdRails[r].localPosition = new Vector3(r == 0 ? minX : maxX, floorY + 0.002f, midZ);
            }
        }

        /// <summary>The slide's sideways offset the line was last bent to (NaN: not yet).</summary>
        private float _slidePathDx = float.NaN;

        /// <summary>Length of a sliding note's line: its sustain, and at least to where the slide lands.</summary>
        private float SlideLineLength
        {
            get
            {
                var (_, slideEnd) = SlideSpan;
                return Mathf.Max((float) NoteRef.TimeLength, slideEnd, 0.12f) * Player.NoteSpeed;
            }
        }

        /// <summary>When the slide starts and lands, in seconds after the note.</summary>
        private (float Start, float End) SlideSpan
        {
            get
            {
                float length = Mathf.Max((float) NoteRef.TimeLength, 0.12f);
                if (NoteRef.SlideEndTime <= 0)
                {
                    return (0f, length);
                }
                float start = Mathf.Max(0f, (float) (NoteRef.SlideStartTime - NoteRef.Time));
                float end = Mathf.Max(start + 0.01f, (float) (NoteRef.SlideEndTime - NoteRef.Time));
                return (start, end);
            }
        }

        private void PlaceSlideLine(ProGuitarNeck neck, float x)
        {
            float dx = NoteRef.SlideToFret > 0
                ? neck.NoteX(NoteRef.SlideToFret) - x
                : neck.FretToX(Mathf.Max(0f, neck.HandLow)) - x;
            if (Mathf.Abs(dx - _slidePathDx) < 0.0005f)
            {
                return;
            }
            _slidePathDx = dx;

            // Held at the fret, across to the target during the slide, then held there
            var (start, end) = SlideSpan;
            float speed = Player.NoteSpeed;
            float total = SlideLineLength;
            var z = new System.Collections.Generic.List<float>(4) { 0f };
            var xs = new System.Collections.Generic.List<float>(4) { 0f };
            if (start * speed > 0.001f)
            {
                z.Add(start * speed);
                xs.Add(0f);
            }
            z.Add(end * speed);
            xs.Add(dx);
            if (total > end * speed + 0.001f)
            {
                z.Add(total);
                xs.Add(dx);
            }
            _sustainLine.SetPath(z.ToArray(), xs.ToArray());
        }

        private void PlaceSlide(ProGuitarNeck neck, float x, float z, float width)
        {
            // From this note's fret to the target fret over the note's length (at least a short trail)
            float length = Mathf.Max((float) NoteRef.TimeLength * Player.NoteSpeed, 0.3f);
            float dx = NoteRef.SlideToFret > 0
                ? neck.NoteX(NoteRef.SlideToFret) - x
                : neck.FretToX(Mathf.Max(0f, neck.HandLow)) - x;

            // While held, cut the part that has already passed the strings
            float start = 0f;
            if (SustainState == SustainState.Hitting)
            {
                start = Mathf.Clamp01((neck.StrikeZ - z) / length);
            }

            var from = new Vector3(dx * start, 0f, length * start);
            var to = new Vector3(dx, 0f, length);
            var span = to - from;

            _slide.gameObject.SetActive(span.z > 0.01f);
            _slide.localPosition = (from + to) / 2f;
            if (span.sqrMagnitude > 1e-8f)
            {
                _slide.localRotation = Quaternion.LookRotation(span.normalized, Vector3.up);
            }
            _slide.localScale = new Vector3(Mathf.Min(0.05f, width * 0.3f), 0.03f, span.magnitude);

            _slideEnd.localPosition = to;
            _slideEnd.localRotation = Quaternion.identity;
            _slideEnd.localScale = new Vector3(Mathf.Min(width, neck.FretWidth * 0.5f), 0.04f, 0.04f);
        }

        private void PlaceChordFrame(ProGuitarNeck neck, float x, float y, float faceZ)
        {
            // Across the hand's frets (and any chord fret outside them), from the board to above the top string
            float minX = Mathf.Min(neck.FretToX(Mathf.Max(0f, neck.HandLow)), neck.FretToX(neck.HandHigh));
            float maxX = Mathf.Max(neck.FretToX(Mathf.Max(0f, neck.HandLow)), neck.FretToX(neck.HandHigh));
            foreach (var note in NoteRef.AllNotes)
            {
                if (note.Fret > 0)
                {
                    float a = neck.FretToX(note.Fret - 1), b = neck.FretToX(note.Fret);
                    minX = Mathf.Min(minX, Mathf.Min(a, b));
                    maxX = Mathf.Max(maxX, Mathf.Max(a, b));
                }
            }

            // Frame corners relative to this note
            float left = minX - x, right = maxX - x;
            float bottom = -y + 0.004f, top = neck.TopStringY - y + FRAME_PADDING;
            if (_repeatChord)
            {
                // Repeats of the same chord: a box a third as tall, so a new chord stands out
                top = bottom + (top - bottom) / 3f;
            }
            float w = right - left, h = top - bottom;
            float cx = (left + right) / 2f, cy = (bottom + top) / 2f;
            float thickness = _repeatChord ? FRAME_THICKNESS : FRAME_THICKNESS * 1.6f;

            _frame[0].localScale = new Vector3(w, thickness, thickness);
            _frame[0].localPosition = new Vector3(cx, top, 0f);
            _frame[1].localScale = new Vector3(w, thickness, thickness);
            _frame[1].localPosition = new Vector3(cx, bottom, 0f);
            _frame[2].localScale = new Vector3(thickness, h, thickness);
            _frame[2].localPosition = new Vector3(left, cy, 0f);
            _frame[3].localScale = new Vector3(thickness, h, thickness);
            _frame[3].localPosition = new Vector3(right, cy, 0f);

            _frameFill.localScale = new Vector3(w, h, 0.002f);
            _frameFill.localPosition = new Vector3(cx, cy, 0.01f);

            // The chord's name above its top-left corner
            _chordName.transform.localPosition = new Vector3(left + 0.1f, top + 0.08f, faceZ);

            PlaceChordNumbers(neck, x, bottom);
        }

        /// <summary>
        /// Numbers along the foot of a new chord's box: the chord's frets in gold, and the usual
        /// fret markers (3, 5, 7, 9, 12...) across the rest of the view, brighter inside the hand.
        /// </summary>
        private void PlaceChordNumbers(ProGuitarNeck neck, float x, float bottom)
        {
            int used = 0;
            // One Fret Number per Chord: just the chord's lowest fret, under that fret at the foot of the frame
            if (ProGuitarNeck.OneChordNumber)
            {
                int lowest = int.MaxValue;
                foreach (var note in NoteRef.AllNotes)
                {
                    if (note.Fret > 0 && !note.IsMuted) lowest = Mathf.Min(lowest, note.Fret);
                }
                if (!_repeatChord && _frame[0].gameObject.activeSelf && lowest != int.MaxValue)
                {
                    float textScale = Mathf.Clamp(neck.FretWidth / 0.33f, 0.6f, 1.4f) * 1.15f;
                    var number = _chordNumbers[used++];
                    number.gameObject.SetActive(true);
                    number.text = lowest.ToString();
                    var color = ChordNumberColor;
                    color.a *= Mathf.Max(0f, _fade);
                    number.color = color;
                    number.transform.localPosition = new Vector3(neck.NoteX(lowest) - x, bottom + 0.07f, -0.01f);
                    number.transform.localScale = Vector3.one * textScale;
                }
            }
            // Only while the box itself shows (it's hidden once the chord is played)
            else if (!_repeatChord && _frame[0].gameObject.activeSelf)
            {
                float textScale = Mathf.Clamp(neck.FretWidth / 0.33f, 0.6f, 1.4f);
                float halfWindow = ProGuitarNeck.WINDOW_WIDTH * 0.8f;
                for (int fret = 1; fret <= ProGuitarNeck.MAX_FRET && used < _chordNumbers.Length; fret++)
                {
                    float fx = neck.NoteX(fret);
                    if (Mathf.Abs(fx) > halfWindow)
                    {
                        continue;
                    }

                    bool played = false;
                    foreach (var note in NoteRef.AllNotes)
                    {
                        if (note.Fret == fret) played = true;
                    }
                    bool marker = System.Array.IndexOf(MarkerFrets, fret) >= 0;
                    if (!played && !marker)
                    {
                        continue;
                    }

                    bool inHand = fret > neck.HandLow + 0.5f && fret < neck.HandHigh + 0.5f;
                    var number = _chordNumbers[used++];
                    number.gameObject.SetActive(true);
                    number.text = fret.ToString();
                    var color = played ? ChordNumberColor : inHand ? HandMarkerColor : OtherMarkerColor;
                    color.a *= Mathf.Max(0f, _fade);
                    number.color = color;
                    number.transform.localPosition = new Vector3(fx - x, bottom + 0.06f, -0.01f);
                    number.transform.localScale = Vector3.one * textScale;
                }
            }

            for (int i = used; i < _chordNumbers.Length; i++)
            {
                _chordNumbers[i].gameObject.SetActive(false);
            }
        }

        private void UpdateColor()
        {
            if (!_built)
            {
                return;
            }

            var color = Player.Neck.StringColor(NoteRef.String);
            if (NoteRef.WasMissed)
            {
                color = MissColor;
            }
            _noteColor = color;

            if (NoteGroup != null && UsesGem)
            {
                var starPowerColor = IsStarPowerVisible ? Color.Lerp(color, Color.white, 0.55f) : color;
                NoteGroup.SetColorWithEmission(starPowerColor, color);
                NoteGroup.SetMetalColor(Player.GetMetalColor(IsStarPowerVisible));
            }

            ApplyColors();
        }

        private void ApplyColors()
        {
            if (!_built)
            {
                return;
            }

            if (_fallbackRenderer != null)
            {
                SetColor(_fallbackRenderer, _noteColor);
            }
            if (UsesOpenLine)
            {
                _openLine.WaitingGlow = 3f;
                _openLine.SetState(NoteRef.WasMissed ? SustainState.Missed : SustainState.Waiting, _noteColor);
            }

            if (_sustainLine != null)
            {
                // Lit like a held sustain while it waits (without the held wobble), not flat
                _sustainLine.WaitingGlow = 3f;
                _sustainLine.SetState(SustainState, _noteColor);
            }
            else
            {
                var sustainColor = _noteColor;
                sustainColor.a = SustainState == SustainState.Hitting ? 0.8f : 0.45f;
                SetColor(_sustainRenderer, sustainColor);
            }

            var slideColor = _noteColor;
            slideColor.a = SustainState == SustainState.Hitting ? 1f : 0.85f;
            SetColor(_slideRenderer, slideColor);
            SetColor(_slideEndRenderer, slideColor);

            if (HasHold)
            {
                bool held = NoteRef.WasHit;
                SetColor(_holdFillRenderer, new Color(0.15f, 0.7f, 0.8f, held ? 0.22f : 0.14f));
                foreach (var rail in _holdRailRenderers)
                {
                    var edge = HoldEdgeColor;
                    edge.a = held ? 1f : HoldEdgeColor.a;
                    SetColor(rail, edge);
                }
                int i = 0;
                foreach (var note in NoteRef.AllNotes)
                {
                    if (i >= _holdBarRenderers.Length) break;
                    if (_holdLines != null)
                    {
                        var line = _holdLines[i++];
                        line.WaitingGlow = 3f;
                        line.SetState(NoteRef.WasMissed ? SustainState.Missed
                            : held ? SustainState.Hitting : SustainState.Waiting, Player.Neck.StringColor(note.String));
                        continue;
                    }
                    var color = NoteRef.WasMissed ? MissColor : Player.Neck.StringColor(note.String);
                    color.a = held ? 1f : 0.8f;
                    SetColor(_holdBarRenderers[i++], color);
                }
            }

            var stemColor = _noteColor;
            stemColor.a = 0.45f;
            SetColor(_stemRenderer, stemColor);

            bool smallRepeats = SettingsManager.Settings?.RealGuitarRepeatOutlines?.Value ?? true;
            foreach (var frame in _frameRenderers)
            {
                SetColor(frame, _repeatChord ? (smallRepeats ? FrameColor : RepeatFrameColor) : FrameColor);
            }
            // Clear Chords: almost no tint inside a new chord's frame, so its gems stand out; Repeated Chords as
            // Outlines: a repeat is an empty frame
            bool clear = ProGuitarNeck.ClearChords;
            bool emptyRepeats = SettingsManager.Settings?.RealGuitarRepeatOutlines?.Value ?? true;
            var fill = _repeatChord ? RepeatFrameFillColor : FrameFillColor;
            if (_repeatChord && emptyRepeats) fill = RepeatBlueFill;
            else if (!_repeatChord && clear) fill.a = 0.05f;
            SetColor(_frameFillRenderer, fill);

            float alpha = Mathf.Max(0f, _fade);
            _number.alpha = alpha;
            _tag.alpha = alpha;
            _chordName.alpha = alpha;

            // Gems use the theme's own fade at the far end of the highway; scale them in as a fallback cue
            if (_gemHolder != null)
            {
                _gemHolder.gameObject.SetActive(alpha > 0.02f);
            }
        }

        private void SetColor(Renderer target, Color color)
        {
            color.a *= Mathf.Max(0f, _fade);
            _block.SetColor(ColorId, color);
            target.SetPropertyBlock(_block);
        }

        private void HideHead()
        {
            if (HasGems)
            {
                HideNotes();
            }
            if (_fallbackHead != null)
            {
                _fallbackHead.gameObject.SetActive(false);
            }
            if (_openLine != null)
            {
                _openLine.gameObject.SetActive(false);
            }
            _number.gameObject.SetActive(false);
            _tag.gameObject.SetActive(false);
            _stem.gameObject.SetActive(false);
            foreach (var side in _frame) side.gameObject.SetActive(false);
            _chordName.gameObject.SetActive(false);
            _frameFill.gameObject.SetActive(false);
            foreach (var number in _chordNumbers) number.gameObject.SetActive(false);
        }

        /// <summary>Heard (ahead of the engine scoring it): the note itself goes at once; a sustain's tail stays.</summary>
        public void ShowPlayed()
        {
            if (_built)
            {
                HideHead();
            }
        }

        public override void HitNote()
        {
            base.HitNote();

            if (NoteRef.IsSustain || HasHold)
            {
                // Keep the tail (or held chord shape) while it's held; the note itself is played
                if (_built)
                {
                    HideHead();
                }
            }
            else
            {
                ParentPool.Return(this);
            }
        }

        public override void MissNote()
        {
            base.MissNote();
            UpdateColor();
        }

        protected override void OnNoteStateChanged()
        {
            base.OnNoteStateChanged();
            UpdateColor();
        }

        public override void OnStarPowerUpdated()
        {
            base.OnStarPowerUpdated();
            if (_built && (!UsesGem || _repeatChord) && HasGems)
            {
                // The base class swaps in the star power gem; open strings show their bar instead
                HideNotes();
            }
            UpdateColor();
        }

        protected override void HideElement()
        {
            if (!_built)
            {
                return;
            }

            HideHead();
            _slide.gameObject.SetActive(false);
            _slideEnd.gameObject.SetActive(false);
            _holdFill.gameObject.SetActive(false);
            foreach (var rail in _holdRails) rail.gameObject.SetActive(false);
            foreach (var bar in _holdBars) bar.gameObject.SetActive(false);
            if (_holdLines != null)
            {
                foreach (var line in _holdLines) line.gameObject.SetActive(false);
            }
            if (_sustainLine != null) _sustainLine.gameObject.SetActive(false);
            else _sustain.gameObject.SetActive(false);
        }
    }
}
