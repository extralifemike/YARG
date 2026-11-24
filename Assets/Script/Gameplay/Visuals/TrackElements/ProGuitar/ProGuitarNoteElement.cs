using System.Collections.Generic;
using TMPro;
using UnityEngine;
using YARG.Core.Chart;
using YARG.Gameplay.Player;
using YARG.Themes;

namespace YARG.Gameplay.Visuals
{
    /// <summary>
    /// A pro guitar note: a themed five-fret gem in its string's lane and color, with the fret number on top
    /// ("X" for a muted note).
    /// </summary>
    /// <remarks>
    /// Created at runtime by <see cref="ProGuitarPlayer"/> from a copy of the five-fret note prefab, so the
    /// sustain line is handed over with <see cref="SetSustainLine"/> instead of being set in a prefab.
    /// </remarks>
    public sealed class ProGuitarNoteElement : NoteElement<ProGuitarNote, ProGuitarPlayer>
    {
        private enum NoteType
        {
            Strum = 0,
            HOPO  = 1,
            Tap   = 2,

            Count
        }

        // Font size and height above the gem for the fret number; tune here if it reads too big or small
        private const float FRET_TEXT_SIZE = 2.6f;
        private const float FRET_TEXT_HEIGHT = 0.12f;
        private static readonly Color FRET_TEXT_COLOR = Color.black;

        // The five-fret gems are sized for five lanes
        private const int GEM_DESIGN_LANES = 5;

        [SerializeField]
        private SustainLine _sustainLine;

        private TextMeshPro _fretText;

        protected override float RemovePointOffset => (float) NoteRef.TimeLength * Player.NoteSpeed;

        public void SetSustainLine(SustainLine sustainLine)
        {
            _sustainLine = sustainLine;
        }

        public override void SetThemeModels(
            Dictionary<ThemeNoteType, GameObject> models,
            Dictionary<ThemeNoteType, GameObject> starPowerModels)
        {
            CreateNoteGroupArrays((int) NoteType.Count);

            AssignNoteGroup(models, starPowerModels, (int) NoteType.Strum, ThemeNoteType.Normal);
            AssignNoteGroup(models, starPowerModels, (int) NoteType.HOPO,  ThemeNoteType.HOPO);
            AssignNoteGroup(models, starPowerModels, (int) NoteType.Tap,   ThemeNoteType.Tap);
        }

        protected override void InitializeElement()
        {
            base.InitializeElement();

            var noteGroups = IsStarPowerVisible ? StarPowerNoteGroups : NoteGroups;

            int lanes = Player.StringCount;
            int lane = Player.GetLane(NoteRef.String);
            transform.localPosition = new Vector3(GetElementX(lane, lanes), 0f, 0f);

            // Shrink the gems sideways so six lanes don't overlap
            var scale = transform.localScale;
            scale.x = Mathf.Min(1f, GEM_DESIGN_LANES / (float) lanes);
            transform.localScale = scale;

            NoteGroup = NoteRef.Type switch
            {
                ProGuitarNoteType.Hopo => noteGroups[(int) NoteType.HOPO],
                ProGuitarNoteType.Tap  => noteGroups[(int) NoteType.Tap],
                _                      => noteGroups[(int) NoteType.Strum],
            };

            NoteGroup.SetActive(true);
            NoteGroup.Initialize();

            ShowFretNumber();

            if (NoteRef.IsSustain && _sustainLine != null)
            {
                _sustainLine.gameObject.SetActive(true);
                _sustainLine.Initialize((float) NoteRef.TimeLength * Player.NoteSpeed);
            }

            UpdateColor();
        }

        private void ShowFretNumber()
        {
            if (_fretText == null)
            {
                var textObject = new GameObject("Fret Number");
                textObject.transform.SetParent(transform, false);

                _fretText = textObject.AddComponent<TextMeshPro>();
                _fretText.alignment = TextAlignmentOptions.Center;
                _fretText.fontStyle = FontStyles.Bold;
                _fretText.textWrappingMode = TextWrappingModes.NoWrap;
                _fretText.rectTransform.sizeDelta = new Vector2(1f, 0.5f);
            }

            // Lie flat on the highway, facing up, just above the gem
            var textTransform = _fretText.transform;
            textTransform.localPosition = new Vector3(0f, FRET_TEXT_HEIGHT, 0f);
            textTransform.localRotation = Quaternion.Euler(90f, 0f, 0f);

            // Undo the gem's sideways squash so digits keep their shape
            var parentScale = transform.localScale;
            textTransform.localScale = new Vector3(1f / Mathf.Max(parentScale.x, 0.01f), 1f, 1f);

            _fretText.fontSize = FRET_TEXT_SIZE;
            _fretText.color = FRET_TEXT_COLOR;
            _fretText.text = NoteRef.IsMuted ? "X" : NoteRef.Fret.ToString();
            _fretText.gameObject.SetActive(true);
        }

        public override void HitNote()
        {
            base.HitNote();

            if (_fretText != null)
            {
                _fretText.gameObject.SetActive(false);
            }

            if (NoteRef.IsSustain)
            {
                HideNotes();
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

        protected override void UpdateElement()
        {
            base.UpdateElement();

            if (NoteRef.IsSustain && _sustainLine != null)
            {
                _sustainLine.UpdateSustainLine();
            }
        }

        protected override void OnNoteStateChanged()
        {
            base.OnNoteStateChanged();
            UpdateColor();
        }

        public override void OnStarPowerUpdated()
        {
            base.OnStarPowerUpdated();
            UpdateColor();
        }

        private void UpdateColor()
        {
            var colorNoStarPower = Player.GetStringColor(NoteRef.String, false);
            var color = IsStarPowerVisible ? Player.GetStringColor(NoteRef.String, true) : colorNoStarPower;

            if (NoteRef.WasMissed)
            {
                color = Player.GetMissColor();
            }

            if (!NoteRef.WasHit && NoteGroup != null)
            {
                NoteGroup.SetColorWithEmission(color, colorNoStarPower);
                NoteGroup.SetMetalColor(Player.GetMetalColor(IsStarPowerVisible));
            }

            if (NoteRef.IsSustain && _sustainLine != null)
            {
                _sustainLine.SetState(SustainState, color);
            }
        }

        protected override void HideElement()
        {
            // The element exists before the theme gives it models, so the arrays may not be filled yet
            if (NoteGroups != null && StarPowerNoteGroups != null)
            {
                HideNotes();
            }

            if (_sustainLine != null)
            {
                _sustainLine.gameObject.SetActive(false);
            }

            if (_fretText != null)
            {
                _fretText.gameObject.SetActive(false);
            }
        }
    }
}
