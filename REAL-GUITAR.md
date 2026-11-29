# YARG Real Guitar

An unofficial mod of [YARG](https://github.com/YARC-Official/YARG) that lets you play YARG songs on a **real electric guitar or bass**, Rocksmith-style. You plug the guitar into the PC with a Rocksmith Real Tone Cable (or another USB guitar interface), and the game listens to what you actually play.

This is a personal fork. It isn't affiliated with or endorsed by the YARG team, Ubisoft or Rocksmith.

## What it does

- **Real Guitar instrument** (lead, rhythm and bass): a Rocksmith-style highway with strings, fret numbers, chord boxes, sustains, slides, hammer-ons and pull-offs.
- **Note detection from the cable**: the game listens to the guitar in low-latency (exclusive) mode and checks which strings and frets you played, chords included.
- **Charts from Guitar Pro tabs or feedpaks**: the Guitar Pro Linker app (in `YARG.Core/GuitarProLinker`) combines a Guitar Pro tab (.gp, .gpx, .gp5, .gp4, .gp3) or a [feedpak](https://github.com/got-feedBack/feedpak-spec) chart from feedBack with a Clone Hero / YARG song you already have. It lines the chart up with the song automatically and saves a Real Guitar chart in the song's folder.
- **Tab search**: the Linker can browse free tabs on GProTab.net, with ratings, and picks up downloaded tabs from your Downloads folder.
- **Neck view that follows your hand**: it pans to each new position as soon as the last notes have passed, and holds while a note is still ringing.
- **Built-in tuner**.
- **String colours**: pick each string's colour in Settings → Sound (Real Guitar String Colors).
- **Hear My Guitar** setting (off by default): plays your guitar through YARG's speakers if you aren't using an amp.
- The band's audio never mutes on a miss, so every part of the song keeps playing.

## Setting it up

1. Build YARG from this fork as usual (Unity 6000.3.5f2). YARG.Core is a submodule pointing at this fork's YARG.Core.
2. Plug in the guitar cable. Unplug it while Unity recompiles scripts.
3. Run `YARG.Core/run-guitar-pro-linker.ps1` to build the Guitar Pro Linker and create a desktop shortcut.
4. In the Linker, pick a song, drop a Guitar Pro tab or a .feedpak on it (or find a tab on GProTab), choose which track is Lead, Rhythm or Bass, and click **Create Real Guitar chart**.
5. In YARG, choose **Real Guitar** as your instrument. Songs with a chart show up under the "Real Guitar" filter.

Settings live under Settings → Sound → Input: Real Guitar Exclusive Mode, Hear My Guitar and Real Guitar Volume.

No songs, tabs or Rocksmith files are included in this repository.

## To-do

- [ ] **Miss sounds**: the quiet string "clunk" on a missed note still isn't audible in testing. Check whether it fires (the log says "Real guitar: miss sound … played") and whether sound effects reach the WASAPI exclusive output.
- [ ] **Pick timing**: hits log 20–180 ms "ahead". This is probably audio output latency, not the chart. Investigate and calibrate.
- [ ] **Wrong-chord detection**: tune it so wrong chords (wrong frets, all open strings) aren't counted as hits.
- [ ] **Guitar tones**: if Hear My Guitar is on, match an amp tone per song section from the song's guitar track. A prototype exists.
- [ ] **Synthesized parts**: for songs with no recording of a part, optionally have the game play it from the tab.

## License

YARG and YARG.Core are licensed under the GNU Lesser General Public License v3.0 (or later), and this fork keeps that license. See [LICENSE](LICENSE). All credit for YARG itself goes to the YARC team and contributors.
