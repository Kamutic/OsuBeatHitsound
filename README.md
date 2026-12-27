# OsuBeatHitsound

Lightweight standalone native Windows app (`.NET 11` x64, WinForms, direct WASAPI, **zero NuGet dependencies**, **zero `tosu`**, **zero web server**) that plays **sample-accurate, read-ahead, beat-synced hitsounds** for **osu!lazer** — supporting **osu!mania** and **osu!standard**.

It latches directly onto `osu!.exe` using pure Win32 `VirtualQueryEx` + `ReadProcessMemory` pattern scanning modeled on `tosu`'s `lazer.ts`:
- Embedded offsets for **osu!lazer `2026.1223.1`** (with optional `offsets.json` override placed beside `OsuBeatHitsound.exe` using `tosu`'s schema for future updates).
- Polls live screen state, beatmap SHA-256 hash, pause state, gameplay clock time, and live playback rate (DT/HT/NC/DC/custom speed mods) at **100 Hz** with ~25–30 MB RAM total.
- Reads `.osu` beatmaps straight from your osu!lazer storage folder (auto-detected from memory or `%APPDATA%\osu\storage.ini`).

> **Fair-play notice:** Playing exact on-beat cues for every note is intended for **unranked / offline / practice play**. Keep ranked scores clean unless confirmed allowed.

---

## Quick Start

### 1. Mute osu! hitsounds
In **osu!lazer → Settings → Audio**, set **Effect Volume = 0%** (leave Music at your normal volume).

### 2. Launch `osu!lazer` and `OsuBeatHitsound.exe`
- The status pill turns green (**osu!lazer latched**) automatically and shows the current screen.
- By default (**Active osu! Skin**), it automatically reads your currently selected osu!lazer skin's actual hitsounds (`.wav`, `.ogg`, `.mp3`), including:
  - All 3 sample sets (`normal`, `soft`, `drum`) and per-object/timing-point overrides
  - 0-byte muted hitsound files (e.g., silent `slidertick.ogg`)
  - Built-in osu!lazer skins (`Argon Pro`, `Argon`, `Triangles`, `Classic`) straight from `osu.Game.Resources.dll`
  - Live hot-reload whenever you switch skins in osu!lazer
- You can also switch to `ADOFAI Crisp`, `Classic Soft`, `Woodblock`, or a custom folder (**Custom WAV** — also supports `.ogg`/`.mp3`).
- Toggle **Uniform Hitsound (primary sound)** if you want every note to play the active skin's primary hitsound, or leave it off for full Normal / Whistle / Finish / Clap mapping.
- For **Standard**: toggle `Slider Repeats`, `Slider Tails`, `Slider Ticks`.
- For **Mania**: toggle `LN Releases` (simultaneous chords within 2 ms are automatically deduplicated so they never clip).
- If osu!lazer's `files` folder is ever in a non-standard location not detected automatically, click **Set osu! files folder...**.

---

## Calibrating Read-Ahead Offset

- **Positive (`+ ms`)** = play hitsounds **earlier** (more read-ahead to compensate for latency).
- **Negative (`- ms`)** = play hitsounds **later**.
- While playing a simple rhythm map:
  - If ticks sound **late** relative to the song beat, nudge `+5 ms` / `+10 ms`.
  - If ticks sound **early**, nudge `-5 ms` / `-10 ms`.
- You can also use **Start 120 BPM** + **Tap on Beat (Space)** to measure your average delta over 8 taps and click **Apply**.

---

## Custom WAV Folder

Choose **Custom WAV** in the kit dropdown and click **Browse WAV...** to point at an osu! skin folder. Supported filenames (with automatic fallback to `soft-*` / `drum-*` / built-in `ADOFAI Crisp`):
- `normal-hitnormal.wav`
- `normal-hitwhistle.wav`
- `normal-hitfinish.wav`
- `normal-hitclap.wav`
- `normal-slidertick.wav` (or `slidertick.wav`)

Both PCM (8/16/24/32-bit) and IEEE Float 32-bit WAV files are supported, automatically resampled to your audio device's mix rate.

---

## Build, Self-Test & Live Probe

```powershell
dotnet build -c Release
.\bin\Release\net11.0-windows\OsuBeatHitsound.exe --self-test
.\bin\Release\net11.0-windows\OsuBeatHitsound.exe --probe-lazer
```
