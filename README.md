# OsuBeatHitsound

The app that makes osu! feel like a rhythm game again! Tap on beat (and learn foreign BPM streams!) easily with this app. 
Say goodbye to randomly burst tapping to get a feel for the BPM. The BPM is handed to you!
Enjoy. 
(Note: App built with Antigravity, so bugs may be present. Tried to keep it as lightweight as possible though.)

Lightweight standalone native Windows app (`.NET 11` x64, WinForms, direct WASAPI, **zero `tosu`**, **zero web server**) that plays **sample-accurate, read-ahead, beat-synced hitsounds** for both **osu!lazer** and **osu!stable** — supporting **osu!mania** and **osu!standard**.

Use the **`lazer` | `stable`** toggle in the top bar to pick which client to latch onto (only one detector runs at a time, so there is zero overhead or conflict):
- **osu!lazer:** Pattern-scans `OsuGame` via pure Win32 `VirtualQueryEx` + `ReadProcessMemory` with embedded offsets for **`2026.1223.1`** (and optional `offsets.json` override beside `OsuBeatHitsound.exe` using `tosu`'s schema). Reads `.osu` beatmaps from memory or `%APPDATA%\osu\storage.ini`.
- **osu!stable:** Masked AOB signature-scans 32-bit `osu!.exe` (modeled on `tosu`'s `stable.ts`), resolves `Songs` from memory or `osu!.<user>.cfg`, decodes DT/NC (`1.5×`) & HT (`0.75×`) mods, and reads the active skin folder directly from `Skins\<name>`.
- Polls live screen state, beatmap, pause state, playback clock, and active skin at **100 Hz** with low RAM usage.

> **Fair-play notice:** Playing exact on-beat cues for every note is intended for **unranked / offline / practice play**. Keep ranked scores clean unless confirmed allowed.

---

## Quick Start

### 1. Mute osu! hitsounds
In **osu!lazer → Settings → Audio**, set **Effect Volume = 0%** (leave Music at your normal volume).

### 2. Launch osu! and `OsuBeatHitsound.exe`
- Click **`lazer`** or **`stable`** in the top bar to match the client you are running.
- The status pill turns green (**latched**) automatically and shows the current screen.
- By default (**Active osu! Skin**), it automatically reads your currently selected skin's actual hitsounds (`.wav`, `.ogg`, `.mp3`), including:
  - All 3 sample sets (`normal`, `soft`, `drum`) and per-object/timing-point overrides
  - 0-byte muted hitsound files (e.g., silent `slidertick.ogg`)
  - Built-in osu!lazer skins (`Argon Pro`, `Argon`, `Triangles`, `Classic`) straight from `osu.Game.Resources.dll`
  - Live hot-reload whenever you switch skins
- Non-head slider hitsounds (ends/tails, repeats, ticks) are **OFF by default** so only slider heads play (toggleable anytime in **Standard & Mania Options**).
- You can also switch to `ADOFAI Crisp`, `Classic Soft`, `Woodblock`, or a custom folder (**Custom WAV** — also supports `.ogg`/`.mp3`).
- Toggle **Uniform Hitsound (primary sound)** if you want every note to play the active skin's primary hitsound, or leave it off for full Normal / Whistle / Finish / Clap mapping.
- For **Mania**: toggle `LN Releases` (simultaneous chords within 2 ms are automatically deduplicated so they never clip).
- If your beatmap storage folder isn't detected automatically, click **Set osu! files folder...** (lazer) or **Set Songs folder...** (stable).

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

## Build, Self-Test & Live Probes

```powershell
dotnet build -c Release
.\bin\Release\net11.0-windows\OsuBeatHitsound.exe --self-test
.\bin\Release\net11.0-windows\OsuBeatHitsound.exe --probe-lazer
.\bin\Release\net11.0-windows\OsuBeatHitsound.exe --probe-stable
```
