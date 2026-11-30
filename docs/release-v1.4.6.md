A health panel you can actually trust: green only means "verified running", and it names the broken link instead of guessing.

## What changed

**The three status lines were rebuilt around one rule: green is earned, never assumed.**
Previously `BepInEx: OK` meant "the files are on disk". That is wrong — a BepInEx
with a mismatched Doorstop can sit there with every file present and never load a
single plugin, which is exactly what one of the test machines had been doing since
July. Now the panel says what it verified:

| | Values |
| --- | --- |
| `BepInEx` | `OK` / `Installed` / `Broken` / `Missing` |
| `Native DLL` | `OK` / `Loaded` / `Files present` / `Files missing` |
| third line | one sentence: what to do next |

`OK` is only shown when the native layer answered on port 8899 this session, or
its own log says it started during this process. `Installed` and `Files present`
are amber: the bits are there, but nothing has confirmed they ran. Install
something and don't restart — you land on amber, not green.

**Port 8899 "in use" is now detected correctly.** It used to be inferred from a
50 ms connect timeout, which is backwards: a timeout almost always means *nothing
is listening*, i.e. the native layer never loaded, and telling the user to close
some other program sends them in the wrong direction. The real signal is the
native layer's own `bind failed 10048 (port 8899 busy?)` line in `VRLiveNative.log`.

**Crashed BepInEx is a distinct state.** If the newest `preloader_*.log` says
`Could not run preloader` and its timestamp falls inside this process, the panel
reports `Broken` and tells you to reinstall BepInEx 5.4.23.6. Reinstalling the
plugin cannot fix that one — the plugin never gets loaded.

**Bugs fixed**

- `BepInEx: ?` was shown when everything was fine (a missing branch in the state
  table, green text with a question mark in it).
- The preloader crash check silently never fired: `FileManagerSecure.GetFiles`
  returns paths with mixed separators (`E:/path\preloader_….log`), and the parser
  split on `/` only, cutting the filename in half. Fixed, and the result is also
  filtered by prefix so an unrelated file cannot win "newest".
- `FileLastWriteTime` does not exist in VaM 1.20.77.3, so the plugin failed to
  compile there. Timestamps are now parsed out of the preloader log's filename and
  compared against `Time.realtimeSinceStartup`.

**Readability.** Status lines are two points larger with the value in bold, line
height 35 → 40, and the advice line is tall enough for three lines so a path never
gets clipped.

**`install.bat` can now unpack the `.var`.** If the DLLs aren't next to it in
`dist/`, the script looks for `AddonPackages/DaoSight.VRLive.*.var`, extracts it
with `tar` (falls back to `Expand-Archive`) and copies both DLLs into place. So the
Hub install path self-heals too — no digging inside the package by hand.

## Downloads

| File | What it is |
| --- | --- |
| `v1.4.6.zip` | Full install. Extract into the VaM root — everything lands where it belongs. |
| `DaoSight.VRLive.10.var` | Plugin only, for the Hub / Package Manager. Contains `Custom/Scripts/VRLive/**` (including `dist/`). |

`.var` packages cannot carry BepInEx — VaM only mounts `Custom`, `Saves` and
`AddonPackages` — so the native layer still needs the one-time `install.bat` step.

## Install

1. Either drop `DaoSight.VRLive.10.var` into `AddonPackages\`, or extract
   `v1.4.6.zip` into your VaM folder.
2. Start VaM and add `Custom/Scripts/VRLive/VRLive.cslist` to a Camera atom via
   Plugin Manager.
3. Read the third line of the panel. If it points at `install.bat`, run
   `Custom/PluginData/VRLive/install.bat` once and restart VaM. The plugin writes
   that file itself the first time it loads.

When both status lines say `OK` and the advice line says *Ready*, press ▶.

## Binaries

Unchanged from v1.4.4 — this release is C# and packaging only.

- `VRLiveNative.dll` — `96f9d644caf4c78e…`
- `VRLiveBootstrap.dll` — `05d48bcec0df13a…`

## Known limitations

- `Loaded` is inferred from the native layer's log, not from a handle in the
  process — the managed side cannot enumerate modules without breaking VaM's
  plugin sandbox. It is strong evidence, not proof, which is why it is amber.
- The native `AttachToTexture` occasionally stalls for a long time on 8K sessions
  (suspected driver TDR). Start/stop recovers.
- VR180 half-face mode is on by default and saves ~40% of the pixels; the extreme
  left/right edges (±45°–90°) have not been verified on real hardware as
  thoroughly as the centre.
