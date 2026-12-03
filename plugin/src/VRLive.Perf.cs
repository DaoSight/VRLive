// VRLive —— 日志与性能面板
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

        // Buffer pool for asynchronous image encoding: the pool is deliberately larger than
        // the number of concurrent encodes so the render thread can run ahead instead of
        // stalling as soon as every buffer happens to be in flight.
        private const int MAX_ENC_THREADS = 16;
        private const int ENC_EXTRA_BUFFERS = 2;
        private const float MAX_ENC_BUFFER_GB = 2.0f;

        private JSONStorableString myMemoryInfo;
        private float myMemoryEstimate = -1.0f;
        private float myEncBufferEstimate = -1.0f;

        // v3: per-frame timing so the bottleneck can be read off the panel instead of guessed.
        // Time.realtimeSinceStartup is used instead of System.Diagnostics.Stopwatch on purpose:
        // VaM's plugin sandbox restricts namespaces (System.IO and System.Net are hard blocks)
        // and System.Diagnostics is not worth betting a compile on.
        private JSONStorableString perfInfo;
        private string perfLastText;
        private bool perfIdleShown;
        private double perfFrameStartTime;
        private double perfReadbackThisFrame;
        private double perfRbWaitThisFrame;
        private double perfRbCopyThisFrame;
        private double perfReadbackStart;
        private double perfBufferStart;
        private double perfLastSubmitMs;
        private double perfLastBufferWaitMs;
        private double perfAccFrameMs;
        private double perfAccSubmitMs;
        private double perfAccReadbackMs;
        private double perfAccRbWaitMs;
        private double perfAccRbCopyMs;
        private double perfAccBufferWaitMs;
        private int perfAccFrames;
        private long perfAccEncodeTicks;
        private int perfAccEncodeCount;
        private double perfLastUiUpdate;
        private double perfWindowStart;

        private JSONStorableString effectiveFrameRate;
        private int effectiveFrameRateInt = 60;

        private bool bRecordVideo = false;
        private bool bFlatRender = false;
        private bool bStereoRender = true;
        private bool b180Degrees = true;

        // ---- 日志 ---------------------------------------------------------
        // 发行版 DEBUG_LOG = false：**托管侧一条日志都不写**，output_log.txt 里
        // 不会出现任何 VRLive 的行。要排查时改成 true，三种壳子会同时开口。
        //
        // 所有日志必须走下面三个壳子，禁止在业务代码里直接调 Debug.Log ——
        // VRLive.cs 引了 System.Diagnostics（Process / Stopwatch），裸写 Debug
        // 会和 System.Diagnostics.Debug 撞名，报 CS104 歧义；壳子内部用全名，
        // 外部就再也碰不到这个歧义。
        // 2026-11-30 为查「点加载到出画面慢 / 移除慢」临时开过 true，量完已改回
        // false（v1.4.4 发行版）。下次要再查，改这一行即可。
        // 同日又开过两次：preloader 崩溃检测为什么没触发、健康面板状态表重排后
        // 各档是否正确。**查完必须改回 false —— v1.4.6 发行版是 false。**
        // 2026-12-01 为「时间累积降噪」原型开着（面板上会多出两个实验控件），
        // 见 VRLive.Denoise.cs。该原型已实测封存（无时域噪声可降），改回 false。
        static readonly bool DEBUG_LOG = false;

        // ---- 预览基准日志 ----
        // 采样每秒一次，但落盘不每秒做：先记在内存 + 打到 VaM 自己的日志里（无提示），
        // 文件只在「写盘间隔」到点时整表覆盖写一次，0 表示完全不碰磁盘。
        List<string> logLines = new List<string>();
        bool logReady;
        int logFrames;
        float logT0;
        JSONStorableString logInfo;
        JSONStorableString nativeInfo;
        bool nativeDeviceReady;

        // ---- 全景渲染成本诊断 ----
        // 每个「真的渲了」的帧，UpdateVRPreview 整段（5 面 × 2 眼 + 重采样）的
        // 墙上耗时。它的作用是分辨瓶颈性质：
        //   面分辨率降了一半而这里几乎不变 → 钱花在「遍数」上，不在像素上；
        //   跟着面分辨率一起掉 → 钱花在填充率上，那降面就有用。
        float vrCostMsSum;
        float vrCostMsMax;
        int vrCostSamples;

        // 「推帧」耗时：StreamPushFrame 整段，含 SBS 合成、readback、交给编码器。
        // 它跟 vrCost 是互斥的两块：一帧要么在渲全景，要么在推帧，剩下的才是 VaM 自己。
        // 三者相加接近帧时间，就知道该往哪儿开刀了。
        float pushCostMsSum;
        float pushCostMsMax;
        int pushCostSamples;

        static void SilentLog(string s)
        {
            if (DEBUG_LOG) SuperController.LogMessage(s);
        }

        static void SilentErr(string s)
        {
            if (DEBUG_LOG) SuperController.LogError(s);
        }

        // 唯一的日志出口。内部写全名 UnityEngine.Debug，避开 System.Diagnostics.Debug。
        // 只进 output_log.txt，不弹 VaM 消息、不在界面亮红字。
        static void DebugLog(string s)
        {
            if (DEBUG_LOG) UnityEngine.Debug.Log(s);
        }

        // 把 "HEVC 5120x2560 60Mbps  60 frames / 2287.0 ms = 26.2 fps  0.05 MB  -> 路径"
        // 压成信息行能放下的一小段：去掉帧数和耗时、去掉输出路径。
        string RateSummary(string s)
        {
            int arrow = s.IndexOf("->");
            if (arrow > 0) s = s.Substring(0, arrow);
            int eq = s.IndexOf('=');
            if (eq < 0) return s.Trim();

            string head = s.Substring(0, eq).Trim();
            string tail = s.Substring(eq + 1).Trim();
            int fr = head.IndexOf(" frames");
            if (fr > 0) head = head.Substring(0, fr).Trim();
            return head + "  " + tail;
        }

        // 从多行响应里挑出某前缀那一行（服务器连上会先发 HELLO，不能整段判断）
        string FindLine(string resp, string prefix)
        {
            if (resp == null) return null;
            foreach (string line in resp.Split('\n'))
            {
                string t = line.TrimEnd('\r');
                if (t.StartsWith(prefix)) return t.Substring(prefix.Length);
            }
            return null;
        }

        void PreviewLogInit()
        {
            try
            {
                // 采样落点：只能走 UnityEngine.Debug.Log。VaM 的沙箱把 System.IO
                // 整个命名空间禁了（跟 System.Reflection 一样，编译期就拒），
                // 所以插件自身没法写文件；FileManagerSecure 又要每次手动放行，
                // 更不能用。Debug.Log 会被 BepInEx 落进 output_log.txt，够用。
                //
                // 2026-11-17：不再写 VRLive_preview.log。FileManagerSecure 每次写盘都会弹确认，
                // 间隔设 0 也挡不住（OnDestroy 里还会补一次）。采样只留在内存 + VaM 日志。
                // logPath = Utils.GetPluginPath(this) + "/VRLive_preview.log";
                logLines.Clear();
                LogLine("# VRLive 预览基准日志");
                LogLine("# 启动 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                LogLine("# 每行一次采样（1 秒）。fps 是预览窗口实际渲染出来的帧率，不是面板上的目标值。");
                LogLine("# 采样写进 VaM 的 output_log.txt（搜 VRLive |），面板上同时显示最新一行。");
                LogLine("# 时间 | fps | 投影 | 立体 | 预览贴图 | 等距柱状 | 最终输出 | MSAA | 近/远裁剪面 渲染路径 | 阴影 | 后处理 | 命令缓冲 | 渲 遍数 | 渲 ms 占 % 峰");
                logReady = true;
                DebugLog("VRLive: 性能采样已启动，1 秒/行，搜 VRLive |");
            }
            catch (Exception e)
            {
                SilentErr("VRLive: 日志初始化失败 - " + e.Message);
            }
        }

        void LogLine(string s)
        {
            logLines.Add(s);
            if (logLines.Count > 400)
                logLines.RemoveRange(0, logLines.Count - 400);
        }

        // 2026-11-17 停用：FileManagerSecure.WriteAllText 每次写盘都要用户手动放行，
        // 即使「写盘间隔」设 0，OnDestroy 收尾那次也会弹。整段注释掉，保留方法名以免调用点报错。
        void FlushLog()
        {
            // if (logPath == null || !logDirty) return;
            // try
            // {
            //     StringBuilder sb = new StringBuilder(logLines.Count * 96);
            //     for (int i = 0; i < logLines.Count; i++)
            //         sb.Append(logLines[i]).Append('\n');
            //     FileManagerSecure.WriteAllText(logPath, sb.ToString());
            //     logDirty = false;
            //     logLastFlush = Time.realtimeSinceStartup;
            // }
            // catch (Exception e)
            // {
            //     if (!logErrorOnce)
            //     {
            //         logErrorOnce = true;
            //         SilentErr("VRLive: 日志写入失败 - " + e.Message);
            //     }
            // }
        }

        void PreviewLogTick()
        {
            if (!logReady) return;
            float now = Time.realtimeSinceStartup;
            if (logT0 <= 0f) { logT0 = now; logFrames = 0; return; }
            float span = now - logT0;
            if (span < 1f) return;

            string line = SampleLine(logFrames / span);
            LogLine(line);
            logFrames = 0;
            logT0 = now;
            vrCostMsSum = 0f;
            vrCostMsMax = 0f;
            vrCostSamples = 0;
            pushCostMsSum = 0f;
            pushCostMsMax = 0f;
            pushCostSamples = 0;

            // 面板上直接能看到最新一行，不必去翻文件
            if (logInfo != null)
                logInfo.val = line;

            EmitPerfLine(line);
        }

        // 采样行的落地。开相机时主界面看不见，必须能从外部读到。
        //
        // 只有一条路：DebugLog → UnityEngine.Debug.Log → BepInEx 落进 output_log.txt。
        // VaM 的沙箱把整个 System.IO 命名空间列为禁止引用（编译期 SecurityException，
        // NamespaceRestriction），插件自己写不了文件；FileManagerSecure 又要每次
        // 手动点放行。所以别想着「顺手写个本地日志文件」了，走不通。
        //
        // 不走 SuperController.LogMessage：那个会往游戏内的消息条刷，每秒一条没法看。
        void EmitPerfLine(string line)
        {
            DebugLog("VRLive | " + line);
        }

        string SampleLine(float fps)
        {
            string proj = bFlatRender ? "平面" : (b180Degrees ? "VR180" : "VR360");

            string stereo;
            if (!bStereoRender) stereo = "单眼";
            else if (stereoMode == STEREO_STATIC) stereo = "5面";
            else if (stereoMode == STEREO_COLUMN) stereo = "上中下";
            else if (stereoMode == STEREO_DUAL_120) stereo = "2面";
            else if (stereoMode == STEREO_SINGLE140)
                stereo = "1面" + SingleFovDeg().ToString("0");
            else stereo = "?";

            string preview = (previewTex != null && previewTex.IsCreated())
                ? previewTex.width + "x" + previewTex.height : "-";
            string eq = equirectL != null ? equirectL.width + "x" + equirectL.height : "-";

            StringBuilder sb = new StringBuilder(192);
            sb.Append(DateTime.Now.ToString("HH:mm:ss")).Append(" | ");
            sb.Append(fps.ToString("F1")).Append(" | ");
            sb.Append(proj).Append(" | ").Append(stereo).Append(" | ");
            sb.Append(preview).Append(" | ");
            // 这一列是相机角分辨率（px/度）。以前打的是「每面边长」，但边长只在
            // 立方图上等于 90°×角度，2 面/1 面档的边长含义不同，跨模式没法比。
            sb.Append(AngRes().ToString("0")).Append("px/°").Append(" | ");
            sb.Append(eq).Append(" | ");
            // 相机实际输出的 SBS 尺寸，不是 finalResolution —— 后者是「输出分辨率」
            // 那个隐藏项的值，只影响非 180 路径和内存估算，跟相机负载毫无关系。
            // 以前这里打的是它，`7680x3840` 看着像压力山大，实际每帧只动 3840x1920。
            if (equirectSbs != null)
                sb.Append(equirectSbs.width).Append("x").Append(equirectSbs.height);
            else
                sb.Append("-");
            sb.Append(" | ");
            sb.Append("MSAA ").Append(myMsaaLevel).Append(" | ");
            // 相机的近/远裁剪面 + 渲染路径。这两个值从来没被我们设过 ——
            // CreateFlatCamera 是 Instantiate VaM 的 hiResScreenshotCamera，
            // 连设置一起复制。打出来是为了回答问题时有数，不是要改它们：
            // 远平面只决定视锥剔除的边界，房间墙体都在几十米内，
            // 压到 100 也剔不掉任何东西，跟帧率基本无关。
            if (renderCam != null)
            {
                sb.Append("剪 ").Append(renderCam.nearClipPlane.ToString("0.###"))
                  .Append("/").Append(renderCam.farClipPlane.ToString("0"))
                  .Append(" ").Append(renderCam.actualRenderingPath.ToString()).Append(" | ");
            }
            // 阴影状态必须打出来：这个开关直接决定每帧多算 10 遍 shadow pass，
            // 不显示的话，两次采样对不上都不知道是不是它变了。
            sb.Append("阴影 ").Append(cubemapSkipShadowChooser != null && cubemapSkipShadowChooser.val ? "关" : "开");
            // 预算三项**总是**打。只在「预算已应用」时才打的话，默认档（完整）
            // 等于什么都不显示，而那正是「房间场景为什么慢」最需要看的一行：
            //   距（shadowDistance）= shadow map 覆盖半径，房间的墙和家具全在里面
            //   影（shadowResolution）= 一遍 shadow pass 的填充量，Medium 是 High 的 1/4
            //   层（cascades）= 一张 map 拆几份，越多每帧越贵
            // 注意这三项与相机 farClipPlane 完全无关，只跟 QualitySettings 有关。
            if (shadowBudgetApplied)
                sb.Append(QualitySettings.shadowCascades <= 1 ? "/预算省" : "/预算平衡");
            else
                sb.Append("/原值");
            sb.Append(" 层").Append(QualitySettings.shadowCascades);
            sb.Append(" 影").Append((int)QualitySettings.shadowResolution);
            sb.Append(" 距").Append(QualitySettings.shadowDistance.ToString("0"));
            sb.Append(" | ");
            sb.Append("后处理 ").Append(usePostProcessing.val ? "开" : "关").Append(" | ");
            sb.Append("命令缓冲 ").Append(useCommandBuffers.val ? "开" : "关");

            // 「面 6」是 renderFaces 数组长度，两只眼复用同一组 face，极容易被读成
            // 「只渲了 6 遍」。这里改成实际调用 cam.Render() 的遍数。
            int passes;
            if (bFlatRender) passes = streamOn ? 2 : 1;
            else if (streamPlanarSbsChooser != null && streamPlanarSbsChooser.val) passes = streamOn ? 2 : 1;
            else
            {
                // 只有 VR180 下的「上中下」才是 3 面：VR360 要整个水平一圈，跳左右
                // 反而会在画面中间留两道空白（见 RenderCubemap 里的说明）。
                // 上中下两种实现在遍数上都是 3（分段 3 段 / 立方图跳左右各 3 面），
                // 上下只有在分段材质到位时才是 2，否则回落到 5 面立方图。
                //
                // 单面档（STEREO_SINGLE140）以前漏在这里：它走的是分段路径、
                // segCount = 1，每眼只渲 1 遍，但这段代码按「非上中下/非上下
                // 的 180° 就是 5 面」算成 5，于是面板显示「渲 10 遍」，
                // 实际只渲了 2 遍 —— 会把排查方向带偏（以为遍数是瓶颈）。
                // 判据必须和 Preview.cs 里 useSegments 那一段保持一致。
                bool column3 = bStereoRender && b180Degrees && stereoMode == STEREO_COLUMN;
                bool dual2 = bStereoRender && b180Degrees
                             && stereoMode == STEREO_DUAL_120
                             && _segmentsMat != null && _segmentsMat.shader != null;
                bool single1 = bStereoRender && b180Degrees
                               && stereoMode == STEREO_SINGLE140
                               && _segmentsMat != null && _segmentsMat.shader != null
                               && segCount == 1;
                int perEye = column3 ? 3 : (dual2 ? 2 : (single1 ? 1 : (b180Degrees ? 5 : 6)));
                passes = perEye;
                if (bStereoRender && streamOn) passes *= 2;
            }
            sb.Append(" | 渲 ").Append(passes).Append(" 遍");

            // 一帧的两块自有开销。判读方法：
            //   渲 + 推 接近帧时间 → 瓶颈在我们，可以继续砍；
            //   两块加起来只占一小半 → 剩下的是 VaM 自己（物理、主相机、UI），
            //   再怎么优化 cubemap 都是徒劳。
            float frameMs = fps > 0.01f ? 1000f / fps : 0f;
            if (vrCostSamples > 0)
            {
                float avgCost = vrCostMsSum / vrCostSamples;
                sb.Append(" | 渲 ").Append(avgCost.ToString("F1")).Append("ms");
                if (frameMs > 0f)
                    sb.Append(" 占 ").Append((avgCost / frameMs * 100f).ToString("F0")).Append("%");
                sb.Append(" 峰 ").Append(vrCostMsMax.ToString("F1"));
            }
            if (pushCostSamples > 0)
            {
                float avgPush = pushCostMsSum / pushCostSamples;
                sb.Append(" | 推 ").Append(avgPush.ToString("F1")).Append("ms");
                if (frameMs > 0f)
                    sb.Append(" 占 ").Append((avgPush / frameMs * 100f).ToString("F0")).Append("%");
                sb.Append(" 峰 ").Append(pushCostMsMax.ToString("F1"));
            }

            // 音轨状态：只在这一次真的开了音轨时打，免得没录时行尾挂一串 0 干扰阅读。
            if (audioCapturing || audioFileOpen || audioBytesSent > 0)
            {
                int abps = audioSampleRate * audioChannels * 2;
                double asec = abps > 0 ? (double)audioBytesSent / abps : 0.0;
                sb.Append(" | 音 ").Append(asec.ToString("F1")).Append("s");
                sb.Append(" ok").Append(audioOkFrames).Append("/补:").Append(audioShortFrames);
                if (audioFailFrames > 0) sb.Append("/x:").Append(audioFailFrames);
            }

            return sb.ToString();
        }

        void UpdatePerfInfo()
        {
            if (perfInfo == null)
                return;

            if (!bRendering)
            {
                if (!perfIdleShown)
                {
                    // Keep the last measured numbers on screen after a render ends - that is
                    // the value worth reading, and it would be lost if the panel went blank.
                    perfInfo.val = perfLastText != null ? perfLastText + "\n<i>上次渲染（已结束）</i>"
                        : "<b>性能</b>\n开始渲染或截图后显示";
                    perfIdleShown = true;
                }
                return;
            }
            perfIdleShown = false;

            double now = Time.realtimeSinceStartup;
            if (perfWindowStart <= 0.0)
                perfWindowStart = now;

            if (now - perfLastUiUpdate < 0.5)
                return;
            perfLastUiUpdate = now;

            FlushPerfWindow();
        }

        // Turns whatever has accumulated since the last flush into one averaged sample. Used by
        // the on-screen panel and by the log file, so both always describe the same window.
        void FlushPerfWindow()
        {
            int frames = perfAccFrames;
            if (frames <= 0)
                return;

            long encodeTicks = Interlocked.Exchange(ref perfAccEncodeTicks, 0);
            int encodes = Interlocked.Exchange(ref perfAccEncodeCount, 0);

            double avgFrame = perfAccFrameMs / frames;
            double avgSubmit = perfAccSubmitMs / frames;
            double avgReadback = perfAccReadbackMs / frames;
            double avgRbWait = perfAccRbWaitMs / frames;
            double avgRbCopy = perfAccRbCopyMs / frames;
            double avgWait = perfAccBufferWaitMs / frames;

            perfAccFrameMs = 0.0;
            perfAccSubmitMs = 0.0;
            perfAccReadbackMs = 0.0;
            perfAccRbWaitMs = 0.0;
            perfAccRbCopyMs = 0.0;
            perfAccBufferWaitMs = 0.0;
            perfAccFrames = 0;
            perfWindowStart = Time.realtimeSinceStartup;

            double fpm = avgFrame > 0.0 ? 60000.0 / avgFrame : 0.0;

            // Whatever is left over happens outside this method: VaM's own animation/physics
            // simulation, the main camera render and the UI, all between two OnPreRender calls.
            double avgOther = avgFrame - avgSubmit - avgReadback - avgWait;
            if (avgOther < 0.0)
                avgOther = 0.0;

            double totalEncodeMs = encodeTicks / 10000.0; // DateTime ticks are 100 ns
            double encPerFrame = totalEncodeMs / frames;
            double encEach = encodes > 0 ? totalEncodeMs / encodes : 0.0;

            string text = "<b>性能</b> " + avgFrame.ToString("0.0") + " 毫秒/帧（" + fpm.ToString("0") + " 帧/分）\n";
            text += PerfStat("提交", avgSubmit, avgFrame) + "   " + PerfStat("回读", avgReadback, avgFrame) + "\n";
            text += PerfStat("其他", avgOther, avgFrame) + "   " + PerfStat("等缓冲", avgWait, avgFrame) + "\n";
            text += "回读等待 " + avgRbWait.ToString("0.0") + "   回读拷贝 " + avgRbCopy.ToString("0.0");

            if (encodes > 0)
                text += "   编码 " + encPerFrame.ToString("0.0");

            perfInfo.val = text;
            perfLastText = text;
        }

        string PerfStat(string label, double value, double total)
        {
            int percent = total > 0.0 ? (int)Math.Round(value / total * 100.0) : 0;
            return label + " " + value.ToString("0.0") + "ms (" + percent + "%)";
        }
    }
}
