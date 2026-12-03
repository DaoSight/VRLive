// VRLive —— 开发期实验：静态场景时间累积降噪
// 拆分自 VRLive.cs（partial class）。改这里只需要看这一段职责。
//
// 这不是功能，是给「要不要上 DLSS-NR」做决策用的原型。整段由 DEBUG_LOG
// 这个总闸关着，发行版 DEBUG_LOG = false → 一行都不跑，
// 行为与 v1.4.7 完全一致。
//
// ===================== 2026-12-01 真机结论：这条路不通，已封存 =====================
//
// 机制本身是好的（下面「真机验证」一段有证据），问题是**前提不成立**：
// VaM 在相机静止时是确定性渲染，每帧像素完全相同，没有时域随机量可平均。
//
//   两张相隔 10 秒的抓帧之差：平均 0.063/255，99.46% 的像素差 ≤2。
//   若 σ=5 的高频成分是逐帧随机的，两帧差该是 σ·√2 ≈ 7 —— 实测低两个数量级。
//
// 所以 8 帧累积的实测收益是 σ −0.7% / 边缘 −0.1%（OFF 4.985/8.289 对
// 双眼 4.951/8.284），等于没有；而代价是在任何运动画面上拖出 0.22 秒残影。
//
// 由此对 DLSS-NR 的判决也变了：既然没有时域噪声，它的收益不可能是「去噪」。
//
// ================= 2026-12-02 更正：它不是空间平滑 =================
//
// 上一版这里写的是「−39% 只能来自空间平滑，边缘 −26%」。**这个结论是错的**，
// 错在指标：梯度均值本身被噪声的梯度撑着，去掉噪声必然让数字下降，
// 哪怕真实边缘变得更锐。用它量锐度，降噪永远看着像「抹细节」。
//
// 改用径向功率谱重测（同一场景 A/B，先把整体亮度对齐以剔除调色影响）：
//     20~50 px 周期   −0.74 dB      ← 低频略降，主要是整体压暗
//     10~20 px        −0.58 dB
//     5~6.7 px        −0.02 dB
//     4~5 px          +0.52 dB
//     3.3~4 px        +0.72 dB
//     2.9~3.3 px      +0.90 dB      ← 峰值，振幅 +11%
//     2~2.5 px        +0.50 dB
// 另外整张脸所有区域亮度都降了 4.6%（135.9 → 129.7），那是调色，不是重建。
//
// 形状 = high-shelf boost：低频不动、2~5 px 抬 0.5~0.9 dB。**没有低通。**
// 用 radius 0.8px / 强度 20% 的 unsharp mask 能把这条曲线拟合到 0.37 dB，
// 但残差全压在结构边缘上（睫毛、眼睑、虹膜边），说明真实现场是**边缘自适应**
// 的，不是全局一刀切。面板上的 `Local structure` 就是这件事。
//
// 它也不是时域方案：人物快速移动时没有任何拖影。不过「不拖影」本身证明不了
// 这一点（带正确运动矢量的时域方案本来就不拖影）。真正定死它的是——
// VaM 静止时两帧像素级相同（0.063/255），时域平均确定性输入等于恒等，
// 不可能凭空抬 11%。**那两个增益只能来自 2D 网络。**
//
// 判决：仍然不上，但理由换了。
//   ① 它挂在 VaM 主相机的后处理链上，碰不到我们的 equirectSbs，
//      想用在推流上得在原生里自己喂 mvec/depth 调 nvngx_dlssnr；
//   ② 主视图是 22 px/度，我们输出 10.67 px/度，那 2~5 px 的结构早被抽样毁了，
//      锐化只会变成振铃。收益上限被输出分辨率卡死。
//   ③ 代价实打实：pane 45.3 ms (22 fps) vs 15.6 ms (64 fps)，NR 开着多 29.7 ms。
// 想在自己的输出上做类似观感，就走 2D：边缘自适应锐化（亮度/深度梯度做 mask），
// 形状照抄上面那张表，成本 < 1 ms。
//
// 代码留着当档案，不要再往下做。真要复活，先找到一种「每帧确实不同」的
// 画面来源（例如相机微抖做超采样抗锯齿），否则任何时间累积都是白干。
//
// 真机验证（怎么确认「它真的在叠」，而不是管线坏了）
//   SPLIT 模式下戴头显看推流：只有左眼拖影、右眼干净 —— 左半叠、右半直通，
//   不会认错。BOTH 模式双眼都拖。静止画面则完全看不出差别（没有可叠的东西）。
//   注意桌面预览窗口走 previewCamera，不经过 SBS，永远看不到 DN 效果。
//
// 为什么值得试（最初的假设，已被上面推翻，留作记录）
//   静止画面里，SSS 抖动、逐像素采样噪声每帧都不一样，但真实内容不变。
//   把 N 帧按 1/N 的权重叠起来，随机量按 1/√N 下降（8 帧 ≈ -65%），
//   而结构性内容（毛孔、发丝、边缘）不会被削。
//   这正是神经网络降噪做不到的地方：它分不清噪声和细节，只能一起压。
//   ↑ 上面这句已被推翻（见前文 12-02 频谱测量）：NR 根本没有低通，
//     2~5 px 频段是被抬起来的。真正做不到的是反过来 —— 时间累积拿不到
//     确定性渲染之外的信息，网络却能凭先验把结构「重建」得更锐。
//   2026-12-01 对 VamDlssNr 做的 A/B 实测：噪声 -39%，边缘能量同时 -26%
//   （皮肤区 15.00 → 11.10）。这组数字后来被判定为指标选错（见上）。
//
// 为什么必须自带 shader（2026-12-01 真机日志，三条路一条条试掉的）
//   最初想「不写 shader 也能混合」：DirectDrawTexture 带顶点色，让硬件
//   SrcAlpha/OneMinusSrcAlpha 替我 lerp。真机自检三连：
//     Graphics.DrawTexture            读回 1.000  —— 一个像素都没画上
//     GL.Begin + Hidden/Internal-Colored  读回 1.000
//     GL.Begin + UI/Default            读回 1.000
//     对照 Graphics.Blit 铺满           读回 0.000  —— 链路是通的
//   结论：GL 立即模式在脚本 Update 里根本不出图，但 Graphics.Blit 能。
//   所以改走「Blit + 会混合的材质」：dst 不清屏，材质开
//   Blend SrcAlpha OneMinusSrcAlpha，一次 Blit 就是一次 lerp。
//   shader 是 unity/VRRendererBundle/Assets/Shaders/VRLiveAccum.shader，
//   打包成 VRLiveAccum.shaderbundle，放在插件目录旁边。
//
// 已知缺陷（原型阶段不修）
//   * 只看相机。角色呼吸、头发物理、表情动画都不算「动了」，这些会拖影。
//     帧数因此默认压在 8（22 fps 下约 0.36 秒）。
//   * 换人、换衣服、改材质都不触发重置，要重开一次流。
//   * 会话是 sRGB 的，混合发生在 gamma 空间，权重 1/N 在暗部略微偏重。
//     正式版应当在线性空间做，或者干脆做在原生层。

using UnityEngine;
using System;
using System.Collections.Generic;
using MeshVR;
using MacGruber;                     // Utils / UIDynamicButton
using MVR.FileManagementSecure;     // FileManagerSecure：写白名单只有 Custom/PluginData 等
using Request = MeshVR.AssetLoader.AssetBundleFromFileRequest;

namespace VrLive
{
    public partial class VRLive
    {
        // ===================== 开关与常量 =====================

        // 总闸直接用 DEBUG_LOG，不另存一份常量：跨 partial 文件的
        // static readonly 初始化按声明次序来，另存有可能先于 DEBUG_LOG 求值，
        // 那就成了一个永远 false 的开关，排查起来毫无线索。

        // 三种模式。不用 enum：DynamicCSharp 的 Mono 2.x TypeBuilder 不允许
        // class 里出现嵌套类型，嵌套 enum 会让点插件的瞬间段错误（硬规则 58）。
        public const int DN_OFF = 0;
        public const int DN_BOTH = 1;      // 双眼都累积
        public const int DN_SPLIT = 2;     // 只累积左半（左眼），右半原样直通

        // 面板下拉的三项。storable 里存的就是这几个中文字面量。
        public static readonly List<string> DN_MODE_NAMES = new List<string>() { "关", "双眼累积", "左眼对比" };

        // 最多叠多少帧。越大越干净，动起来越容易拖影。
        const int DN_FRAMES_DEF = 8;
        const int DN_FRAMES_MIN = 1;
        const int DN_FRAMES_MAX = 16;

        // 相机位移 / 转角超过这个量才算「动了」。
        //
        // 原来是 1e-4 m（0.1 mm）+ 0.01 度，写得太紧：VR 头显哪怕不动，
        // tracking 噪声也有零点几毫米，于是每帧都被判「动了」→ dnFrames 永远
        // 停在 1 → 权重恒为 1 → 等于直通，画面上一点降噪都没有。
        // 现在的量级：1 mm @1 m 距离约 0.057 度，在 2560 宽的 VR180 面上
        // 约 0.8 像素，叠 8 帧会有一点软但不至于糊；0.03 度同理。
        const float DN_POS_EPS = 1e-3f;
        const float DN_ROT_EPS_DEG = 0.03f;
        const float DN_FOV_EPS = 1e-3f;

        const int DN_LOG_EVERY = 90;      // 多少帧打一行诊断
        const int DN_DIAG_EVERY = 12;     // 面板诊断行每多少帧刷一次

        const string DN_BUNDLE_FILE = "/VRLiveAccum.shaderbundle";
        const string DN_BUNDLE_ASSET = "Assets/VRLiveAccum.mat";

        // ===================== 运行期控件（只在 DEBUG_LOG 时创建） =====================

        JSONStorableStringChooser dnModeChooser;
        JSONStorableFloat dnFrameSlider;
        JSONStorableString dnDiag;
        UIDynamicButton dnShotButton;

        // 已经生效的那一组设置。和当前值不一样就说明用户切了，要丢历史重来。
        int dnAppliedMode = DN_OFF;
        int dnAppliedCap = DN_FRAMES_DEF;

        // ===================== 材质 =====================

        Material dnAccumMat;              // 混合用材质，来自 VRLiveAccum.shaderbundle
        bool     dnBundleRequested;       // 请求发过没有
        float    dnBundleRetryAt;         // 下次允许重发的时间（bundle 竞态兜底）

        // ===================== 状态 =====================

        RenderTexture dnAccum;        // 累计缓冲，每帧被 lerp 一次
        int   dnFrames;               // 当前累积帧数，1 = 只有本帧
        float dnWeight = 1f;          // 本帧权重 = 1 / dnFrames

        bool  dnBlendChecked;         // 混合自检做过没有
        bool  dnBlendOk;              // 自检结果（混合 + 缓冲跨帧保留，两个都过才算）
        float dnBlendR = -1f;         // 第一次 Blit 后读回的像素
        float dnBlendR2 = -1f;        // 第二次 Blit 后读回的像素（阶梯自检）

        bool       dnHasLast;         // 上一帧相机状态
        Vector3    dnLastPos;
        Quaternion dnLastRot;
        float      dnLastFov;

        // 上一帧实测的位移 / 转角，诊断行要用它说明「为什么又重置了」。
        float dnLastMoveMm;
        float dnLastMoveDeg;

        int   dnStaticRun;            // 连续静止帧数（诊断用）
        long  dnResets;               // 丢掉历史的次数（诊断用）
        int   dnLogCount;             // 距上一行日志的帧数
        int   dnDiagCount;            // 距上一次刷诊断行的帧数
        float dnCostSum;              // 提交耗时累计（ms）
        int   dnCostN;

        // 抓帧：按钮只置一个标志，真正读像素放在推帧路径里做 —— 那里
        // equirectSbs 刚被 DN 写完，抓到的就是「已降噪」的那一帧；
        // 放在 UI 回调里抓，可能抓到上一帧甚至被覆盖了一半的画面。
        bool   dnShotPending;
        string dnShotNote = "";
        float  dnShotNoteUntil;

        // 面板上的控件。DEBUG_LOG = false 时整个方法体不执行，
        // 面板上不会出现任何一项，发行版界面与 v1.4.7 完全一致。
        void DnBuildUi()
        {
            if (!DEBUG_LOG) return;

            dnModeChooser = SetupChooserLoc("降噪对比（实验）", DN_MODE_NAMES, DN_OFF, false,
                                            "降噪对比（实验）", "Off", "Both eyes", "Left eye A/B");
            dnModeChooser.setCallbackFunction += (string v) =>
            {
                SilentLog("VRLive[dn]: 模式 -> " + v);
            };

            dnFrameSlider = SetupSliderLoc("降噪累积帧数", DN_FRAMES_DEF,
                                           DN_FRAMES_MIN, DN_FRAMES_MAX, false, "降噪累积帧数");
            dnFrameSlider.setCallbackFunction += (float v) =>
            {
                SilentLog("VRLive[dn]: 帧数 -> " + DnFrameCap);
            };

            // 诊断行。用户「开关看不出区别」时，答案全在这一行里：
            //   bundle      → shaderbundle 没读进来，后面什么都不用查
            //   FAIL        → 材质没开混合 / Blit 没落到目标上
            //   n 1/8       → 相机每帧都被判「动了」，权重恒为 1，等于没叠
            //   n 8/8       → 真在叠，那就只剩「8 帧差别是不是本来就很小」
            dnDiag = new JSONStorableString("DnDiag", "DN -");
            Utils.SetupInfoOneLine(this, dnDiag, false);

            dnShotButton = Utils.SetupButton(this, "抓一帧对比图", DnTakeShot, false);
            LocReg(dnShotButton, "抓一帧对比图");

            DnEnsureBundle();
        }

        // ===================== shaderbundle =====================
        //
        // 走 VaM 的 AssetLoader 而不是 AssetBundle.LoadFromFile：
        // 插件装在 .var 里时包内文件对 C# 不可见（硬规则 61），只有 AssetLoader
        // 那套能穿透 var。代价是异步 —— 材质回来之前 DnUpdate 什么都不做，
        // 诊断行显示 "bundle"。
        //
        // 竞态同 VRRenderer 那份：换场景时旧实例销毁、bundle 被卸载，新实例的
        // 请求可能撞上卸载而回调不回来。所以不指望一次成功，3 秒一次重发。
        void DnEnsureBundle()
        {
            if (dnAccumMat != null && dnAccumMat.shader != null) return;
            if (Time.unscaledTime < dnBundleRetryAt) return;

            dnBundleRetryAt = Time.unscaledTime + 3f;
            dnBundleRequested = true;

            string url = Utils.GetPluginPath(this) + DN_BUNDLE_FILE;
            Request req = new AssetLoader.AssetBundleFromFileRequest
            {
                path = url,
                callback = DnOnBundleLoaded
            };
            AssetLoader.QueueLoadAssetBundleFromFile(req);
        }

        void DnOnBundleLoaded(Request aRequest)
        {
            dnAccumMat = aRequest.assetBundle?.LoadAsset<Material>(DN_BUNDLE_ASSET);
            if (dnAccumMat == null || dnAccumMat.shader == null)
            {
                dnAccumMat = null;
                // 不进发行版的东西读不到是正常的，只在开发时提示一句。
                DebugLog("VRLive[dn]: 没能从 bundle 里取到 " + DN_BUNDLE_ASSET
                    + "（发行版不带这个包，属正常）");
                return;
            }
            DebugLog("VRLive[dn]: 材质就绪 " + dnAccumMat.shader.name);
        }

        // 当前模式。每帧直接读 storable，不做缓存同步 —— 场景加载恢复值时
        // setCallbackFunction 未必被调用，而这里多一次字符串比较可以忽略。
        int DnModeValue
        {
            get
            {
                if (dnModeChooser == null) return DN_OFF;
                int i = DN_MODE_NAMES.IndexOf(dnModeChooser.val);
                return (i < 0) ? DN_OFF : i;
            }
        }

        int DnFrameCap
        {
            get
            {
                if (dnFrameSlider == null) return DN_FRAMES_DEF;
                int n = Mathf.RoundToInt(dnFrameSlider.val);
                return (n < DN_FRAMES_MIN) ? DN_FRAMES_MIN
                     : (n > DN_FRAMES_MAX) ? DN_FRAMES_MAX : n;
            }
        }

        // ===================== 主流程 =====================

        // 每帧调用一次，位置在 StreamComposeSbs() 之后、CopyTexture 之前。
        // 只动 equirectSbs 的内容，下游一个字都不用改。
        void DnUpdate()
        {
            if (!DEBUG_LOG || equirectSbs == null) return;

            int cap = DnFrameCap;
            int mode = DnModeValue;
            if (mode == DN_OFF)
            {
                dnAppliedMode = DN_OFF;
                dnDiagCount = DN_DIAG_EVERY - 1;   // 让下一行立刻刷新
                DnRefreshDiag(mode, cap);
                return;
            }

            if (dnAccumMat == null)
            {
                DnEnsureBundle();
                DnRefreshDiag(mode, cap);
                return;
            }

            if (!dnBlendOk && !DnSelfTest())
            {
                DnRefreshDiag(mode, cap);
                return;
            }

            int w = equirectSbs.width;
            int h = equirectSbs.height;
            if (w <= 0 || h <= 0) return;

            if (dnAccum == null || dnAccum.width != w || dnAccum.height != h)
            {
                if (dnAccum != null) DestroyRT(dnAccum);
                dnAccum = GetRenderTexture(w, h, 1, false);
                dnAccum.Create();
                dnFrames = 0;
                dnHasLast = false;
                DebugLog("VRLive[dn]: 累计缓冲重建 " + w + "x" + h);
            }

            // 切模式、改帧数都要把历史丢掉：否则从「双眼」切到「左眼对比」时
            // 右半会带着上一次累积的旧内容，而右半从此不再更新，永远停在那。
            if (mode != dnAppliedMode || cap != dnAppliedCap)
            {
                dnAppliedMode = mode;
                dnAppliedCap = cap;
                dnFrames = 0;
                dnHasLast = false;
                dnLogCount = 0;
                dnCostSum = 0f;
                dnCostN = 0;
                DebugLog("VRLive[dn]: 设置生效 " + DN_MODE_NAMES[mode] + " / " + cap + " 帧");
            }

            // 相机一动就把历史丢掉重来 —— 位置、朝向、FOV 任何一个变了都算。
            // 静止时 dnFrames 一路涨到 cap，之后权重钉在 1/cap：
            // 那是「指数滑动平均」而不是「一直平均下去」。好处是万一场景
            // 悄悄变了（呼吸、飘动的头发），cap 帧就把它代谢掉，不会永远留住。
            if (!DnSceneStatic()) dnFrames = 0;
            if (dnFrames < cap) dnFrames++;
            dnWeight = 1f / (float)dnFrames;

            float t0 = Time.realtimeSinceStartup;

            // 一次 Blit 就是一次 lerp：dst 不清屏，材质开
            // Blend SrcAlpha OneMinusSrcAlpha，alpha 由 _Weight 给。
            //   out = cur * w + accum * (1 - w)
            // N=1 时 w=1，等于直接铺满，所以重置后第一帧不会拖上一帧的残影。
            //
            // 分裂对比靠 _SplitX：右半 alpha 钉 1 = 每帧整块覆盖 = 不过滤。
            // 两半来自同一帧同一台相机，中间只差这一层混合。
            dnAccumMat.SetFloat("_Weight", dnWeight);
            dnAccumMat.SetFloat("_SplitX", (mode == DN_SPLIT) ? 0.5f : 0f);
            RenderTexture dnPrevRt = RenderTexture.active;
            Graphics.Blit(equirectSbs, dnAccum, dnAccumMat);

            // 累计结果拷回 SBS。不带材质的 Blit 是纯拷贝，不会二次混合。
            Graphics.Blit(dnAccum, equirectSbs);

            // Blit 会把 RenderTexture.active 改成目标，且不还原。这里跑在
            // Update 里、渲染管线之外，后面还有别人的绘制（GUI、下一帧的相机），
            // 留一个 RT 挂着 active 没有好处。ComposeSbs 自己也是这么收尾的。
            RenderTexture.active = dnPrevRt;

            dnCostSum += (Time.realtimeSinceStartup - t0) * 1000f;
            dnCostN++;
            dnLogCount++;
            if (dnLogCount >= DN_LOG_EVERY)
            {
                dnLogCount = 0;
                DebugLog("VRLive[dn]: " + DN_MODE_NAMES[dnAppliedMode]
                    + " n=" + dnFrames + "/" + cap
                    + " 权重=" + dnWeight.ToString("F3")
                    + " 连续静止=" + dnStaticRun + " 帧"
                    + " 重置=" + dnResets + " 次"
                    + " 上一帧位移=" + dnLastMoveMm.ToString("F3") + " mm / "
                    + dnLastMoveDeg.ToString("F4") + " 度"
                    + " 提交=" + (dnCostSum / (float)dnCostN).ToString("F2") + " ms/帧"
                    + "（提交不等于 GPU 完成，只说明 CPU 这边没阻塞）");
                dnCostSum = 0f;
                dnCostN = 0;
            }

            DnRefreshDiag(mode, cap);
        }

        // 面板诊断行。刻意用 ASCII 短写：半宽面板一行放不下中文长句。
        //   DN .750 | LEFT | n 8/8 | d .031mm .004deg | rst 2
        void DnRefreshDiag(int mode, int cap)
        {
            if (dnDiag == null) return;
            dnDiagCount++;
            if (dnDiagCount < DN_DIAG_EVERY) return;
            dnDiagCount = 0;

            string blend;
            if (dnAccumMat == null) blend = "bundle?";
            else if (!dnBlendChecked) blend = "?";
            else if (dnBlendR < 0.4f || dnBlendR > 0.99f) blend = "FAIL " + dnBlendR.ToString("F2");
            else blend = dnBlendOk ? dnBlendR.ToString("F3") : "NOACC";

            string tag = (mode == DN_SPLIT) ? "LEFT" : (mode == DN_BOTH ? "BOTH" : "off");

            string s = "DN " + blend + " | " + tag + " | n " + dnFrames + "/" + cap
                     + " | d " + dnLastMoveMm.ToString("F3") + "mm "
                     + dnLastMoveDeg.ToString("F3") + "deg | rst " + dnResets;

            // 抓帧结果 / 失败原因临时顶掉几秒，比去翻日志快。
            if (dnShotNote.Length > 0 && Time.realtimeSinceStartup < dnShotNoteUntil)
                s = dnShotNote;

            dnDiag.val = s;
        }

        // ===================== 抓一帧 =====================

        // 按钮回调：只置标志。真正读像素在 DnShotTick 里，那里 equirectSbs
        // 刚被 DN 写完。没开流就没有 SBS 内容可抓，直接拒绝，省得存出一张黑图。
        void DnTakeShot()
        {
            if (!DEBUG_LOG) return;
            if (!streamOn || equirectSbs == null)
            {
                dnShotNote = "DN shot: 先开始录制";
                dnShotNoteUntil = Time.realtimeSinceStartup + 3f;
                SilentLog("VRLive[dn]: 抓帧失败 —— 没在推流/录文件");
                return;
            }
            dnShotPending = true;
            dnShotNote = "DN shot: queued";
            dnShotNoteUntil = Time.realtimeSinceStartup + 3f;
        }

        // 每帧在 DnUpdate 之后调用（StreamPushFrame 里）。
        //   *****注意***** 一次 5120x2560 的 ReadPixels + EncodeToPNG 是
        //   秒级的同步操作，会当场卡住一帧。只用于开发对照，不进发行版。
        void DnShotTick()
        {
            if (!dnShotPending) return;
            dnShotPending = false;
            DnWriteShot();
        }

        void DnWriteShot()
        {
            int w = equirectSbs.width;
            int h = equirectSbs.height;
            Texture2D tex = null;
            RenderTexture prev = RenderTexture.active;
            try
            {
                RenderTexture.active = equirectSbs;
                tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                tex.ReadPixels(new Rect(0f, 0f, (float)w, (float)h), 0, 0, false);
                tex.Apply(false);

                // 静态调用而不是 tex.EncodeToPNG() 扩展方法：两者等价，
                // 但静态形式不依赖扩展方法的命名空间查找，批处理编译器下更稳。
                byte[] png = UnityEngine.ImageConversion.EncodeToPNG(tex);
                RenderTexture.active = prev;

                int mode = DnModeValue;
                string tag = (mode == DN_SPLIT) ? "split" : (mode == DN_BOTH ? "both" : "off");
                int n = (mode == DN_OFF) ? 0 : dnFrames;
                string name = "dn_" + DateTime.Now.ToString("HHmmss") + "_" + tag + "_n" + n + ".png";

                // 写白名单只有 Saves / Custom / 两者的 PluginData。
                // Custom/PluginData 是现成的（VaM 自带），VRLive 子目录没有，得先建；
                // 建不出来就降到 PluginData 根，不因为一个目录名让整件事失败。
                string dir = "Custom/PluginData/VRLive";
                if (!DnDirExists(dir))
                {
                    try { FileManagerSecure.CreateDirectory(dir); } catch { }
                }
                if (!DnDirExists(dir)) dir = "Custom/PluginData";
                string path = dir + "/" + name;

                FileManagerSecure.WriteAllBytes(path, png);

                dnShotNote = "DN shot: " + name;
                dnShotNoteUntil = Time.realtimeSinceStartup + 6f;
                DebugLog("VRLive[dn]: 抓帧 " + path + " " + w + "x" + h
                    + " 模式=" + tag + " n=" + n + " 自检=" + dnBlendR.ToString("F3")
                    + " 字节=" + png.Length);
            }
            catch (Exception e)
            {
                dnShotNote = "DN shot: " + e.Message;
                dnShotNoteUntil = Time.realtimeSinceStartup + 6f;
                SilentLog("VRLive[dn]: 抓帧异常 - " + e.Message);
            }
            finally
            {
                RenderTexture.active = prev;
                if (tex != null) Destroy(tex);
            }
        }

        // DirectoryExists 第二参数是 secure 开关，都用 try 包住 ——
        // 目录不存在时它可能抛也可能返回 false。
        bool DnDirExists(string p)
        {
            try { return FileManagerSecure.DirectoryExists(p, true); }
            catch { return false; }
        }

        // ===================== 相机静止判定 =====================

        bool DnSceneStatic()
        {
            if (renderCam == null) return false;

            Transform t = renderCam.transform;
            Vector3 pos = t.position;
            Quaternion rot = t.rotation;
            float fov = renderCam.fieldOfView;

            if (!dnHasLast)
            {
                dnHasLast = true;
                dnLastPos = pos;
                dnLastRot = rot;
                dnLastFov = fov;
                return false;
            }

            float moveMm = (pos - dnLastPos).magnitude * 1000f;
            float moveDeg = Quaternion.Angle(rot, dnLastRot);
            dnLastMoveMm = moveMm;
            dnLastMoveDeg = moveDeg;

            bool moved =
                moveMm > DN_POS_EPS * 1000f ||
                moveDeg > DN_ROT_EPS_DEG ||
                Mathf.Abs(fov - dnLastFov) > DN_FOV_EPS;

            dnLastPos = pos;
            dnLastRot = rot;
            dnLastFov = fov;

            if (moved)
            {
                dnStaticRun = 0;
                dnResets++;
            }
            else
            {
                dnStaticRun++;
            }
            return !moved;
        }

        // ===================== 混合自检 =====================

        // 8x8 白底上以 _Weight=0.25 叠一张纯黑，读回中心一个像素：
        //   r ≈ 0.75（Gamma）/ ≈ 0.88（Linear）→ 混合成立
        //   r ≈ 0.00 → 画上了但没混合（Blend 没生效）
        //   r ≈ 1.00 → 压根没画上
        // 只跑一次，结果缓存在 dnBlendChecked 里。
        // 材质还没到时**不**置 dnBlendChecked —— 否则第一次因为 bundle 没加载
        // 失败，之后就永远失败了。
        bool DnSelfTest()
        {
            if (dnBlendChecked) return dnBlendOk;
            if (dnAccumMat == null) return false;
            dnBlendChecked = true;
            dnBlendOk = false;

            RenderTexture probe = null;
            Texture2D read = null;
            RenderTexture prev = RenderTexture.active;
            try
            {
                probe = RenderTexture.GetTemporary(8, 8, 0, RenderTextureFormat.ARGB32);
                Graphics.SetRenderTarget(probe);
                GL.Clear(true, true, Color.white);

                dnAccumMat.SetFloat("_Weight", 0.25f);
                dnAccumMat.SetFloat("_SplitX", 0f);

                read = new Texture2D(8, 8, TextureFormat.RGBA32, false);

                // 第一阶：白底上叠一次 25% 黑 → 期望 0.75 线性（sRGB 读回 ≈0.88）
                Graphics.Blit(Texture2D.blackTexture, probe, dnAccumMat);
                RenderTexture.active = probe;
                read.ReadPixels(new Rect(3f, 3f, 1f, 1f), 0, 0);
                read.Apply();
                dnBlendR = read.GetPixel(0, 0).r;

                // 第二阶：再叠一次同样的 25% 黑。
                //   目标缓冲跨帧保留 → 0.75 再乘 0.75 = 0.5625（sRGB ≈0.78），r2 < r1
                //   每次 Blit 都从空白开始 → 还是 0.75，r2 == r1，说明 dnAccum 里
                //   根本没留住上一帧，那「累积 8 帧」实际只等于 1 帧，面板上的 n 是假的。
                Graphics.Blit(Texture2D.blackTexture, probe, dnAccumMat);
                RenderTexture.active = probe;
                read.ReadPixels(new Rect(3f, 3f, 1f, 1f), 0, 0);
                read.Apply();
                dnBlendR2 = read.GetPixel(0, 0).r;

                bool blendOk = (dnBlendR > 0.4f && dnBlendR < 0.99f);
                bool ladderOk = (dnBlendR2 < dnBlendR - 0.03f);
                dnBlendOk = blendOk && ladderOk;

                DebugLog("VRLive[dn]: 混合自检 r1=" + dnBlendR.ToString("F3")
                    + " r2=" + dnBlendR2.ToString("F3")
                    + (dnBlendOk ? " -> 混合成立且缓冲跨帧保留，时间累积有效"
                       : !blendOk ? " -> 画上了但没混合，或压根没画上"
                       : " -> 混合成立但缓冲**没**跨帧保留，n 是假的"));
            }
            catch (Exception e)
            {
                DebugLog("VRLive[dn]: 自检异常 - " + e.Message);
            }
            finally
            {
                RenderTexture.active = prev;
                if (probe != null) RenderTexture.ReleaseTemporary(probe);
                if (read != null) Destroy(read);
            }
            return dnBlendOk;
        }

        // ===================== 释放 =====================

        // 停流时把累计缓冲还掉。不清的话每开关一次流多占一份 5120x2560。
        // 材质不还：它在 bundle 里，跨流复用；而且 Destroy 掉之后 VaM 的
        // AssetLoader 会把整个 bundle 的引用计数算错。
        void DnRelease()
        {
            if (dnAccum != null)
            {
                DestroyRT(dnAccum);
                dnAccum = null;
            }
            dnFrames = 0;
            dnHasLast = false;
            dnStaticRun = 0;
            dnCostSum = 0f;
            dnCostN = 0;
            dnShotPending = false;
        }
    }
}
