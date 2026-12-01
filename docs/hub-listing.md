# Hub listing copy (English)

Paste-ready text for the Virt-a-Mate Hub item. Sections map to the Hub form:  
**Title** / **Tagline** / **Description** / **Tags**.

---

## Title

VRLive — VR180 / VR360 stereo video for VaM (live HLS + HEVC files)

## Tagline (one line, ~120 chars)

Renders your scene from its own stereo cameras, encodes with NVENC, and either streams it live to your headset or writes .h265 files.

## Description

**VRLive turns any VaM scene into a stereo VR video — live or on disk — without screen recording.**

It captures your scene — the one running in VaM on the desktop — as a live VR video stream and hands it to the headset over m3u8 (a small HTTP server on port 8898).

Built on Eosin's VRRenderer, with the rendering job moved entirely onto the GPU. That is what lets 1 cam/eye mode hold a frame rate no CPU-bound path could reach. The trade-off is a native DLL that has to be loaded through BepInEx. The health check at the top of the panel tells you whether BepInEx and that DLL are actually working, and on first load it walks you through the one-time manual install.

BepInEx and VR Live Native DLL pack could be downloaded from github.

- BepInEx: <https://github.com/BepInEx/BepInEx/releases/> 
- VR Live Native DLL: <https://github.com/DaoSight/VRLive/releases>

It adds its own camera rig (VR180 / VR360, one to five cameras per eye), renders the scene at the angular resolution you ask for, and hands the frames to NVENC (HEVC) on your GPU. From there you pick one of two paths:

**1 · Live HLS stream** — the plugin serves MPEG-TS over HTTP on port 8898 with an AAC-LC audio track. Open the .m3u8 in 4XVR, Pico's built-in player, or anything that speaks HLS, and you are watching the scene in the headset while it happens.

**2 · Record to file** — same encoder, written to `Saves\VrLive\<date>.h265` with a matching .wav next to it. A converter script in the same folder turns it into MP4 without you typing a frame rate.

### Why not just capture the desktop?

Because the interesting part is the projection, not the pixels. VRLive renders the scene with its own cameras and its own equirectangular / segmented-sphere materials, so:

- **VR180 and VR360 are real** — two eyes, correct IPD, correct angular resolution, no barrel distortion from a flat mirror projection.
- **Angular resolution is one slider.** Pick how many pixels each degree of view should get; the plugin sizes the render textures to match, and tells you what that costs in VRAM before you press start.
- **Per-eye camera count is a quality/speed dial.** 5 cameras per eye is a cubemap — accurate in every direction. 2 is a segmented sphere, noticeably faster on heavy scenes. 1 is a single pass straight ahead, the only setting that can fill a streaming frame rate on a mid-range card.
- **Half-face mode** skips the hemisphere behind you in VR180 and gives you ~40% more pixels per degree for free — because nobody is looking backwards in a VR180 video.

### Measured on the test box

RTX 3070 8 GB · VaM 1.22.0.13 · Pico Neo3 (1832×1920 per eye)

- **Live HLS** — VR180, 1 cam/eye, 1920×1920/eye: 36 fps sustained, 8898 serving to the headset
- **Record** — VR180, 5 cams/eye, 3840/eye: offline quality pass, one animation frame per video frame

Frame-time breakdown on a heavy scene (95.9 fps): total 10.48 ms — render 1.11 ms, script 2.14 ms, physics **7.23 ms**. Rendering is 11% of the frame. That is why the useful levers here are picture quality and FOV, not fps.

### Requirements

- Virt-a-Mate **1.22.0.13** (Windows, D3D11). Also runs on 1.20.77.3 — the panel and the native layer were both verified there.
- NVIDIA GPU with **NVENC HEVC** (GTX 1000 series or newer; 8 GB VRAM recommended for 5 cams/eye)
- **BepInEx 5.4.23.6** (x64, Unity Mono) with UnityDoorstop 4.6 — the native encoder lives behind it
- A headset that plays HLS for the streaming path (4XVR, Pico built-in player, VLC, ffplay…)

### Install

**Two downloads, on purpose.** This `.var` contains the plugin scripts and nothing else. VaM  
does not allow a package to carry DLLs or installers, so the native encoder travels as a  
separate ZIP that is not part of this package. Neither half is optional — the plugin will  
tell you from inside VaM which one is missing.

Nothing inside the `.var` runs, installs, or writes anything: unpack it with any archiver and  
check for yourself. There are no DLLs, no `.exe`, no scripts outside VaM's own `Custom`  
folders, and the plugin never writes to disk.

**1 — the plugin (this package).** Drop `DaoSight.VRLive.11.var` into `AddonPackages`, or  
install it from the Hub. Then in VaM: select the Camera atom → **Plugin Manager → Add Plugin  
→ Custom/Scripts/VRLive/VRLive.cslist**.

**2 — the native layer.** Download `VRLive-Native-v1.4.7.zip` from the GitHub release page  
(<https://github.com/DaoSight/VRLive/releases>). The ZIP is laid out relative to your **BepInEx**  
folder, not to the VaM root, so unzipping it leaves exactly two folders to move:

- `plugins\` → merge into `BepInEx\plugins\` (that one already exists)
- `VRLive\` → becomes `BepInEx\VRLive\` (create it)

Copy both into `BepInEx\` and nothing at all lands in the VaM root. There is no installer to  
run — moving two folders is the whole job. BepInEx **5.4.23.6** (x64, Unity Mono build) with  
UnityDoorstop 4.6 is required; the DLLs sit there harmlessly until it is installed.

**3 — check the panel.** The first two lines are status, the third is what to do next.

- **BepInEx** — `OK`, `Installed`, `Broken` or `Missing`
- **Native DLL** — `OK`, `Loaded`, `Files present` or `Files missing`
- **Suggestion** — one sentence: the thing to do next

Green only appears when the native layer is **verified running** — it answered on port 8899  
this session, or its own log says it started. `Installed` and `Files present` are amber on  
purpose: the bits are on disk, nothing has confirmed they run yet.

The panel is read-only. It reads your VaM logs, connects to 127.0.0.1:8899, and writes  
nothing anywhere — no scripts, no config, no DLLs. Installing the native layer is a manual  
step by design, in this plugin and in every other VaM plugin that needs one.

### Using it

- **Output Mode** flips the whole rig for you: *Stream* sets 36 fps / 1920 per eye / 1 cam per eye and switches every VamTimeline in the scene to **Real time**; *Record to File* sets 60 fps / 3840 per eye / 5 cams per eye and switches them to **Game time** (with a locked frame rate, that is what keeps animation and video frames in lockstep instead of slow motion).
- **Start / Stop** on the panel, or **F12**. ESC still brings the other cameras back — that one is never disabled.
- Live URL: `http://<your-LAN-IP>:8898/tst_hevc_hls/vr180.m3u8`
- Recorded files: `Saves\VrLive\` — drag them into `convert_to_mp4.bat` when you are done.

### Known limitations

- Do **not** load this alongside VRRenderer. Both drive `Time.captureFramerate`, `Camera.onPreRender` and AudioRenderer; running them together kills both.
- 5 cams/eye at 3840 is a VRAM decision, not a speed decision — check the estimate in the panel before starting on an 8 GB card.
- VR180's far left/right (±45°–90°) has no field data yet for its horizontal offset; it is unnoticeable in practice but not proven.
- Port **8899** is how the panel verifies the native layer. If another program holds it, the panel says so — it reads the native layer's own `bind failed 10048` line. Close that program and restart VaM.

### License & credits

CC BY-SA. Special thanks to **Eosin** for his fantastic work on VRRenderer — the stereo camera rig, the equirectangular and segmented-sphere materials, and the projection maths this plugin stands on. MacGruber's utilities and Élie Michel's articles did the rest. Full license text ships in `Custom/Scripts/VRLive/LICENSE.txt`.

Source, since some of you will want to look before loading a DLL: all source code, including the native DLL, is at <https://github.com/DaoSight/VRLive>. Feel free to use it as reference.

Bug reports with a log excerpt are welcome as issues there — Hub comments are bad at attaching files.

## Tags

vr180, vr360, 360 video, stereo, stereoscopic, hls, streaming, hevc, h265, nvenc, video export, record, camera, timeline
