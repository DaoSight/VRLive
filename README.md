# VRLive

English | [简体中文](README.zh-CN.md)

A VR video renderer for Virt-a-Mate. It renders the scene as VR180 / VR360 / flat stereo and
feeds it to an HEVC encoder. Two destinations: **live HLS streaming** (with audio) or
**recording to file** (raw `.h265`).

## Origin

[Eosin's VRRenderer](https://hub.virtamate.com/resources/video-renderer-for-3d-vr180-vr360-and-flat-2d-audio-bvh-animation-recorder.11994/)
(CC BY-SA) is where this started. VRLive is a rewrite on top of it: stereo face splitting,
sampling remap, encoding and muxing all moved into native code (NVENC + HLS segmentation),
and the UI, state machine, paths and namespace no longer follow the original either.

Eosin's original code is still in the plugin, together with **MacGruber**'s Essentials and
**Élie Michel**'s LilyRender360 shader (MIT) that it references. License at the bottom.

## Installation

Three ways in. Pick one:

**All at once** — extract `Release/v1.5.1.zip` into the VaM root folder (the one containing
`VaM.exe`). Paths inside the archive are relative to the root, so the two DLLs, the plugin
and the mp4 conversion batch file all land in place — nothing to move by hand.

**Plugin only, from the Hub** — drop `DaoSight.VRLive.13.var` into `AddonPackages`. The
`.var` carries the C# half and nothing else; the native layer is a second download, below.

**From source** — see *Building* at the bottom.

### The native layer is a separate download

Two reasons it cannot ride along inside the `.var`:

- A VaM `.var` can only put files under `Custom/`, and BepInEx only reads `winhttp.dll`
  and `BepInEx/` in the root folder.
- VaM Hub forbids plugin packages from carrying DLLs or installation scripts. That rule is
  about safety, not ceremony: a package that ships an executable can drop it anywhere.

The native layer is also injected **before** Unity creates the D3D11 device, so it has to
go through BepInEx rather than being loaded at runtime.

So it ships as `VRLive-Native-v<version>.zip`, with its folders laid out relative to your
**BepInEx** folder rather than the VaM root:

```
plugins\VRLiveBootstrap.dll  ->  into BepInEx\plugins\
VRLive\VRLiveNative.dll      ->  into BepInEx\VRLive\
```

Unzip it, copy both folders into `BepInEx\`, restart VaM. Nothing lands in the VaM root
and there is no installer to run — moving two folders is the whole job.

The panel's second line tells you which one is missing. It only reports — the plugin never
writes to disk.

### BepInEx first

BepInEx **5.4.23.6** (x64, Unity Mono build) with UnityDoorstop 4.6. Once installed, the VaM
root should contain:

```
<VaM>\winhttp.dll              Doorstop injector
<VaM>\doorstop_config.ini      target_assembly = BepInEx\core\BepInEx.Preloader.dll
<VaM>\BepInEx\core\            BepInEx itself
```

**One trap on VaM 1.22**: `VaM_Data\Managed` ships Mono.Cecil 0.9.6 (its script compiler
needs it for the assembly safety check), while BepInEx 5.4 was compiled against 0.10.4.
Mono searches `Managed` first, picks up 0.9.6, and the preloader dies with
`MissingMethodException`. Add this to `doorstop_config.ini`:

```ini
[UnityMono]
dll_search_path_override = BepInEx\core
```

Now Mono looks in `BepInEx\core` first (0.10.4 lives there), while VaM's own compiler still
falls back to `Managed` for 0.9.6 — each side gets what it needs. A wrong section name
raises no error; it just silently loads nothing.

### Installing the plugin files

| Copy to                                       | Files                                                            |
| --------------------------------------------- | ---------------------------------------------------------------- |
| `<VaM>\BepInEx\plugins\VRLiveBootstrap.dll`   | Loader. The only place in the process allowed to call `LoadLibrary` |
| `<VaM>\BepInEx\VRLive\VRLiveNative.dll`       | Native layer (NVENC + HLS + HTTP server)                          |
| `<VaM>\Custom\Scripts\VRLive\`                | `VRLive.cslist` + `src\*.cs` + three `*.shaderbundle` + `meta.json` |

```
<VaM>\
├─ winhttp.dll                          Doorstop
├─ doorstop_config.ini
├─ BepInEx\
│  ├─ core\                             BepInEx 5.4.23.6
│  ├─ plugins\
│  │  └─ VRLiveBootstrap.dll            ← put it here
│  └─ VRLive\
│     └─ VRLiveNative.dll               ← put it here (not under plugins)
└─ Custom\Scripts\VRLive\
   ├─ VRLive.cslist
   ├─ meta.json
   ├─ VRLiveSegments.shaderbundle
   ├─ VRRenderer.shaderbundle
   ├─ MacGruber_Convolution.shaderbundle
   └─ src\  (12 .cs files)
```

Why a BepInEx plugin has to act as middleman: VaM's script sandbox blocks both `DllImport`
and reflection, so the plugin cannot load a native library itself. BepInEx runs outside the
sandbox, so those few dozen lines of `LoadLibrary` have to live there.

### Verifying the install

Start VaM once and check two places:

1. `<VaM>\VRLive_bootstrap.log` exists and contains
   `native dll=… exists=True` → `LoadLibraryW ok` → `VRLive_Init -> 1`
2. `BepInEx\LogOutput.log` contains `Loading [VRLive Native Loader 1.0.0]` and
   `native ping = 12345`

**No `VRLive_bootstrap.log`** means the BepInEx plugin was never instantiated (BepInEx didn't
load, or the DLL isn't in `plugins`). That is a different failure from "the native DLL didn't
load" — don't go looking at NVENC for it.

## Usage

1. Load a scene, select the camera atom → **Plugin Manager → Add Plugin** →
   `Custom/Scripts/VRLive/VRLive.cslist`
2. **`立体模式`** (stereo mode): `每眼5面渲染` / `每眼2面渲染` / `每眼1面` (5 / 2 / 1 cams per
   eye). In the 1-cam mode, **`单眼1面FOV`** sets the frustum (90–170, step 10).
3. **`相机角分辨率`** (angular resolution) defaults to 22. A perspective camera's projection
   density is uneven, so set it from the table below.
4. **`输出方式`** (output): **`推流（HTTP 直播）`** (stream) or **`存储到文件`** (save to
   file), then click **`▶ 开始`** (start).
   - Stream: open `http://<LAN IP of this machine>:8898/tst_hevc_hls/vr180.m3u8` in a headset
     player (4XVR, Pico's built-in player, etc.)
   - File: written to `<VaM>\Saves\VrLive\date_time.h265`
5. While running, one sample line per second goes into `output_log.txt` (search `VRLive |`).
   See "Performance sampling" below.

The IP in the stream URL is the **LAN** address of the machine running VaM, and the headset
must be on the same subnet. Port 8899 is the control channel and serves nothing — don't put
it in a player.

## Angular resolution: how much each FOV needs

**`相机角分辨率`** is source pixels per degree. There is exactly one right value for a given
FOV — no need to experiment. Look at this table before changing FOV.

The output canvas is fixed at 4096 px across 180°, i.e. **22.76 px/degree**, independent of
FOV. Angular density at the center of the source frustum is
`FOV × res / (2·tan(FOV/2))` px/rad. The center is where a perspective projection is sparsest
(density grows as sec²θ outward), so no undersampling at the center means no undersampling
anywhere in the frame:

```
res_min = 1303.7 × 2·tan(FOV/2) / FOV
```

| Mode       | Frustum (H×V) | res_min | Source     | VRAM               |
| ---------- | ------------- | ------- | ---------- | ------------------ |
| 5 cams/eye  | 90°×90°      | 29      | 2608²      | 54 MB ×5 = 272 MB  |
| 2 cams/eye  | 120°×90°     | 38      | 4560×2632  | 96 MB ×2 = 192 MB  |
| 1 cam/eye   | 90°          | 29      | 2608²      | 54 MB              |
| 1 cam/eye   | 100°         | 32      | 3200²      | 82 MB              |
| 1 cam/eye   | 110°         | 34      | 3736²      | 112 MB             |
| 1 cam/eye   | 120°         | 38      | 4560²      | 166 MB             |
| 1 cam/eye   | 130°         | 44      | 5720²      | 262 MB             |
| 1 cam/eye   | 140°         | 52      | 7280²      | 424 MB             |
| 1 cam/eye   | 150°         | 65      | 9744²      | 760 MB             |
| 1 cam/eye   | 160°         | 93      | 14880²     | 1771 MB            |
| 1 cam/eye   | 170°         | 176     | 29920²     | over the texture limit |

How to read it:

- Edge length = `FOV × res`, rounded down to a multiple of 8. Height follows `tanH/tanV`,
  which is 1 for the square frustums of the 1-face mode.
- VRAM uses the plugin's own accounting: color + 24-bit depth (allocated as 32-bit) = 8 B per
  pixel, excluding MSAA. With MSAA, multiply by the sample count. Both eyes reuse the same
  source render textures, so it doesn't double.
- 160° needs 1.7 GB, which is unusable on an 8 GB card. 170° would be 29920 px wide, past
  Unity's 16384 texture limit, so it can't even be created. 150° is the practical ceiling.

**Above res_min you only gain anti-aliasing, not sharpness** — the canvas pins sharpness at
22.76 px/degree and every extra source pixel is discarded. Below it you are upscaling, and
the center goes soft as well.

Three things that are easy to get wrong:

- **5 cams (90°×90°) and a single 90° cam use the same formula.** Both are square frustums
  with tan45 = 1, and both critical values are 29.
- **A single cam at 140° is only 0.43× at the default res = 22** — each canvas pixel gets
  0.43 source pixels. 5 cams is 0.76×, 2 cams 0.58×. That is the quantitative explanation
  for the long-standing "the three modes don't look the same".
- The default 22 (0.966×, picked to save VRAM) is soft in all three modes: 17.2 px/degree at
  the center for 5 cams, 9.8 for a single 140° cam. To actually fill the canvas, raise it
  according to the table.

## The two output paths

|          | Stream                                        | Save to file                          |
| -------- | --------------------------------------------- | ------------------------------------- |
| Where    | `http://<this machine>:8898/tst_hevc_hls/vr180.m3u8` | `<VaM>/Saves/VrLive/date_time.h265` |
| Container| HLS segments; HEVC and AAC-LC share one TS    | Raw HEVC stream, no container         |
| Audio    | Yes (AAC-LC 128k / 48k / 2ch, PID 0x101)      | Written as a sibling `.wav` (muted while recording; frame sync is the original path) |
| Bitrate  | CBR, mandatory                                | Constant QP                           |

Segments and the playlist are produced by the native layer directly, without ffmpeg. Audio is
muxed into the same TS segments with two ES in the PMT, so players (4XVR, Pico and friends)
need no extra steps.

**About FOV**: HLS/TS carries no FOV field, so a player can only guess the projection from the
aspect ratio. A 1:1 canvas is read as 180×180 — which means that with a single 140° face, the
455 px of background color on each side end up in the headset image too, and the player has
to crop them.

## Don't load this alongside VRRenderer

Enabling both breaks both, reliably. They fight over the same **process-wide** state and
nothing arbitrates:

| Contested                       | VRLive                              | VRRenderer           |
| ------------------------------- | ----------------------------------- | -------------------- |
| `Camera.onPreRender` (global static event) | subscribed at `VRLive.cs:590` | original `:690`      |
| `Time.captureFramerate` (global time system) | set at `VRLive.Stream.cs:744`, restored at `:1198` | original `:3754` / `:3810` |
| `AudioRenderer` (Unity static API) | file path Start / Stop          | original `:2236`     |
| Screen cameras' `cullingMask`   | "hide other cameras" sets them all to 0 | doesn't have it, but its driver camera is one of those screen cameras |

The consequences are concrete:

- **`captureFramerate` unlock races.** Each side saves "the value before it started". A starts
  first (saves 0, sets 60), B starts next (saves 60, sets 30). A stops first and unlocks time
  to 0 while B is still recording with no frame timing at all; when B stops it restores 60 and
  the game is stuck in a frame-rate lock.
- **"Hide other cameras" kills the other side's driver camera.** It zeroes `cullingMask` on
  every camera with no `targetTexture`, and VRRenderer drives `onPreRender` from a screen
  camera. Zeroed, it keeps running and reporting no errors — it just never outputs a frame.
  VRLive's self-healing only recognizes its own cameras and can't rescue the other one.
- **Both `Camera.onPreRender` callbacks run every frame.** Each `handledPre` flag only
  guarantees one run per frame for its own instance; it cannot stop the other.

So pick one. Note the conflict only triggers **when both are actively rendering** — installed
but unchecked won't break anything, though both callbacks still run every frame, so keeping a
single one is cleaner.

## Tips

1. For maximum performance, hide everything the PC-side UI draws: uncheck
   **`显示预览窗口`** and press F1 to hide the menu. Neither passes through the capture
   camera, but both occupy the GPU queue on the desktop path — clearing them moves the
   frame rate up.
2. Set VaM's quality to Max, then drop render scale to 0.5 — measured, no visible impact on
   stream or recording frame rate.
3. Start with **1 cam per eye**: two camera renders per frame, the fastest at equal image
   quality. Leave the rest at defaults.
4. If the scene has a room or a skybox, hide it first. Measured, it adds a large rendering cost.
5. With **1 cam per eye** and **angular resolution 22**, frame rate should exceed 60 fps after
   clicking start. If it's already low at that point, simplify the scene rather than lowering
   FOV and angular resolution. Then raise angular resolution gradually until sharpness and
   frame rate balance out. Don't push it very high — the upper end is for testing only and
   loads the GPU heavily.
6. **`相机单眼分辨率`** (per-eye resolution) is the per-eye resolution of the final video, and
   it determines the bitrate the stream needs (shown live on the panel). Keep that bitrate
   within what your local network can carry. Raising it improves what you see, at the cost of
   more GPU load.
7. **`隐藏其他相机（ESC 恢复）`** (hide other cameras, top of the panel) raises frame rate.
   Once checked, everything except the preview window goes black — that's expected. Streaming
   checks it automatically and unchecks it on stop. ESC also restores the display, but ESC
   does **not** end the stream: to stop, press F12 (or F11 — F12 is often swallowed by Steam's
   screenshot key) or click stop.
8. In stream mode, write down the URL first. After you click start the main camera is hidden
   and the URL is no longer visible on screen.
9. Stream mode doesn't handle real-time frame-rate jumps. If the headset player can't handle
   them either (Pico Neo3's live stream, for example), a jump shows "loading video" and drags
   down playback afterwards. Use a player that tolerates frame-rate changes; players with a
   PC-side stream capture are better still.
10. **`只渲染前半球`** (front hemisphere only, saves 40% of the pixels) is **on by default**:
   the back half never shows up in a VR180 frame, so rendering it is waste. It does not
   participate at all in VR360 mode (the whole half-frame branch is skipped).

## Architecture

| Layer | Where | Does |
| ----- | ----- | ---- |
| Managed (`src/`, 13 files, all `partial class VRLive`) | Inside VaM's plugin sandbox | Camera rendering, stereo face splitting, reprojection, UI, state machine |
| Native (`VRLiveNative.dll`) | BepInEx-injected, same process | NVENC encoding, HLS segmentation, AAC muxing, HTTP server |

Neither side uses `DllImport`: VaM's sandbox rejects unmanaged references at compile time
(`Security Check (ModuleReference)`), so control goes over a local TCP channel (8899) and the
bitstream over HTTP (8898).

The C# side does no `ReadPixels` and runs no managed encoding thread — the rendered
RenderTexture goes straight to native code with no CPU copy at any point. The original's
"multithreaded image sequence → disk" path has been removed entirely.

## Performance sampling

The read-only info box in the UI refreshes one line per second, and the same line is written to
VaM's `output_log.txt` (search `VRLive |`). The main UI is invisible while the camera runs, so
the log is the only way to read it.

Format:

```
# time | fps | projection | stereo | preview texture | angular res | equirect | output SBS | MSAA | shadow | post | cmd buffer | passes | render ms share peak
14:22:07 | 95.9 | VR180 | 2 faces | 2640x1520 | 22px/° | 4096x4096 | 1920x1920 | MSAA 0 | shadow on/budget balanced layer4 2048 dist150 | post off | cmd buffer off | render 4 passes | render 1.8ms share 17% peak 3.4
```

Only two numbers matter for judging our own cost (the trailing `render` and `push`):

- **`render + push` close to the frame time** → we are the bottleneck, keep cutting.
- **The two together are less than half** → the rest is VaM itself (physics, main camera, UI),
  and further render optimization is pointless.

Three ways to misread it:

- **`angular res` is px/degree, not "edge length of a face".** Edge length equals
  `90° × angular res` only on a cubemap; the 2-face and 1-face modes mean something different,
  so you can't compare across modes.
- **`output SBS` is what the camera actually writes, not the hidden "output resolution"
  field.** The latter only affects the memory estimate and has nothing to do with camera load.
  It used to be what got printed, making `7680x3840` look terrifying while each frame only
  touched 1920×1920.
- **`shadow` may be followed by a budget tier** (`/budget balanced layer4 2048 dist150`). When
  frame rate changes, look at that column and `passes` first — don't mistake "changed the
  budget" for "changed the scene".

## UI language

The UI ships in **English and Chinese, switchable at runtime** — the control at the very top
of the panel is `Language` / `界面语言`, and the choice is saved with the scene. It defaults
to English.

Switching language touches the **display layer only**:

- A control's `label` is rendering only. The **storable name** behind it is still the
  historical Chinese string (`相机角分辨率`, `相机单眼分辨率`, …) — that string is the key
  stored in scenes and the name VaM triggers bind to. Renaming it would break every existing
  scene, so it never happens.
- Dropdown items go through `displayChoices`; the stored `val` stays Chinese, for the same
  reason. Old scenes therefore load with every setting intact.
- Because of that, this README quotes the Chinese labels (in `code style`) even in English
  sections: that is the string you will find in a saved scene or in a trigger action picker.

Scenes carried over from VRRenderer are a different story: they store English keys and point
at the old plugin path (`Custom/Scripts/VRLive/VRLive.cslist`), so they first report a missing
plugin; after you swap in the new cslist by hand, those values sit at their defaults — set them
once and save the scene. Action names behind buttons work the same way: triggers bound during
the VRRenderer era (`TakeSingleScreenshot` and friends) stop working and have to be re-bound.

## Repository layout

```
plugin/      whole folder goes to <VaM>\Custom\Scripts\VRLive\
native/      native layer source; build output = <VaM>\BepInEx\VRLive\VRLiveNative.dll
bootstrap/   loader source; build output = <VaM>\BepInEx\plugins\VRLiveBootstrap.dll
dist/        prebuilt versions of both DLLs; source of VRLive-Native-*.zip
docs/        native layer design notes (the NVENC zero-copy detour)
tools/       batch files to convert .h265 / .h264 to mp4; see tools/readme.txt
Release/     v1.5.1.zip (extract into the VaM root), DaoSight.VRLive.13.var (Hub),
             VRLive-Native-v1.5.1.zip (native layer only)
```

`plugin/` is the copy VaM loads; `native/` and `bootstrap/` only exist to get the native layer
into the process and take no part in running it afterwards. Where each of the three goes is in
"Installation" above.

Not included: the `version.dll` proxy branch and the Doorstop 3-era `VRLiveBootstrap.exe` —
both are obsolete (the DLL deployed as a proxy was never loaded once); and the offline test
benches under `src/tests/` (AAC / HLS / shared-texture probes), which are development-only
diagnostics and not part of the build.

## Building from source

Requirements: VS 2022 Build Tools (MSVC) + Windows SDK 10. The loader is compiled with the
`csc.exe` that ships with .NET Framework, so no extra SDK is needed.

```
native\build_bepinex.bat   "D:\path\to\VaM"
bootstrap\build_bootstrap.bat "D:\path\to\VaM"
```

Pass a path and it installs straight into that VaM; omit it and it only builds, leaving the
output in the respective folder. Toolchain versions are hardcoded at the top of each script
(`MSVCVER` / `SDKVER` / `VSDIR`) — edit those three lines if they don't match.

The C# layer needs no compilation — VaM compiles it on the fly from `VRLive.cslist` when a
scene loads, so edit, save, reload the scene. That's also why there's no `.csproj` in the repo:
it only exists for IDE completion, and its `HintPath` is a relative path written for the
`Custom/Scripts/VRLive` location. Move it elsewhere and it's wrong.

The DLLs in `dist/` are the v1.5.1 build artifacts, packaged for anyone who'd
rather not install a compiler (`make_native_zip.py` lays them out relative to
BepInEx — `plugins\` and `VRLive\` — in `VRLive-Native-v1.5.1.zip`):

| File                  | first 16 hex of sha256 |
| --------------------- | ---------------------- |
| `VRLiveNative.dll`    | `fdbf9fc0763a0f9f`     |
| `VRLiveBootstrap.dll` | `05d48bccef0df13a`     |

## Tested environment

- **VaM** 1.22.0.13
- **Unity** 2018.1.9f2 (bundled with VaM)
- **OS** Windows 11
- **GPU** RTX 3070 8 GB, driver 610.88
- **Injection** BepInEx 5.4.23.6 + Doorstop
- **Graphics API** Direct3D 11

It has only run on that setup. Other GPUs and other VaM versions are untested — the native
layer's NVENC calls (`VRLiveNative.dll`) use generic HEVC parameters, but actual usability
depends on the driver.

## License

**CC BY-SA 2.0.** This is Eosin's original license (full text in `LICENSE`). His code is still
in the plugin, so this is a continuation, not a new choice.

## Credits

- **Eosin** — original VRRenderer, which this plugin is rewritten from
- **MacGruber** — Essentials code; rendering and utility functions rely on it heavily
- **Élie Michel** — LilyRender360 shader, roughly 15× faster than the CPU implementation
- **kuler** — provided the correct approach to transparent rendering in VaM
- **ragingsimian**, **morkork**, **VAMguy**, **3115062**, **Cleo**, **Vezezepu** — suggestions
