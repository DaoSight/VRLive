// VRLive —— 立体方案本身：分段计划、每段相机、立方图、展开 shader 参数
// 拆分自 VRLive.cs（partial class）。改这里只需要看这一段职责。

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
    public partial class VRLive
    {

        // tan(70°) / tan(22.5°)：两种分段方案里反复用到的半视角正切。
        static readonly float TAN70 = Mathf.Tan(70f * Mathf.Deg2Rad);
        static readonly float TAN60 = Mathf.Tan(60f * Mathf.Deg2Rad);
        static readonly float TAN22_5 = Mathf.Tan(22.5f * Mathf.Deg2Rad);
        static readonly string[] SEG_PARAM_NAMES = { "_SegParams0", "_SegParams1", "_SegParams2" };
        Texture2D[] finalOutputTextures;
        bool encThreadingEnabled;
        int encBufferCount;
        int encPendingEncodes;
        int encErrorCount;
        string encFirstError;
        readonly Queue<int> encFreeBuffers = new Queue<int>();
        readonly object encLock = new object();
        RenderTexture equirectL, equirectR;

        // ---------------------------------------------------------- 分段球面
        //
        // 与 cubemap 路径的根本区别：立方体的「面」只能是 90°×90° 正方形，
        // 而这里每段是一个可以任意比例的透视视锥。于是能拿 140°×90° 这样的大面
        // 去盖半球，遍数从 5 降到 3（上下方案甚至 2）。
        //
        // 定量依据（矩形视锥立体角 Ω = 4·atan(ab/√(1+a²+b²))）：
        //   5 面 90°×90°     = 10.47 sr 盖 6.28 sr → 利用率 60%
        //   3 段 140/90 + 上下 90/45 = 5.09 sr      → 利用率 96%
        // 立方图有 40% 的渲染面积落在用不到的方向上，这才是它贵的原因 ——
        // 不是「cubemap」这个名字，而是 90° 面这个形状。
        //
        // 材质完全不参与：场景照常由透视相机渲成普通 RT，这里只是把颜色
        // 按方向重排到 equirect，开销与场景复杂度无关。
        void BuildSegmentPlan()
        {
            if (stereoMode == STEREO_COLUMN)
            {
                // 中段 140°(H)×90°(V)，上下段 90°×45°，俯仰 ±67.5°。
                // 中段的垂直边界是 cos(phi) ≥ |tan(theta)|，上段的恰好相反，
                // 两式互补 —— 这是它既无缺口也无重叠的原因。
                segCount = 3;
                segTanH = new float[3] { TAN70, 1f, 1f };
                segTanV = new float[3] { 1f, TAN22_5, TAN22_5 };
                segPitchDeg = new float[3] { 0f, 67.5f, -67.5f };
                // 中段管 ±45°，上下段各管剩下的 45°。接缝落在 ±45°，不在正中。
                segHalfWDeg = new float[3] { 45f, 22.5f, 22.5f };
                segCoverFovDeg = 140f;
            }
            else if (stereoMode == STEREO_DUAL_120)
            {
                // 上下两段，每段 120°(H) × 90°(V)，俯仰 ±45°。
                // 竖直正好拼满 180°（[0,90] ∪ [−90,0]），**零重叠**。
                //
                // 2026-11-24 从 140°×100° 改来，目的：同一块像素预算里抬中心密度。
                //   旧 140×100：3080×1336 = 4.09 Mpx，覆盖 3.21 sr，中心 9.8 px/度
                //   新 120×90 ：2640×1520 = 4.01 Mpx，覆盖 2.64 sr，中心 13.3 px/度
                // 面积几乎不变，覆盖少 18%，中心密度涨 36%。竖直的「平均」密度
                // 13.3 → 16.9 只是覆盖收缩的副作用，不是单独赚的。
                //
                // 实际覆盖形状（不是「±60 的方窗」）：赤道方向 ±51.3°（edge = 1.02），
                // phi = 30° 时 ±78°，phi = 45° 时 ±90°。因为赤道上方向在段坐标系里
                // 恒处于 −45° 仰角（ty ≡ tan45），赤道只受 tx 约束；仰角越高，ty 越松，
                // 方位就能张得越开。
                //
                // 零重叠是安全的：赤道正好是两段的公共边界（edge = 1.00 在 50.8°，
                // 1.02 在 51.3°），shader 的 (1.02 − edge) 保证那里权重 0.16 而不是 0，
                // wphi 各 0.5，两段仍能归一化混合 —— 那条 2% 余量本来就是为
                // 「边界相接」留的。代价是赤道采到的是两张片子最外一两行像素，
                // 而赤道正是 VR180 的正视方向，实机先盯这一条。
                // 想留重叠就抬 V：96 → 重叠 6°、h = 1688；100 → 重叠 10°、h = 1816。
                // 注意 V 只影响天顶天底和竖直覆盖，**赤道宽度与 V 无关**
                // （V ≥ 90 时 ty 项永远小于 tx 项，不参与 edge 的 max）。
                segCount = 2;
                segTanH = new float[2] { TAN60, TAN60 };
                segTanV = new float[2] { 1f, 1f };          // tan(90/2) = 1
                segPitchDeg = new float[2] { 45f, -45f };
                segHalfWDeg = new float[2] { 45f, 45f };
                // 水平方向**不做软切**（_CoverFov 给满画幅，见下面的算式）。
                //
                // 原式 2·atan(cos45·tanH) = 101.5° 算的是「赤道方向上视锥的水平
                // 边界」（tx = tanH 处），也就是 50.77° 半宽。它贴在赤道边界上，
                // 对赤道本身影响为零 —— 赤道真正的边界是 51.3°（edge = 1.02），
                // 比它还宽半度。所以那半个式子从来不是在裁赤道。
                //
                // 它裁的是**肩膀**：phi 越大，视锥的方位覆盖越宽（phi=30° 时能到
                // ±78°，phi=45° 时到 ±90°）。恒定 50.77° 把整幅裁成矩形，代价是
                // 上面那圈能看到的角落全被切掉。2026-11-24 路问「不切行不行」，
                // 结论是行：不切只多出肩膀，赤道一点不变，边界跟着视锥走。
                //
                // 给满画幅而不是删掉这段：shader 的 fade 在 halfCover 前 1° 内线性
                // 淡出，180 画幅下等于只在最边上 1° 羽化，正好兜住视锥边缘的纹理
                // clamp。360 画幅必须给 360，否则 |θ| 一大 fade 就归零、整幅变背景。
                segCoverFovDeg = b180Degrees ? 180f : 360f;
            }
            else if (stereoMode == STEREO_SINGLE140)
            {
                // 一段，俯仰 0：正前方 ±FOV/2 的方形视锥，像素 1:1（tanH == tanV）。
                // FOV 由「单眼1面FOV」滑块给，90~170（步长 10），越界的由
                // SingleFovDeg() 夹掉。
                //
                // 视锥之外没内容不是 bug：shader 里 wsum 为 0，返回背景色。它是
                // 「一遍换帧率」的代价 —— 一遍 = 60 fps，两遍 = 30 fps，这个台阶
                // 比 FOV 大小重要得多，所以档位只在这条路上做文章。
                //
                // 仰角半宽 = FOV/2：shader 的 wphi 判据是 |dphi| ≤ halfW + span/2，
                // 方形视锥的四角在 (FOV/2, FOV/2)、对角方向更远，但那一角本来就被
                // edge 判掉，wphi 只要不先于 edge 收紧即可。
                //
                // 同一个 RT 尺寸下，FOV 只改「这张方片代表多大角度」，中心像素密度
                // 反比于 tan(FOV/2)：90° 时 1.00、150° 时 3.73、170° 时 11.4。
                // 所以加 FOV 不花填充的钱（RT 一样大），代价全在边缘的透视畸变
                // 和中心的有效分辨率上 —— 实测里帧率对 FOV 的响应也确实乱，
                // 见 SingleFovDeg() 上面那段调参史。
                float fovDeg = SingleFovDeg();
                float tanHalf = Mathf.Tan(fovDeg * 0.5f * Mathf.Deg2Rad);
                segCount = 1;
                segTanH = new float[1] { tanHalf };
                segTanV = new float[1] { tanHalf };
                segPitchDeg = new float[1] { 0f };
                segHalfWDeg = new float[1] { fovDeg * 0.5f };
                segCoverFovDeg = fovDeg;
            }
            else
            {
                segCount = 0;
                segTanH = null;
                segTanV = null;
                segPitchDeg = null;
                segHalfWDeg = null;
                segCoverFovDeg = 0f;
            }
        }

        void CreateSegmentFaces()
        {
            if (segFaces != null)
            {
                foreach (var rt in segFaces)
                    DestroyRT(rt);
                segFaces = null;
            }

            // 宽由**水平** FOV 定（角分辨率在这里精确），高按 tan 比例推。
            //
            // 为什么不能两个方向都直接乘：相机 aspect 用的是 tanH/tanV（见
            // RenderSegments），RT 比例必须与它一致，否则画面被拉扁 —— 2 面档
            // 140°×100° 两个方向直接乘会得到 1.4 的比例，而视锥实际是 2.3，
            // 画面会横向压掉一半。所以只能保一边，保水平是因为 VR180 里它铺得
            // 最开、最容易被看软。
            //
            // 方形段（H == V，比如单面 140×140）例外：两个方向都等于 FOV × 角
            // 分辨率，这时两种算法给出同一个结果。
            segFaces = new RenderTexture[segCount];
            for (int i = 0; i < segCount; ++i)
            {
                int w = FovToPixels(2f * Mathf.Atan(segTanH[i]) * Mathf.Rad2Deg);
                int h = Mathf.RoundToInt(w / (segTanH[i] / segTanV[i]));
                h &= ~7;
                h = Mathf.Max(64, h);
                segFaces[i] = GetRenderTexture(w, h, myMsaaLevel, true);
            }
            segFacesAngRes = AngRes();
            segFacesAspect = (segCount > 0) ? segTanH[0] / segTanV[0] : -1f;
        }

        void RenderSegments(Camera cam, RenderTexture[] segs, Vector3 sideVector)
        {
            Color bg = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);
            bg.a = 1f;

            for (int i = 0; i < segCount; i++)
            {
                RenderTexture rt = segs[i];
                if (rt == null) continue;

                cam.targetTexture = rt;

                // 半面模式会把 pixelRect 压成半张，这里必须显式复位，
                // 否则从那个模式切过来只有左下角一块被渲染。
                cam.pixelRect = new Rect(0f, 0f, rt.width, rt.height);

                // ResetAspect 按 RT 宽高比设 aspect，随后用真实视锥比例覆盖：
                // RT 尺寸是取整过的，与 tan 比例差那一点就会把画面轻微拉扁，
                // 而 shader 是按 tan 比例反算 UV 的，两边必须一致。
                cam.ResetAspect();
                cam.aspect = segTanH[i] / segTanV[i];
                cam.fieldOfView = 2f * Mathf.Atan(segTanV[i]) * Mathf.Rad2Deg;
                cam.ResetProjectionMatrix();

                // Unity 里 Euler.x 为正表示低头，所以仰 pitch 要取负。
                // 朝向固定：段自己的俯仰是布局决定的常量，不再叠任何手动偏移
                // （转向那套 2026-11-23 删了，见 STEREO_SINGLE140 的注释）。
                cam.transform.localPosition = sideVector;
                cam.transform.localRotation = Quaternion.Euler(-segPitchDeg[i], 0f, 0f);

                cam.backgroundColor = bg;
                cam.Render();
            }
        }

        private void RenderCubemap(Camera cam, RenderTexture[] textures, Vector3 sideVector)
        {
            bool bPreserveAlphaInRender = (myFileFormat == FORMAT_PNG && preserveTransparencyChooser.val) || (renderBackgroundChooser.val && (previewBackground != null || videoPlayer != null));
            bool bPreserveAlphaNow = bPreserveAlphaInRender || (!bRendering && hideBackgroundColorOnPreviewOnly.val);

            Quaternion[] rotations = new Quaternion[6] { // clockwise rotation when looking through the axis = negative value
            Quaternion.Euler( 90,0,0), // bottom
            Quaternion.Euler(270,0,0), // top
            Quaternion.Euler(0,180,0), // back
            Quaternion.Euler(0, 0, 0), // front
            Quaternion.Euler(0, 90,0), // right
            Quaternion.Euler(0, 270,0), // left
        };
            float verticalFov = 90f;

            if (!bPreserveAlphaNow)
                cam.backgroundColor = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);

            if (lilyRenderOverlap != 0f)
            {
                verticalFov = 2f * Mathf.Atan(1f + lilyRenderOverlap) / Mathf.PI * 180f;
            }

            // 「3 面，上中下」的降级路径：分段球面材质没读到时，退回这套 90° 立方图，
            // 只渲 前(3)/上(1)/下(0)，跳过 后(2)/左(5)/右(4)。
            // 它只能覆盖「水平 ±45° 的整个垂直 180°」，两侧会留下两个方形的洞 ——
            // 这正是分段方案要解决的问题（140° 宽面 + 球面重映射）。
            //
            // 必须跟 b180Degrees 绑定：VR360 的 equirect 是 360° 宽，跳掉左右
            // 会在画面里留下两道空白，不是「两侧没画面」而是「中间被切开」。
            bool skipSides = bStereoRender && b180Degrees && stereoMode == STEREO_COLUMN;

            if (skipSides)
            {
                // 左右两面不再被渲染，但 equirect 在 ±45° 以外仍然会去采它们。
                // 不清就采到上一次（可能是别的模式，或者几秒前）的画面，转头时
                // 表现为两侧边缘拖影，比纯色难看得多。
                //
                // 颜色直接取背景色、alpha 恒为 1，不看 cam.backgroundColor：
                // 透明模式下那是黑白交替的中间值，拿来清场会留下灰边；而且
                // smooth 采样会做 color /= color.a，a<1 直接出鬼影。
                Color hsvBg = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);
                Color clearColor = new Color(hsvBg.r, hsvBg.g, hsvBg.b, 1f);

                // 只在「颜色变了 / 面重建了 / 刚从别的模式切回来」时真清一次。
                // 平时每帧清两个 2048²MSAA2 面约 0.2ms，白给；而这两张面在
                // 本模式下本来就不会再被写，清一次能一直用。
                int sidePx = (textures[4] != null) ? textures[4].width : -1;
                if (sidesClearedSize != sidePx || sidesClearedColor != clearColor)
                {
                    for (int k = 4; k <= 5; k++)
                    {
                        if (textures[k] == null) continue;
                        Graphics.SetRenderTarget(textures[k]);
                        GL.Clear(true, true, clearColor);
                    }
                    sidesClearedSize = sidePx;
                    sidesClearedColor = clearColor;
                }
            }
            else
            {
                // 离开本模式后左右两面又会照常被渲染，标记必须作废，
                // 否则下次切回来时以为「已经清过了」，实际是别的模式留下的旧画面。
                sidesClearedSize = -1;
            }

            // 半面模式：只写前半球那半边，另一半永远不会被写到。刚切过来时
            // 那半边还留着上一个模式的画面，要先清一次背景色，否则 shader 在
            // 90° 接缝处做双线性采样会把它的边缘混进来。
            bool useHalfFace = halfFaceChooser != null && halfFaceChooser.val
                && b180Degrees && !skipSides && !bPreserveAlphaNow;
            if (useHalfFace)
            {
                int hfPx = (textures[3] != null) ? textures[3].width : -1;
                if (halfFaceClearedSize != hfPx)
                {
                    Color hfBg = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);
                    hfBg.a = 1f;
                    for (int k = 0; k < 6; k++)
                    {
                        if (textures[k] == null) continue;
                        Graphics.SetRenderTarget(textures[k]);
                        GL.Clear(true, true, hfBg);
                    }
                    halfFaceClearedSize = hfPx;
                }
            }
            else halfFaceClearedSize = -1;

            for (int i = 0; i < 6; i++)
            {
                if (b180Degrees && i == 2)
                    continue;
                if (skipSides && (i == 4 || i == 5))
                    continue;

                cam.transform.localPosition = sideVector;
                cam.transform.localRotation = rotations[i];
                cam.targetTexture = textures[i];
                cam.fieldOfView = verticalFov;

                // 半面模式：把视锥压到前半球那一块。哪半边由 shader 的采样公式定死
                // （Equirectangular.cginc）：
                //   px.x = (c*scale+1)/2，px.y = 1-(b*scale+1)/2，scale=beta/a，
                //   (a,b,c) 是 sampleCube 的三个入参。
                //   · ±X 面传的是 (|x|, y, -z) → z>0 时 px.x<0.5 → 左/右半（按面分）；
                //   · ±Y 面传的是 (|y|, -z, x) → z>0 时 px.y<0.5 → 都是**下半**。
                // 但 Y 两面在绑定处是互换的（_FaceTexPY ← faces[0] 底面、
                // _FaceTexNY ← faces[1] 顶面，见 CubemapToEquirectShader），所以落回
                // 「faces 数组」这一层：顶面 i=1 要的是下半、底面 i=0 要的是上半。
                // 2026-11-25 之前这两条写反了，症状就是开了这个开关后上下两端没画面。
                //
                // pixelRect 决定「写到纹理的哪半边」，m02/m12 决定「把画面的哪半边
                // 平移进视口」。半宽时 aspect=0.5，Unity 自己把 m00 加倍，只补 m02；
                // 半高时 aspect=2 不会加，m11 要手动 ×2，再补 m12。
                bool halfNow = useHalfFace && i != 3;
                if (halfNow)
                {
                    int hw = textures[i].width, hh = textures[i].height;
                    if (i == 4)      cam.pixelRect = new Rect(0, 0, hw * 0.5f, hh);         // 右面 → 左半
                    else if (i == 5) cam.pixelRect = new Rect(hw * 0.5f, 0, hw * 0.5f, hh); // 左面 → 右半
                    else if (i == 1) cam.pixelRect = new Rect(0, 0, hw, hh * 0.5f);         // 顶面 → 下半
                    else             cam.pixelRect = new Rect(0, hh * 0.5f, hw, hh * 0.5f); // 底面 → 上半

                    cam.ResetAspect();
                    cam.ResetProjectionMatrix();
                    Matrix4x4 pm = cam.projectionMatrix;
                    if (i == 4) pm.m02 = -1f;
                    else if (i == 5) pm.m02 = 1f;
                    else if (i == 1) { pm.m11 *= 2f; pm.m12 = -1f; }   // 下半视口 → 看下半张
                    else { pm.m11 *= 2f; pm.m12 = 1f; }                // 上半视口 → 看上半张
                    cam.projectionMatrix = pm;
                }
                else
                {
                    cam.pixelRect = new Rect(0, 0, textures[i].width, textures[i].height);
                    cam.ResetAspect();
                    cam.ResetProjectionMatrix();
                }

                if (!bPreserveAlphaNow)
                    cam.Render();
                else
                {
                    cam.targetTexture = blackBgRenderTex;
                    cam.backgroundColor = Color.black;
                    cam.Render();
                    cam.targetTexture = whiteBgRenderTex;
                    cam.backgroundColor = Color.white;
                    cam.Render();

                    AlphaFromDifferenceShader(blackBgRenderTex, whiteBgRenderTex, textures[i]);
                }
            }
        }

        private Camera CreateFlatCamera(Transform parent)
        {
            Camera screenshotCamera = SuperController.singleton.hiResScreenshotCamera;

            int cullingMask = 1 << LayerMask.NameToLayer("UI")
                            | 1 << LayerMask.NameToLayer("LoadUI")
                            | 1 << LayerMask.NameToLayer("ScreenUI")
                            | 1 << LayerMask.NameToLayer("GUI");
            cullingMask = screenshotCamera.cullingMask & ~cullingMask;

            // 这份掩码只采一次，之后再也不读模板相机。理由见字段声明处：
            // 模板自己也可能被「隐藏其他相机」清零，跟着它走的相机就全盲了。
            if (baseFlatCullingMask == 0)
                baseFlatCullingMask = cullingMask;
            if (baseFlatCullingMask == 0)
                baseFlatCullingMask = ~(1 << LayerMask.NameToLayer("UI")
                                      | 1 << LayerMask.NameToLayer("LoadUI")
                                      | 1 << LayerMask.NameToLayer("ScreenUI")
                                      | 1 << LayerMask.NameToLayer("GUI"));
            cullingMask = baseFlatCullingMask;

            Camera c = Instantiate<Camera>(screenshotCamera, parent);

            MoveAndRotateAs mr = c.GetComponent<MoveAndRotateAs>();
            if (mr)
                mr.MoveAndRotateAsTransform = null;
            c.gameObject.name = "SubCamera";
            c.enabled = true;

            c.transform.localPosition = Vector3.zero;
            c.transform.localRotation = Quaternion.identity;

            c.fieldOfView = 90f;
            c.cullingMask = cullingMask;
            c.targetTexture = null;
            c.clearFlags = CameraClearFlags.SolidColor;
            c.backgroundColor = Color.black;
            c.enabled = false;

            return c;
        }

        void SegmentsToEquirect(RenderTexture[] segs, RenderTexture output)
        {
            Material m = _segmentsMat;
            if (m == null || m.shader == null) return;

            m.SetTexture("_SegTex0", segs[0]);
            m.SetTexture("_SegTex1", segCount > 1 ? (Texture)segs[1] : blackTex);
            m.SetTexture("_SegTex2", segCount > 2 ? (Texture)segs[2] : blackTex);
            m.SetFloat("_SegCount", segCount);

            // 这两个是互斥的「非常规输入」开关，必须每帧显式写：材质是运行期
            // new 出来的，切档时没人替我们复位。漏写的话从非常规档切回 5 面，
            // 5 面会被当成一张方片硬塞，整幅全错（而且看着不像坏了，像"镜头不对"）。
            //
            // _SegStretch 恒 0：拉伸档（140°→180°）2026-11-23 删掉了，但 shader
            // 里那条分支留着 —— 改 shader 要重编 bundle，为一个已经判死的实验档
            // 重打包不值。恒写 0 保证它永远走不到。
            m.SetFloat("_FishMode", 0f);
            m.SetFloat("_SegStretch", 0f);

            for (int i = 0; i < 3; i++)
            {
                // 用不到的段把 tanV 压到极小：任何方向都会被判到视锥外，
                // 权重为 0，不会污染加权平均。
                float tanH = (i < segCount) ? segTanH[i] : 1f;
                float tanV = (i < segCount) ? segTanV[i] : 1e-4f;
                float pitch = ((i < segCount ? segPitchDeg[i] : 0f)) * Mathf.Deg2Rad;
                // w 分量是段的 yaw（弧度）。原先给鼠标转向用，现在恒 0 —— 相机
                // 始终朝正前方、shader 也按正前方反算 UV，两边一致。参数位保留：
                // 它是 (_SegParams.w) 唯一的 yaw 通道，删了要多改 shader。
                m.SetVector(SEG_PARAM_NAMES[i], new Vector4(tanH, tanV, pitch, 0f));
            }

            // 仰角归属区间 + 过渡带宽。带宽 4° 是有意的：太窄会在接缝上留下
            // 一条硬线（两段的分辨率不同，硬切能看出来），太宽又会把两条
            // 视锥边缘叠在一起，反而比单段更糊。
            m.SetVector("_SegSpan", new Vector4(
                segHalfWDeg[0] * Mathf.Deg2Rad,
                (segCount > 1 ? segHalfWDeg[1] : 0f) * Mathf.Deg2Rad,
                (segCount > 2 ? segHalfWDeg[2] : 0f) * Mathf.Deg2Rad,
                4f * Mathf.Deg2Rad));

            m.SetFloat("_HorizontalFov", (b180Degrees ? 180f : 360f) * Mathf.Deg2Rad);
            m.SetFloat("_VerticalFov", 180f * Mathf.Deg2Rad);
            m.SetFloat("_CoverFov", segCoverFovDeg * Mathf.Deg2Rad);

            Color bg = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);
            bg.a = 1f;
            m.SetColor("_BackgroundColor", bg);

            Graphics.SetRenderTarget(output);
            GL.Clear(true, false, Color.black);
            Graphics.Blit(null, output, m, 0);
        }

        void CubemapToEquirectShader(RenderTexture[] faces, RenderTexture outputTexture, Texture background = null)
        {
            Material renderMat;
            if ((myFileFormat == FORMAT_PNG && preserveTransparencyChooser.val) ||
                (renderBackgroundChooser.val && (previewBackground != null || videoPlayer != null)) ||
                !bRendering)
                renderMat = _equirectMatAlpha;
            else
                renderMat = _equirectMat;

            Matrix4x4 orientMatrix = Matrix4x4.identity;

            renderMat.SetTexture("_FaceTexPY", faces[0]); // bottom
            renderMat.SetTexture("_FaceTexNY", faces[1]); // top
            renderMat.SetTexture("_FaceTexPZ", faces[3]); // front
            renderMat.SetTexture("_FaceTexNZ", faces[2]); // back
            renderMat.SetTexture("_FaceTexPX", faces[4]); // right
            renderMat.SetTexture("_FaceTexNX", faces[5]); // left

            if (lilyRenderOverlap > 0f)
                renderMat.EnableKeyword("SMOOTH_STITCHING");
            else
                renderMat.DisableKeyword("SMOOTH_STITCHING");

            renderMat.SetMatrix("_OrientMatrix", orientMatrix);
            renderMat.SetFloat("_Beta", 1f / (1f + lilyRenderOverlap));

            float horizontalFov = (b180Degrees) ? 180f : 360f;
            renderMat.SetFloat("_HorizontalFov", horizontalFov * Mathf.Deg2Rad);
            renderMat.SetFloat("_VerticalFov", 180f * Mathf.Deg2Rad);

            bool bLeftSide = (outputTexture == equirectL);

            if (background != null)
                SetBackgroundParameters(renderMat, background, bLeftSide);

            // equirect 现在带深度缓冲了（平面 SBS 要直接往里渲，必须有）。
            // 全景模式下这里只是 Graphics.Blit，不清深度的话残留值会把全屏片元
            // 挡掉、整屏变黑。只清深度、不动颜色。
            Graphics.SetRenderTarget(outputTexture);
            GL.Clear(true, false, Color.black);

            Graphics.Blit(null, outputTexture, renderMat, 0);
        }

        void AlphaFromDifferenceShader(RenderTexture blackBgTex, RenderTexture whiteBgTex, RenderTexture outputTexture, Texture background = null, bool? customLeftSide = null)
        {
            Material renderMat = alphaDiffMat;

            renderMat.SetTexture("_BlackBgTex", blackBgTex);
            renderMat.SetTexture("_WhiteBgTex", whiteBgTex);

            bool bLeftSide = (outputTexture == equirectL);
            if (customLeftSide != null)
                bLeftSide = (bool)customLeftSide;

            SetBackgroundParameters(renderMat, background, bLeftSide);

            Graphics.Blit(null, outputTexture, renderMat);
        }

        void SetBackgroundParameters(Material renderMat, Texture background, bool bLeftSide)
        {
            if (background != null)
            {
                renderMat.EnableKeyword("USE_BACKGROUND");
                renderMat.SetTexture("_BackgroundTex", background);
                renderMat.SetTexture("_Background", background);

                if (backgroundStereoLayout == BG_MONO)
                    renderMat.SetFloat("_EyeLocation", 0);
                else
                {
                    if (backgroundStereoLayout == BG_LEFTRIGHT)
                        renderMat.SetFloat("_EyeLocation", bLeftSide ? 1 : 2);
                    else if (backgroundStereoLayout == BG_RIGHTLEFT)
                        renderMat.SetFloat("_EyeLocation", bLeftSide ? 2 : 1);
                    else if (backgroundStereoLayout == BG_DOWNUP)
                        renderMat.SetFloat("_EyeLocation", bLeftSide ? 3 : 4);
                    else if (backgroundStereoLayout == BG_UPDOWN)
                        renderMat.SetFloat("_EyeLocation", bLeftSide ? 4 : 3);
                }
            }
            else
                renderMat.DisableKeyword("USE_BACKGROUND");
        }

        // shaderbundle 只在 Init 里请求一次。VaM 的 AssetLoader 会在引用计数归零时
        // 把 bundle 卸掉（日志里的 "Unloading unused asset bundle .../VRLive/VRRenderer.shaderbundle"），
        // 换场景＝旧实例销毁＋新实例 Init，这里存在一个竞态：新实例的请求可能
        // 撞上旧的卸载，回调不回来，`_equirectMat` 就一直是 null。
        //
        // 后果全是静默的：BeginVRPreview 在 `_equirectMat == null` 处直接 return，
        // equirectL 永远是 null → 预览框只有边框、里面全黑，渲染总开关点了没反应，
        // 相机那边则编出来的全是黑帧（原生层照样报 fps 正常，所以看起来像「原生层坏了」）。
        //
        // 对策：不指望那一次请求。Setup 每次跑都查一遍，缺了就重发（3 秒一次，
        // 不刷屏），材质到位的回调里本来就会置 myNeedSetup + oldPreviewSize。
        void EnsureLilyRenderMaterials()
        {
            bool ok = _equirectMat != null && _equirectMat.shader != null
                   && _equirectMatAlpha != null && _equirectMatAlpha.shader != null;
            if (ok)
            {
                lilyRetryAt = 0f;
                return;
            }

            if (Time.unscaledTime < lilyRetryAt) return;
            lilyRetryAt = Time.unscaledTime + 3f;

            if (myLilyRenderBundleURL == null)
                myLilyRenderBundleURL = Utils.GetPluginPath(this) + "/VRRenderer.shaderbundle";

            Request req = new AssetLoader.AssetBundleFromFileRequest
            {
                path = myLilyRenderBundleURL,
                callback = OnLilyRenderBundleLoaded
            };
            AssetLoader.QueueLoadAssetBundleFromFile(req);

            NativeLog("lily bundle missing, reload requested: " + myLilyRenderBundleURL);
            if (nativeInfo != null)
                nativeInfo.val = "<color=red>渲染材质未加载 —— 正在重新读取 shaderbundle，读不到就一直是黑屏</color>";
        }

        private void OnDownsampleBundleLoaded(Request aRequest)
        {
            myConvolutionMaterial = aRequest.assetBundle?.LoadAsset<Material>("Assets/SuperResolution/Convolution.mat");

            if (myConvolutionMaterial == null)
                SilentErr("VRLive: Could not load flat supersampling shader, probably because SuperShot is loaded. Supersampling is unavailable but this does not affect any other functionality.");
            myNeedSetup = true;
        }

        private void OnLilyRenderBundleLoaded(Request aRequest)
        {
            _equirectMat = aRequest.assetBundle?.LoadAsset<Material>("Assets/LilyRender.mat");
            if (_equirectMat == null)
                SilentErr("VRLive: Could not load LilyRender shader!");
            _equirectMatAlpha = aRequest.assetBundle?.LoadAsset<Material>("Assets/LilyRenderAlpha.mat");
            if (_equirectMatAlpha == null)
                SilentErr("VRLive: Could not load LilyRenderAlpha shader!");
            _equirectMatRotate = aRequest.assetBundle?.LoadAsset<Material>("Assets/LilyRenderRotate.mat");
            if (_equirectMatRotate == null)
                SilentErr("VRLive: Could not load LilyRenderRotate shader!");
            _equirectMatRotateTriangle = aRequest.assetBundle?.LoadAsset<Material>("Assets/LilyRenderRotateTriangle.mat");
            if (_equirectMatRotateTriangle == null)
                SilentErr("VRLive: Could not load LilyRenderRotateTriangle shader!");
            sliceEquirectMat = aRequest.assetBundle?.LoadAsset<Material>("Assets/PixelSliceEquirect.mat");
            if (sliceEquirectMat == null)
                SilentErr("VRLive: Could not load PixelSliceEquirect shader!");
            alphaDiffMat = aRequest.assetBundle?.LoadAsset<Material>("Assets/AlphaFromDifference.mat");
            if (alphaDiffMat == null)
                SilentErr("VRLive: Could not load AlphaFromDifference shader!");

            oldPreviewSize = -1f;
            myNeedSetup = true;

            if (_equirectMat != null && _equirectMat.shader != null && nativeInfo != null)
                nativeInfo.val = "<color=#7CFC00>渲染材质已加载</color>";
        }

        private void OnSegmentsBundleLoaded(Request aRequest)
        {
            _segmentsMat = aRequest.assetBundle?.LoadAsset<Material>("Assets/VRLiveSegments.mat");
            if (_segmentsMat == null)
                SilentErr("VRLive: 分段球面材质未加载（VRLiveSegments.shaderbundle），上中下/上下两种模式会退回 5 面立方图。");
            myNeedSetup = true;
        }
    }
}
