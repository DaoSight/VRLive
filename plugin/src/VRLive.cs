/*
    VR Renderer for Virt-a-Mate
    by Eosin
    License: CC BY-SA
 
    Uses code from MacGruber's Essentials (SuperShot, SuperResolution, SkyMagicExporter and utility functions), licensed under CC BY-SA.
    https://hub.virtamate.com/resources/macgruber-essentials.160/

    Uses LilyRender360 shader created by Elie Michel, licensed under MIT License.
    https://github.com/eliemichel/LilyRender360
    
    v2 changes on top of the original (this file):
    - Encoder buffer pool is decoupled from the encoder thread count (pool = threads + 2,
      capped by a 2 GB budget) so the render thread runs ahead instead of stalling.
    - Encoder exception safety: a failed encode/write can no longer leak a buffer and hang
      the game. Errors are logged and the frame is skipped instead.
    - No per-frame Texture2D.Apply(): the CPU copy that the encoder reads is all that is
      needed, and the flat preview now draws the source RenderTexture. Saves a full-frame
      re-upload to VRAM on every frame (~90 MB at 8K).
    - Encoder buffer memory is reported in the UI, and the default thread count follows the
      actual CPU instead of a hardcoded 4.

    v3 changes:
    - Per-frame timing panel (Perf) splitting frame time into submit / readback /
      other (VaM simulation) / buffer wait, plus encoder throughput. Read the bottleneck
      off the panel instead of guessing.
    - The same numbers used to be written to <output>/<name>_perf.log. That is gone in v4.1 -
      it left a log file in every render folder, and the panel is enough.
    - readback is split into rb-wait (waiting for the GPU to finish the frame, since the first
      ReadPixels is a full sync) and rb-copy (the plain GPU to CPU copy).
    - ARGB32 readback buffers, on by default: avoids Unity's per-pixel ARGB32 -> RGB24
      conversion during ReadPixels, at the cost of a third more RAM.
    - JPEG is the default output format instead of PNG.

    v4 changes:
    - UI is in Chinese (labels, dropdown entries, buttons, info panels). Labels double as
      storage keys, so existing scenes reset to defaults once.
    - Optional ffmpeg muxing when a render ends: writes convert_to_mp4.bat next to the frames
      and asks Windows to run it via Application.OpenURL. True stdin piping is impossible here
      (needs System.IO.Stream, and the System.IO namespace is banned). Process.Start is also
      out: System.Diagnostics is not on the namespace blacklist, but the *type*
      System.Diagnostics.Process is banned by a separate TypeRestriction check.

    v4.1 changes:
    - The perf log is removed; the Perf panel is the only consumer of the timings now.
    - "Mute other cameras" is no longer a per-render thing: ticking the box clears the culling
      masks immediately, unticking restores them immediately. Nothing happens in Begin/EndRender.
      The cameras stay enabled, only their mask is changed, otherwise Camera.onPreRender stops
      firing and the render loop dies with it. The mask keeps the UI layers (Unity "UI" plus
      VaM's "WorldUI" if it exists), because VaM draws the plugin panel with those same cameras -
      a hard zero hides the very checkbox that would undo it.

    Measured on a 3070, 7680x3840 stereo, cubemap 2048, JPG q98, per frame:
      RGB24 buffers, MSAA 2x : 90.3 ms  (rb-wait 44.2, rb-copy 23.8)
      RGB24 buffers, MSAA off: 89.4 ms  (MSAA is free at this resolution, leave it on)
      ARGB32 buffers, MSAA 2x: 73.1 ms  (rb-wait 34.4, rb-copy 14.2)
    GPU work is only about 20 ms/frame; (rb-wait - rb-copy) estimates it, because both reads
    copy the same amount.

	v15

    - Fixed BVH export being inaccurate especially on the arms, hands and spine
    - Fixed end sites of fingers, toes, breasts and face being misaligned with model in BVH export
	- Added option to export BVH with unoriented rest pose if intention is to later reimport a modified motion with VAM BVH player
	>>> The DAZ-standard BVH rest pose (bind pose with relaxed arms) is different from the VAM/DAZ zero-rotation internal rest pose (axis-aligned T-pose). VAM BVH player currently does not account for this difference which leads to inaccurate results when importing a standard BVH with the default DAZ bind pose (same inaccuracy as old v14). The unoriented rest pose does not align with a VAM or DAZ 3D model but produces correct result when loaded into VAM BVH player. The unoriented rest skeleton could also be used as a retargeting target in an external application if the intention is to load an authored motion into BVH player.
	- Fixed exported BVH FPS interpreted as one less by Blender importer due to rounding down instead of rounding to nearest
	- Fixed BVH export could output very small values in exponential notation
	
    v14

    - Added BVH animation export so you can edit and utilize VaM mocap, behavior and animations externally.
    - The export respects all bone morphs on the rig and you get a 1:1 match with VaM obj export T-pose and can reimport via BVH player
    - When exporting to Blender, you need to set BVH import coordinate system to Y up, -Z forward.
    >>> I recommend the Enhanced BVH plugin for Blender, which can export BVH to a different coordinate system (such as VaM) and also apply the BVH to an existing rig
    - When exporting to DAZ and related software, you can set scale to be in centimeters.

    v13
    
    (v13b)
    - Fixed bug with cannot start new recording if recorded full length of specified seconds once
    - Fixed bug with asking to overwrite a frame when using pause after reaching full length of specified seconds
    - Fix wav file name frame number 1 too high
    - Fix rendering one frame too many

    (v13)
    - Added audio recording when recording video. Audio is recorded at the position of the rendering camera (the control holding the plugin), not the main game view. Audio is saved as a WAV file to the video folder.
    > Audio sample range should usually remain at 32768 but if unexpectedly there are popping noises in the recording you may try reducing this by a notch or two.
    - Video and audio recording can now be paused and resumed (within the same game session). Escape pauses recording if the checkbox is ticked, or if you tick the checkbox afterwards and record again.
    > Pausing recording does not pause any audio playback in the scene, you could use freeze motion/sound for this functionality
    > The total recorded audio is written to a new file with each pause, this seems better than waiting for the user to finalize a single audio file
    - fixed a bug with incomplete cleanup on reload/remove plugin
    - Known issue: Improved PoV plugin (hiding head and hair) does not work in this plugin. Simplest solution for VR180 and flat probably to make character bald and place camera just in front of eyes instead of inside

    v12

    - Added support for command buffer effects
        -> Subsurface Scattering Skin is partially broken because of camera-based effects inside the plugin
    - Added support for post processing effects such as MacGruber's PostMagic
        > Some post processing effects don't work correctly in a VR render. This may be partially ameliorated by using "smooth stitching" functionality. If you cannot get good results you have to use post-processing in a video edtor.
        > Some post processing effects don't work correctly with exporting transparency

    v11

    - Added panoramic stereo mode for VR render: Each pixel column is rendered from the correct position, creating seamless accurate stereo in all view directions except directly up and down.
    >>> This option is around 15-30 times slower than the normal method. However, very low VRAM cost also allows maximum rendering quality next to accurate stereo. VaM will be unresponsive while rendering out a frame.
    - Full support for transparency with semi-transparent clothing and materials in all cases thanks to contribution by kuler. Note this new method is slightly slower and slightly increases VRAM usage but better results, the old method is no longer available.
    - Reduced VRAM consumption for all stereo renders by 30-40% and remove reduce vram option (using different method)
    - Added camera target option to automatically make camera look at an object. Works best with an Empty target and parenting it to your target object, since you cannot select a specific sub-control of an atom inside the plugin.
    - Empty sphere of camera and target can now stay visible when empty is deselected to make it possible to select from the scene instead of menu without needing symbols for whole scene
    - Added "start playback unfreezes motion" option for scenes which don't use scene animation for motion
    - Stereo VR preview for normal and panoramic mode is now from center of both eyes instead of left eye, except when using stereoscopic background

    v10
    
    - Added triangular mapping for stereo 360° VR with pivoting eyes. Scene will be built from 3x3 120°+ FOV cameras instead of cube, reducing seams to 3 (1 directly behind viewer, 2 on sides)
    - Custom seam texture and color can be chosen, seam hiding now has parallax which can make it less distracting
    - Issue: some materials and items are invisible when outputting transparency and there is nothing behind them, these items don't seem to write to alpha or z-buffer
        >>> default transparency to off since most people will not use it by default and would rather see semi-transparent material correctly
        >>> you can now choose a background color and use it to chroma key in an external software to preserve transparency in these cases
        >>> preview now reflects user choice in transparency and updates instantly when changing transparency settings
    - Video render progress is now a GUI bar with time left estimation instead of spamming console
    - Empty's sphere is now invisible in preview when using empty to host the plugin

    v9
    
    - You can now render the background directly to the output and don't have to composite in an external editor if you don't need advanced compositing features
    - You can now load a video file as a background source and directly composite it into the output (Note: No support for x265 codec which applies to some high-resolution VR videos)
        - Note: May rarely get into a bugged state where you can't composite with video even after reloading plugin. Have to restart VaM and it should work.
    - You can now load a stereo image or video as a background source and specify the 3D layout
    - Implemented feature "Rotate Eyes Horizontally" for stereo VR. The eye pair will be rotated around a pivot for each of the horizontal directions, so stereopsis will be correct in all directions. However vertical seams will appear, which are more apparent the closer an object is.
        - You can choose to hide the seams with black but this seems to work poorly because of stereoscopy unaccounted for
    - Fixed a bug where errors would be spammed until settings were changed if initial loading of the shader took longer than 1 frame.    
    - Experimental option to reduce VRAM when rendering stereo by using a single cubemap rendered twice per frame. Performance -33%
    - change over-under 360 layout to top-right bottom-left
    - Render progress information

    v8

    - You can now preview the VR render in real time, at the quality level of the final render. This should make it much easier to position things accurately and judge impact of cubemap resolution, smooth stitching and MSAA settings.
    - You can now load a background image into the preview window. This makes it easy to composite a render into existing VR or flat footage by matching lighting and positioning, or FOV for flat content.
    - Correction to v6 note: smooth stitching actually improves results in all cases, but the improvement can be quite subtle in VR for some scenes. But it is apparent when adjusting smooth stitching in the real time preview.
    - Preview is 2:1 aspect ratio for 360 degree VR
    - Info text to vertical middle since the UI is getting too big
    
    v7
    
    - Added transparency support for VR and flat renders. This allows compositing multiple VR videos together or compositing Virt-a-Mate VR footage into real-life VR footage.
        Note: Loading any scene with PostMagic disables transparency everywhere until you restart VaM
    - Preview window can stay open permanently for positioning scene elements relative to camera
    - Improved crosshair and added borders to preview window so it's clearly visible in empty scenes used when rendering transparent footage
    - Fixed last small bug with field of view on preview camera when changing aspect ratio in VR context
    - Reduce default preview FOV to 120

    v6
    
    - fixed video recording not actually stopping automatically for non-integer recording times
    - added preview resizing and preview crosshair
    - preview window is now always square when rendering VR
    - added support for LilyRender360 smooth stitching
    - increased default preview FOV to 140 to better estimate VR view
    - default MSAA to off, filename empty
    - remove infobox due to lack of space

    v5

    - Fixed incorrect field of view calculation for preview and flat renders
    - Fixed preview window in wrong color space due to Unity bug
    - Preview window remains open during render to verify correct orientation

    1.3
    
    - Added 2:1 resolutions and more options for 1:1 resolutions

    1.2
    
    - Now using Unity capture time setting for frame rate control, leaving physics rate untouched

    1.1

    - Added flat video recording, with supersampling by MacGruber.
    - Mute all sound while recording.
    - Added preview window.
    - Added hotkeys.
    - Fixed non-standard resolution aspect ratios
    - Reduce VRAM consumption slightly.
    - Improve memory estimate (maybe)
    - Added warnings for texture sizes and VRAM consumption exceeding capabilities of GPU.

    1.0

    Intitial release

---------------------
    performance

    // 8k 2048 2MSAA -> 123 frames per minute -> 487 ms per frame
    // cubemap conversion: 127 ms per frame = 25%
    // non-encoding total: 154ms
    // endoding jpeg: 333ms = 70%
    // total jpeg: 487
    // endoding png: 1331ms = 90%
    // total png: 1485
 */

using UnityEngine;
using UnityEngine.XR;
using UnityEngine.UI;
using UnityEngine.Events;
using UnityEngine.PostProcessing;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System;
using System.Diagnostics;
using MeshVR;
using MVR.FileManagementSecure;
using MacGruber;
using Request = MeshVR.AssetLoader.AssetBundleFromFileRequest;
using UnityEngine.Video;
using System.Threading;
// Timeline 的 timeMode 只能按名字取：System.Reflection 被 VaM 沙箱整命名空间禁掉，
// System.Linq.Expressions 在 .NET 2.0/3.5 档里又没有按名字取成员的 API。
// TypeDescriptor 只认属性，但 Timeline 这两处正好都是属性。详见 GetMember 的注释。
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using UnityEngine.Rendering;
using Unity.Collections;
using UnityEngine.Audio;

namespace VrLive
{
    public partial class VRLive : MVRScript
    {

        private static readonly List<string> RENDERMODE_NAMES = new List<string>() {
            "平面",
            "VR180 立体",
            "VR360 立体",
            "VR180 单眼",
            "VR360 单眼"
        };

        private static readonly List<string> STEREOMODE_NAMES = new List<string>() {
            "每眼5面渲染",
            "每眼2面渲染",
            "每眼1面（固定视角，FOV 见下）"
        };

        // 索引即常量值：回调里用名字反查 STEREOMODE_NAMES 的下标。
        const int STEREO_STATIC = 0;        // 每眼 5 面：6 面立方图跳掉背面
        const int STEREO_DUAL_120 = 1;      // 每眼 2 面：上下各 120°×90°，俯仰 ±45°
        const int STEREO_SINGLE140 = 2;     // 每眼 1 面：正前方一块方形视锥

        // 分段方案的 3 段布局，UI 不暴露。保留它是给「分段材质没读到」留兜底：
        // 那条路上 skipSides 会只渲前/上/下三面，布局从这里来。
        const int STEREO_COLUMN = 3;

        // 三个分段模式的共同点：都走 RenderSegments + SegmentsToEquirect，
        // 都不碰 cubemap。集中一处，省得每次加模式漏掉某个 if。
        bool IsSegmentMode()
        {
            return stereoMode == STEREO_COLUMN || stereoMode == STEREO_DUAL_120
                || stereoMode == STEREO_SINGLE140;
        }

        // 单眼 1 面档的 FOV，九档 90 / 100 / ... / 170（步长 10，起点 90）。
        // 滑块是连续的（JSONStorable 里没有步长这一说），所以每次读都吸附到
        // 90 + 10k —— 读的地方有 BuildSegmentPlan、状态行两处，集中在这里吸
        // 一次，别让「104.37°」这种东西漏进去。
        //
        // 2026-11-23 的调参史（路自己扫的，记着省得重来）：
        //   20:51  90~170 步长 20，五档 —— 1024² 全平，2048² 台阶状
        //          （90°=62、110°=38，之后 32~37 不再恶化）。
        //   21:10  90~110 步进 1，想量那道崖的形状 —— **毫无规律**。
        //   21:33  退回九档步长 10。结论：那条曲线不是「采样不够细」的问题，
        //          同一档重复测的抖动比相邻档之间的差还大。别再往细里扫。
        //
        // 唯一稳的观测是 21:33 之后这一条：**单眼 1 面已经稳定快于单眼 2 面**。
        // 早期「140° 单面只有 25 fps」那次再没复现过，当时大概率撞上了
        // 某个一次性状态（显存分配 / shader 变体编译 / 首帧阴影重建），
        // 不该当成设计参数去优化。别再拿那次当基准算 ms/Mpx。
        float SingleFovDeg()
        {
            float v = (singleFovChooser != null) ? singleFovChooser.val : 140f;
            v = 90f + Mathf.Round((v - 90f) / 10f) * 10f;
            return Mathf.Clamp(v, 90f, 170f);
        }

        // ---- 相机角分辨率：所有源 RT 尺寸的唯一来源 ----
        //
        // 每张 RT 的宽 = 该相机的水平 FOV × AngRes()，高 = 垂直 FOV × AngRes()。
        // 这样「画质」只有一个入口，换模式不会顺手把清晰度也换掉。
        float AngRes()
        {
            return (angResChooser != null) ? angResChooser.val : DEFAULT_ANG_RES;
        }

        // 由 FOV（度）算 RT 边长。对齐 8：D3D 的 MSAA resolve 与块压缩都按块走，
        // 非 8 倍数会多出一次边界处理，也让取整误差随尺寸漂移。
        int FovToPixels(float fovDeg)
        {
            int n = Mathf.RoundToInt(fovDeg * AngRes());
            n &= ~7;
            return Mathf.Max(64, n);
        }

        // 立方图每面覆盖的角度。平滑拼接重叠不为 0 时与 RenderCubemap 里给相机的
        // fieldOfView 用同一个式子 —— 两处必须一致，否则重采样会错位。
        float CubeFaceFovDeg()
        {
            if (lilyRenderOverlap == 0f) return 90f;
            return 2f * Mathf.Atan(1f + lilyRenderOverlap) * Mathf.Rad2Deg;
        }

        // 名字必须与 STEREOMODE_NAMES 逐字一致：回调拿这里的字符串去那边 FindIndex。
        private static readonly List<string> STEREOMODE_NAMES_SHORT = STEREOMODE_NAMES;

        // 输出方式二选一。索引 0 = 推流，索引 1 = 存文件。
        public static readonly List<string> STREAM_TARGET_NAMES = new List<string>() {
            "推流（HTTP 直播）",
            "存储到文件"
        };

        public static readonly List<string> KERNEL_NAMES = new List<string>() { "线性（模糊）", "Lanczos 3（锐化）" };
        public const int KERNEL_LINEAR = 0;
        public const int KERNEL_LANCZOS3 = 1;

        private static readonly List<string> ASPECTRATIO_NAMES = new List<string>() {
            "36:9",
            "32:9",
            "21:9",
            "16:9",
            "16:10",
            "4:3",
            "2:1",
            "1:1"
        };

        private static readonly List<Vector2Int>[] RESOLUTION_VALUES = new List<Vector2Int>[] {
            new List<Vector2Int>() { // 36:9
				new Vector2Int(1600, 400),
                new Vector2Int(3200, 800),
                new Vector2Int(6400, 1600)
            },
            new List<Vector2Int>() { // 32:9
				new Vector2Int(2048, 576),
                new Vector2Int(2560, 720),
                new Vector2Int(3840, 1080),
                new Vector2Int(5120, 1440),
                new Vector2Int(7680, 2160),
            },
            new List<Vector2Int>() { // 21:9
				new Vector2Int(2560, 1080),
                new Vector2Int(3440, 1440),
                new Vector2Int(5120, 2160)
            },
            new List<Vector2Int>() { // 16:9
				new Vector2Int(1280, 720),
                new Vector2Int(1920, 1080),
                new Vector2Int(2560, 1440),
                new Vector2Int(3840, 2160),
                new Vector2Int(5120, 2880),
                new Vector2Int(5888, 3312),
                new Vector2Int(6784, 3816),
                new Vector2Int(7680, 4320),
                new Vector2Int(10240, 5760),
                new Vector2Int(11776, 6624),
                new Vector2Int(15360, 8640)
            },
            new List<Vector2Int>() { // 16:10
				new Vector2Int(1280, 800),
                new Vector2Int(1440, 900),
                new Vector2Int(1920, 1200),
                new Vector2Int(3840, 2400),
                new Vector2Int(7680, 4800)
            },
            new List<Vector2Int>() { // 4:3
				new Vector2Int(800, 600),
                new Vector2Int(1024, 768),
                new Vector2Int(2048, 1536),
                new Vector2Int(4096, 3072),
                new Vector2Int(8192, 6144),
            },
            new List<Vector2Int>() { // 2:1
				new Vector2Int(1280, 640),
                new Vector2Int(1920, 960),
                new Vector2Int(2560, 1280),
                new Vector2Int(3840, 1920),
                new Vector2Int(5120, 2560),
                new Vector2Int(5888, 2944),
                new Vector2Int(6784, 3392),
                new Vector2Int(7680, 3840),
                new Vector2Int(10240, 5120),
                new Vector2Int(11776, 5888),
                new Vector2Int(15360, 7680)
            },
            new List<Vector2Int>() { // 1:1
                new Vector2Int(256, 256),
                new Vector2Int(512, 512),
                new Vector2Int(1024, 1024),
                new Vector2Int(1920, 1920),
                new Vector2Int(2048, 2048),
                new Vector2Int(2560, 2560),
                new Vector2Int(3840, 3840),
                new Vector2Int(4096, 4096),
                new Vector2Int(5120, 5120),
                new Vector2Int(5888, 5888),
                new Vector2Int(6784, 6784),
                new Vector2Int(7680, 7680),
                new Vector2Int(8192, 8192),
                new Vector2Int(10240, 10240),
                new Vector2Int(11776, 11776),
                new Vector2Int(15360, 15360)
            }
        };

        private static readonly List<string>[] RESOLUTION_NAMES = new List<string>[] {
            new List<string>() { // 36:9
				"1600x400",
                "3200x800",
                "6400x1600"
            },
            new List<string>() { // 32:9
				"2048x576",
                "2560x720",
                "3840x1080 (DFHD)",
                "5120x1440 (DQHD)",
                "7680x2160 (DUHD)",
            },
            new List<string>() { // 21:9
				"2560x1080 (WFHD)",
                "3440x1440 (WQHD)",
                "5120x2160 (4K WUHD)"
            },
            new List<string>() { // 16:9
				"1280x720 (HD)",
                "1920x1080 (FHD)",
                "2560x1440 (QHD)",
                "3840x2160 (4K UHD)",
                "5120x2880 (5K)",
                "5888x3312 (6K)",
                "6784x3816 (7K)",
                "7680x4320 (8K UHD)",
                "10240x5760 (10K)",
                "11776x6624 (12K)",
                "15360x8640 (16K)"
            },
            new List<string>() { // 16:10
				"1280x800 (WXGA)",
                "1440x900 (WXGA+)",
                "1920x1200 (WUXGA)",
                "3840x2400 (2x WUXGA)",
                "7680x4800 (4x WUXGA)"
            },
            new List<string>() { // 4:3
				"800x600 (SVGA)",
                "1024x768 (XGA)",
                "2048x1536 (2x XGA)",
                "4096x3072 (4x XGA)",
                "8192x6144 (8x XGA)"
            },
            new List<string>() { // 2:1
				"1280x640",
                "1920x960",
                "2560x1280",
                "3840x1920 (4K)",
                "5120x2560 (5K)",
                "5888x2944 (6K)",
                "6784x3392 (7K)",
                "7680x3840 (8K)",
                "10240x5120 (10K)",
                "11776x5888 (12K)",
                "15360x7680 (16K)"
            },
            new List<string>() { // 1:1
				"256x256",
                "512x512",
                "1024x1024",
                "1920x1920",
                "2048x2048",
                "2560x2560",
                "3840x3840 (4K)",
                "4096x4096",
                "5120x5120 (5K)",
                "5888x5888 (6K)",
                "6784x6784 (7K)",
                "7680x7680 (8K)",
                "8192x8192",
                "10240x10240 (10K)",
                "11776x11776 (12K)",
                "15360x15360 (16K)",
            }
        };

        private static readonly List<int> FRAMERATE_VALUES = new List<int>() { 30, 36, 40, 45, 60, 72, 80, 90, 120, 144, 165, 240, 288 };

        private static readonly List<string> FRAMERATE_NAMES = new List<string>() { "30", "36", "40", "45", "60", "72", "80", "90", "120", "144", "165", "240", "288" };

        public static readonly List<int> MSAA_VALUES = new List<int>() { 1, 2, 4, 8 };
        public static readonly List<string> MSAA_NAMES = new List<string>() { "关闭", "2x", "4x", "8x" };
        public static readonly List<string> FORMAT_NAMES = new List<string>() { "PNG（无损，大且慢）\n支持透明", "JPEG（有损，小且快）\n不支持透明" };
        public const int FORMAT_PNG = 0;
        public const int FORMAT_JPG = 1;

        private static readonly int[] DEFAULT_RESOLUTION_IDX = new int[] { 1, 1, 0, 7, 2, 1, 7, 11 };

        private const int DEFAULT_RENDERMODE_IDX = 1;
        private const float DEFAULT_IPD = 64;
        // 相机角分辨率默认 22 px/度：3840 宽铺 180° 是 21.3，所以 22 意味着
        // 「源图不比 8K 输出软」。下限 10、上限 55 见 angResChooser 那段。
        private const float DEFAULT_ANG_RES = 22f;
        private const int DEFAULT_ASPECTRATIO_IDX = 6;
        // MSAA 默认 2x，段纹理 mipmap 默认关 —— 与 v1.4.7 一致。
        //
        // 曾经反过来试过（mip 开 + MSAA 关），被实测否掉：默认输出是 8K，
        // 每眼 3840 宽铺 180° = 21.3 px/度，而角分辨率默认 22，源/输出比 1.03，
        // 复合阶段几乎没有缩小 → 硬件永远选 mip0，mip 链白建、一次不采。
        // 8K 下的锯齿来自几何边缘，只有 MSAA 治得了；mip 治的是缩小走样。
        // 要用 mip 的人是自己切到 4K 输出的（那里比值 2.06，正好 mip1）。
        // 注意：MSAA RT 不能带 mipmap（Unity 静默关掉），所以勾 mip 时必须先把
        // MSAA 拨到「关闭」，这是唯一需要配对的地方，代码不替用户联动。
        private const int DEFAULT_MSAA_IDX = 1;
        // JPEG by default: PNG encoding at 8K costs seconds per frame, and the frames are
        // almost always re-encoded into a video afterwards anyway.
        private const int DEFAULT_FORMAT = FORMAT_JPG;
        private const int DEFAULT_FRAMERATE_IDX = 4;

        private int myAspectRatioIdx = DEFAULT_ASPECTRATIO_IDX;
        private int myResolutionIdx = DEFAULT_RESOLUTION_IDX[DEFAULT_ASPECTRATIO_IDX];
        private int myMsaaLevel = MSAA_VALUES[DEFAULT_MSAA_IDX];
        private int myFileFormat = DEFAULT_FORMAT;

        private FreeControllerV3 mySelectedController = null;
        private bool myNeedSetup = true;

        // 加载耗时埋点：Init 结束 / 首次 Setup 结束各打一行（DEBUG_LOG 控制）。
        // 「点加载到出画面」= Init + VaM 自己的面板收尾 + 首次 Setup（建 RT、编 shader），
        // 只有把这三段分开计时，才知道慢在谁身上。
        private float tInitEnd;
        private bool firstSetupLogged;

        public static readonly string SCREENSHOT_DIRECTORY = "Saves/VR_Renders/";
        string myLilyRenderBundleURL = null;
        float lilyRetryAt;      // 下次允许重发 shaderbundle 请求的时刻（unscaledTime）
        string myDownsampleBundleURL = null;
        string mySegmentsBundleURL = null;

        int delayedInitCounter = 2;

        void DelayedInit()
        {
            // 「输出方式」是二选一 chooser，实际生效的是 streamHttp。
            // 场景里存的选择要同步过来，否则界面显示「存储到文件」而代码还在推流。
            if (streamTargetChooser != null)
            {
                streamHttp = (streamTargetChooser.val == STREAM_TARGET_NAMES[0]);
                RefreshStreamTargetLines();
            }
            // 地址为空就填本机检测结果（控件刚建好、场景里还没有值时是空串）。
            if (streamHostChooser != null && string.IsNullOrEmpty(streamHostChooser.val))
                streamHostChooser.val = GetLanIp() + ":" + DEFAULT_HTTP_PORT;

            originalAudioListener = GameObject.FindObjectOfType<AudioListener>()?.gameObject;
            if (originalAudioListener != null)
            {
                originalVelocityUpdateMode = originalAudioListener.GetComponent<AudioListener>().velocityUpdateMode;
                originalAudioListener.GetComponent<AudioListener>().enabled = false;
                Destroy(originalAudioListener.GetComponent<AudioListener>());
            }
            else
            {
                SilentLog("VRLive: Note: No existing AudioListener in scene");
                originalVelocityUpdateMode = AudioVelocityUpdateMode.Auto;
            }

            containingAtom.mainController.gameObject.AddComponent<AudioListener>();
            containingAtom.mainController.gameObject.GetComponent<AudioListener>().velocityUpdateMode = originalVelocityUpdateMode;
        }

        public override void Init()
        {
            // 计时埋点：加载慢的时候要知道慢在哪一段（BuildUI / 资产包 / 其余）。
            // 只打一行，正常用户看不出区别，排查时是唯一的依据。
            float tInit = Time.realtimeSinceStartup;
            myNeedSetup = true;

            myLilyRenderBundleURL = Utils.GetPluginPath(this) + "/VRRenderer.shaderbundle";
            Request request = new AssetLoader.AssetBundleFromFileRequest { path = myLilyRenderBundleURL, callback = OnLilyRenderBundleLoaded };
            AssetLoader.QueueLoadAssetBundleFromFile(request);

            myDownsampleBundleURL = Utils.GetPluginPath(this) + "/MacGruber_Convolution.shaderbundle";
            request = new AssetLoader.AssetBundleFromFileRequest { path = myDownsampleBundleURL, callback = OnDownsampleBundleLoaded };
            AssetLoader.QueueLoadAssetBundleFromFile(request);

            // 分段球面的 shader。读不到只是让「上中下 / 上下」退回 5 面立方图，
            // 不影响任何已有模式，所以这里不做失败告警。
            mySegmentsBundleURL = Utils.GetPluginPath(this) + "/VRLiveSegments.shaderbundle";
            request = new AssetLoader.AssetBundleFromFileRequest { path = mySegmentsBundleURL, callback = OnSegmentsBundleLoaded };
            AssetLoader.QueueLoadAssetBundleFromFile(request);

            myContainingAtom = containingAtom;

            BuildUI();
            float tUi = Time.realtimeSinceStartup;

            timestamps = new List<float>(500);

            Camera.onPreRender += OnPreRenderCallback;
            // Camera.onPostRender += OnPostRenderCallback;

            previewCamera = CreateFlatCamera(containingAtom.mainController.transform);
            previewCamera.clearFlags = CameraClearFlags.SolidColor;
            previewCamera.targetTexture = previewTex;
            previewCamera.fieldOfView = flatVerticalFov;
            SyncCameraTransform();

            clearTex = new Texture2D(1, 1);
            clearTex.SetPixel(0, 0, new Color(0, 0, 0, 0));
            clearTex.Apply();

            blackTex = new Texture2D(1, 1);
            blackTex.SetPixel(0, 0, new Color(0, 0, 0, 1));
            blackTex.Apply();

            semiTex = new Texture2D(1, 1);
            semiTex.SetPixel(0, 0, new Color(0, 0, 0, 0.75f));
            semiTex.Apply();

            Transform origin = containingAtom.mainController.gameObject.transform;
            Transform t;
            if ((t = origin.parent) != null && t.gameObject.name == "reParentObject")
            {
                if ((t = t.Find("object")) != null)
                {
                    if ((t = t.Find("rescaleObject")) != null)
                    {
                        if ((t = t.Find("SphereRender")) != null)
                        {
                            if (t.gameObject.GetComponent<MeshRenderer>() != null)
                            {
                                sphereObject = t.gameObject;

                                int layer = LayerMask.NameToLayer("UI");
                                if ((t.gameObject.layer & layer) != layer)
                                {
                                    sphereLayerChanged = true;
                                    sphereObject.layer |= layer;
                                }
                            }
                        }
                    }
                }
            }

            myNeedSetup = true;

            PreviewLogInit();

            // 走 DebugLog 壳子：DEBUG_LOG=false 时整条不执行（发行版零日志），
            // 排查加载慢时把它改 true 才有这一行。
            DebugLog("[VRLive] Init 用时 " + ((Time.realtimeSinceStartup - tInit) * 1000f).ToString("F0")
                + " ms，其中 BuildUI " + ((tUi - tInit) * 1000f).ToString("F0") + " ms");
            tInitEnd = Time.realtimeSinceStartup;
        }

        // 「整个进程要走了」的标记。Unity 在销毁对象之前先调 OnApplicationQuit，
        // 用它把「换场景 / 移除插件」和「关掉 VaM」两种情况分开。
        bool quitting;

        void OnApplicationQuit()
        {
            quitting = true;
            // 打点：退出排查用。下一行出现 = 我们的退出分支进来了；
            // 若卡死日志里没有这一行，说明卡在我们之前，跟插件的收尾无关。
            try { DebugLog("[VRLive] teardown-v2: OnApplicationQuit"); } catch (Exception) { }

            // ── 退出卡死的病根（不在我们这边） ──────────────────────────────
            // 2026-11-20 抓栈定位：主线程永远停在 mono_unity_jit_cleanup ->
            // mono_thread_suspend_all_other_threads；另一条线程停在
            // WS2_32!recvfrom，对应场景里 VAMLaunch 插件（hazmhox.vamlaunch.2）
            // 的 UdpClient.Receive 收包循环。只要那个端口收到一个包，recvfrom
            // 立刻返回，mono 就能挂起它，进程当场退出（实测两次）。
            //
            // 13:46 那次更进一步：C# 编译失败、插件根本没加载，VaM 照样卡死在
            // 同一位置 —— 所以这事不是我们引入的，是那个插件 + VaM 退出流程
            // 自身的问题。我们只是「顺手」把它救出来。
            //
            // 做法保持通用：不点名任何插件、不改别人的状态，只让原生层枚举本进程
            // 的全部 UDP 套接字各捅一个空包。必须用原生线程 —— 挂起风潮一来，
            // 托管线程会被一起冻住，正好在需要发包的那一刻停摆。
            try { NativeCommand("QUITKICK", 0); } catch (Exception) { }

            // 进程要走的当口只做一件事：把两条 socket 通道拍掉，不等任何回复。
            try { FrameDisconnect(); } catch (Exception) { }
            try { NativeDisconnect(); } catch (Exception) { }
        }

        private void OnDestroy()
        {
            float tDestroy = Time.realtimeSinceStartup;
            try { DebugLog("[VRLive] teardown-v2: OnDestroy 开始"); } catch (Exception) { }
            // 每一组收尾各自 try。以前是一个大 try 包住全部，结果 AudioListener
            // 那段在对象已在销毁时报空引（日志里的 "Can't add component to object
            // that is being destroyed" 就是它），后面的清理全被跳过。
            try { SetOtherCamerasHidden(false); }
            catch (Exception) { }
            // 锁定帧率是我们自己按下去的，撤插件时一定要收回来。
            try { RestoreCaptureFramerate(); }
            catch (Exception) { }

            // 相机还开着就让它停下，否则码流文件不 flush。只在「换场景 / 移除插件」
            // 时发命令；整个进程要走时不发 —— 原生层自己的 DETACH 分支会把会话
            // 收干净（日志里 VRLive_Detach 一直返回 1），而退出阶段每多发一条命令
            // 就多一次可能卡住的机会。
            try
            {
                if (streamOn && !quitting)
                {
                    streamOn = false;
                    try { NativeCommand("STOP", 2); } catch (Exception) { }
                }
            }
            catch (Exception) { }

            // 音轨：正常换场景时走完整收尾（AUDIOCLOSE 会把 wav 头里的两个长度
            // 补上，少了它文件多数播放器不认）。进程退出时只停 AudioRenderer、
            // 不发命令 —— 和上面 STOP 同一个理由，那个时刻每多发一条命令就多
            // 一次卡住的机会；原生层在自己的 DETACH 分支里会把文件补好再关。
            try { EndAudioCapture(quitting); } catch (Exception) { }

            try
            {
                if (!quitting)
                {
                    // 让原生控制线程自己收摊，进程退出时就不用去强杀一个还阻塞在
                    // accept 里的线程。注意它的回复可能永远不来（对方已经 close），
                    // 所以里面靠 Poll 截止，不会无限等。
                    //
                    // 只在「这个实例连上过原生层」或「探测说原生层是活的」时才发：
                    // 原生层根本没加载的时候，这条命令只会在 Connect 上空等一个
                    // 连接预算（150 ms），换来一个必然的异常。
                    if (nativeLinked || natState == NAT_OK)
                        NativeCommand("SHUTDOWN", 1);
                }
            }
            catch (Exception) { }

            // socket 关闭必须在最前面、且各自独立：这是唯一能保证「不留阻塞线程」
            // 的动作，不能因为前面的某一步抛异常而被跳过。
            try { NativeDisconnect(); } catch (Exception) { }   // 常驻控制通道
            try { FrameDisconnect(); } catch (Exception) { }    // 帧通道

            try { SyncSelectionVisibility(); } catch (Exception) { }
            try { Camera.onPreRender -= OnPreRenderCallback; } catch (Exception) { }
            // Camera.onPostRender -= OnPostRenderCallback;

            try
            {
                if (equirectSbs != null)
                {
                    DestroyRT(equirectSbs);
                    equirectSbs = null;
                }
            }
            catch (Exception) { }

            try
            {
                if (sphereLayerChanged && sphereObject != null)
                    sphereObject.layer ^= LayerMask.NameToLayer("UI");

                if (targetSphereObject)
                    targetSphereObject.layer ^= LayerMask.NameToLayer("UI");
            }
            catch (Exception) { }

            // 音频监听复位。退出阶段 GameObject 往往已经在销毁，AddComponent 会
            // 直接返回 null（引擎只打一行 "Can't add component..."），所以每一步
            // 都要判空；进程要退出时干脆不做，省一次踩空。
            try
            {
                if (!quitting)
                {
                    GameObject currentAudioListener = GameObject.FindObjectOfType<AudioListener>()?.gameObject;
                    if (currentAudioListener != originalAudioListener && currentAudioListener != null)
                    {
                        AudioListener cur = currentAudioListener.GetComponent<AudioListener>();
                        if (cur != null)
                        {
                            cur.enabled = false;
                            Destroy(cur);
                        }
                    }

                    if (originalAudioListener != null)
                    {
                        AudioListener back = originalAudioListener.AddComponent<AudioListener>();
                        if (back != null) back.velocityUpdateMode = originalVelocityUpdateMode;
                    }
                }
            }
            catch (Exception) { }

            try
            {
                DestroyRT(previewTex);
                Destroy(previewCamera);
                Destroy(blackTex);
                Destroy(semiTex);
                if (previewBackground != null)
                    Destroy(previewBackground);

                if (renderCamParentObj != null)
                    EndVRPreview();

                if (go != null)
                    Destroy(go);
            }
            catch (Exception) { }

            try { Utils.OnDestroyUI(); }
            catch (Exception e) { SilentErr(e.ToString()); }

            // 故意不调 DoneWithAssetBundleFromFile：一调 VaM 的引用计数就归零，
            // 它会把 shaderbundle 卸掉（日志里 "Unloading unused asset bundle ...
            // /VRLive/VRRenderer.shaderbundle"）。换场景时旧实例卸、新实例再请求，
            // 中间那个竞态会让新实例永远拿不到材质 —— 预览黑、相机编黑帧，
            // 而且一句报错都没有（2026-11-20 实机踩了半个上午）。
            // 代价只是几个 MB 的 bundle 常驻，比起「黑屏且无从恢复」划算得多。
            // myLilyRenderBundleURL / myDownsampleBundleURL 保留，供重新请求用。

            try
            {
                DebugLog("[VRLive] teardown-v2: OnDestroy 结束 " 
                    + ((Time.realtimeSinceStartup - tDestroy) * 1000f).ToString("F0") + " ms");
            }
            catch (Exception) { }
        }

        bool requestingSetup;

        void OnGUI()
        {
            // HUD 放在所有早退之前：它只跟「相机开没开」有关，跟选没选中这个
            // atom、预览窗口开没开都无关 —— 开流时人在别的 atom 上操作很正常。
            try { DrawDesktopHud(); }
            catch (Exception e)
            {
                // 只报第一次：真抛的话每帧一条会把日志刷爆，而第一条就够定位。
                if (!hudErrorLogged)
                {
                    hudErrorLogged = true;
                    try { DebugLog("VRLive | HUD 异常（只报第一次）：" + e); } catch (Exception) { }
                }
            }

            // 只看这一个开关：勾了就画，不勾就不画，跟当前选中哪个 atom 无关。
            // 原来还夹着「atom 是否被选中」和 bRendering（从 VRRenderer 抄来的
            // 死字段，全文只赋过 false），于是"取消勾选后要切走 atom 才消失"，
            // 语义绕得没人猜得到。
            if (!previewStaysOpenChooser.val) return;
            if (previewChooser.val && Event.current.type.Equals(EventType.Repaint) && previewTex != null)
            {
                int width = previewTex.width;
                int height = previewTex.height;
                int pad = (int)(Screen.width * previewPadding);
                Rect previewRect;
                float barHeight = 18;

                // 开流时 HUD 占着屏幕最下面两行，预览窗口整体上移给它让位；
                // 停流后 HUD 消失，窗口回到底边（不常驻上移，免得挡住上面）。
                float hudReserve = streamOn ? HudBottomReserve() : 0f;
                float previewY = Screen.height - height - pad - hudReserve;
                if (previewY < pad) previewY = pad;   // 窗口太高时别顶出屏幕上沿
                previewRect = new Rect(Screen.width - width - pad, previewY, width, height);
                GL.sRGBWrite = true;

                Texture backgroundTexture;
                if (previewBackground != null)
                    backgroundTexture = previewBackground;
                else if (videoPlayer != null && videoPlayer.texture != null)
                    backgroundTexture = videoPlayer.texture;
                else
                    backgroundTexture = null;

                if (backgroundTexture != null)
                {
                    Rect sourceRect = default(Rect);
                    if (backgroundStereoLayout == BG_MONO)
                        sourceRect = new Rect(0, 0, 1f, 1f);
                    else if (backgroundStereoLayout == BG_LEFTRIGHT)
                        sourceRect = new Rect(0, 0, 0.5f, 1f);
                    else if (backgroundStereoLayout == BG_RIGHTLEFT)
                        sourceRect = new Rect(0.5f, 0, 0.5f, 1f);
                    else if (backgroundStereoLayout == BG_DOWNUP)
                        sourceRect = new Rect(0, 0f, 1f, 0.5f);
                    else if (backgroundStereoLayout == BG_UPDOWN)
                        sourceRect = new Rect(0, 0.5f, 1f, 0.5f);
                    Graphics.DrawTexture(previewRect, backgroundTexture, sourceRect, 0, 0, 0, 0, new Color(0.5f, 0.5f, 0.5f, 0.5f));
                }
                if (!bFlatRender && equirectL != null)
                    Graphics.DrawTexture(previewRect, equirectL);
                else if (previewTex != null)
                    Graphics.DrawTexture(previewRect, previewTex);

                int borderWidth = 1;

                Rect topBorder = new Rect(previewRect.min.x - borderWidth, previewRect.min.y - borderWidth, previewRect.width + 2 * borderWidth, borderWidth);
                Rect bottomBorder = new Rect(previewRect.min.x - borderWidth, previewRect.max.y, previewRect.width + 2 * borderWidth, borderWidth);
                Rect leftBorder = new Rect(previewRect.min.x - borderWidth, previewRect.min.y - borderWidth, borderWidth, previewRect.height + 2 * borderWidth);
                Rect rightBorder = new Rect(previewRect.max.x, previewRect.min.y - borderWidth, borderWidth, previewRect.height + 2 * borderWidth);

                Graphics.DrawTexture(topBorder, Texture2D.whiteTexture);
                Graphics.DrawTexture(bottomBorder, Texture2D.whiteTexture);
                Graphics.DrawTexture(leftBorder, Texture2D.whiteTexture);
                Graphics.DrawTexture(rightBorder, Texture2D.whiteTexture);

                if (crosshairChooser.val)
                {
                    Texture2D backTex = semiTex;
                    Texture2D outerTex = Texture2D.whiteTexture;
                    Texture2D innerTex = blackTex;
                    Texture2D centerTex = Texture2D.whiteTexture;

                    int lineLength = (int)(width * 0.2f);
                    int offsetW = width - 1;
                    int offsetH = height - 1;

                    Rect backHLine = new Rect(previewRect.min.x, previewRect.min.y + offsetH / 2f, offsetW, 1);
                    Rect backVLine = new Rect(previewRect.min.x + offsetW / 2f, previewRect.min.y, 1, offsetH);

                    int outerLength = lineLength / 6;
                    Rect lineLeft = new Rect(previewRect.min.x, previewRect.min.y + offsetH / 2, outerLength, 1);
                    Rect lineRight = new Rect(previewRect.max.x - outerLength, previewRect.min.y + offsetH / 2, outerLength, 1);
                    Rect lineTop = new Rect(previewRect.min.x + offsetW / 2, previewRect.min.y, 1, outerLength);
                    Rect lineBottom = new Rect(previewRect.min.x + offsetW / 2, previewRect.max.y - outerLength, 1, outerLength);

                    Rect horizontalLine = new Rect(previewRect.min.x + offsetW / 2 - lineLength / 2, previewRect.min.y + offsetH / 2, lineLength, 1);
                    Rect verticalLine = new Rect(previewRect.min.x + offsetW / 2, previewRect.min.y + offsetH / 2 - lineLength / 2, 1, lineLength);

                    Rect horizontalLineSmall = new Rect(previewRect.min.x + offsetW / 2 - (3 * lineLength) / 10, previewRect.min.y + offsetH / 2, 2 * (3 * lineLength) / 10, 1);
                    Rect verticalLineSmall = new Rect(previewRect.min.x + offsetW / 2, previewRect.min.y + offsetH / 2 - (3 * lineLength) / 10, 1, 2 * (3 * lineLength) / 10);

                    Rect horizontalLineSmaller = new Rect(previewRect.min.x + offsetW / 2 - lineLength / 8, previewRect.min.y + offsetH / 2, lineLength / 4, 1);
                    Rect verticalLineSmaller = new Rect(previewRect.min.x + offsetW / 2, previewRect.min.y + offsetH / 2 - lineLength / 8, 1, lineLength / 4);

                    Rect dot = new Rect(previewRect.min.x + offsetW / 2 - 1, previewRect.min.y + offsetH / 2 - 1, 3, 3);

                    Graphics.DrawTexture(backHLine, backTex);
                    Graphics.DrawTexture(backVLine, backTex);
                    Graphics.DrawTexture(lineLeft, centerTex);
                    Graphics.DrawTexture(lineRight, centerTex);
                    Graphics.DrawTexture(lineTop, centerTex);
                    Graphics.DrawTexture(lineBottom, centerTex);
                    Graphics.DrawTexture(horizontalLine, outerTex);
                    Graphics.DrawTexture(verticalLine, outerTex);
                    Graphics.DrawTexture(horizontalLineSmall, innerTex);
                    Graphics.DrawTexture(verticalLineSmall, innerTex);
                    Graphics.DrawTexture(horizontalLineSmaller, centerTex);
                    Graphics.DrawTexture(verticalLineSmaller, centerTex);
                    Graphics.DrawTexture(dot, innerTex);
                }

                GL.sRGBWrite = false;
            }
        }

        private void Update()
        {
            try
            {
                handledPre = false;
                handledPost = false;

                // 界面文字自愈：每秒对一次账，被别处改回中文的标题/当前值改回来。
                // 正常情况下这一句只是 30 来次字符串比较。
                LocWatch();

                // 原生层健康检查：启动后几秒内探几次，出结果就不再跑。
                HealthTick();

                // 开流期间把「单眼分辨率 / 帧率 / 码率」三个滑块置灰，停了自动恢复。
                // 这三个值已经写进正在跑的编码会话，改滑块只会让面板骗人。
                LockStreamSetup();

                // 按钮冷却到点就恢复可点。忙的时候已经置灰，不用每帧重刷。
                if (!streamBusy && streamBusyUntil > 0f
                    && Time.realtimeSinceStartup >= streamBusyUntil)
                {
                    streamBusyUntil = 0f;
                    UpdateStreamButton();
                }

                // 停录后的音量淡入：EndAudioCapture 把音量压到 0 才切回硬件输出，
                // 这里负责「先闷 0.3 秒，再 0.25 秒爬到原值」。直接跳到原音量还会
                // 再「啵」一声，斜坡就没有台阶。
                if (volRampTarget >= 0f)
                {
                    float t = (Time.realtimeSinceStartup - volRampStart) / VOL_RAMP_SEC;
                    try
                    {
                        if (t >= 1f)
                        {
                            AudioListener.volume = volRampTarget;
                            volRampTarget = -1f;
                        }
                        else if (t > 0f)
                        {
                            AudioListener.volume = Mathf.Clamp01(volRampTarget) * t;
                        }
                    }
                    catch (Exception) { volRampTarget = -1f; }
                }

                // 自愈：任何把 streamOn 置 false 的路径（START 后续步骤失败、
                // 场景切换、热键）都不该把整台机器留在锁定帧率里 —— 那种状态
                // 下手感像掉到 0.3 倍速，很容易被当成 VaM 卡死。
                if (!streamOn)
                {
                    RestoreCaptureFramerate();
                    // 兜底：开流中途失败、场景切换这些路径也把阴影预算还回去
                    RestoreShadowBudget();
                }

                // 同一类自愈：相机没在跑却还挂着采样器、音量还被压成 0、或者
                // AudioRenderer 还开着（它会一直把音频扣在离线缓冲里 —— 表现就是
                // 整台机器没声音），都说明中途出了岔子。收干净。
                if (!streamOn && (audioTap != null || savedListenerVolume >= 0f || audioUseRenderer))
                {
                    try { EndAudioCapture(); } catch (Exception) { }
                }

                // Timeline 列表：Init 时别的 atom 往往还没实例化完，扫出来是空的。
                // 等场景真正加载完再补一次，之后只在按按钮时重扫 —— 这不是每帧该干的活。
                if (!timelineBooted && SuperController.singleton != null
                    && !SuperController.singleton.isLoading)
                {
                    timelineBooted = true;
                    RefreshTimelineInfo();
                }

                // 热键：F12 切相机。F11 是备用 —— F12 在不少机器上会被 Steam 的
                // 截图键、录屏软件或者别的全局钩子先吃掉，轮到 Unity 时已经收不到了。
                // 另外键盘焦点必须在 VaM 窗口上：先点一下画面再按。
                bool hotkey = Input.GetKeyDown(KeyCode.F12) || Input.GetKeyDown(KeyCode.F11);
                if (hotkey)
                {
                    NativeLog("hotkey pressed, streamOn was " + streamOn);
                    // 原生层不在时，热键也要拦。按钮那边有 HealthBlocksStart 挡着，
                    // 键盘没有 —— 放过去会走完整个开流前半段（切尺寸、算码率、降阴影），
                    // 最后卡在 8899 的连接上，白折腾一趟，还留下半套状态。
                    //
                    // ⚠ 只拦「开」，不拦「停」：停流任何时候都必须能停。
                    // ⚠ ESC 那段故意不在此列：它是「隐藏其他相机」的开关，
                    //   手滑关掉以后唯一的恢复手段就是再按一次，堵了就真回不来了。
                    if (!streamOn && HealthBlocksStart())
                    {
                        // 用第二行的 8 秒保留位，不调 HostError —— 那是给真故障用的，
                        // 手滑按错键不该在右上角刷红字。
                        hostErrorUntil = Time.unscaledTime + 8f;
                        if (streamStatLine2 != null)
                            streamStatLine2.val = "<color=#FF5252>" + T("原生层不可用，热键已忽略") + "</color>";
                    }
                    else
                    {
                        if (streamOn) StreamStop();
                        else StreamStart();
                        if (streamStat != null)
                            streamStat.val = T(streamOn ? "热键：已开始" : "热键：已停止");
                    }
                }
                // F10：抓一张双眼 SBS（开发期对照），见 VRLive.Shot.cs。
                // 和上面那组刻意分开：F12/F11 是开关流，有 HealthBlocksStart 一整套
                // 拦截（原生层不在就得拦）；截图走的是 Unity 自己的 ReadPixels，
                // 不依赖原生层，原生挂了照样能抓 —— 那正是排查时最需要的东西。
                if (Input.GetKeyDown(KeyCode.F10))
                {
                    ShotTake();
                }

                if (hideOtherCamsChooser != null && hideOtherCamsChooser.val
                    && Input.GetKeyDown(KeyCode.Escape))
                {
                    hideOtherCamsChooser.val = false;
                }

                // 推上一帧的渲染结果。Update 位于渲染管线之外，此刻没有任何
                // 相机在渲染，也没有排队的渲染命令 —— 编码器拿到的是一张
                // 已经写完、没人再动的纹理。代价是延迟一帧（约 16ms）。
                if (frameReadyForEncode)
                {
                    frameReadyForEncode = false;
                    float pushT0 = Time.realtimeSinceStartup;
                    StreamPushFrame();
                    float pushMs = (Time.realtimeSinceStartup - pushT0) * 1000f;
                    pushCostMsSum += pushMs;
                    if (pushMs > pushCostMsMax) pushCostMsMax = pushMs;
                    pushCostSamples++;

                    // 音频紧跟着这一帧取：captureFramerate 下每帧的样本数是固定的，
                    // 所以 WAV 时长天然等于「帧数 / 帧率」，不会跟视频错位。
                    // 放在推帧之后，单帧失败也不会少录一段。
                    RecordFrameAudio();

                    // 录制时长到了就停。放在音频之后：最后一帧的声音也不能少。
                    // 内部只有两个 bool 判断，没到点就返回。
                    StreamDurationTick();
                }

                UpdatePerfInfo();
                PreviewLogTick();

                if (delayedInitCounter > 0)
                {
                    delayedInitCounter--;
                    if (delayedInitCounter == 0)
                        DelayedInit();
                }

                if (leaveEmptySphereVisible.val)
                {
                    if (sphereObject != null)
                    {
                        sphereObject.active = true;
                        sphereObject.GetComponent<MeshRenderer>().enabled = true;
                    }

                    if (targetSphereObject != null)
                    {
                        targetSphereObject.gameObject.active = true;
                        targetSphereObject.GetComponent<MeshRenderer>().enabled = true;
                    }
                }

                insideUpdate = true;
                if (videoPlayer != null && videoPlayer.isPlaying && timeSlider != null)
                    timeSlider.slider.value = (float)videoPlayer.time;// timeChooser.val = (float)videoPlayer.time;
                insideUpdate = false;
                if (videoPlayer != null && videoNotPausedYet && videoPlayer.isPlaying)
                {
                    if (videoPlayer.frame > 2)
                    {
                        videoPlayer.Pause();
                        videoNotPausedYet = false;
                    }
                }

                if (renderEndedLastFrame)
                {
                    renderEndedLastFrame = false;
                    if (!bFlatRender && previewChooser.val)
                    {
                        BeginVRPreview();
                        myNeedSetup = true;
                        oldOverlap = -1;
                    }
                }

                if (myNeedSetup)
                {
                    float tSetup = Time.realtimeSinceStartup;
                    Setup();
                    if (!firstSetupLogged)
                    {
                        firstSetupLogged = true;
                        DebugLog("[VRLive] 首次 Setup 用时 "
                            + ((Time.realtimeSinceStartup - tSetup) * 1000f).ToString("F0")
                            + " ms，距 Init 结束 "
                            + ((tSetup - tInitEnd) * 1000f).ToString("F0") + " ms");
                    }
                }
            }
            catch (Exception e)
            {
                SilentErr(e.ToString());
            }
        }
    }
}
