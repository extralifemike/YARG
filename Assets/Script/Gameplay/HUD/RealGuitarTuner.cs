#nullable enable
using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;
using YARG.Core.Input;
using YARG.Core.Logging;
using YARG.Menu.Navigation;
using YARG.Gameplay.Player;

namespace YARG.Gameplay.HUD
{
    /// <summary>
    /// A tuner shown before a Real Guitar / Real Bass song starts: the first song after YARG opens, and whenever a
    /// song is in a different tuning from the one last tuned to. Each listening player gets a panel; the song is
    /// held until every string of every player is in tune (or the tuner is skipped), then starts by itself.
    /// It also proves the guitar is being heard before the song starts.
    /// </summary>
    public sealed class RealGuitarTuner : MonoBehaviour
    {
        /// <summary>Close enough to call a string in tune, in cents.</summary>
        private const double IN_TUNE_CENTS = 4;
        /// <summary>How long a string has to stay in tune to count.</summary>
        private const float HOLD_IN_TUNE = 0.35f;
        /// <summary>Pause after everything is in tune, so "all in tune" can be read, before the song starts.</summary>
        private const float START_DELAY = 0.8f;
        /// <summary>Input below this (dBFS) counts as silence for the "hearing your guitar" light.</summary>
        private const double HEARD_DB = -50;

        // The tuning each input was last tuned to (for this run of YARG), so the tuner only comes back when the
        // tuning changes
        private static readonly Dictionary<string, string> LastTuned = new();

        private static readonly string[] NoteNames = { "C", "Db", "D", "Eb", "E", "F", "Gb", "G", "Ab", "A", "Bb", "B" };

        // The player's chosen string colors (Settings › Real Guitar String Colors)
        private static Color[] StringColors
        {
            get
            {
                var colors = new Color[6];
                for (int i = 0; i < colors.Length; i++)
                {
                    colors[i] = YARG.Settings.SettingsManager.SettingContainer.GetRealGuitarStringColor(i);
                }
                return colors;
            }
        }

        private static readonly Color Background = new(0.027f, 0.04f, 0.07f, 0.96f);
        private static readonly Color Muted = new(0.5f, 0.54f, 0.64f, 1f);
        private static readonly Color Good = new(0.25f, 0.75f, 0.37f, 1f);
        private static readonly Color Bad = new(0.91f, 0.25f, 0.29f, 1f);
        private static readonly Color Needle = new(0.31f, 0.85f, 1f, 1f);

        private sealed class Panel
        {
            public ProGuitarPlayer Player = null!;
            /// <summary>Null when the guitar's input couldn't be opened: the panel then says so instead of tuning.</summary>
            public RealGuitarListener? Listener => Player.Listener;
            /// <summary>The listener tuning was started on (the input can be picked up again as a new one).</summary>
            public RealGuitarListener? TuningOn;
            public string Key = string.Empty;
            public double[] Targets = Array.Empty<double>();
            public bool[] Done = Array.Empty<bool>();
            public int Current;
            public float InTuneFor;
            public double ShownCents = double.NaN;
            public bool Heard;

            public Image Dot = null!;
            public TextMeshProUGUI InputText = null!;
            public Image[] Boxes = Array.Empty<Image>();
            public Image[] BoxStripes = Array.Empty<Image>();
            public TextMeshProUGUI[] BoxStatus = Array.Empty<TextMeshProUGUI>();
            public TextMeshProUGUI Prompt = null!;
            public TextMeshProUGUI BigNote = null!;
            public TextMeshProUGUI CentsText = null!;
            public RectTransform NeedleRect = null!;
            public Image NeedleImage = null!;
            public TextMeshProUGUI Footer = null!;

            public bool AllDone
            {
                get
                {
                    if (Listener == null) return false;
                    foreach (bool done in Done) if (!done) return false;
                    return true;
                }
            }
        }

        /// <summary>The tuner on screen, if any (the pause button skips it instead of pausing).</summary>
        public static RealGuitarTuner? Active { get; private set; }

        private readonly List<Panel> _panels = new();
        private GameManager _gameManager = null!;
        private float _allDoneFor = -1f;
        private bool _finished;

        // ------------------------------------------------------------------------------------------------
        // Starting

        /// <summary>
        /// Holds the song and shows the tuner if any listening player needs it. Call once the song has started.
        /// </summary>
        public static void ShowIfNeeded(GameManager gameManager, IEnumerable<BasePlayer> players)
        {
            var needed = new List<ProGuitarPlayer>();
            foreach (var player in players)
            {
                if (player is not ProGuitarPlayer guitar || !guitar.WantsListening)
                {
                    continue;
                }

                // No input: always shown, so the song doesn't start with the guitar unheard
                if (guitar.Listener == null)
                {
                    needed.Add(guitar);
                    continue;
                }

                string key = TuningKey(guitar.GetTuningTargets());
                if (LastTuned.TryGetValue(guitar.InputName, out var last) && last == key)
                {
                    continue;
                }
                needed.Add(guitar);
            }

            if (needed.Count == 0)
            {
                return;
            }

            var host = new GameObject("Real Guitar Tuner");
            var tuner = host.AddComponent<RealGuitarTuner>();
            tuner.Begin(gameManager, needed);
        }

        private void Begin(GameManager gameManager, List<ProGuitarPlayer> players)
        {
            _gameManager = gameManager;
            _gameManager.OverridePause();
            Active = this;

            // Controller and keyboard: confirm skips the tuner, back leaves the song
            Navigator.Instance.PushSchemeImmediate(new NavigationScheme(new()
            {
                new NavigationScheme.Entry(MenuAction.Green, "Menu.Common.Confirm", () => Finish(skipped: true)),
                new NavigationScheme.Entry(MenuAction.Red, "Menu.Common.Back", QuitSong),
            }, false));
            YargLogger.LogFormatInfo("Real guitar: tuning before the song ({0} player(s))", players.Count);

            EnsureEventSystem();
            var canvas = BuildCanvas();
            var row = Row(canvas, "Players", 40f, TextAnchor.MiddleCenter);
            Stretch(row, 60f);

            foreach (var player in players)
            {
                var targets = player.GetTuningTargets();
                var panel = new Panel
                {
                    Player = player,
                    Key = TuningKey(targets),
                    Targets = targets,
                    Done = new bool[targets.Length],
                };
                BuildPanel(row, panel, player);
                _panels.Add(panel);
                if (panel.Listener != null)
                {
                    Select(panel, 0);
                }
                else
                {
                    ShowMissingInput(panel);
                }
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Every frame (unscaled: the game is paused)

        private void Update()
        {
            if (_finished)
            {
                return;
            }

            var keyboard = Keyboard.current;
            if (keyboard != null && (keyboard.enterKey.wasPressedThisFrame || keyboard.spaceKey.wasPressedThisFrame))
            {
                Finish(skipped: true);
                return;
            }

            float dt = Time.unscaledDeltaTime;
            foreach (var panel in _panels)
            {
                UpdatePanel(panel, dt);
            }

            bool allDone = true;
            foreach (var panel in _panels)
            {
                if (!panel.AllDone) allDone = false;
            }

            if (allDone)
            {
                if (_allDoneFor < 0f) _allDoneFor = 0f;
                _allDoneFor += dt;
                if (_allDoneFor >= START_DELAY)
                {
                    Finish(skipped: false);
                }
            }
        }

        /// <summary>The pause button while tuning: skip the tuner (the song can't be paused before it starts).</summary>
        public void OnPausePressed() => Finish(skipped: true);

        private void QuitSong()
        {
            Finish(skipped: true, quitting: true);
            _gameManager.ForceQuitSong();
        }

        private void UpdatePanel(Panel panel, float dt)
        {
            // The input can come back (plugged in again, or freed by another program)
            panel.Player.RefreshInput();
            var listener = panel.Listener;
            if (listener != null && listener.Opening)
            {
                panel.InputText.text = "Opening your guitar input...";
                panel.NeedleImage.enabled = false;
                return;
            }
            if (listener == null || listener.InputFailed)
            {
                if (panel.Heard || panel.TuningOn != null)
                {
                    panel.Heard = false;
                    panel.TuningOn = null;
                    panel.Dot.color = Bad;
                }
                panel.InputText.text = listener == null ? "Can't open your guitar's input" : "Lost your guitar's input";
                panel.Prompt.text = "Plug your guitar in, check Settings > Sound > Guitar Input, and close any other program using it, then restart the song";
                panel.Prompt.textWrappingMode = TextWrappingModes.Normal;
                panel.NeedleImage.enabled = false;
                return;
            }

            if (panel.TuningOn != listener)
            {
                // A new (or recovered) input: start tuning on it
                panel.Prompt.textWrappingMode = TextWrappingModes.NoWrap;
                panel.InputText.text = "No sound from your guitar yet";
                Select(panel, panel.AllDone ? 0 : panel.Current);
            }

            if (!panel.Heard && listener.LevelDb > HEARD_DB)
            {
                panel.Heard = true;
                panel.Dot.color = Good;
                panel.InputText.text = "Hearing your guitar";
            }

            if (panel.AllDone)
            {
                panel.NeedleImage.enabled = false;
                return;
            }

            double target = panel.Targets[panel.Current];
            double heard = listener.TunerMidi;
            if (double.IsNaN(heard))
            {
                // Hold the last reading briefly so the needle doesn't flicker between picks
                panel.InTuneFor = 0f;
                return;
            }

            double cents = (heard - target) * 100.0;
            panel.ShownCents = double.IsNaN(panel.ShownCents) ? cents : panel.ShownCents + (cents - panel.ShownCents) * 0.35;
            double shown = Math.Clamp(panel.ShownCents, -50, 50);

            bool inTune = Math.Abs(panel.ShownCents) <= IN_TUNE_CENTS;
            panel.NeedleImage.enabled = true;
            panel.NeedleImage.color = inTune ? Good : Needle;
            var parent = (RectTransform) panel.NeedleRect.parent;
            float width = parent.rect.width;
            panel.NeedleRect.anchoredPosition = new Vector2((float) (shown / 50.0) * width / 2f, 0f);

            int rounded = (int) Math.Round(panel.ShownCents);
            panel.CentsText.text = inTune ? "<color=#3FBF5F>In tune</color>"
                : rounded < 0 ? $"{-rounded} cents flat, tighten" : $"{rounded} cents sharp, loosen";

            if (inTune)
            {
                panel.InTuneFor += dt;
                if (panel.InTuneFor >= HOLD_IN_TUNE)
                {
                    panel.Done[panel.Current] = true;
                    int next = Array.IndexOf(panel.Done, false);
                    if (next >= 0)
                    {
                        Select(panel, next);
                    }
                    else
                    {
                        panel.Footer.text = "All strings in tune: starting the song";
                        RefreshBoxes(panel);
                    }
                }
            }
            else
            {
                panel.InTuneFor = 0f;
            }
        }

        private static void ShowMissingInput(Panel panel)
        {
            panel.InputText.text = "Can't open your guitar's input";
            panel.BigNote.text = "-";
            panel.Prompt.text = "Plug your guitar in, check Settings > Sound > Guitar Input, and close any other program using it, then restart the song";
            panel.Prompt.textWrappingMode = TextWrappingModes.Normal;
            panel.Footer.text = "Press Enter to play without your guitar being heard";
            panel.NeedleImage.enabled = false;
            for (int i = 0; i < panel.Boxes.Length; i++)
            {
                panel.BoxStatus[i].text = " ";
                var stripe = StringColors[i % StringColors.Length];
                stripe.a = 0.25f;
                panel.BoxStripes[i].color = stripe;
            }
        }

        private void Select(Panel panel, int stringIndex)
        {
            if (panel.Listener == null)
            {
                return;
            }

            panel.Current = stringIndex;
            panel.InTuneFor = 0f;
            panel.ShownCents = double.NaN;
            panel.NeedleImage.enabled = false;
            panel.CentsText.text = " ";
            panel.Listener.StartTuning(panel.Targets[stringIndex]);
            panel.TuningOn = panel.Listener;
            panel.BigNote.text = NoteName(panel.Targets[stringIndex]);

            int count = panel.Targets.Length;
            panel.Prompt.text = stringIndex == 0 ? "Play the low string, open"
                : stringIndex == count - 1 ? "Play the high string, open"
                : $"Play string {count - stringIndex}, open";
            RefreshBoxes(panel);
        }

        private void RefreshBoxes(Panel panel)
        {
            for (int i = 0; i < panel.Boxes.Length; i++)
            {
                bool current = i == panel.Current && !panel.AllDone;
                panel.Boxes[i].color = current ? new Color(0.07f, 0.1f, 0.17f, 1f) : new Color(0.045f, 0.063f, 0.106f, 1f);
                var outline = panel.Boxes[i].GetComponent<Outline>();
                outline.effectColor = current ? StringColors[i % StringColors.Length] : new Color(0.11f, 0.14f, 0.2f, 1f);
                var stripe = StringColors[i % StringColors.Length];
                stripe.a = panel.Done[i] || current ? 1f : 0.4f;
                panel.BoxStripes[i].color = stripe;
                panel.BoxStatus[i].text = panel.Done[i] ? "In tune" : current ? "Now" : " ";
                panel.BoxStatus[i].color = panel.Done[i] ? Good : Muted;
            }
        }

        private void Finish(bool skipped, bool quitting = false)
        {
            if (_finished)
            {
                return;
            }
            _finished = true;
            if (Active == this)
            {
                Active = null;
            }
            Navigator.Instance.PopScheme();

            foreach (var panel in _panels)
            {
                panel.Listener?.StopTuning();
                panel.Player.OnTuningFinished();
                // A skipped tuner comes back next song; a finished one only when the tuning changes
                if (!skipped && panel.Listener != null)
                {
                    LastTuned[panel.Player.InputName] = panel.Key;
                }
            }

            YargLogger.LogInfo(quitting ? "Real guitar: left the song from the tuner"
                : skipped ? "Real guitar: tuner skipped" : "Real guitar: in tune, starting the song");
            if (!quitting)
            {
                _gameManager.OverrideResume();
            }
            Destroy(gameObject);
        }

        private void OnDestroy()
        {
            if (Active == this)
            {
                Active = null;
                Navigator.Instance?.PopScheme();
            }
            if (!_finished && _gameManager != null)
            {
                // Leaving the song while tuning
                foreach (var panel in _panels)
                {
                    panel.Listener?.StopTuning();
                }
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Tuning names

        public static string TuningKey(double[] targets)
        {
            var parts = new string[targets.Length];
            for (int i = 0; i < targets.Length; i++)
            {
                parts[i] = Math.Round(targets[i] * 100).ToString();
            }
            return string.Join(",", parts);
        }

        private static string NoteName(double midi)
        {
            int note = (int) Math.Round(midi);
            return NoteNames[((note % 12) + 12) % 12];
        }

        /// <summary>"E standard", "Eb standard", "Drop D", or the notes, low to high.</summary>
        public static string TuningName(double[] targets, double[] standard)
        {
            int count = targets.Length;
            var offsets = new int[count];
            for (int i = 0; i < count; i++)
            {
                offsets[i] = (int) Math.Round(targets[i]) - (int) Math.Round(standard[i]);
            }

            bool allSame = true;
            for (int i = 1; i < count; i++) if (offsets[i] != offsets[0]) allSame = false;
            if (allSame)
            {
                return NoteName(standard[0] + offsets[0]) + " standard";
            }

            bool drop = offsets[0] == offsets[1] - 2;
            for (int i = 2; i < count; i++) if (offsets[i] != offsets[1]) drop = false;
            if (drop)
            {
                return "Drop " + NoteName(targets[0]);
            }

            var names = new string[count];
            for (int i = 0; i < count; i++) names[i] = NoteName(targets[i]);
            return string.Join(" ", names);
        }

        // ------------------------------------------------------------------------------------------------
        // Building the screen

        private static void EnsureEventSystem()
        {
            if (EventSystem.current != null)
            {
                return;
            }
            var go = new GameObject("Real Guitar Tuner Events");
            go.AddComponent<EventSystem>();
            go.AddComponent<InputSystemUIInputModule>();
        }

        private RectTransform BuildCanvas()
        {
            var canvas = gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 500;
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();

            // Dim the paused game behind
            var dim = NewChild((RectTransform) transform, "Dim");
            Stretch(dim, 0f);
            dim.gameObject.AddComponent<Image>().color = new Color(0f, 0f, 0f, 0.6f);
            return (RectTransform) transform;
        }

        private void BuildPanel(RectTransform parent, Panel panel, ProGuitarPlayer player)
        {
            var root = NewChild(parent, "Tuner Panel");
            root.gameObject.AddComponent<Image>().color = Background;
            var layout = root.gameObject.AddComponent<VerticalLayoutGroup>();
            layout.padding = new RectOffset(36, 36, 30, 30);
            layout.spacing = 14f;
            layout.childForceExpandHeight = false;
            layout.childControlHeight = true;
            layout.childControlWidth = true;
            var fit = root.gameObject.AddComponent<LayoutElement>();
            fit.preferredWidth = 760f;

            // Header: tuning on the left, input light on the right
            var header = Row(root, "Header", 10f, TextAnchor.MiddleLeft);
            var titleColumn = NewChild(header, "Title");
            var titleLayout = titleColumn.gameObject.AddComponent<VerticalLayoutGroup>();
            titleLayout.childControlHeight = true;
            titleLayout.childControlWidth = true;
            titleColumn.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
            Label(titleColumn, $"{player.Player.Profile.Name}: this song is in", 20f, Muted);
            Label(titleColumn, player.TuningName, 40f, Color.white);

            var status = Row(header, "Input", 10f, TextAnchor.MiddleRight);
            var dot = NewChild(status, "Light");
            panel.Dot = dot.gameObject.AddComponent<Image>();
            panel.Dot.color = Bad;
            var dotSize = dot.gameObject.AddComponent<LayoutElement>();
            dotSize.preferredWidth = 16f;
            dotSize.preferredHeight = 16f;
            panel.InputText = Label(status, "No sound from your guitar yet", 20f, Color.white);

            // One box per string, low to high
            var strings = Row(root, "Strings", 10f, TextAnchor.MiddleCenter);
            int count = panel.Targets.Length;
            panel.Boxes = new Image[count];
            panel.BoxStripes = new Image[count];
            panel.BoxStatus = new TextMeshProUGUI[count];
            for (int i = 0; i < count; i++)
            {
                int index = i;
                var box = NewChild(strings, $"String {i + 1}");
                var image = box.gameObject.AddComponent<Image>();
                box.gameObject.AddComponent<Outline>().effectDistance = new Vector2(2f, -2f);
                var boxLayout = box.gameObject.AddComponent<VerticalLayoutGroup>();
                boxLayout.padding = new RectOffset(10, 10, 10, 10);
                boxLayout.spacing = 4f;
                boxLayout.childControlHeight = true;
                boxLayout.childControlWidth = true;
                var boxSize = box.gameObject.AddComponent<LayoutElement>();
                boxSize.flexibleWidth = 1f;
                boxSize.preferredHeight = 96f;

                var stripe = NewChild(box, "Stripe");
                panel.BoxStripes[i] = stripe.gameObject.AddComponent<Image>();
                stripe.gameObject.AddComponent<LayoutElement>().preferredHeight = 6f;
                var name = Label(box, NoteName(panel.Targets[i]), 28f, Color.white);
                name.alignment = TextAlignmentOptions.Center;
                panel.BoxStatus[i] = Label(box, " ", 16f, Muted);
                panel.BoxStatus[i].alignment = TextAlignmentOptions.Center;

                var button = box.gameObject.AddComponent<Button>();
                button.targetGraphic = image;
                button.onClick.AddListener(() => Select(panel, index));
                panel.Boxes[i] = image;
            }

            panel.Prompt = Label(root, " ", 22f, Muted);
            panel.Prompt.alignment = TextAlignmentOptions.Center;
            panel.BigNote = Label(root, " ", 96f, Color.white);
            panel.BigNote.alignment = TextAlignmentOptions.Center;
            panel.CentsText = Label(root, " ", 24f, Color.white);
            panel.CentsText.alignment = TextAlignmentOptions.Center;
            panel.CentsText.richText = true;

            // Meter: red-yellow-green-yellow-red, a centre mark, and the needle
            var meter = NewChild(root, "Meter");
            meter.gameObject.AddComponent<LayoutElement>().preferredHeight = 60f;
            var bar = NewChild(meter, "Bar");
            bar.anchorMin = new Vector2(0f, 0.5f);
            bar.anchorMax = new Vector2(1f, 0.5f);
            bar.sizeDelta = new Vector2(0f, 10f);
            var barLayout = bar.gameObject.AddComponent<HorizontalLayoutGroup>();
            barLayout.childControlWidth = true;
            barLayout.childControlHeight = true;
            barLayout.childForceExpandWidth = false;
            foreach (var (color, weight) in new[]
                { (Bad, 30f), (StringColors[1], 15f), (Good, 10f), (StringColors[1], 15f), (Bad, 30f) })
            {
                var segment = NewChild(bar, "Segment");
                var tint = color;
                tint.a = 0.55f;
                segment.gameObject.AddComponent<Image>().color = tint;
                segment.gameObject.AddComponent<LayoutElement>().flexibleWidth = weight;
            }
            var centre = NewChild(meter, "Centre");
            centre.anchorMin = centre.anchorMax = new Vector2(0.5f, 0.5f);
            centre.sizeDelta = new Vector2(3f, 48f);
            centre.gameObject.AddComponent<Image>().color = new Color(1f, 1f, 1f, 0.6f);
            var needle = NewChild(meter, "Needle");
            needle.anchorMin = needle.anchorMax = new Vector2(0.5f, 0.5f);
            needle.sizeDelta = new Vector2(6f, 60f);
            panel.NeedleRect = needle;
            panel.NeedleImage = needle.gameObject.AddComponent<Image>();
            panel.NeedleImage.color = Needle;
            panel.NeedleImage.enabled = false;
            var flat = Label(meter, "flat", 16f, Muted);
            flat.rectTransform.anchorMin = flat.rectTransform.anchorMax = new Vector2(0f, 0f);
            flat.rectTransform.pivot = new Vector2(0f, 0f);
            flat.rectTransform.anchoredPosition = Vector2.zero;
            var sharp = Label(meter, "sharp", 16f, Muted);
            sharp.rectTransform.anchorMin = sharp.rectTransform.anchorMax = new Vector2(1f, 0f);
            sharp.rectTransform.pivot = new Vector2(1f, 0f);
            sharp.rectTransform.anchoredPosition = Vector2.zero;
            sharp.alignment = TextAlignmentOptions.Right;

            // Footer: skip, and what happens next
            var footer = Row(root, "Footer", 16f, TextAnchor.MiddleLeft);
            var skip = NewChild(footer, "Skip");
            var skipImage = skip.gameObject.AddComponent<Image>();
            skipImage.color = new Color(0.12f, 0.15f, 0.22f, 1f);
            var skipSize = skip.gameObject.AddComponent<LayoutElement>();
            skipSize.preferredWidth = 200f;
            skipSize.preferredHeight = 48f;
            var skipText = Label(skip, "Skip tuning", 20f, Color.white);
            skipText.alignment = TextAlignmentOptions.Center;
            Stretch(skipText.rectTransform, 0f);
            var skipButton = skip.gameObject.AddComponent<Button>();
            skipButton.targetGraphic = skipImage;
            skipButton.onClick.AddListener(() => Finish(skipped: true));
            panel.Footer = Label(footer, "The song starts once every string is in tune (confirm skips, back leaves)", 18f, Muted);
            panel.Footer.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
        }

        // ------------------------------------------------------------------------------------------------
        // Small helpers

        private static RectTransform NewChild(RectTransform parent, string name)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            var rect = (RectTransform) go.transform;
            rect.SetParent(parent, false);
            return rect;
        }

        private static RectTransform Row(RectTransform parent, string name, float spacing, TextAnchor alignment)
        {
            var row = NewChild(parent, name);
            var layout = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = spacing;
            layout.childAlignment = alignment;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = false;
            return row;
        }

        private static void Stretch(RectTransform rect, float inset)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(inset, inset);
            rect.offsetMax = new Vector2(-inset, -inset);
        }

        private static TextMeshProUGUI Label(RectTransform parent, string text, float size, Color color)
        {
            var rect = NewChild(parent, "Text");
            var label = rect.gameObject.AddComponent<TextMeshProUGUI>();
            label.text = text;
            label.fontSize = size;
            label.color = color;
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.raycastTarget = false;
            return label;
        }
    }
}
