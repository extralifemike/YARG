# YARG Real Guitar

An unofficial mod of [YARG](https://github.com/YARC-Official/YARG) that lets you play YARG songs on a **real electric guitar or bass**. You plug the guitar into the PC with a Real Tone Cable (or another USB guitar interface), and the game listens to what you actually play.

This is a personal fork. It isn't affiliated with or endorsed by the YARG team.

## What it does

- **Real Guitar instrument** (lead, rhythm and bass): a highway with strings, fret numbers, chord boxes, sustains, slides, hammer-ons and pull-offs.
- **Note detection from the cable**: the game listens to the guitar in low-latency (exclusive) mode and checks which strings and frets you played, chords included.
- **Any audio interface**: besides the Real Tone Cable, Settings → Sound → Guitar Input can use any Windows input, or an ASIO input channel for the lowest delay. ASIO works whether or not YARG's own sound output is set to ASIO.
- **Charts from Guitar Pro tabs or other charts**: the Guitar Pro Linker app (in `YARG.Core/GuitarProLinker`) combines a Guitar Pro tab (.gp, .gpx, .gp5, .gp4, .gp3) or another chart with a Clone Hero / YARG song you already have. It lines the chart up with the song automatically and saves a Real Guitar chart in the song's folder.
- **Finding charts**: the Linker's Guitar Pro section browses free tabs on GProTab.net, with ratings, and picks up downloaded tabs from your Downloads folder. Its Other Charts section opens [FeedForge](https://feedforge.org/) in your browser (with a search for the song you picked), and a chart you download there opens in the Linker by itself.
- **Single-file songs**: songs stored as one file, Clone Hero .sng files and Rock Band CON packages, work too. They're never unpacked or changed; their Real Guitar charts go in a companion folder beside the file (`Song.sng.realguitar`, or `Pack.realguitar\<song>` for each song in a CON).
- **More than one chart per song**: every chart you make for a song is kept, and the Linker's **Linked chart** choice (under Create) picks which one YARG uses.
- **Filters**: in YARG and in the Linker, show only songs with a Guitar Pro chart, an other chart, or no chart.
- **Neck view that follows your hand**: it pans to each new position as soon as the last notes have passed, and holds while a note is still ringing.
- **Easier-to-read highway** (Settings → Sound → Real Guitar Highway, each on by default so you can compare): a Rocksmith-style camera that sits off to the side and zooms in on the frets in use, chords as a thin frame with gems only on the played frets and open strings as thin lines, strike-line targets for the next chord only, repeated chords as short blue boxes with a white outline, a glowing hand-position lane, and one fret number per chord.
- **Built-in tuner**.
- **String colours**: pick each string's colour in Settings → Sound (Real Guitar String Colors).
- **Hear My Guitar** setting (off by default): plays your guitar through YARG's speakers if you aren't using an amp.
- The band's audio never mutes on a miss, so every part of the song keeps playing.

## Screenshots

**Guitar Input**: pick the Real Tone Cable, any Windows input, or an ASIO input.

![Guitar Input setting](Images/real-guitar/guitar-input.png)

**String colours**: a colour picker for each string.

![Real Guitar string colours](Images/real-guitar/string-colors.png)

**Sound settings**: volume controls, with SFX Volume also setting the miss sound's level.

![Sound settings](Images/real-guitar/sound-settings.png)

## Setting it up

1. Build YARG from this fork as usual (Unity 6000.3.5f2). YARG.Core is a submodule pointing at this fork's YARG.Core.
2. Plug in the guitar cable. Unplug it while Unity recompiles scripts.
3. Run `YARG.Core/run-guitar-pro-linker.ps1` to build the Guitar Pro Linker and create a desktop shortcut.
4. In the Linker, pick a song, drop a Guitar Pro tab or another chart on it (or find one with **Find tabs** or **Find charts**), choose which track is Lead, Rhythm or Bass, and click **Create Real Guitar chart**.
5. In YARG, choose **Real Guitar** as your instrument. The "Real Guitar" filter shows songs with a Guitar Pro chart, an other chart, or none.

Settings live under Settings → Sound → Input: Guitar Input (with Rescan Guitar Inputs), Real Guitar Exclusive Mode, Hear My Guitar and Real Guitar Volume. If your interface isn't heard, send the Player.log: it lists every input found and exactly what happened when the chosen one was opened.

No songs, tabs or charts are included in this repository.

## To-do

- [ ] **ASIO testing**: ASIO guitar input is untested on real hardware; check testers' logs.
- [ ] **Pick timing**: hits log 20–180 ms "ahead". This is probably audio output latency, not the chart. Investigate and calibrate.
- [ ] **Wrong-chord detection**: tune it so wrong chords (wrong frets, all open strings) aren't counted as hits.
- [ ] **Guitar tones**: if Hear My Guitar is on, match an amp tone per song section from the song's guitar track. A prototype exists.
- [ ] **Synthesized parts**: for songs with no recording of a part, optionally have the game play it from the tab.

## License

YARG and YARG.Core are licensed under the GNU Lesser General Public License v3.0 (or later), and this fork keeps that license. See [LICENSE](LICENSE). All credit for YARG itself goes to the YARC team and contributors.
