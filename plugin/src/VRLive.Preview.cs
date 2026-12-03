// VRLive —— 预览与录制管线：资源分配、每帧驱动、相机同步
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

        RenderTextureFormat renderTextureFormat = RenderTextureFormat.ARGB32;
        private int renderModeIdx = DEFAULT_RENDERMODE_IDX;
        private int stereoMode = STEREO_STATIC;
        // 「立体模式」下拉本身。提成字段是为了让 ApplyTargetDefaults 能在换
        // 输出方式时把默认档拨过去（原先它是 BuildUI 里的局部变量）。
        JSONStorableStringChooser stereoModeUI;
        private float ipd = DEFAULT_IPD;
        private int frameCounter = 0;
        private static int frameRateInt = 60;
        private int frameRateIdx = DEFAULT_FRAMERATE_IDX;
        string myDirectory = "";
        bool generatedFilename = false;
        UserPreferences.PhysicsRate oldFrameRate = UserPreferences.PhysicsRate._60;
        private int framesToSkip = 0;
        private int frameSkipCounter = 0;
        private float flatHorizontalFov = 80f;
        private float flatVerticalFov = 80f;
        private int flatSupersampling = 1;
        public int myKernelMode = KERNEL_LANCZOS3;
        private Vector2Int finalResolution;
        List<float> audioVolumes;
        List<AudioSource> audioSources; // Note: dictionary doesn't seem to complile in VaM plugin
        int previewResolution = 400;
        JSONStorableBool previewChooser;
        JSONStorableBool previewStaysOpenChooser;
        JSONStorableBool unfreezeOnPlaybackChooser;
        JSONStorableUrl previewBackgroundChooser;
        bool cubemapRendered;
        float oldPreviewSize;
        int oldMsaaLevel;
        int oldFlatMsaaLevel;
        float oldAngRes;
        // 立体模式决定 renderFaces 的长度。长度对不上的时候 UpdateVRPreview 里
        // 每个分支都不成立，画面直接空掉，而且不报错。
        int oldStereoMode = -1;
        // 「3 面，上中下」跳过的左右两面最后一次被清成什么颜色、多大尺寸。
        // 两个值都对得上就不必再清 —— 见 RenderCubemap 里那段说明。
        Color sidesClearedColor = new Color(-1f, -1f, -1f, -1f);
        int sidesClearedSize = -1;
        // 半面模式的清场标记：从别的模式切过来时清一次，之后不再动。
        int halfFaceClearedSize = -1;
        JSONStorableBool halfFaceChooser;
        // 段纹理开 mipmap。只在 MSAA「关闭」时生效（Unity 的 MSAA RT 不支持 mip）。
        // 治的是合成阶段 2:1 缩小的锯齿，代价是 +33% 段纹理显存，不加采样数。
        JSONStorableBool segMipChooser;
        // 最近一次预览/开流用的**单眼输出宽度**（px），0 = 还没建过。
        // 只给 mip 那条日志算「源/输出比」，不参与任何渲染决策 —— 那个比值决定
        // mip 到底采不采得到，光看 MSAA 是判不出来的（2026-12-03 踩过）。
        int lastEqEyeW = 0;

        // 三个地方要问同一个问题（建 RT、显存估算、截图文件名），收成一处，
        // 免得三处判据漂了 —— MSAA 一旦 > 1，Unity 会静默把 mip 关掉。
        bool SegMipsOn()
        {
            return segMipChooser != null && segMipChooser.val && myMsaaLevel <= 1;
        }
        int oldRenderMode;
        int oldResolution;
        float oldOverlap;
        float lastResize;
        float previewResizePerSecond = 2;
        bool bRendering;

        // 全景渲染期间关闭实时阴影。默认关（true = 关阴影）是因为它大概率是
        // 「原子一多就掉帧」的主因，见 UpdateVRPreview 里的注释。
        JSONStorableBool cubemapSkipShadowChooser;

        // 「录制阴影预算」：关掉实时阴影能省 17ms（实测重场景 17fps -> 24fps），
        // 但人物没有实时阴影看着像塑料。这里换个方向 —— 不关，只降精度。
        //
        // built-in 管线下每调一次 cam.Render() 都要重建一遍 shadow map，全景一帧
        // 渲 10 遍（VR180 立体 = 5 面 x 2 眼），同一份 shadow map 被重建 10 次。
        // 这 10 次里 9 次是完全重复的，但公开 API 没有「这一遍复用上次的 shadow map」
        // 这种开关（Light.shadows 会切 shader 变体，代价更大）。能动的只有
        // 「重建一次有多贵」：层数(cascades) x 分辨率^2 x caster 数(shadowDistance)。
        //
        // 三档只在开流期间生效，停流立刻还原。不要每帧设 —— 改 cascades 会重排
        // shadow map，每帧付一次比省下的还贵。
        JSONStorableStringChooser shadowBudgetChooser;
        public static readonly List<string> SHADOW_BUDGET_NAMES = new List<string>()
            { "完整", "平衡（远影变糙）", "省（近影保留）" };
        bool shadowBudgetApplied;
        int savedShadowCascades;
        int savedShadowResolution;
        float shadowBudgetDistance;

        // 渲染回调只负责把画面渲进 equirect，不在那里推帧。
        // 置真表示「有一帧数据已经渲好，等 Update 来取」。
        // 这样做是为了让编码彻底离开相机的渲染上下文：OnPreRender 期间
        // 手动 SetRenderTarget、又要阻塞等编码器，会和渲染队列互相牵制。
        bool frameReadyForEncode;

        // 闸门累加器（秒）。见 RenderGateOpen()：渲之前就挡，而不是渲完再丢。
        //
        // 早先这里是 float nextRenderTime（绝对时刻比较），有两个毛病：
        //   1. float 在 realtimeSinceStartup 走到几万秒时精度只剩毫秒级，长直播会漂；
        //   2. 主循环帧率不是目标帧率整数倍时（VaM 常见 96~97fps / 30fps），
        //      每格的实际间隔被量化成「整数个主循环帧」，平均出帧会偏离目标几个百分点。
        // 换成「每帧累加真实 delta、扣掉一格」的写法，长期平均严格等于目标值。
        double gateAcc;

        float panoramicVerticalFov = 75f;
        Transform cameraTarget;
        bool unfrozeOnStart;
        // 相机期间由我们解冻的标志。与 unfrozeOnStart 分开：那个是「播放/暂停」
        // 按钮用的，两者可能同时存在，停流时不该替它做决定。
        bool unfrozeForStream;
        Atom myContainingAtom;
        JSONStorableBool recordAudioChooser;
        JSONStorableBool previewAudioFromCamPos;
        JSONStorableFloat audioSampleRangeChooser;
        const float maxShort = 32768f;
        bool bBvhRender;

        // global render resources
        Camera renderCam, previewCamera;
        GameObject renderCamParentObj;
        // 创建 renderCam / previewCamera 时用的 cullingMask 基线，只在第一台相机
        // 创建时从 hiResScreenshotCamera 采一次。不能每次现读 —— 「隐藏其他相机」
        // 会把所有屏幕相机的 cullingMask 清成 0，之后再新建相机就继承了个 0，
        // 表现为预览和相机全黑，而且一点异常都不报（相机是 disabled 的，
        // 靠手动 Render() 出图）。2026-11-20 实机踩过。
        int baseFlatCullingMask;
        Material sliceEquirectMat, _equirectMat, _equirectMatAlpha, _equirectMatRotate, _equirectMatRotateTriangle, myConvolutionMaterial, alphaDiffMat;

        // 分段球面（上中下 / 上下）走独立 bundle，见 VRLiveSegments.shaderbundle。
        // 不并进 VRRenderer.shaderbundle 是刻意的：那个包里六个材质的 props 只是
        // 探针读出来的、从没重写过，动它风险远大于收益。
        Material _segmentsMat;
        RenderTexture[] segFaces;
        // 每段的几何参数，按当前模式在 BuildSegmentPlan 里填。
        // tanH/tanV 是 tan(半视角)，pitchDeg 是该段相机的仰角。
        float[] segTanH, segTanV, segPitchDeg;
        // 每段「认领」的仰角半宽（度）。shader 靠它决定接缝两侧谁负责，
        // 光看视锥边缘在「上下」方案里分不开 —— 赤道正好是两段的共同边界。
        float[] segHalfWDeg;
        int segCount;
        float segCoverFovDeg;
        // 段 RT 建好时的宽高比。段数相同但比例不同（上下 140×100 ↔ 120×90 都是
        // 2 段）时，只比 side 和段数会漏掉重建 —— 于是新比例的投影被塞进旧比例的
        // RT，画面整体横向压扁，而 shader 按 tan 比例反算 UV，看不出是哪一步错。
        float segFacesAspect = -1f;
        // 段 RT 比其它路径更贵（中段就是 4096 宽），尺寸变化必须真的重建，
        // 否则换分辨率后 shader 仍按旧 aspect 采样，画面会整体拉扁。
        float segFacesAngRes = -1f;

        // ---- 实时相机 ----------------------------------------------------
        //
        // 渲染线程每帧做两件事：把双眼用 Unity 自己的 API 拼成一张 SBS
        // （顺带上下翻转），然后发一个 FEED 指针。编码在原生层的线程里跑。
        //
        // 2026-11-17 15:26 的教训：原生层**不能**用自己的着色器往 D3D11 立即
        // 上下文上画。Unity 渲染线程正占着同一个上下文，我们插进去的
        // OMSetRenderTargets / viewport / shader 会把它的状态搅乱，几十帧内
        // 整个进程冻结。所以拼接和翻转必须留在 C# 这一侧用 Unity API 完成，
        // 原生那边只剩一次 CopyResource。
        bool streamOn;
        // 本次开流实际用的恒定帧率（= 开流那一刻滑块的读数）。
        // 音轨要跟它对齐：Unity 的 capture rate 必须等于它，音画才不漂。
        int activeStreamFps;
        // START 成功的时刻（墙钟）。音频从 AUDIOOPEN 开始记，和它隔几秒 ——
        // 但**不需要补静音**：音频是挂在「喂出一帧」上取的，音轨第一条数据
        // 天生对应视频第一帧。中间那几秒只要没有帧被喂出去，就没有空白。
        // （旧代码按墙钟秒补了一段静音，实测既没落进文件、又会制造错位。）
        float streamT0;
        int streamEyeSize = STREAM_EYE_STREAM;   // 每眼边长（180 度模式是正方形）
        int streamMbps = 100;
        long streamFed, streamDrop;
        int streamFpsFrames;
        float streamFpsTimer;
        float streamOutFps;
        RenderTexture equirectSbs;    // 相机实际喂给编码器的那张（双眼并排）
        // 送进编码器的纹理必须是 **typed** 的 R8G8B8A8_UNORM(28)：NVENC 明确
        // 拒收 typeless（实测 TYPELESS+ABGR -> UNSUPPORTED_PARAM），而 Unity 的
        // RenderTexture 天生是 typeless(27)。`new Texture2D(...,RGBA32,...,true)`
        // 就是 28，所以用 Graphics.CopyTexture 把拼好的 SBS 搬进去，再把指针发
        // 给原生层直接注册。两张交替，编码器读 A 的时候渲染线程写 B。
        //
        // 2026-11-17 15:37 的教训：只要原生线程碰一次 D3D 立即上下文（blit 或
        // CopyResource），就跟 Unity 渲染线程撞死；码流都停在第一帧，CPU 掉 0。
        // 所以现在原生每帧只收一个指针 + SetEvent，一次 D3D 调用都不做。
        Texture2D[] feedTex = new Texture2D[2];
        // 这两个指针从纹理创建到销毁都不变，只在开流时取一次。
        //
        // GetNativeTexturePtr() 内部会 flush 命令队列并等 GPU 执行完，每帧调一次
        // 等于每帧插一道全同步 —— 之前三次疑似冻结里有两次就停在那一句上
        // （[VT] 最后一行是 2.copied，3.ptr 永远不出现）。
        long[] feedPtr = new long[2];
        int feedSlot;
        bool streamFlipV = true;      // 画面上下颠倒就把这个取反
        JSONStorableBool streamFlipChooser;

        // 「隐藏其他相机」：纯手动开关，勾上就把所有直接画到屏幕的相机停掉。
        // 渲染到 RenderTexture 的相机一律不动 —— 相机用的 renderCam 和预览相机
        // 都属于这一类，停了就等于停相机。
        // 列表存的是被我们关掉的相机，取消勾选时按原样恢复。
        JSONStorableBool hideOtherCamsChooser;
        // 隐藏其他相机时是否留住 UI 层。细节和已知副作用见 SetOtherCamerasHidden。
        JSONStorableBool keepUiOnHideChooser;
        // 鼠标转向 2026-11-23 晚已删：真机拖一次就延时半秒，体验极差，而且播放端
        // 还得跟着手动转，两头不对齐。改成固定视角 + 三档 FOV 滑块。
        JSONStorableFloat singleFovChooser;
        readonly List<Camera> hiddenCams = new List<Camera>();
        readonly List<int> hiddenCamsMask = new List<int>();   // 隐藏前的 cullingMask，恢复时原样还回去
        RenderTexture flatRenderTex, passTexture, outputRenderTexture;
        RenderTexture flatRenderTexBlack, flatRenderTexWhite, blackBgRenderTex, whiteBgRenderTex;
        RenderTexture[] renderFaces;
        RenderTexture previewTex, previewTexBlack, previewTexWhite;
        Texture2D blackTex, semiTex, clearTex;
        Texture2D previewBackground;

        // ---------------------------------------------------------- 实时相机
        //
        // 渲染线程每帧多做的事：拼一次 SBS（两次 DrawTexture，全在 GPU 内）
        // 加一次 FEED（原生层 blit + 一次本地 TCP 往返，实测平均 0.03 ms）。
        // 编码在原生层自己的线程里跑，这里发完就不管了 —— 所以掉不掉帧
        // 取决于编码器吞吐，跟 VaM 的渲染帧率是解耦的。

        bool usingPostProcessing;

        // Muting the desktop cameras during a render: the plugin renders to its own target, so
        // nothing on screen is needed. Saves the per-frame culling and draw submission for the
        // window view (which lands in the "other" bucket of the perf log).
        // 2026-11-20 评审：与「隐藏其他相机」重复且更粗暴（连 UI 都不画），已删除。
        // 原来的 SetOtherCamerasMuted 已随本次评审删除（与「隐藏其他相机」重复）。

        private void Setup()
        {
            // 材质没加载完的时候，预览和相机都是「什么都不画、什么都不报」：
            // BeginVRPreview 在门槛上静默 return，equirectL 一直是 null，
            // 预览框只剩边框、渲染总开关点了跟没点一样，连异常都没有。
            if (previewChooser.val) EnsureLilyRenderMaterials();

            finalResolution = RESOLUTION_VALUES[myAspectRatioIdx][myResolutionIdx];

            float aspect = (float)finalResolution.x / (float)finalResolution.y;
            flatVerticalFov = Mathf.Rad2Deg * 2f * Mathf.Atan(Mathf.Tan(Mathf.Deg2Rad * flatHorizontalFov * 0.5f) / aspect);

            previewResolution = (int)((int)(Screen.width * previewSize) / 2) * 2 + 1;
            int previewHeight = 0;
            if (b180Degrees)
                previewHeight = previewResolution;
            else
                previewHeight = (int)(previewResolution / 4) * 2 + 1;
            if (bFlatRender)
                previewHeight = (int)((int)(previewResolution / aspect) / 2) * 2 + 1;

            if (previewTex == null || previewResolution != previewTex.width || previewHeight != previewTex.height || oldFlatMsaaLevel != myMsaaLevel)
            {
                DestroyRT(previewTex);
                DestroyRT(previewTexBlack);
                DestroyRT(previewTexWhite);
                previewTexBlack = GetRenderTexture(previewResolution, previewHeight, myMsaaLevel, true);
                previewTexWhite = GetRenderTexture(previewResolution, previewHeight, myMsaaLevel, true);
                previewTex = GetRenderTexture(previewResolution, previewHeight, myMsaaLevel, true);
                oldFlatMsaaLevel = myMsaaLevel;
            }

            previewCamera.targetTexture = previewTex;
            previewCamera.fieldOfView = bFlatRender ? flatVerticalFov : flatHorizontalFov;

            // 自愈：cullingMask 被清成 0 的相机能画，但画不出东西，而且不报错。
            // 每次 Setup 顺手检查一次，被谁清零都补回基线。
            if (previewCamera.cullingMask == 0 && baseFlatCullingMask != 0)
            {
                previewCamera.cullingMask = baseFlatCullingMask;
                NativeLog("previewCamera cullingMask=0 -> 0x" + baseFlatCullingMask.ToString("X"));
            }

            // 这串条件里只要有一项变了就必须重建 RT —— 尤其是角分辨率与 msaa，
            // 它们直接决定尺寸，变而不重建的表现是「面板上是 22，实际跑的还是旧尺寸」。
            float curAngRes = AngRes();
            if (!bFlatRender && previewChooser.val && _equirectMat != null && (oldPreviewSize != previewSize || oldAngRes != curAngRes || oldMsaaLevel != myMsaaLevel || oldRenderMode != renderModeIdx || oldResolution != myResolutionIdx || oldOverlap != lilyRenderOverlap || oldStereoMode != stereoMode))
            {
                if (Time.realtimeSinceStartup - lastResize > 1f / previewResizePerSecond)
                {
                    requestingSetup = false;
                    oldPreviewSize = previewSize;
                    oldAngRes = curAngRes;
                    oldMsaaLevel = myMsaaLevel;
                    oldRenderMode = renderModeIdx;
                    oldResolution = myResolutionIdx;
                    oldOverlap = lilyRenderOverlap;
                    oldStereoMode = stereoMode;
                    if (renderCamParentObj != null)
                        EndVRPreview();
                    BeginVRPreview();
                    if (lastResize + 1f / previewResizePerSecond > Time.realtimeSinceStartup)
                        lastResize += 1f / previewResizePerSecond;
                    else
                        lastResize = Time.realtimeSinceStartup;
                }
                else if (!requestingSetup)
                {
                    StartCoroutine("RequestSetupDelayed", 1f / previewResizePerSecond);
                }
            }

            if (!bBvhRender)
                effectiveFrameRateInt = (int)((float)frameRateInt / (float)(framesToSkip > 0f ? framesToSkip + 1 : 1f));
            else
                effectiveFrameRateInt = frameRateInt;

            effectiveFrameRate.val = "<b>Effective Frame Rate: " + effectiveFrameRateInt + " FPS</b>";

            float memoryEstimate = GetMemoryEstimate();
            float encBufferEstimate = GetEncodingBufferEstimate();
            if (myMemoryEstimate != memoryEstimate || myEncBufferEstimate != encBufferEstimate)
            {
                myMemoryEstimate = memoryEstimate;
                myEncBufferEstimate = encBufferEstimate;
                string color = "";
                if (myMemoryEstimate * 1024 > SystemInfo.graphicsMemorySize - 3072)
                    color = "FF0000";
                else if (myMemoryEstimate * 1024 > SystemInfo.graphicsMemorySize - 4096)
                    color = "FF8800";
                myMemoryInfo.val = color != "" ? "<color=#" + color + ">" : "";
                myMemoryInfo.val += "<b>" + T("预计显存占用：~") + myMemoryEstimate.ToString("0.0") + " GB</b>";
                myMemoryInfo.val += color != "" ? "</color>" : "";

                if (encBufferEstimate > 0f)
                    myMemoryInfo.val += "\n<b>" + T("编码缓冲：~") + encBufferEstimate.ToString("0.00") + T(" GB 内存（")
                        + GetPlannedBufferCount() + " x " + finalResolution.x + "x" + finalResolution.y + (IsZh ? "）" : ")") + "</b>";
            }

            myNeedSetup = false;
        }

        void BeginVRPreview()
        {
            // 入口自清理。原来这套依赖四个调用点各自先 End，其中「渲染结束」那条
            // （renderEndedLastFrame 分支）就没有 End —— 一旦走到，整套 RT 变孤儿，
            // 而且它们被材质和 CreateExternalTexture 抓着，GC 也收不走。
            // 收到入口上来，以后新增调用点不用再记得这件事。
            if (renderCamParentObj != null || renderFaces != null || segFaces != null || equirectL != null)
                EndVRPreview();

            bRendering = false;

            int width = previewTex.width;
            int height = previewTex.height;

            // 源图尺寸只有一个来源：**相机角分辨率 × 该相机的 FOV**。
            // 预览窗口多大都不影响它 —— 窗口只决定最后那张贴图铺多宽。
            //
            // 立方图每面在这里定下来（含平滑拼接重叠的 FOV 放大）；分段模式在
            // CreateSegmentFaces 里按每段自己的 H/V FOV 算，用的是同一个 AngRes()。
            // 开流与否不再改变尺寸：以前相机态和预览态用两套基数，结果同一个滑块
            // 在两种状态下意味着两种画质，对比实验时一直对不上号。
            int previewCubemapSideLength = FovToPixels(CubeFaceFovDeg());
            float curAngRes = AngRes();

            if (renderCamParentObj == null)
                renderCamParentObj = new GameObject();
            if (renderCam == null)
                renderCam = CreateFlatCamera(renderCamParentObj.transform);

            if (renderCam.cullingMask == 0 && baseFlatCullingMask != 0)
            {
                renderCam.cullingMask = baseFlatCullingMask;
                NativeLog("renderCam cullingMask=0 -> 0x" + baseFlatCullingMask.ToString("X"));
            }

            SyncPostProcessing(renderCam);
            SyncCommandBuffers(renderCam);

            SyncCameraTransform();

            // shader 也要查：bundle 被卸载之后 _equirectMat 这个 Material 对象还在，
            // 但它的 shader 已经没了，画出来就是一片黑 —— 只看 != null 是查不出来的。
            if (_equirectMat == null || _equirectMat.shader == null
                || _equirectMatAlpha == null || _equirectMatAlpha.shader == null)
            {
                SilentErr("LilyRender shader not loaded.");
                EnsureLilyRenderMaterials();
                return;
            }

            int eqW = width, eqH = height;
            if (streamOn)
            {
                // 相机用固定的正方形尺寸，不受预览窗口大小限制
                eqW = streamEyeSize & ~1;   // 编码器要偶数
                eqH = eqW;
            }
            // mip 日志要用的单眼输出宽度（见 segMipChooser 的回调）
            lastEqEyeW = eqW;

            // 深度缓冲必须给（原来这里是 false）：
            //   全景模式下这两张只是 CubemapToEquirectShader 的画布，只要颜色；
            //   但平面 SBS 模式下相机是直接往它们里面渲染的，没有深度缓冲时
            //   ZWrite 无处可写、ZTest 恒通过，绘制顺序决定遮挡，皮肤这类
            //   多层叠加的材质就会互相穿插，表现为"皮肤透明"。
            // msaa 保持 1 不能改：原生层用 GetNativeTexturePtr() 取 D3D11 纹理直接
            // 拷贝，MSAA 纹理拿到的是 resolve 前的资源，会解不出画面。
            equirectL = GetRenderTexture(eqW, eqH, 1, true);
            equirectR = GetRenderTexture(eqW, eqH, 1, true);

            // RenderTexture 是懒创建的：不 Create() 的话立刻 GetNativeTexturePtr() 拿到 0，
            // 而相机是建完马上要指针（不像预览那样先渲染几帧）
            equirectL.Create();
            equirectR.Create();

            // 立方图恒为 6 面（VR180 只渲前/上/下/左/右五面，第六面留给 VR360）。
            const int sideCount = 6;

            // 分段模式下一张正面都不会被采样（见 RenderVRPreviewCore 的 useSegments
            // 分支），但 6 面加黑白两张要吃掉几百 MB。3070 只有 8GB，那一块直接
            // 决定重场景开不开得起来 —— 所以分段路径干脆不建。
            // 唯一必须建的情况是「分段材质没读到、要降级成方块」；材质是启动时
            // 异步加载的，真失败时这里的条件为 false，下次 Setup 重建会补上。
            BuildSegmentPlan();
            bool useSegPlan = bStereoRender && b180Degrees
                && IsSegmentMode()
                && _segmentsMat != null && _segmentsMat.shader != null
                && segCount > 0;

            if (useSegPlan)
            {
                // 空数组而不是 null：好几处判断写的是 renderFaces != null
                // （开流闸门、预览绘制），给 null 会把它们一起关掉。
                renderFaces = new RenderTexture[0];
                blackBgRenderTex = null;
                whiteBgRenderTex = null;
            }
            else
            {
                // always transparency support in preview
                blackBgRenderTex = GetRenderTexture(previewCubemapSideLength, previewCubemapSideLength, myMsaaLevel, true);
                whiteBgRenderTex = GetRenderTexture(previewCubemapSideLength, previewCubemapSideLength, myMsaaLevel, true);

                renderFaces = new RenderTexture[sideCount];
                for (int i = 0; i < sideCount; i++)
                    renderFaces[i] = GetRenderTexture(previewCubemapSideLength, previewCubemapSideLength, myMsaaLevel, true);
            }

            // 分段球面的源图：每段的尺寸从自己的 FOV 和同一个 AngRes() 算出来，
            // 所以「5 面 / 2 面 / 1 面」三档之间画质可比。
            if (segCount > 0)
            {
                // 三个条件都要比：角分辨率变了要重算尺寸；段数变了数组长度对不上；
                // 段的比例变了（140→120 或 V100→90）宽高比要跟着变。
                if (segFacesAngRes != curAngRes
                    || segFaces == null || segFaces.Length != segCount
                    || Mathf.Abs(segFacesAspect - segTanH[0] / segTanV[0]) > 0.001f)
                    CreateSegmentFaces();
            }
            else if (segFaces != null)
            {
                foreach (var rt in segFaces)
                    DestroyRT(rt);
                segFaces = null;
                segFacesAngRes = -1;
                segFacesAspect = -1f;
            }

            // 这一行是排查显存的锚点：同一场景同一套参数下它必须稳定。
            // 数字往上走 = 有重建路径没配平，与「GPU 占用越来越高」对得上。
            SilentLog("VRLive: RT 常驻 " + rtLiveCount + " 张 / "
                + (rtLiveBytes / 1048576L) + " MB（面 " + previewCubemapSideLength
                + "，段 " + segCount + "，MSAA " + myMsaaLevel + "，eye " + eqW + "）");
        }

        void EndVRPreview()
        {
            // renderCamParentObj 可能为 null（BeginVRPreview 在材质没加载完时会提前
            // return，此时什么都没建）。以前这里直接 SetActive 会抛 NullReference，
            // 把调用方（StreamStart/StreamStop/OnDestroy）后半段全带走。
            if (renderCamParentObj != null)
            {
                renderCamParentObj.SetActive(false);
                Destroy(renderCamParentObj);
                renderCamParentObj = null;
            }

            if (renderCam != null)
            {
                Destroy(renderCam);
                renderCam = null;
            }

            if (renderFaces != null)
            {
                foreach (var rt in renderFaces)
                    DestroyRT(rt);
                renderFaces = null;
            }

            if (segFaces != null)
            {
                foreach (var rt in segFaces)
                    DestroyRT(rt);
                segFaces = null;
                segFacesAngRes = -1;
                segFacesAspect = -1f;
            }
            DestroyRT(equirectL);
            DestroyRT(equirectR);
            equirectL = null;
            equirectR = null;

            DestroyRT(blackBgRenderTex);
            blackBgRenderTex = null;
            DestroyRT(whiteBgRenderTex);
            whiteBgRenderTex = null;

            // 面全销毁重建了，内容不可预期。让「上中下」模式下次重新清一遍，
            // 否则它会以为左右两面还是上次那份纯色，实际采到的是新 RT 的初值。
            sidesClearedSize = -1;
        }

        void UpdateVRPreview()
        {
            // 不再做 20fps 节流：主相机每渲一帧，预览就跟一帧，上限交给 VaM 自己的帧率。
            renderCam.clearFlags = CameraClearFlags.SolidColor;
            Color color = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);
            renderCam.backgroundColor = new Color(color.r, color.g, color.b, 1f);

            // ---- 全景一帧的固定开销：shadow map 被重算 N 遍 ----
            //
            // built-in 管线下，每调一次 cam.Render() 都要重建一遍 shadow map。
            // 全景路线一帧要渲 6~10 遍（VR180 立体 = 5 面 × 2 眼），也就是同一份
            // shadow map 算 6~10 次，每次都要把所有 shadow caster 重新提交一遍。
            //
            // 关键的错配：shadow map 的分辨率由 QualitySettings 决定（2048/4096 级），
            // 跟 cubemap 面边长完全无关。所以把面从 2048 降到 1024，这部分成本
            // 一个字节都不会少 —— 面分辨率只影响「着色那几遍」的像素量，而像素
            // 早就不是瓶颈了。
            //
            // 压 shadowDistance 而不是改 Light.shadows：前者只是一个距离参数，
            // 每帧随手赋值不触发任何 shader keyword 切换；后者会让整套材质重编
            // 变体（SHADOWS_SCREEN 开关），一开一关卡几百毫秒，比省下的还贵。
            float savedShadowDistance = -1f;
            if (cubemapSkipShadowChooser != null && cubemapSkipShadowChooser.val)
            {
                savedShadowDistance = QualitySettings.shadowDistance;
                QualitySettings.shadowDistance = 0f;
            }

            float costT0 = Time.realtimeSinceStartup;
            try
            {
                RenderVRPreviewCore();
            }
            finally
            {
                // 必须放 finally：中途任何一个异常都不能把全局 shadowDistance
                // 永久留在 0 —— 那会让 VaM 主视图也一起没阴影，而且看不出是谁干的。
                if (savedShadowDistance >= 0f)
                    QualitySettings.shadowDistance = savedShadowDistance;
            }
            float costMs = (Time.realtimeSinceStartup - costT0) * 1000f;
            vrCostMsSum += costMs;
            if (costMs > vrCostMsMax) vrCostMsMax = costMs;
            vrCostSamples++;

            logFrames++;   // 只统计「真的渲了」的那一帧
            frameReadyForEncode = true;
        }

        void RenderVRPreviewCore()
        {
            if (streamPlanarSbsChooser != null && streamPlanarSbsChooser.val)
            {
                RenderPlanarSbs();
            }
            else if (bStereoRender)
            {
                // 上中下 / 上下走分段球面：渲 N 个大视角透视视锥，再按方向重映射。
                // 只用 VR180（VR360 要绕一圈，三段拼不出来），且材质必须到位，
                // 否则下面的立方图分支接手做降级。
                bool useSegments = b180Degrees
                    && IsSegmentMode()
                    && _segmentsMat != null && _segmentsMat.shader != null
                    && segFaces != null && segCount > 0 && segFaces.Length == segCount;

                if (useSegments)
                {
                    // 左眼先渲，两眼复用同一组段 RT —— 与 cubemap 路径同一套约定。
                    RenderSegments(renderCam, segFaces, Vector3.left * ipd / 2000f);
                    SegmentsToEquirect(segFaces, equirectL);

                    if (streamOn && equirectR != null)
                    {
                        RenderSegments(renderCam, segFaces, Vector3.right * ipd / 2000f);
                        SegmentsToEquirect(segFaces, equirectR);
                    }
                }
                // 其余模式共用同一条 cubemap 路径。renderFaces 恒为 6 面。
                //
                // 分段模式出现在这里只有一个原因：分段材质没加载成功，此时退回
                // 5 面立方图，至少不是黑屏。
                else if ((stereoMode == STEREO_STATIC || IsSegmentMode())
                    && renderFaces.Length == 6)
                {
                    // 左眼先渲，复用同一组 cubemap face。眼偏移始终给足，
                    // 否则场景本身没有立体感（背景是无限远球面，3cm 偏移看不出来）。
                    RenderCubemap(renderCam, renderFaces, Vector3.left * ipd / 2000f);
                    CubemapToEquirectShader(renderFaces, equirectL);

                    if (streamOn && equirectR != null)
                    {
                        RenderCubemap(renderCam, renderFaces, Vector3.right * ipd / 2000f);
                        CubemapToEquirectShader(renderFaces, equirectR);
                    }
                }
            }
            else if (renderFaces.Length == 6)
            {
                RenderCubemap(renderCam, renderFaces, Vector3.zero);
                CubemapToEquirectShader(renderFaces, equirectL);
            }
        }

        void UpdateFlatPreview()
        {
            bool bPreserveAlphaInRender = preserveTransparencyChooser.val || (renderBackgroundChooser.val && (previewBackground != null || videoPlayer != null));
            bool bPreserveAlphaNow = bPreserveAlphaInRender || (hideBackgroundColorOnPreviewOnly.val);

            previewCamera.fieldOfView = flatVerticalFov;

            if (bPreserveAlphaNow)
            {
                previewCamera.targetTexture = previewTexBlack;
                previewCamera.backgroundColor = Color.black;
                previewCamera.Render();
                previewCamera.targetTexture = previewTexWhite;
                previewCamera.backgroundColor = Color.white;
                previewCamera.Render();
                AlphaFromDifferenceShader(previewTexBlack, previewTexWhite, previewTex);
            }
            else
            {
                Color color = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);
                previewCamera.backgroundColor = new Color(color.r, color.g, color.b, 1f);
                previewCamera.Render();
            }

            logFrames++;
            frameReadyForEncode = true;
        }

        // 平面 SBS：每只眼只渲一个透视视锥，直接渲进 equirectL / equirectR。
        //
        // 为什么能省这么多：全景路线为了覆盖 180°，必须把相机转 5 个方向各渲一遍
        // （180° 模式跳过背面），两只眼就是 10 遍全场景；渲完还得把 6 面立方图
        // 重采样成等距柱状图。这里只要一个视锥，输出 RT 本身就是最终布局 ——
        // 合成那一步（StreamComposeSbs）仍然只是并排贴两张图，一行没改。
        //
        // 「不能转头」是这条路的定义，不是缺陷：视锥外的内容根本没渲过，
        // 播放器把头转过去看到的是画面边缘，不会长出新东西。
        void RenderPlanarSbs()
        {
            if (equirectL == null) return;

            float fov = streamPlanarFovChooser != null ? streamPlanarFovChooser.val : 100f;
            float halfIpd = ipd / 2000f;

            renderCam.fieldOfView = fov;

            renderCam.targetTexture = equirectL;
            renderCam.transform.localPosition = Vector3.left * halfIpd;
            renderCam.transform.localRotation = Quaternion.identity;   // 正前方
            renderCam.Render();

            // 右眼只在开相机时要；预览窗口只显示左眼那一张。
            if (streamOn && equirectR != null)
            {
                renderCam.targetTexture = equirectR;
                renderCam.transform.localPosition = Vector3.right * halfIpd;
                renderCam.transform.localRotation = Quaternion.identity;
                renderCam.Render();
            }
        }

        void SyncCameraTransform()
        {
            if (renderCamParentObj != null)
            {
                renderCamParentObj.transform.position = containingAtom.mainController.transform.position;
                if (cameraTarget != null)
                    renderCamParentObj.transform.LookAt(cameraTarget, containingAtom.mainController.transform.up);
                else
                    renderCamParentObj.transform.rotation = containingAtom.mainController.transform.rotation;
            }
            if (previewCamera != null)
            {
                previewCamera.transform.position = containingAtom.mainController.transform.position;
                if (cameraTarget != null)
                    previewCamera.transform.LookAt(cameraTarget, containingAtom.mainController.transform.up);
                else
                    previewCamera.transform.rotation = containingAtom.mainController.transform.rotation;
            }
        }

        void OnPreRenderCallback(Camera cam)
        {
            if (handledPre)
                return;

            handledPre = true;

            if (!bRendering)
            {
                SyncPostProcessing(previewCamera);
                SyncCommandBuffers(previewCamera);
            }

            SyncPostProcessing(renderCam);
            SyncCommandBuffers(renderCam);

            SyncCameraTransform();

            // renderFaces / equirectL 也要查：BeginVRPreview 在材质没加载完时会在
            // 建完 renderCam 之后提前 return，此时这两样是 null，进 UpdateVRPreview
            // 就是每帧一个 NullReference —— 而且堆栈里看不出是哪来的。
            if (renderCam != null && !bFlatRender && previewChooser.val && renderCamParentObj != null
                && renderFaces != null && equirectL != null && RenderGateOpen())
            {
                UpdateVRPreview();
            }
            else if (previewChooser.val && previewCamera != null && bFlatRender)
            {
                UpdateFlatPreview();
            }

            // 音频必须**每帧** Render 一次 —— 跳过的帧 Unity 直接丢弃音频（文档明确）。
            // 放在这里而不是喂帧处，正是因为闸门会拦掉一部分帧；拦掉的帧没有画面，
            // 但那一刻的声音不能丢，否则音轨就整体缩短了。
            //
            // 条件只看 audioCapturing：bRendering 是从 VRRenderer 抄来的字段，我们这条
            // 代码路径里它恒为 false（只有 5366 行置 false，没有任何地方置 true），
            // 拿它当条件等于一次都不调。
            if (audioCapturing && audioUseRenderer) AudioRendererTick();

            // 推帧不在这里做。渲染回调里只把画面渲进 equirect，标一个「有数据了」，
            // 由下一次 Update 取走编码 —— 见 Update() 里的 frameReadyForEncode。
        }

        void OnPostRenderCallback(Camera cam)
        {
            if (handledPost)
                return;

            handledPost = true;
        }

        void SyncCommandBuffers(Camera cam)
        {
            if (cam == null)
                return;
            if (!useCommandBuffers.val)
            {
                cam.depthTextureMode = DepthTextureMode.None;
                cam.RemoveAllCommandBuffers();
                return;
            }

            Camera sourceCam = Camera.main; // SuperController.singleton.hiResScreenshotCamera;
            CameraEvent[] camEvents = (CameraEvent[])Enum.GetValues(typeof(CameraEvent));
            cam.RemoveAllCommandBuffers();
            foreach (CameraEvent camEvent in camEvents)
            {
                CommandBuffer[] buffers = sourceCam.GetCommandBuffers(camEvent);
                foreach (CommandBuffer buff in buffers)
                {
                    if (buff.name.Contains("Subsurface"))
                        cam.depthTextureMode = DepthTextureMode.Depth;
                    cam.AddCommandBuffer(camEvent, buff);
                }
            }
        }

        void SyncPostProcessing(Camera cam)
        {
            if (cam == null)
                return;
            PostProcessingBehaviour myBehaviour = cam.GetComponent<PostProcessingBehaviour>();
            if (!usePostProcessing.val)
            {
                usingPostProcessing = false;
                if (myBehaviour != null)
                    myBehaviour.enabled = false;
                return;
            }

            Camera sourceCam = Camera.main;
            PostProcessingBehaviour sourceBehaviour = sourceCam.GetComponent<PostProcessingBehaviour>();

            if (sourceBehaviour == null)
            {
                if (myBehaviour != null)
                    myBehaviour.enabled = false;

                usingPostProcessing = false;
            }
            else
            {
                if (myBehaviour == null)
                    myBehaviour = cam.gameObject.AddComponent<PostProcessingBehaviour>();

                myBehaviour.enabled = sourceBehaviour.enabled;
                myBehaviour.profile = sourceBehaviour.profile;

                usingPostProcessing = myBehaviour.enabled;
            }
        }

        // 渲染节流：让「渲出来的帧数」≈ 「送进码流的帧数」。
        //
        // 原本闸门只在原生层 VrlFeed 里（g_st.nextFeedSec），也就是 10 遍场景渲染
        // 全部做完之后才判断收不收 —— VaM 跑 97fps 时真的渲 97 次/秒，其中 69%
        // 随后被丢掉，白烧 GPU。
        //
        // 而且这是个负反馈：面尺寸调小 → 单帧变便宜 → VaM 帧率更高 → 总工作量不降。
        // 在渲染之前先挡，成本为零 —— 这些帧本来就进不了码流。
        bool RenderGateOpen()
        {
            // 开相机时按「相机帧率（恒定）」那个滑块走（原生层 g_st.fps 就是它），
            // 没相机才用预览帧率。用错这个会导致闸门形同虚设 —— 2026-11-19 踩过：
            // 预览帧率初值 60，比片率 30 高一倍，45fps 的 VaM 一帧都拦不住。
            int rf;
            if (streamOn && streamFpsChooser != null)
                rf = (int)streamFpsChooser.val;
            else
            {
                rf = frameRateInt;
                if (framesToSkip > 0)
                    rf = Mathf.Max(1, Mathf.RoundToInt((float)rf / (framesToSkip + 1)));
            }
            if (rf <= 0)
                return true;                    // 没设目标帧率就不节流

            // 累加器：每帧把真实经过的时间加进来，攒够一格就放行一格、扣掉一格。
            //
            // 关键在「扣」而不是「对齐到某个绝对时刻」：累加器不记绝对时间，
            // 所以不受 float 精度和主循环步长量化的影响，长期平均严格 1/step。
            // 反之，若主循环比目标帧率还慢（GPU 顶不住），累加器只会一直 > step，
            // 表现为「每帧都放行」而不是越欠越多 —— 这正是想要的降级行为。
            double step = 1.0 / rf;
            gateAcc += Time.unscaledDeltaTime;
            if (gateAcc < step)
                return false;

            gateAcc -= step;
            // 落后两格以上说明刚卡过一大下（切场景、加载模型）。别追帧，
            // 一把清零重新起算 —— 追帧会让随后几秒突然冒出一串密集帧，
            // 播放器那边表现为「快进一下」。
            if (gateAcc > step * 2.0)
                gateAcc = 0.0;
            return true;
        }

        // 只关「直接渲染到屏幕」的相机。targetTexture != null 的一律放过 ——
        // 相机的 renderCam 和预览相机都渲染到 RenderTexture，关掉等于停相机。
        //
        // 「保留 UI」的做法（2026-11-29 第三次改）：对每台相机**只做减法**，
        // 掩码与 UI 层取交集，场景层丢掉、原有的 UI 层原样留着；绝不加法。
        // 之前两版都错在加法上：
        //   v1 把掩码整体改写成 1<<UI —— 等于把本来不认 UI 的相机改造成认 UI 的，
        //      ScreenUICamera 于是把同一张画布从自己的机位又画了一遍（那块倾斜的副本）；
        //   v2 只认「纯 UI 相机」放过、场景相机清零 —— 桌面 UI 在 UI(5) 层上，
        //      是 MonitorRig 画的，清零就连它一起灭了（实测「桌面上什么都没有了」）。
        //
        // 真机实测的三台相机（2026-11-29）：
        //   ScreenCameraClear depth=-1 mask=0x00000000  只清屏
        //   MonitorRig        depth= 2 mask=0xF77FFFFF  剔掉 Player(27) 和 ScreenUI(23)
        //   ScreenUICamera    depth=10 mask=0x00800000  只认 ScreenUI(23)
        // 层表：UI=5 / LoadUI=22 / ScreenUI=23 / GUI=24（注意不是 18/19/20，那是我
        // 一开始按字符串顺序数出来的错值，真正的表在 VaM_Data/globalgamemanagers 里）。
        // 所以 MonitorRig & uiMask = 5|22|24 = 0x01400020：桌面面板（层 5）留下、
        // 场景全灭；ScreenUI(23) 本来就是 ScreenUICamera 专管，MonitorRig 不认它。
        static readonly string[] UI_LAYER_NAMES = { "UI", "LoadUI", "ScreenUI", "GUI" };

        static int UiLayerMask()
        {
            int m = 0;
            for (int i = 0; i < UI_LAYER_NAMES.Length; i++)
            {
                int l = LayerMask.NameToLayer(UI_LAYER_NAMES[i]);
                if (l >= 0) m |= 1 << l;
            }
            return m;
        }

        // 掩码是 32 位，全选在 int 里就是 -1；按 8 位十六进制写才不会看成负数
        static string MaskHex(int m)
        {
            return "0x" + m.ToString("X8");
        }

        // 相机清单必须真进 output_log.txt：
        //   SilentLog 被 DEBUG_LOG 挡着（默认 false），走它是空函数；
        //   SuperController.LogMessage 会往游戏内的消息条刷，一次隐藏刷五六条没法看。
        // 所以走 DebugLog（= UnityEngine.Debug.Log），前缀跟性能采样一样用 "VRLive |"。
        static void CamLog(string s)
        {
            DebugLog("VRLive | " + s);
        }

        void SetOtherCamerasHidden(bool hide)
        {
            if (hide)
            {
                // 每次重新扫一遍，不假设上次的列表还成立（VaM 会动态增删相机）
                hiddenCams.Clear();
                hiddenCamsMask.Clear();

                int uiMask = UiLayerMask();
                bool keepUi = keepUiOnHideChooser != null && keepUiOnHideChooser.val;

                // 这三台碰不得：
                //   previewCamera / renderCam —— 我们自己的，targetTexture 虽然一般
                //     不为空，但在 Setup 跑起来之前是空的，那时正好在遍历窗口里；
                //   hiResScreenshotCamera —— CreateFlatCamera 是拿它当模板 Instantiate
                //     的，把它清零等于给之后新建的相机发一张全零掩码（全黑），
                //     而且 VaM 自己的截图也会跟着瞎。
                Camera hiResCam = SuperController.singleton != null
                    ? SuperController.singleton.hiResScreenshotCamera : null;

                int kept = 0;
                foreach (Camera c in Camera.allCameras)
                {
                    if (c == null || c.targetTexture != null) continue;
                    if (c == previewCamera || c == renderCam || c == hiResCam) continue;

                    int orig = c.cullingMask;

                    // 只做减法：与 UI 层求交。本来不认 UI 的相机交集是 0（全灭），
                    // 认 UI 的相机只丢掉场景层。交集等于原掩码 → 这台根本不用动。
                    int newMask = keepUi ? (orig & uiMask) : 0;
                    if (newMask == orig)
                    {
                        kept++;
                        CamLog("cam \"" + c.name + "\" depth=" + c.depth + " mask=" + MaskHex(orig)
                            + " → 不动（本来就只有 UI 层）");
                        continue;
                    }

                    hiddenCams.Add(c);
                    hiddenCamsMask.Add(orig);
                    // 改 cullingMask 而不是 enabled=false：相机照常 clear，
                    // 只是少画几层。留着 enabled 的好处是不会在 UI 上留上一帧
                    // 的残影，也不用担心被我们自己重新 enable 回来。
                    c.cullingMask = newMask;
                    CamLog("cam \"" + c.name + "\" depth=" + c.depth + " mask=" + MaskHex(orig)
                        + " → " + MaskHex(newMask) + (newMask == 0 ? "（隐藏）" : "（只留 UI 层）"));
                }
                CamLog("隐藏场景：改动 " + hiddenCams.Count + " 台，未动 " + kept
                    + " 台（共 " + Camera.allCamerasCount + " 台，按 ESC 恢复）");
            }
            else
            {
                int n = 0;
                for (int i = 0; i < hiddenCams.Count; i++)
                {
                    if (hiddenCams[i] != null && i < hiddenCamsMask.Count)
                    {
                        hiddenCams[i].cullingMask = hiddenCamsMask[i];
                        n++;
                    }
                }
                hiddenCams.Clear();
                hiddenCamsMask.Clear();
                if (n > 0) SilentLog("VRLive: 已恢复 " + n + " 台相机");
            }
        }

        RenderTexture GetRenderTexture(int width, int height, int msaa, bool depth)
        {
            return GetRenderTexture(width, height, msaa, depth, false);
        }

        // mips = true 时给这张 RT 生成 mip 链。
        //
        // 只给段纹理用。合成那一步是 2:1 缩小（源 22 px/度 → 输出 10.67 px/度），
        // 而 SegmentsToEquirect 里是 `tex2D`（隐式 LOD）—— 只要有 mip 链，
        // 硬件自己按导数选 mip 1，等于免费做一次 2×2 盒式平均。
        // 没有 mip 时采样点常常落在纹素中心，退化成零滤波，1 像素硬边原样留下，
        // 这就是 2x MSAA 下锯齿的来路。
        //
        // 代价是 mip 链的 +33% 显存和每帧一次 GenerateMips，**不加采样数**，
        // 所以不像 4x MSAA 那样把帧时间抬一半。
        // Unity 的 MSAA RT 不支持 mipmap（会静默关掉），调用方负责只在 msaa == 1 时打开。
        RenderTexture GetRenderTexture(int width, int height, int msaa, bool depth, bool mips)
        {
            bool useMips = mips && msaa <= 1;
            RenderTextureDescriptor descriptor = new RenderTextureDescriptor(width, height, renderTextureFormat, depth ? 24 : 0);
            descriptor.msaaSamples = msaa;
            // 不要 autoGenerateMips：它依赖「相机渲染完自动补 mip」这条隐式行为，
            // 实测没有生效（三张截图的平坦区逐位相同 = mip 根本没被采到）。
            // 改成 RenderSegments 里 cam.Render() 之后显式 GenerateMips()，确定性更好。
            descriptor.autoGenerateMips = false;
            descriptor.useMipMap = useMips;
            descriptor.sRGB = true;
            RenderTexture texture = new RenderTexture(descriptor);
            texture.filterMode = FilterMode.Bilinear;
            texture.wrapMode = TextureWrapMode.Clamp;

            // MSAA 的 RT 在 resolve 前是 samples 份，按 samples 记才接近真实占用；
            // 深度缓冲是 24 位但要按 32 位对齐分配。
            long px = (long)width * (long)height;
            long oneSample = px * 4L;
            long per = oneSample * (msaa > 1 ? msaa : 1) + (depth ? oneSample * (msaa > 1 ? msaa : 1) : 0L);
            // mip 链总长是 4/3 倍（1 + 1/4 + 1/16 …），只有颜色有 mip。
            if (useMips) per += oneSample / 3L;
            rtBytes[texture] = per;
            rtLiveCount++;
            rtLiveBytes += per;

            return texture;
        }

        // Destroy 只把对象排到帧末，D3D 资源还留着；而调用方通常在同一帧里
        // 立刻新建一整套同尺寸的 RT（改分辨率、切模式、开流都是这样），
        // 峰值于是变成「旧 + 新」两份 —— 8GB 卡上这一刻会顶到 WDDM 换页，
        // 而且事后显存也不一定回落。Release() 先把 GPU 侧那份还掉。
        void DestroyRT(RenderTexture rt)
        {
            if (rt == null) return;

            long b;
            if (rtBytes.TryGetValue(rt, out b))
            {
                rtBytes.Remove(rt);
                rtLiveBytes -= b;
                rtLiveCount--;
                if (rtLiveCount < 0) rtLiveCount = 0;
                if (rtLiveBytes < 0) rtLiveBytes = 0;
            }

            rt.Release();
            Destroy(rt);
        }

        // ===== desktop camera muting ======================================================
        // The plugin renders through its own camera into its own render texture, so whatever
        // the window draws is pure waste. Clearing the culling mask keeps the cameras enabled
        // (so Camera.onPreRender still fires and the render loop keeps ticking) but stops them
        // from drawing the scene. The toggle applies the moment it is ticked or unticked;
        // OnDestroy restores the masks if the plugin is removed while they are still zeroed.
        //
        // The mask is NOT set to 0: VaM draws its world space UI (the plugin panel included)
        // with those same cameras, so a hard zero hides the checkbox that would turn this off
        // again - a one way trip to a black screen. Only the UI layers survive.

        Texture GetCurrentBackground()
        {
            if (renderBackgroundChooser.val && (previewBackground != null || (videoPlayer != null)))
            {
                if (previewBackground != null)
                    return previewBackground;
                else if (videoPlayer != null)
                    return videoPlayer.texture;
                else
                    return null;
            }
            else
                return null;
        }

        private static float Lanczos(float a, float x)
        {
            if (-0.001f < x && x < 0.001f)
                return 1.0f;
            else if (x <= -a || x >= a)
                return 0.0f;

            float xPi = Mathf.PI * x;
            return a * Mathf.Sin(xPi) * Mathf.Sin(xPi / a) / (xPi * xPi);
        }
    }
}
