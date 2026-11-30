Output mode now drives the scene's timelines, plus the first `.var` package and English metadata.

## What changed

**Output mode ⇄ Timeline, automatic.** Picking *Record to file* now switches every
Timeline in the scene to **Game time**; picking *Stream* switches them to
**Real time** — the same thing as clicking All → on the panel, but you no longer
have to remember.

It matters because recording locks `Time.captureFramerate`. With the framerate
locked, `deltaTime` is a constant `1/fps`, and Game time is the mode that follows
`deltaTime` — one animation frame per video frame, so playback runs at real speed.
Real time follows the wall clock instead, and under a heavy scene the animation
outruns the frames, which records as audio/video drift. Streaming is the opposite:
there is no finished timeline to align to, so Real time is the correct mode there.

The switch is skipped while a scene is loading, so opening someone else's scene
does not silently rewrite their timelines.

**Switching output mode re-dials four things**, not just the destination: frame
rate, per-eye resolution, stereo mode, and the timeline time base. Treat it as
"picking a route = choosing all four again"; values you tuned by hand are
overwritten, so tune after picking.

## Downloads

| File | What it is |
| --- | --- |
| `v1.4.5.zip` | Full install. Extract into the VaM root — everything lands where it belongs. |
| `DaoSight.VRLive.1.var` | Plugin only, for the Hub / Package Manager. Contains `Custom/Scripts/VRLive/**` (including `dist/`). |

`.var` packages cannot carry BepInEx — VaM only mounts `Custom`, `Saves` and
`AddonPackages` — so the native layer still needs the one-time `install.bat` step
below. The plugin's own panel tells you whether that step is done.

## Install

1. Extract `v1.4.5.zip` into your VaM folder.
2. In VaM, run `Custom/PluginData/VRLive/install.bat` **once**, then restart VaM.
   The plugin exports that file next to a copy of both DLLs the first time it
   loads; running it puts them into `BepInEx\plugins\` and `BepInEx\VRLive\`.
3. Add `Custom/Scripts/VRLive/VRLive.cslist` to a Camera atom via Plugin Manager.

The three lines at the top of the panel are the whole diagnostic: `BepInEx`,
`Native DLL`, and one line of advice. If both say OK and the advice line is empty,
you are ready to press ▶.

## Binaries

Unchanged from v1.4.4 — this release is C# and packaging only.

- `VRLiveNative.dll` — `96f9d644caf4c78e…`
- `VRLiveBootstrap.dll` — `05d48bcec0df13a…`

## Known limitations

- If port **8899** is held by a program that accepts connections but never sends
  `HELLO`, the probe reports "native layer not loaded" instead of "port in use",
  and each probe waits up to 800 ms. Retrying costs a fraction of a second, not a
  failed session.
- The native `AttachToTexture` occasionally stalls for a long time on 8K sessions
  (suspected driver TDR). Start/stop recovers.
- VR180 half-face mode is on by default and saves ~40% of the pixels; the extreme
  left/right edges (±45°–90°) have not been verified on real hardware as
  thoroughly as the centre.
