# DJ Media Player Pro

A native Windows 10/11 player that mixes a pool of WAV, MP3 and FLAC files the way a DJ would:
every track blends into the next on the beat, with the tempo ramped over the last 30 seconds so the
two tracks meet at the same BPM, without changing pitch.

## What it does

| Feature | How |
|---|---|
| **Tempo and beat grid** | Spectral-flux onset detection, kick-weighted, autocorrelation tempo estimate, then a fine search that folds the onsets over one beat to find the exact BPM and beat phase. Downbeats from kick strength and chord changes. |
| **Key detection** | Chromagram correlated with Krumhansl-Kessler major/minor profiles, shown as key name and Camelot code (8A, 9B...). |
| **Song map (per-measure JSON)** | Every measure: start time, tempo, chord on each beat, main chord, energy, bass share and section. Sections (intro, verse, pre-chorus, chorus, bridge, breakdown, outro) with their length in measures, found by bar-by-bar self-similarity and labelled by repetition, loudness and position. |
| **Tempo ramp** | In the 30 s (configurable) before the next track comes in, the playing track is sped up or slowed down to the next track's BPM with a smooth S-curve. The next track is never stretched: it starts and stays at its own tempo. Tracks further apart than the max tempo change (12% by default) get a quick fade instead. |
| **Half / double time** | A song whose every other beat is only a hi-hat (hip-hop, R&B) is read at its real tempo, e.g. 82 rather than 164 BPM. Half- and double-time songs mix with each other without any ramp. Right-click a track to set its tempo to ÷2 or ×2 by hand (marked with \*); "Re-detect tempo" undoes that. |
| **Listens first** | Before playing along, each song is "listened to" once: the groove (accent on every 16th step, swing), where the band holds a chord or stops dead, and where the melody sings, note by note. It's stored in the song map as `feel` (`X` hit, `n` new notes, `x` drum accent, `-` held, `.` silent) and `melody` per measure, plus `groove`, `bassGroove` and `swing` per song. The band then plays *with* the song: harmony holds when the band holds and stops when it stops, keys and percussion ride the song's own accents, the lead answers the melody in its gaps (call and response) instead of playing over it, and a pickup run or tom fill leads into the one when the band comes back in. |
| **Music vs. play-along** | In Advanced view, a balance slider sets how much of the music and of the play-along band you hear. Both are at full level in the middle; double-click it to centre. |
| **Time-stretch without pitch shift** | Built-in WSOLA time-stretcher that reports which source sample is playing at every output sample, so tracks stay phase-locked while their tempo moves. |
| **Beat-aligned blends** | The next track drops in on a downbeat; a phase-locked loop keeps it within a fraction of a millisecond of the playing track. Bass is swapped half way like on a DJ mixer. |
| **Structure-aware mix points** | Blends play the outgoing track's outro under the incoming track's intro, so the new verse/drop lands exactly when the old track ends. |
| **Harmonic mixing** | Tracks in the same or neighbouring Camelot keys get long "mashup" blends; clashing keys get short blends with the incoming melody held back. "Order harmonically" sorts the queue by key, tempo and energy. |
| **Advanced view** | Live scrolling waveforms per deck (low / mid / high bands in different colours), beat grid with bar numbers, song sections along the top, whole-track overview, the cued next track, the remix layer, and a mixer showing faders, EQ, master BPM, beat-sync error and the current chord. |
| **SF2 play-along band** | Instruments from any General MIDI SoundFont play along on the beat and in key: sustained harmony (voice-led chords), arpeggios, an improvised lead that composes two-bar phrases from the coming chords, optional bass, and percussion (shaker, tambourine, crashes on new sections, tom fills into choruses). It follows whichever track leads the mix, including tempo ramps, and stays out of intros/outros where tracks are blended. Choose instruments, levels, improvisation, intensity and humanize in the advanced view; a keyboard shows what's playing. |
| **"Catch the one"** | Songs that end on a final downbeat with a held, ringing chord are detected. The DJ keeps counting 2-3-4 through the ring and drops the next song exactly on the next downbeat; with compatible keys the chord rings on under it, otherwise it is cut quickly. |
| **Smart shuffle / Loop set** | Smart shuffle picks each next song live: the unplayed one with the smoothest transition from the current song (key, tempo, energy), with a little variety. Loop set blends from the last song back into the first (or starts a new shuffle round) instead of stopping. |
| **Remix layers** | Optional: 8-bar loops from the chorus of other tracks in compatible keys are layered (bass removed, beat-locked) over the verses/bridges of the playing track. |

Analysis results are cached as readable JSON in `%LocalAppData%\DjMixPro\analysis\<song>.<id>.json`.

## Why this stack

C# / .NET 8 with WPF and NAudio: native on Windows 10/11, no extra runtime when published self-contained,
WASAPI audio output with low latency, and MP3/FLAC decoding through Windows Media Foundation (built into Windows).
The time-stretcher is written in-house instead of wrapping SoundTouch because exact beat-locking needs to know
the source position of every output sample, which black-box stretchers hide behind internal latency.

## Projects

- `src/DjMixPro.Core` - analysis, time-stretching, mixing engine (portable .NET 8 library)
- `src/DjMixPro.App` - the Windows app (WPF)
- `src/DjMixPro.Cli` - `djmix` command line: `analyze <folder>`, `render <folder> <out.wav> [--remix] [--playalong <file.sf2>]`, `demo <folder>`
- `tests/DjMixPro.Tests` - tests on synthetic tracks with known tempo, key and song form

## Build

Download the `DjMixPro-win-x64` artifact from the latest **Build** run in GitHub Actions, unzip, run `DjMixPro.exe`.

Or build yourself with the .NET 8 SDK on Windows:

```
dotnet test
dotnet publish src/DjMixPro.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

## Using it

1. **Add folder…** (or drag files/folders onto the window). Tracks are analysed in the background.
2. Optionally **Order harmonically**.
3. **Start mix**. Double-click a track to start from it. **Mix now** blends into the next track from the next bar; **Skip** cuts.
4. Settings: tempo-ramp length, max tempo change, blend length, remix layers.

## Known limits

- Tempo is assumed constant within a track (true for most electronic and pop music); the song map stores a BPM per measure so variable tempo maps can be added.
- Section labels are heuristic. They are reliable for clearly structured songs, less so for through-composed music.
- MP3/FLAC decoding uses Windows Media Foundation, so the command line tool decodes only WAV on Linux/macOS.

## Soundfont

The play-along needs a General MIDI `.sf2` soundfont, for example GeneralUser GS by S. Christian Collins.
Click **Soundfont…** and pick the `.sf2`, or the `.zip` exactly as downloaded: the app extracts the soundfont
to `%LocalAppData%\DjMixPro\soundfonts` and remembers it. On first start it also looks for `GeneralUser*`
in your Downloads, Music and Documents folders. The soundfont is not included in this repository.
