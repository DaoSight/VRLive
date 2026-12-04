// VRLive —— 推流与存储的状态机：开流、停流、码率、地址、阴影预算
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

        // ===================== 自动码率 =====================
        // 码率不该按「感觉」定，而是 码率 = 整幅像素 × 输出帧率 × bpp × 画质档位。
        //
        // 标定点不是从教科书抄的，是从自己录出来的文件反推的：
        //   2026-11-20 17:23（3840x1920，设定 100Mbps）→ 2425 帧 454.70MB
        //   = 1.57 Mbit/帧 ÷ 7.37 Mpix = 0.213 bpp
        //   2026-11-20 17:07（7680x3840，设定 400Mbps）→ 772 帧 484.56MB
        //   = 5.26 Mbit/帧 ÷ 29.49 Mpix = 0.178 bpp
        // 两段都是「效果非常好」的那几段，且高分辨率那一档的 bpp 天然更低 ——
        // 所以取 3840x1920 为 0.220（略高于实测的 0.213，保证默认档不弱于这两段），
        // 指数 0.2 拟合（8K 落回 0.167，也在实测 0.178 附近）。指数 0.2 的含义：
        // 分辨率翻 4 倍，每帧需要的字节只涨 3 倍。
        //
        // 注意 bpp 是「每帧」的量，乘上的是输出帧率（播放帧率），不是渲染帧率。
        //
        // 但这个「每帧」只在**按 QP 编码**时才是守恒的（存文件那条路）：渲染掉到
        // 18fps 而标称 60fps 时，帧少了，每帧还是那么多比特 → 文件变小、单帧画质不变。
        //
        // **推流走 CBR，这条不成立**：CBR 按「每秒多少比特」花，帧少了编码器会把
        // 省下的额度压进剩下的帧（降 QP），总码率照样贴着目标走，变的是单帧画质。
        // 所以判「额度用掉几成」只能拿墙钟码率比目标，不能拿每帧字节比每帧额度 ——
        // 拿每帧算会在掉帧时反过来报「超出设定」，见 ReportActualBitrate。
        const float BITRATE_BPP_AT_REF = 0.220f;
        const float BITRATE_BPP_EXPONENT = 0.2f;
        const float BITRATE_REF_MEGAPIX = 3840f * 1920f / 1000000f;   // 7.3728
        // 画质档位倍率，与 STREAM_QUALITY_NAMES 逐项对应。
        static readonly float[] STREAM_QUALITY_SCALE = new float[] { 1.0f, 0.72f, 1.45f };
        private static readonly List<string> STREAM_QUALITY_NAMES = new List<string>() {
            "均衡（推荐）",
            "省空间（约 -28%）",
            "画质优先（约 +45%）"
        };
        // H.264 同画质大约要多给 50% 比特；它还有个 4096 宽的上限，实际很少用到。
        const float BITRATE_H264_PENALTY = 1.5f;
        // 滑块量程 10~400，自动值必须落在里面，否则 JSONStorableFloat 会夹。
        const int BITRATE_MIN_MBPS = 10;
        const int BITRATE_MAX_MBPS = 400;
        // 两条输出路线各有一个「正确帧率」，换路线时自动拨过去：
        //   存文件 60 —— 走 Time.captureFramerate（timeline 按 VaM 设置的帧率推
        //     动画），出 60 才是一帧动画对一帧视频，播放速度与真实时间一致；
        //   推流 36 —— 受 GPU 和网络双重限制，36 是实测甜点（P4 预设 enc 10ms）。
        const int STREAM_FPS_STREAM = 36;
        const int STREAM_FPS_FILE = 60;
        // 每眼边长的「起步值」，同样按路线分：
        //   存文件 3840 —— 体积由 QP 决定，不看码率额度，能给的像素就给满
        //     （SBS 7680x3840，还在 NVENC 单幅 8192 宽的上限内）；
        //   推流 2560 —— SBS 5120x2560。原先是 1920（3840x1920），2026-12-03 抬到
        //     2560：1920 在头显里偏软，2560 是「细节看得出、36fps 还撑得住」的那档。
        //     代价是自动码率从约 58 Mbps 涨到约 93 Mbps（均衡档），Wi-Fi 得够。
        const int STREAM_EYE_STREAM = 2560;
        const int STREAM_EYE_FILE = 3840;
        // 推流地址的路径固定带 vr180：Pico 的播放器按 URL 里的字样决定投影，
        // live.m3u8 会被当成普通平面视频（详见 2026-11-19 的排查结论）。
        const string STREAM_URL_PATH = "tst_hevc_hls/vr180.m3u8";
        // 原生层默认监听端口（VRLiveNative.cpp 的 HTTP_PORT）。控制通道占 8899，别撞。
        const int DEFAULT_HTTP_PORT = 8898;
        const int CONTROL_PORT = 8899;

        // ffmpeg muxing. VaM's sandbox bans System.IO, so we cannot pipe frames into ffmpeg's
        // stdin (that needs a Stream). System.Diagnostics is not on the blacklist, so we can at
        // least launch ffmpeg on the finished sequence and write a double-clickable .bat.
        JSONStorableBool autoMuxToggle;
        JSONStorableString ffmpegPathStorable;
        JSONStorableStringChooser muxCodecChooser;
        JSONStorableFloat muxCrfSlider;
        int muxCodecIdx;

        public static readonly List<string> MUX_CODEC_NAMES = new List<string>() {
            "H.264 (libx264)",
            "H.265 (libx265)",
            "H.264 (NVENC)",
            "H.265 (NVENC)"
        };

        // 码流去处由 streamTargetChooser 决定（推流 / 存文件），实际开关是 streamHttp。
        // 存文件时写到 <VaM>/Saves/VrLive/日期_时分秒.h265。
        JSONStorableBool streamH264Chooser;     // 勾 = H.264（兼容优先），不勾 = HEVC（界面上已隐藏）

        // 平面 SBS：跳过 cubemap 和 cubemap→equirect 重投影，相机直接透视渲染
        // 进左右眼两张 RT。每帧从 5 面×2 眼（10 遍）降到 2 遍，而且像素一进一出
        // 不重采样。代价是头显里不能转头 —— 像一块固定的 3D 大屏。
        JSONStorableBool    streamPlanarSbsChooser;
        JSONStorableFloat   streamPlanarFovChooser;

        JSONStorableFloat streamEyeSizeChooser, streamMbpsChooser, streamFpsChooser;
        // 开流期间要置灰的三个滑块。这三个值在 START 那一刻就写进了编码会话
        // （分辨率进 nvEncInitializeEncoder 的缓冲、帧率进 SPS、码率进 RC 配置），
        // 开流后改滑块**不会改正在跑的那条流**：
        //   · 帧率是唯一会真出事的 —— C# 的 RenderGateOpen() 读滑块现值，立刻按新值
        //     放行，而原生 nextFeedSec 还按 START 快照收，差额被静默丢掉（实测一轮
        //     丢 26%），屏幕上是「相机生成 45 / 码流推送 35」。
        //   · 分辨率、码率改了则完全不生效，只是让面板显示与新流对不上。
        // 两种都不是用户想要的结果，所以开流期间直接置灰（LockStreamSetup）。
        UIDynamicSlider streamEyeSizeUi, streamFpsUi, streamMbpsUi;
        // 码率自动：按「合成后的整幅尺寸 × 输出帧率」算，不用每次猜。
        JSONStorableBool streamAutoBitrateChooser;
        JSONStorableStringChooser streamQualityChooser;
        // 存文件专用：恒定 QP 的档位。推流不读这个（那条路必须 CBR）。
        JSONStorableFloat fileQpChooser;
        // 录制时长上限（秒）。到点自动停。参考 VRenderer 的 "Seconds To Record"。
        // 最小值 1、初始最大值 600、默认 300；当前值超过最大值就把范围抬上去，
        // 不设天花板。只对存文件生效 —— 推流是实时的，没有「长度」这回事。
        JSONStorableFloat   recordSecondsChooser;
        UIDynamicSlider     recordSecondsUi;
        JSONStorableString bitrateInfo;      // 面板上那一行：算出来是多少、按什么算的
        // 这个信息框的行数不是常数：推流/存文件各一套文案，再加「上一次录完
        // 的实测」那半句，同一个面板宽度下会在 2~5 行之间折。写死高度就会
        // 压住下面的 timeline 状态栏（已实测到过），所以按估算行数给它高度。
        UIDynamicTextInfo bitrateInfoUi;
        string lastBitrateNote;              // 上一次录完的实测码率，附在 bitrateInfo 第二行
        JSONStorableFloat angResChooser;    // 相机角分辨率（px/度）：所有源 RT 的宽高 = FOV × 它
        JSONStorableString streamStat;

        // 2026-11-20 UI 评审后的新界面构件
        UIDynamicButton streamToggleButton;          // 开/停合成一个按钮，文字随状态变

        // 开始/停止的「忙锁」。
        //
        // 一次开始要动原生层（PTR 建设备 → START 建会话 → SHAREPREP 装 hook
        // → SRC 注册纹理），中间任何一步慢下来都是几秒。这几秒里再点一次，
        // 就是两条流程在同一个 TCP 通道和同一个原生会话上交错：回包错位、
        // 编码器会话泄漏。2026-11-21 04:30 那次就是这么坏的 —— 第一次卡在
        // PTR，第二次按下去原生 rc=0 真起来了，托管侧却读到上一条的回包，
        // 报"启动失败"撒手不管，留下一个占着 7680x3840 缓冲的僵尸会话。
        //
        // 所以：操作期间按钮置灰，结束后再冷却一小段时间 —— 因为操作是同步
        // 阻塞的，期间按下的那一下会在本帧结束后才被 EventSystem 派发出来，
        // 立刻恢复可点等于放它进来再来一遍。
        bool streamBusy;
        string streamBusyLabel;
        float streamBusyUntil;                       // Time.realtimeSinceStartup 截止点
        const float STREAM_UI_COOLDOWN = 0.6f;
        JSONStorableString streamStatLine2;          // 第二行：推流地址或存储目录
        JSONStorableStringChooser streamTargetChooser;  // 推流 / 存储 二选一
        bool streamHttp = true;                      // 实际生效的输出方式，由 chooser 驱动
        // 直播服务器地址，格式「IP:端口」。原生层的 HTTP 服务绑 INADDR_ANY，
        // 所以端口可以随便换（换机器时 8898 被别的程序占了就改这里）；
        // IP 只是给播放器用的地址，必须是本机能被头显访问到的那个网卡地址。
        JSONStorableString streamHostChooser;
        float hostErrorUntil;    // 错误提示的保留截止时间（Time.unscaledTime）
        string cachedLanIp;
        bool planarWasOnBeforeStream;                // 开流前的「预览模式」勾选状态，停流时还原

        int streamTraceN;

        void StreamProbe()
        {
            if (equirectL == null)
            {
                SilentErr("VRLive: 预览纹理还没创建 —— 先打开「渲染总开关」让画面出来再点。");
                nativeInfo.val = "<color=orange>" + T("纹理探测：预览未启动") + "</color>";
                return;
            }

            try
            {
                long raw = equirectL.GetNativeTexturePtr().ToInt64();
                NativeCommand("PTR " + raw.ToString("X"), 8);

                string resp = NativeCommand("PROBE " + raw.ToString("X"), 2);
                string ok = FindLine(resp, "PROBEOK ");
                if (ok == null)
                {
                    string err = FindLine(resp, "ERR ");
                    SilentErr("VRLive: 纹理探测失败 - "
                        + (err != null ? err : resp.Replace("\n", " | ")));
                    nativeInfo.val = "<color=red>" + T("纹理探测失败") + "</color>";
                    return;
                }

                SilentLog("VRLive: 纹理探测 " + ok);
                nativeInfo.val = "<color=#7CFC00>" + T("纹理有内容") + "</color>  " + ok;
            }
            catch (Exception e)
            {
                SilentErr("VRLive: 纹理探测异常 - " + e.Message);
                nativeInfo.val = "<color=red>" + T("纹理探测异常") + "</color>";
            }
        }

        void StreamFeedTest()
        {
            if (equirectL == null)
            {
                SilentErr("VRLive: 预览纹理还没创建 —— 先打开「渲染总开关」让画面出来再点。");
                nativeInfo.val = "<color=orange>" + T("喂纹理：预览未启动") + "</color>";
                return;
            }

            int w = equirectL.width;
            int h = equirectL.height;
            long raw = equirectL.GetNativeTexturePtr().ToInt64();

            try
            {
                NativeCommand("PTR " + raw.ToString("X"), 8);

                string st = NativeCommand("START " + w + " " + h + " 60", 2);
                if (FindLine(st, "STARTOK ") == null)
                {
                    string err = FindLine(st, "ERR ");
                    SilentErr("VRLive: START 失败 - "
                        + (err != null ? err : st.Replace("\n", " | ")));
                    nativeInfo.val = "<color=red>" + T("START 失败") + "</color>";
                    return;
                }

                nativeInfo.val = T("喂纹理中…");

                int okFrames = 0;
                long totalBytes = 0;
                float encSum = 0f, copySum = 0f;
                string fail = null;

                for (int i = 0; i < 60; i++)
                {
                    string fr = NativeCommand("SEND " + raw.ToString("X"), 2);
                    string ok = FindLine(fr, "FRAMED ");
                    if (ok == null)
                    {
                        string err = FindLine(fr, "ERR ");
                        fail = err != null ? err : fr.Replace("\n", " | ");
                        break;
                    }
                    okFrames++;

                    string[] parts = ok.Split(' ');
                    int b;
                    if (parts.Length >= 1 && int.TryParse(parts[0], out b)) totalBytes += b;
                    float f;
                    if (parts.Length >= 2 && float.TryParse(parts[1], out f)) encSum += f;
                    if (parts.Length >= 3 && float.TryParse(parts[2], out f)) copySum += f;
                }

                string stop = NativeCommand("STOP", 2);
                string stopInfo = FindLine(stop, "STOPOK ");
                if (stopInfo != null)
                    SilentLog("VRLive: 喂纹理收尾 " + stopInfo);

                if (fail != null)
                {
                    SilentErr("VRLive: 喂纹理第 " + okFrames + " 帧失败 - " + fail);
                    nativeInfo.val = "<color=red>" + T("喂纹理失败") + "</color>  " + fail;
                    return;
                }

                string summary = okFrames + " 帧  " + (totalBytes / 1048576f).ToString("F2") + " MB"
                    + "  编码 " + (encSum / okFrames).ToString("F1") + " ms"
                    + "  复制 " + (copySum / okFrames).ToString("F1") + " ms";
                SilentLog("VRLive: 喂纹理 OK " + w + "x" + h + "  " + summary
                    + "  -> VaM 根目录 VRLive_stream.h265");
                nativeInfo.val = "<color=#7CFC00>" + T("喂纹理 OK") + "</color>  " + summary;
            }
            catch (Exception e)
            {
                SilentErr("VRLive: 喂纹理异常 - " + e.GetType().ToString() + " " + e.Message);
                nativeInfo.val = "<color=red>" + T("喂纹理异常") + "</color>";
                try { NativeCommand("STOP", 2); }
                catch (Exception) { }
            }
        }

        void StreamUpdateStat()
        {
            if (streamStat == null) return;

            // 桌面 HUD：问一次原生吞吐，再按最新数字重排两行文字。放在这个
            // 每秒一次的节流里，不额外占帧时间。
            PollStreamStat();
            UpdateHudText();

            int target = streamFpsChooser != null ? (int)streamFpsChooser.val : 0;
            // 实测/目标两个数并排放：只显示实测的时候，看不出「是闸门压到 30」
            // 还是「机器只跑得到 30」，两种情况的处置完全不一样。
            string fpsTxt = streamOutFps.ToString("F1");
            if (target > 0)
            {
                fpsTxt += "/" + target;
                if (streamOn && streamFed > 60 && streamOutFps < target * 0.9f)
                    fpsTxt = "<color=#FFB300>" + fpsTxt + "</color>";
            }
            streamStat.val = (streamOn
                    ? "<color=#7CFC00>" + T("相机运行中") + "</color>"
                    : "<color=grey>" + T("已停止") + "</color>")
                + "  " + (streamEyeSize * 2) + "x" + streamEyeSize
                + "  " + fpsTxt + " fps"
                + "  " + T("送 ") + streamFed;

            // 第二行：去处的实时状态。推流显示地址，存储显示完整目录（含 Saves/VrLive）。
            // 推流/存储的选择本身在 streamTargetChooser 里，这里只负责显示。
            // 错误信息有 8 秒保留期：否则下面这一刷新就把红字冲掉了。
            if (streamStatLine2 == null) return;
            if (Time.unscaledTime >= hostErrorUntil)
            {
                if (streamHttp)
                {
                    string extra = streamOn ? "  <color=#7CFC00>" + T("在线") + "</color>" : "";
                    streamStatLine2.val = "<color=#8AB4F8>http://" + GetLiveHost() + "/" + STREAM_URL_PATH + "</color>" + extra;
                }
                else
                {
                    string extra = streamOn ? "  <color=#7CFC00>" + T("写入中") + "</color>" : "";
                    streamStatLine2.val = "<color=#8AB4F8>" + GetVAMPath() + "/Saves/VrLive</color>" + extra;
                }
            }

            UpdateStreamButton();
        }

        // 开/停合成一个按钮，文字跟着状态走。
        void ToggleStreamFromUi()
        {
            if (streamOn) StreamStop();
            else StreamStart();
        }

        bool BeginStreamBusy(string label)
        {
            if (streamBusy)
            {
                SilentLog("VRLive: 上一次开始/停止还没收尾，忽略这次「" + label + "」");
                return false;
            }
            streamBusy = true;
            streamBusyLabel = label;
            UpdateStreamButton();
            return true;
        }

        void EndStreamBusy()
        {
            streamBusy = false;
            streamBusyLabel = null;
            streamBusyUntil = Time.realtimeSinceStartup + STREAM_UI_COOLDOWN;
            UpdateStreamButton();
        }

        // 把原生的流状态和文本通道都收干净，给下一次尝试一个干净起点。
        //
        // 任何「START 的回包不可信」的分支都要走这里：先断开（丢掉可能错位
        // 的那条连接），再在新连接上补一条 STOP。原生没开流时 STOP 只会回
        // 一句 ERR，无害；真开起来了而这边只管撒手，那就是设备 + 两块 8K
        // 缓冲一直占着，GPU 那边会一路报错到驱动重置。
        // 开始/停止前把通道和原生流状态归零。见 StreamStartCore 里的调用点。
        void NativePreflight()
        {
            NativeDisconnect();
            string r;
            try { r = NativeCommand("STOP", 4); }
            catch (Exception e) { r = "(异常 " + e.Message + ")"; }
            EmitPerfLine("开流 | 复位 <<" + r.Replace("\n", " | ") + ">>");
        }

        void NativeRecover(string why)
        {
            SilentErr("VRLive: 相机通道复位（" + why + "）");
            NativeDisconnect();
            try { NativeCommand("STOP", 4); } catch (Exception) { }
        }

        // 当前该显示/复制的那串地址。不推流时给的是目录，不带文件名。
        string CurrentStreamTarget()
        {
            return streamHttp
                ? "http://" + GetLiveHost() + "/" + STREAM_URL_PATH
                : GetVAMPath() + "/Saves/VrLive";
        }

        void StreamAbort(string why)
        {
            streamOn = false;
            FrameDisconnect();
            // 中途失败也要把音轨收干净，否则 AudioRenderer 一直停在静音状态，
            // 用户会以为游戏没声音了。
            EndAudioCapture();
            // 同上：先把 external texture 拆掉，再让原生释放底层
            for (int i = 0; i < 2; i++)
            {
                if (feedTex[i] != null)
                {
                    Destroy(feedTex[i]);
                    feedTex[i] = null;
                }
            }
            try { NativeCommand("STOP", 2); }
            catch (Exception) { }
            StreamUpdateStat();
            if (nativeInfo != null)
                nativeInfo.val = "<color=red>" + T("相机中断") + "</color>  " + why;
        }

        // ---- 冻结排查用埋点：只写前 12 帧 ----
        // 走 Unity 日志而不是 System.IO（VaM 插件沙箱禁用 System.IO，
        // 一旦引用就整个脚本编译失败、界面都不出来）。
        void StreamTrace(string s)
        {
            try { SilentLog("[VT] " + s); }
            catch (Exception) { }
        }

        // 左右眼并排拼成一张，同时上下翻转。
        //
        // 翻转是必须的：Unity 在 D3D 上渲染出来的纹理行序和编码器/播放器
        // 约定的行序相反，不翻就是全景倒过来（2026-11-17 14:00 实测）。
        // 这里用 GL.LoadPixelMatrix + DrawTexture 完成，全部走 Unity 的
        // 渲染线程，不碰原生层。
        void StreamComposeSbs()
        {
            if (equirectSbs == null || equirectL == null || equirectR == null)
                return;

            int w = equirectSbs.width;
            int h = equirectSbs.height;
            int half = w / 2;

            // sourceRect 的高度取负 = 竖直翻源图
            bool flipV = streamFlipChooser != null ? streamFlipChooser.val : streamFlipV;
            Rect src = flipV ? new Rect(0, 1, 1, -1) : new Rect(0, 0, 1, 1);

            bool tr = streamTraceN < 12;
            if (tr) StreamTrace("  compose#" + streamTraceN + " a.enter");

            RenderTexture prev = RenderTexture.active;
            Graphics.SetRenderTarget(equirectSbs);
            if (tr) StreamTrace("  compose#" + streamTraceN + " b.setRT");

            GL.PushMatrix();
            GL.LoadPixelMatrix(0, w, h, 0);   // 左上角原点
            if (tr) StreamTrace("  compose#" + streamTraceN + " c.matrix");

            Graphics.DrawTexture(new Rect(0, 0, half, h), equirectL, src, 0, 0, 0, 0);
            if (tr) StreamTrace("  compose#" + streamTraceN + " d.drawL");

            Graphics.DrawTexture(new Rect(half, 0, half, h), equirectR, src, 0, 0, 0, 0);
            if (tr) StreamTrace("  compose#" + streamTraceN + " e.drawR");

            GL.PopMatrix();
            Graphics.SetRenderTarget(prev);
            if (tr) StreamTrace("  compose#" + streamTraceN + " f.done");
        }

        void StreamPushFrame()
        {
            if (!streamOn || equirectSbs == null)
                return;

            bool tr = streamTraceN < 12;
            if (tr) StreamTrace("push#" + streamTraceN + " 1.begin");

            StreamComposeSbs();

            // 开发期实验：静态场景时间累积降噪。DEBUG_LOG = false 时第一行
            // 就返回，一次 D3D 调用都不会多。见 VRLive.Denoise.cs。
            DnUpdate();

            // 双眼 SBS 截图：必须在 DnUpdate 之后 —— 此时 equirectSbs 才定稿。
            // 内部只有 shotPending 为真时才干活，平时是一次 bool 判断。
            // 见 VRLive.Shot.cs。
            ShotTick();

            int s = feedSlot;
            feedSlot = s ^ 1;
            if (feedTex[s] == null || feedPtr[s] == 0)
                return;

            // 存文件 = 逐帧录制。推流必须实时，仍走 FEED（只写不读）。
            //
            // 实测：编码器跟不上的时候（8K 高码率、或叠加了任何逐帧后处理），
            // 异步喂帧 820 帧里丢了 769 帧，成片只剩 49 帧 / 0.8 秒，音频却有
            // 13.7 秒 —— 音画长度差十几倍。所以存文件必须保证一帧不丢。
            //
            // 但「不丢」不等于「串行」。2026-12-04 改成两格流水线：
            //   ① 覆盖这一格之前，先问原生「这一格空了没」（FEEDW）。
            //      两格交替，多数时候问的这一刻另一格正在编，所以立刻返回；
            //      只有编码比渲染慢、轮到覆盖还在读的那一格时才真的等。
            //   ② CopyTexture 把双眼 SBS 搬进这一格。
            //   ③ FEEDS 投递，**立刻返回**，不再等编完。
            // 于是「编第 N 帧」和「渲第 N+1 帧」并行。上一版是投完就等，
            // 主线程等的时候本帧渲染命令还没提交，3D 引擎整段空转 ——
            // 实测 8K 存文件 enc 35.3 ms / 18.0 fps，55.5 ms 里有 35 ms
            // GPU 的 3D 部分是闲的（面板上「推」的耗时几乎等于帧时间）。
            bool syncFeed = !streamHttp;
            if (tr) StreamTrace("push#" + streamTraceN + (syncFeed ? " 2.feedw" : " 2.copy"));
            try
            {
                if (syncFeed) NativeCommand("FEEDW " + s, 1, true);
            }
            catch (Exception e)
            {
                SilentErr("VRLive: 相机中断（等编码缓冲）- " + e.Message);
                StreamAbort(T("喂帧通道异常"));
                return;
            }

            try
            {
                Graphics.CopyTexture(equirectSbs, feedTex[s]);
                // 把命令推给驱动，给编码线程留一个执行窗口。只提交不等待，
                // 不会卡帧。
                GL.Flush();
                if (tr) StreamTrace("push#" + streamTraceN + " 3.copied slot=" + s);
            }
            catch (Exception e)
            {
                SilentErr("VRLive: CopyTexture 失败 - " + e.Message);
                StreamAbort(T("CopyTexture 失败"));
                return;
            }

            if (tr) StreamTrace("push#" + streamTraceN + (syncFeed ? " 4.feeds" : " 4.feed"));
            try
            {
                // atMostOnce：FEEDS 重发一次就是同一帧投两次 —— 成片里多一帧，
                // 音频比画面短 1/60 秒。宁可报错让 StreamAbort 收尾。
                if (syncFeed) NativeCommand("FEEDS " + feedPtr[s].ToString("X"), 1, true);
                else NativeSend("FEED " + feedPtr[s].ToString("X"));
                if (tr) StreamTrace("push#" + streamTraceN + " 5.sent");
            }
            catch (Exception e)
            {
                SilentErr("VRLive: 相机中断（喂帧通道）- " + e.Message);
                StreamAbort(T("喂帧通道异常"));
                return;
            }

            streamTraceN++;
            streamFed++;

            streamFpsFrames++;
            streamFpsTimer += Time.unscaledDeltaTime;
            if (streamFpsTimer >= 1f)
            {
                streamOutFps = streamFpsFrames / streamFpsTimer;
                streamFpsTimer = 0f;
                streamFpsFrames = 0;

                StreamUpdateStat();
            }
        }

        // 当前值超过最大值就把范围抬上去，不设上限。
        //
        // 两处都要改：JSONStorableFloat.max 是数据侧的边界，
        // UIDynamicSlider.slider.maxValue 是 UGUI Slider 自己缓存的一份，不跟着走。
        // 只改前者，滑块会停在旧的位置上，拖不出来。
        void GrowRecordSecondsMax(float v)
        {
            if (recordSecondsChooser == null) return;
            float need = Mathf.Ceil(v);
            if (need <= recordSecondsChooser.max) return;
            recordSecondsChooser.max = need;
            if (recordSecondsUi != null && recordSecondsUi.slider != null)
                recordSecondsUi.slider.maxValue = need;
            SilentLog("VRLive: 录制时长上限 -> " + need);
        }

        // 到点自动停。
        //
        // 判据只看 streamFed：存文件走 FEEDS 同步喂帧，fed 与 encoded 一一对应，
        // 所以 fed / fps 就是成片时长。推流的 fed 含被覆盖的帧，不适用，也不该停。
        void StreamDurationTick()
        {
            if (!streamOn || streamHttp) return;
            if (recordSecondsChooser == null) return;

            int fps = Mathf.Max(1, activeStreamFps);
            long limit = (long)Mathf.Round(recordSecondsChooser.val * fps);
            if (limit < 1 || streamFed < limit) return;

            EmitPerfLine("录制时长 | 到点自动停：" + streamFed + " 帧 / " + fps
                + " fps = " + (streamFed / (float)fps).ToString("F1") + " 秒");
            StreamStop();
        }

        // 所有入口（面板按钮 / F12 热键 / VaM 触发器）都从这里进，忙锁只有一处。
        void StreamStart()
        {
            if (!BeginStreamBusy(T("▶ 启动中…"))) return;
            try { StreamStartCore(); }
            catch (Exception e)
            {
                // StreamStartCore 里层已经兜了一圈，能漏到这里的只剩开流前半段
                // （重建预览、取 chooser）—— 那时 streamOn 可能已经是 true，
                // 但原生会话根本不存在。按下失败处理，别留个「在跑」的假状态。
                streamOn = false;
                SilentErr("VRLive: 相机启动异常 - " + e.Message);

                // 连 127.0.0.1:8899 被拒，说明原生层根本不在进程里，跟相机参数无关。
                // 这条以前只发 SilentErr，而 DEBUG_LOG=false 时那是空函数；NativeLog
                // 同样走不通（它本身要过原生）。结果是按钮按下去界面毫无反应、日志
                // 一行没有，看着像插件坏了 —— 所以这里必须吵出来。
                if (e is System.Net.Sockets.SocketException)
                {
                    nativeInfo.val = "<color=red>" + T("连不上原生层（8899）——多半是 VRLiveNative.dll 没加载") + "</color>";
                    HostError(T("连不上原生层（127.0.0.1:8899）。查 <VaM>\\VRLive_bootstrap.log 里的 exists= 那行，是 False 就是 dll 没放对位置。"));
                }
                else
                {
                    nativeInfo.val = "<color=red>" + T("相机启动异常") + "</color>  " + e.Message;
                    HostError(T("相机启动异常：") + e.Message);
                }
            }
            finally { EndStreamBusy(); }
        }

        void StreamStartCore()
        {
            if (streamOn)
            {
                SilentLog("VRLive: 相机已经开着");
                return;
            }
            if (!bStereoRender)
            {
                SilentErr("VRLive: 相机需要立体渲染（单眼模式没有左右视角）。");
                nativeInfo.val = "<color=red>" + T("相机需要立体渲染") + "</color>";
                return;
            }

            // 存文件走 FEEDS，而 FEEDS 是 api 108 才有的命令。版本不符时原生把它
            // 当未知命令回 ERR —— 不抛异常、HUD 的送帧数照涨，只是一帧都编不进去，
            // 录完是个空文件。这种静默失败必须在开流前拦住，不能靠用户回头猜。
            // 2026-12-03 起按钮本身就会被 HealthBlocksStart 锁掉，这里只是兜底：
            // 热键、脚本调用、或探测结果刚好在这一帧翻成 stale 时，仍然进得来。
            if (!streamHttp && healthProbed && natState == NAT_STALE)
            {
                HostError(NativeVerHint());
                return;
            }

            streamEyeSize = ((int)streamEyeSizeChooser.val) & ~1;
            // 码率不能在这里定：它要等 ResolveStreamFps() 给出这一轮真正的
            // 输出帧率，见下面 START 之前那一句。

            streamOn = true;
            streamFed = 0;
            // 相机确认要开了才动全局画质设置；上面那些 return 一条都没改过东西。
            ApplyShadowBudget();
            streamDrop = 0;
            streamFpsFrames = 0;
            streamFpsTimer = 0f;
            streamOutFps = 0f;
            // HUD 的秒差基准归零：上一轮残留的字节数会让第一次采样算出个假数。
            hudStatBase = false;
            hudStatHttpBytes = 0;
            hudStatFileBytes = 0;
            hudStatSampleTime = Time.unscaledTime;
            hudRealMbps = -1f;
            // 编码帧数同理：原生的 g_st.frames 每次 START 从 0 起，这边基准也得跟着归零，
            // 否则第一次差分拿到的是「上一轮的余数」，会先显示一秒假数字。
            hudStatEncFrames = 0;
            hudEncFps = -1f;
            // 立刻把 HUD 打出来，别等第一次每秒刷新：开流那一下必须能看到
            // 「相机确实起来了」，晚一秒的反馈在手感上完全是两回事。
            UpdateHudText();
            // 闸门累加器归零：上一轮残留的半格不该算进这一轮
            gateAcc = 0.0;
            // 别把开流之前渲好的那帧当第一帧推出去
            frameReadyForEncode = false;
            // 纹理指针要重新取：上一轮的已经随纹理销毁失效了
            feedPtr[0] = 0;
            feedPtr[1] = 0;

            // 埋点复位：每次开流重新计数，冻结时只看最后一次
            streamTraceN = 0;

            // 尺寸变了，RT 必须按相机尺寸重建
            if (renderCamParentObj != null)
            {
                EndVRPreview();
                BeginVRPreview();
            }

            if (equirectL == null || equirectR == null)
            {
                streamOn = false;
                SilentErr("VRLive: 相机纹理没建起来 —— 先打开「渲染总开关」。");
                nativeInfo.val = "<color=red>" + T("相机：先开渲染总开关") + "</color>";
                return;
            }

            // 相机用的 SBS 纹理：宽 = 每眼 ×2。Unity 的 RT 是懒创建的，必须显式
            // Create()，否则 GetNativeTexturePtr() 返回 0（2026-11-17 14:45 踩过）。
            {
                int sbsW = streamEyeSize * 2;
                if (equirectSbs == null || equirectSbs.width != sbsW || equirectSbs.height != streamEyeSize)
                {
                    if (equirectSbs != null)
                    {
                        DestroyRT(equirectSbs);
                    }
                    equirectSbs = GetRenderTexture(sbsW, streamEyeSize, 1, false);
                    if (equirectSbs != null) equirectSbs.Create();
                }

                if (equirectSbs == null || equirectSbs.GetNativeTexturePtr().ToInt64() == 0)
                {
                    streamOn = false;
                    SilentErr("VRLive: 相机 SBS 纹理创建失败。");
                    nativeInfo.val = "<color=red>" + T("相机：SBS 纹理创建失败") + "</color>";
                    return;
                }
            }

            // 开始前先把通道和原生流状态归零。
            //
            // 停止流程里只要有一行回包没被读走（历史上有 AUDIOCLOSE 的 AUDIOCOK），
            // 或者上一次启动半路失败留了个原生会话，这一次的 PTR/START 就会读到
            // 别人的回包：轻则「第一次按开始什么也没发生」，重则报回包错位、原生
            // 那边吊着一个没人喂帧的会话把 GPU 拖垮。
            //
            // 断一次连接把这些全部作废 —— 新连接上除了我们此刻发的命令不会有第二样
            // 东西（NativeConnect 里还会再排一次残包）。代价是一条 TCP connect 加
            // 一次 STOP 往返，实测 10~20ms，跟开流本身比可以忽略。
            NativePreflight();

            try
            {
                long raw = equirectL.GetNativeTexturePtr().ToInt64();
                if (raw == 0)
                {
                    streamOn = false;
                    SilentErr("VRLive: 相机纹理还没创建（指针为空）。");
                    nativeInfo.val = "<color=red>" + T("相机：纹理未创建") + "</color>";
                    return;
                }

                string ptrResp = NativeCommand("PTR " + raw.ToString("X"), 8);
                // 每次开流留一份原始回包：出问题时不用再猜托管侧到底看到了什么。
                EmitPerfLine("开流 | PTR 回包 <<" + ptrResp.Replace("\n", " | ") + ">>");
                // 只认「OK」是不够的：一条孤零零的 OK 可能是上一条命令的尾巴
                // （AUDIOCLOSE / LOG / PING 都回 OK），那样等于放行了一个错位通道。
                // PTR 的正确回包必然是 ADAPTER + TEX + OK 三行。
                if (FindLine(ptrResp, "OK") == null || FindLine(ptrResp, "TEX ") == null)
                {
                    string perr = FindLine(ptrResp, "ERR ");
                    string pdetail = perr != null ? perr : ptrResp.Replace("\n", " | ");
                    streamOn = false;
                    SilentErr("VRLive: 相机 PTR 失败 - " + pdetail);
                    nativeInfo.val = "<color=red>" + T("相机 PTR 失败") + "</color>  " + pdetail;
                    NativeRecover("PTR 回包不完整");
                    return;
                }

                // 原生层只负责拷贝和编码，SBS 拼接在 StreamComposeSbs 里做完了
                int sbsW = streamEyeSize * 2;
                bool httpMode = streamHttp;

                // 推流时先把地址拆开：端口要传给原生层去 bind，格式不对就别开流，
                // 否则原生会按自己的默认端口起来，界面上却显示另一个地址。
                int livePort = 0;
                if (httpMode)
                {
                    string hostIp;
                    if (!ParseHostPort(streamHostChooser != null ? streamHostChooser.val : null, out hostIp, out livePort))
                    {
                        streamOn = false;
                        HostError(T("直播服务器地址填得不对：「")
                            + (streamHostChooser != null ? streamHostChooser.val : "")
                            + T("」。应写成 IP:端口，例如 192.168.1.10:8898（端口 1024-65535，且不能是 8899）"));
                        return;
                    }
                }

                // H.264 的帧尺寸上限是 4096x4096，超过就只能 HEVC。
                // 老的场景里这个开关可能还存着勾上的状态，这里直接顶掉，
                // 免得多跑一次必然失败的初始化（那正是 8K 崩驱动的地方）。
                if (streamH264Chooser != null && streamH264Chooser.val && sbsW > 4096)
                {
                    streamH264Chooser.val = false;
                    SilentLog("VRLive: SBS " + sbsW + " 超过 H.264 上限，已强制切到 HEVC。");
                }
                bool useH264 = streamH264Chooser != null && streamH264Chooser.val;
                int streamFps = ResolveStreamFps();
                activeStreamFps = streamFps;
                // 帧率定下来之后再算码率：面板提示和 START 必须用同一个数，
                // 否则就是「显示 29 实际推 26」。
                streamMbps = ResolveStreamMbps(sbsW, streamEyeSize, streamFps, useH264);
                RefreshBitrateInfo();
                // 第八个参数：存文件时让编码器走恒定 QP（体积跟着内容走），
                // 推流传 0 保持 CBR（码率就是带宽）。原生侧还会再判一次 mode。
                int fileQp = 0;
                if (!httpMode)
                {
                    fileQp = Mathf.Clamp(
                        (int)(fileQpChooser != null ? fileQpChooser.val : 22f), 16, 34);
                }
                string st = NativeCommand("START " + sbsW + " "
                    + streamEyeSize + " " + streamMbps + " " + (httpMode ? 1 : 0)
                    + " " + (useH264 ? 1 : 0) + " " + streamFps + " " + livePort
                    + " " + fileQp, 3, true);   // 不重发：重发就是再开一个编码会话
                EmitPerfLine("开流 | START 回包 <<" + st.Replace("\n", " | ") + ">>");
                if (FindLine(st, "STARTOK ") == null)
                {
                    streamOn = false;
                    string err = FindLine(st, "ERR ");
                    string detail = err != null ? err : st.Replace("\n", " | ");

                    // 回包不可信有几种形状：整段 PTR 回包（ADAPTER/TEX）、一条裸 OK
                    // （AUDIOCLOSE / LOG / PING 的尾巴）、空回包。任何一种都说明这条
                    // 通道上积着上一条命令的尾巴，这条 START 到底生效没有无从判断。
                    // 不能当「普通启动失败」放过去：原生可能已经 rc=0 起来了，撒手
                    // 不管就留一个没人喂帧、没人 STOP 的僵尸会话（显存占着，GPU 一路报错）。
                    bool desync = detail == null
                        || detail.StartsWith("OK")
                        || detail.StartsWith("AUDIOCOK")
                        || detail.Contains("ADAPTER ")
                        || detail.Contains("TEX ");
                    if (desync)
                    {
                        nativeInfo.val = "<color=red>" + T("相机：控制通道回包错位") + "</color>";
                        NativeRecover("收到的是上一条命令的回包");
                        HostError(T("相机没能干净地起来（控制通道回包错位，已自动复位）。再点一次开始即可；连着两次都这样就把 VRLiveNative.log 发我。"));
                        return;
                    }

                    nativeInfo.val = "<color=red>" + T("相机 START 失败") + "</color>  " + detail;
                    // 端口被占是最常见的失败原因，单独给一句能照着改的话。
                    if (detail != null && detail.Contains("HTTP"))
                    {
                        NativeRecover("HTTP 服务没起来");
                        HostError(T("直播服务器起不来（端口 ") + livePort + T(" 可能被别的程序占用）。改「直播服务器地址」换一个端口再试。"));
                    }
                    else
                    {
                        NativeRecover("START 返回失败");
                        HostError(T("相机启动失败：") + detail);
                    }
                    return;
                }

                // 视频时间轴的零点。原生 t0 就在 START 那一下，这里取的是收到
                // 回复的时刻，相差几毫秒，对齐够用。
                streamT0 = Time.realtimeSinceStartup;

                // 存文件：把 Unity 的时间基准锁到相机帧率上。
                //
                // 不锁会怎样，2026-11-20 18:10 那次录得很清楚：timeline 按 60 帧/秒
                // 推动画（3202 帧 = 53.4 秒动画），而音频和墙钟走了 187.6 秒 ——
                // 53 秒的内容被摊进 3 分钟的容器里，就是 3.5 倍慢放。
                //
                // 锁上之后 Time.deltaTime 恒为 1/fps：
                //   动画每帧推进 1/fps、AudioRenderer 每帧正好给 1/fps 的采样、
                //   视频按帧号 × 1/fps 记时 —— 三者同源，慢的只有墙钟。
                // 所以这条路上帧率是被时间基准钉死的，不是性能妥协的结果。
                if (!httpMode)
                {
                    savedCaptureFramerate = Time.captureFramerate;
                    Time.captureFramerate = streamFps;
                    // 这套 Unity 里没有 Time.captureDeltaTime（CS117 实测），AudioRenderer
                    // 只能靠 captureFramerate 自己推算每帧该出多少样本。设完立刻读一次
                    // Time.deltaTime 记进日志：它应该变成 1/fps，没变就说明锁定没生效。
                    EmitPerfLine("帧率锁定 | captureFramerate " + savedCaptureFramerate
                        + " -> " + streamFps + "（存文件）deltaTime=" + Time.deltaTime.ToString("F5"));
                }

                string mbTag = !httpMode
                    ? "（存文件：恒定 QP " + fileQp + "）"
                    : (AutoBitrateOn() ? "（推流自动）" : "（推流手动）");
                // 开流这一次用的码率也写进 output_log：开相机时看不到面板，
                // 事后想核对「这段录的是多少 Mbps」只能靠这一行。
                // 存文件那条路的「码率」是 QP 推出来的结果，不是设定值，
                // 所以这里打 QP，实际落盘码率等 STOPOK 再算（见 码率 | 实际）。
                EmitPerfLine("码率 | 开流 " + sbsW + "x" + streamEyeSize + " @" + streamFps
                    + "fps -> " + (httpMode ? streamMbps + "Mbps" : "QP " + fileQp) + mbTag);
                if (httpMode)
                {
                    SilentLog("VRLive: 直播已开 " + sbsW + "x" + streamEyeSize + " " + streamMbps + "Mbps" + mbTag
                        + " @" + streamFps + "fps (" + (useH264 ? "H.264" : "HEVC")
                        + ") -> http://" + GetLiveHost() + "/" + STREAM_URL_PATH);
                }
                else
                {
                    SilentLog("VRLive: 录制已开 " + sbsW + "x" + streamEyeSize
                        + " " + streamMbps + "Mbps" + mbTag + " @" + streamFps + "fps"
                        + " -> Saves/VrLive/ 下按开始时间命名");
                }

                // 两张 typed 纹理：Unity 自己创建，但原生在 ID3D11Device::
                // CreateTexture2D 上挂了 hook，会为它们加上 MISC_SHARED_NTHANDLE。
                // 这样 Unity 照常写、NVENC 在自己设备上读同一块显存，中间没有
                // 任何拷贝，也不需要 CreateExternalTexture（那个 API 只认 Unity
                // 自己创建的指针，喂共享句柄会当场 AV）。
                {
                    string prep = NativeCommand("SHAREPREP " + sbsW + " " + streamEyeSize, 6);
                    if (FindLine(prep, "PREPOK ") == null)
                    {
                        streamOn = false;
                        NativeRecover("SHAREPREP 失败");
                        string perr = FindLine(prep, "ERR ");
                        SilentErr("VRLive: SHAREPREP 失败 - "
                            + (perr != null ? perr : prep.Replace("\n", " | ")));
                        nativeInfo.val = "<color=red>" + T("相机：共享标志未就绪") + "</color>";
                        return;
                    }
                }

                for (int i = 0; i < 2; i++)
                {
                    if (feedTex[i] != null)
                    {
                        Destroy(feedTex[i]);
                        feedTex[i] = null;
                    }
                    feedTex[i] = new Texture2D(sbsW, streamEyeSize, TextureFormat.RGBA32, false, true);
                    feedTex[i].filterMode = FilterMode.Point;
                    feedTex[i].wrapMode = TextureWrapMode.Clamp;
                    feedTex[i].Apply(false, false);   // 逼 Unity 立刻建出 GPU 纹理
                }
                feedSlot = 0;

                for (int i = 0; i < 2; i++)
                {
                    long sp = feedTex[i].GetNativeTexturePtr().ToInt64();
                    if (sp == 0)
                    {
                        streamOn = false;
                        NativeRecover("喂帧纹理指针为空");
                        SilentErr("VRLive: 喂帧纹理指针为空（纹理没建出来）。");
                        nativeInfo.val = "<color=red>" + T("相机：喂帧纹理为空") + "</color>";
                        return;
                    }
                    feedPtr[i] = sp;
                    string sr = NativeCommand("SRC " + sp.ToString("X"), 8);
                    if (FindLine(sr, "SRCOK") == null)
                    {
                        string serr = FindLine(sr, "ERR ");
                        string sdetail = serr != null ? serr : sr.Replace("\n", " | ");
                        streamOn = false;
                        NativeRecover("SRC 失败");
                        SilentErr("VRLive: SRC 失败 - " + sdetail);
                        nativeInfo.val = "<color=red>" + T("相机 SRC 失败") + "</color>  " + sdetail;
                        return;
                    }
                }

                SilentLog("VRLive: 喂帧纹理就绪 sbs=" + sbsW + "x" + streamEyeSize
                    + " ptr " + feedPtr[0].ToString("X") + " " + feedPtr[1].ToString("X"));

                nativeInfo.val = "<color=#7CFC00>" + T("相机运行中") + "</color>  " + sbsW + "x" + streamEyeSize;

                // 到这里才算真的开起来了。之前一行都不许动预览模式 ——
                // 中途失败要 return 的分支太多，动在前面等于给自己挖坑。
                // 相机必须走 cubemap：预览模式（平面透视）只有 ~100° 视锥，渲不出 180° 全景。
                planarWasOnBeforeStream = streamPlanarSbsChooser != null && streamPlanarSbsChooser.val;
                if (planarWasOnBeforeStream)
                {
                    streamPlanarSbsChooser.val = false;
                    SilentLog("VRLive: 相机期间取消「VR相机切换为预览模式」（结束后自动恢复）");
                }

                // 开流顺手勾上「隐藏其他相机」：头显里看不到 PC 屏上那些相机辅助框，
                // 顺带省掉几台相机的白画。停流时无条件取消勾选，回到原来的视图。
                if (hideOtherCamsChooser != null && !hideOtherCamsChooser.val)
                {
                    hideOtherCamsChooser.val = true;
                    SilentLog("VRLive: 相机开始，已隐藏其他相机");
                }

                // 「渲染时恢复视频播放」：VaM 冻结状态下动画/表情都停着，头显里
                // 是一张静止画面。开流时解冻，并记下是我们解的，停流时再冻回去。
                if (unpauseVideoOnRenderChooser != null && unpauseVideoOnRenderChooser.val
                    && SuperController.singleton != null && SuperController.singleton.freezeAnimation)
                {
                    SuperController.singleton.SetFreezeAnimation(false);
                    unfrozeForStream = true;
                    SilentLog("VRLive: 相机开始，已解除 VaM 冻结");
                }

                StreamUpdateStat();

                // 音轨最后开：前面每一个失败分支都 return 掉了，能走到这里
                // 说明编码会话确实起来了，原生那边的 outPath 也已经定下。
                StartAudioCapture();
            }
            catch (Exception e)
            {
                streamOn = false;
                EndAudioCapture();
                RestorePlanarPreviewMode();
                SilentErr("VRLive: 相机启动异常 - " + e.Message);
                nativeInfo.val = "<color=red>" + T("相机启动异常") + "</color>";
            }
        }

        void StreamStop()
        {
            // 没在跑就直接走人，别为了一个空操作把按钮锁 0.6 秒。
            if (!streamOn)
            {
                SilentLog("VRLive: 相机没在跑");
                return;
            }
            if (!BeginStreamBusy(T("■ 停止中…"))) return;
            try { StreamStopCore(); }
            catch (Exception e) { SilentErr("VRLive: 相机停止异常 - " + e.Message); }
            finally { EndStreamBusy(); }
        }

        void StreamStopCore()
        {
            if (!streamOn)
            {
                SilentLog("VRLive: 相机没在跑");
                return;
            }

            streamOn = false;
            DnRelease();      // 实验用的累计缓冲，停流就还掉（5120x2560 一份不小）
            FrameDisconnect();
            // 尽早还原：后面 STOP 要等原生 flush，几秒都有可能，别让用户
            // 在这几秒里看着一屏糙阴影。
            RestoreShadowBudget();

            // 停止要按好几秒，用户会觉得「按钮没反应」。分阶段计时，
            // 哪一段是重活看日志就知道，别靠猜。
            float stopT0 = Time.realtimeSinceStartup;
            float stopPrev = stopT0;
            System.Text.StringBuilder stopTrace = new System.Text.StringBuilder();

            // 音轨先收：AUDIOCLOSE 要补 wav 头里的两个长度，越早做越稳妥。
            EndAudioCapture();
            stopTrace.Append(" 音频 ").Append(Ms(Time.realtimeSinceStartup - stopPrev));
            stopPrev = Time.realtimeSinceStartup;

            // 音频收完立刻把时间基准还回去：STOP 那条命令要等原生 flush
            // 码流，几秒都有可能，别让用户在等待期间继续看 0.3 倍速。
            RestoreCaptureFramerate();

            // 必须在 STOP 之前拆掉 external texture：原生收到 STOP 会 Release
            // OpenSharedResource 开出来的那两张 Unity 纹理，如果 Unity 这边还
            // 抱着包装对象，之后就指向已释放的内存了。
            for (int i = 0; i < 2; i++)
            {
                if (feedTex[i] != null)
                {
                    Destroy(feedTex[i]);
                    feedTex[i] = null;
                }
            }

            stopTrace.Append(" 拆纹理 ").Append(Ms(Time.realtimeSinceStartup - stopPrev));
            stopPrev = Time.realtimeSinceStartup;

            try
            {
                string s = NativeCommand("STOP", 3);
                stopTrace.Append(" STOP ").Append(Ms(Time.realtimeSinceStartup - stopPrev));
                stopPrev = Time.realtimeSinceStartup;
                string info = FindLine(s, "STOPOK ");
                if (info == null && FindLine(s, "ERR ") == null)
                {
                    // 收到的既不是 STOPOK 也不是 ERR：通道已经错位了。断开它 ——
                    // 留着的话下一个开始读到的还是这些残包。
                    SilentErr("VRLive: STOP 回包异常 <<" + s.Replace("\n", " | ") + ">>");
                    NativeDisconnect();
                }
                if (info != null)
                {
                    SilentLog("VRLive: 相机收尾 " + info);
                    nativeInfo.val = "<color=grey>" + T("相机已停止") + "</color>  " + info;
                    // 设定值和实际落盘差多少，只有这里能算出来（帧数 + 字节数都在这一句里）
                    ReportActualBitrate(info);
                }
            }
            catch (Exception e)
            {
                SilentErr("VRLive: 相机停止异常 - " + e.Message);
            }

            streamOutFps = 0f;
            StreamUpdateStat();

            // SBS 纹理只在相机期间存在，停掉就释放，免得占着 1920x960x4 显存
            if (equirectSbs != null)
            {
                DestroyRT(equirectSbs);
                equirectSbs = null;
            }

            // 恢复预览尺寸的 RT。先还原预览模式，重建时才按用户原来的勾选走。
            RestorePlanarPreviewMode();
            stopTrace.Append(" 还原预览 ").Append(Ms(Time.realtimeSinceStartup - stopPrev));
            stopPrev = Time.realtimeSinceStartup;

            // 停流收尾：取消「隐藏其他相机」。顺带说明一下它为什么在这里而不是
            // 在 StreamStart 的失败分支里 —— 那些分支根本没走到勾选那一步。
            if (hideOtherCamsChooser != null && hideOtherCamsChooser.val)
            {
                hideOtherCamsChooser.val = false;
                SilentLog("VRLive: 相机停止，已恢复其他相机");
            }

            // 只在开流时确实是我们解的冻，才冻回去。用户中途自己按过 freeze 的，
            // 这次调用等于空操作，不会把人家解冻后想继续看的状态又冻上。
            if (unfrozeForStream)
            {
                unfrozeForStream = false;
                if (unpauseVideoOnRenderChooser != null && unpauseVideoOnRenderChooser.val
                    && SuperController.singleton != null)
                {
                    SuperController.singleton.SetFreezeAnimation(true);
                    SilentLog("VRLive: 相机停止，已恢复 VaM 冻结");
                }
            }

            stopTrace.Append(" 相机可见 ").Append(Ms(Time.realtimeSinceStartup - stopPrev));
            stopPrev = Time.realtimeSinceStartup;

            if (renderCamParentObj != null)
            {
                EndVRPreview();
                BeginVRPreview();
                stopTrace.Append(" 预览重建 ").Append(Ms(Time.realtimeSinceStartup - stopPrev));
            }

            EmitPerfLine("停止耗时 | 总 " + Ms(Time.realtimeSinceStartup - stopT0) + stopTrace);
        }

        // 换输出方式时把「这一路该怎么拍」的三个参数一起拨过去：帧率、单眼
        // 分辨率、立体模式。三项都是同一套逻辑 —— 换路线等于重新选一次，
        // 用户手调过的值会被覆盖。
        //
        // 为什么两条路不一样，而不是统一用一个数：
        //   存文件：时间基准是 Time.captureFramerate（timeline 按 VaM 设置里的帧率
        //     推动画，60 帧才算过去一秒）。出 60 才是一帧动画对一帧视频，播放速度
        //     天然等于真实时间；出 36 会让动画每帧被采样 1.67 次，等于丢了四成运动。
        //   推流：没有「成片时间轴」这回事，帧率就是渲染吞吐。36 是实测甜点。
        void ApplyTargetDefaults()
        {
            int want = streamHttp ? STREAM_FPS_STREAM : STREAM_FPS_FILE;
            if (streamFpsChooser == null)
                return;
            if (Mathf.RoundToInt(streamFpsChooser.val) != want)
                streamFpsChooser.val = want;

            // 每眼边长也按路线拨回起步值：存文件给满 3840，推流回 2560。
            // 边长本来就是用户自己挑的，切换路线就是重新选一次。
            int eyeWant = streamHttp ? STREAM_EYE_STREAM : STREAM_EYE_FILE;
            if (streamEyeSizeChooser != null && ((int)streamEyeSizeChooser.val & ~1) != eyeWant)
                streamEyeSizeChooser.val = eyeWant;

            // 立体模式同理：推流 1 面（36fps 下 5 面渲不完）、存文件 5 面（不限
            // 实时，画质优先）。赋值会走回调，stereoMode / myNeedSetup 一起更新。
            // 手动选的档会被覆盖，规则跟上面两个一样：换路线 = 重新选一次。
            if (stereoModeUI != null)
            {
                string stereoWant = STEREOMODE_NAMES[streamHttp ? STEREO_SINGLE140 : STEREO_STATIC];
                if (stereoModeUI.val != stereoWant)
                    stereoModeUI.val = stereoWant;
            }

            RefreshBitrateInfo();
        }

        // 这一次开流用哪个恒定帧率：滑块说多少就是多少。
        //
        // 曾经有个「自动档位」，按上一轮的实测 EMA 往下修滑块。2026-11-25 删了：
        // 一是实测帧率对 FOV/角分辨率并不单调（同配置重复测的抖动比相邻档差还大），
        // 拿它当依据降档等于随机数；二是帧率决定的是成片节奏，不该由插件替人决定。
        int ResolveStreamFps()
        {
            int rf = streamFpsChooser != null ? (int)streamFpsChooser.val : STREAM_FPS_STREAM;
            if (rf <= 0) rf = STREAM_FPS_STREAM;
            return rf;
        }

        // 纯计算，不看「自动」开关：面板提示和开流两处共用，免得两处各算一遍
        // 出现「显示 29 实际推 26」的对不上。
        int CalcStreamMbps(int sbsW, int eyeH, int fps, bool forH264)
        {
            float megapix = Mathf.Max(0.05f, (float)sbsW * (float)eyeH / 1000000f);
            float bpp = BITRATE_BPP_AT_REF * Mathf.Pow(BITRATE_REF_MEGAPIX / megapix, BITRATE_BPP_EXPONENT);
            float scale = QualityScale();
            if (forH264) scale *= BITRATE_H264_PENALTY;
            int mbps = Mathf.RoundToInt(megapix * Mathf.Max(1, fps) * bpp * scale);
            return Mathf.Clamp(mbps, BITRATE_MIN_MBPS, BITRATE_MAX_MBPS);
        }

        float QualityScale()
        {
            int idx = 0;
            if (streamQualityChooser != null && streamQualityChooser.val != null)
            {
                int f = STREAM_QUALITY_NAMES.IndexOf(streamQualityChooser.val);
                if (f >= 0 && f < STREAM_QUALITY_SCALE.Length) idx = f;
            }
            return STREAM_QUALITY_SCALE[idx];
        }

        bool AutoBitrateOn()
        {
            return streamAutoBitrateChooser != null && streamAutoBitrateChooser.val;
        }

        // 开流时定码率。自动档直接用算出来的值；手动档用滑块，但把建议值一并
        // 打进日志，方便判断 slider 是不是设得离谱。
        int ResolveStreamMbps(int sbsW, int eyeH, int fps, bool forH264)
        {
            // 存文件：这个值已经不参与决定了。
            //
            // 上一版的想法是「额度只是上限，给满不吃亏」，实测被推翻了：CBR 的
            // 目标就是把额度花掉，它会一路降 QP 逼近 averageBitRate。8K 那段给
            // 400 就跑出 372Mbps（0.210 bpp），而 VRRenderer 用 libx265 CRF18
            // 只要 0.054 bpp —— 差 4 倍，滑块越给体积越大。
            //
            // 现在存文件由「存文件画质 QP」决定（原生侧走 CONSTQP），这里仍返回
            // 一个数只是因为 START 协议要求这个字段；CONSTQP 分支根本不会读它。
            // 推流才需要精算：那条路的码率就是实时带宽，多给会让播放器卡。
            if (!streamHttp)
                return BITRATE_MAX_MBPS;

            int auto = CalcStreamMbps(sbsW, eyeH, fps, forH264);
            if (!AutoBitrateOn())
            {
                int manual = streamMbpsChooser != null
                    ? Mathf.Clamp((int)streamMbpsChooser.val, BITRATE_MIN_MBPS, BITRATE_MAX_MBPS)
                    : auto;
                if (Mathf.Abs(manual - auto) > Mathf.Max(4, auto / 5))
                    SilentLog("VRLive: 手动码率 " + manual + "Mbps 与建议值 " + auto
                        + "Mbps 差得比较多（" + sbsW + "x" + eyeH + "@" + fps + "fps）");
                return manual;
            }
            return auto;
        }

        // "454.70" -> 454.7f，不吃区域设置（有些机器的小数点是逗号）。
        static float ParseFlatFloat(string s)
        {
            int dot = s.IndexOf('.');
            if (dot < 0)
            {
                int v;
                return int.TryParse(s, out v) ? (float)v : 0f;
            }
            int ip, fp;
            int.TryParse(s.Substring(0, dot), out ip);
            string frac = s.Substring(dot + 1);
            int.TryParse(frac, out fp);
            return ip + (float)fp / Mathf.Pow(10f, frac.Length);
        }

        // 从 STOPOK 的「%u frames %.2f MB ... %.1f fps out」反推这次实际落盘的码率。
        //
        // 为什么要有这个：设定值只是「允许花多少」，NVENC 未必花得完 —— 实测
        // 3840x1920 设 100Mbps，2425 帧只有 454.70MB，也就是 1.57 Mbit/帧、
        // 墙钟 27.6Mbps，只用了额度的一半。到底是「设高了白设」还是「内容简单
        // 用不完」，只有把实际值打出来才知道，否则下一次还是靠猜。
        void ReportActualBitrate(string stopMsg)
        {
            if (string.IsNullOrEmpty(stopMsg)) return;

            string[] parts = stopMsg.Split(' ');
            int frames = 0;
            float mb = 0f, fpsOut = 0f;
            for (int i = 1; i < parts.Length; i++)
            {
                if (parts[i] == "frames") int.TryParse(parts[i - 1], out frames);
                else if (parts[i] == "MB") mb = ParseFlatFloat(parts[i - 1]);
                else if (parts[i] == "fps" && i + 1 < parts.Length && parts[i + 1] == "out")
                    fpsOut = ParseFlatFloat(parts[i - 1]);
            }
            if (frames <= 0 || mb <= 0f) return;

            double bytes = (double)mb * 1048576.0;
            float mbitPerFrame = (float)(bytes * 8.0 / frames / 1e6);
            float secs = fpsOut > 0.1f ? frames / fpsOut : 0f;
            float wallMbps = secs > 0f ? (float)(bytes * 8.0 / secs / 1e6) : 0f;

            // 两条路要报的量根本不是一回事：
            //   推流 CBR —— 关心「额度用掉了几成」，低说明设高了。
            //   存文件 QP —— 额度不参与，关心「每像素花了多少比特」，这个数
            //                跟 QP 绑定才有意义（同一 QP 下换内容，bpp 会变）。
            string metric, verdict;
            if (!streamHttp)
            {
                int qp = Mathf.Clamp(
                    (int)(fileQpChooser != null ? fileQpChooser.val : 22f), 16, 34);
                int eye = streamEyeSizeChooser != null
                    ? (((int)streamEyeSizeChooser.val) & ~1) : 0;
                float pix = eye > 0 ? (float)(eye * 2) * (float)eye : 0f;
                float actBpp = pix > 0f ? mbitPerFrame * 1e6f / pix : 0f;
                metric = mbitPerFrame.ToString("F2") + (IsZh ? " Mbit/帧" : " Mbit/frame")
                    + (IsZh ? "・" : " · ")
                    + actBpp.ToString("F3") + " bpp" + (IsZh ? "（QP " : " (QP ") + qp + (IsZh ? "）" : ")");
                // 体积由内容决定，没有「额度没花完」这回事，别给错的暗示。
                verdict = T("恒定质量，体积只跟画面复杂度走");
            }
            else
            {
                // CBR 的额度是「每秒多少比特」，所以完成率只能拿**墙钟码率**比目标。
                //
                // 旧写法是「每帧字节 ÷ (streamMbps / 设定fps)」，帧率一旦偏离就反向
                // 误报：实际 18.4fps、设定 30fps 时每帧自然变大（编码器把省下的帧
                // 的额度压进剩下的帧），算出来 163%，报「超出设定（CBR 瞬时溢出）」——
                // 而那时码率正好贴着目标，一点问题都没有。帧率高于设定时同样错，
                // 方向相反，报「额度没花完」。
                float fill = streamMbps > 0 ? wallMbps / streamMbps : 0f;
                metric = wallMbps.ToString("F1") + "Mbps" + (IsZh ? " / 目标 " : " / target ")
                    + streamMbps + "Mbps（" + Mathf.RoundToInt(fill * 100f) + (IsZh ? "%）" : "%)")
                    + (IsZh ? "・" : " · ")
                    + mbitPerFrame.ToString("F2") + (IsZh ? " Mbit/帧" : " Mbit/frame");
                verdict = fill < 0.7f
                    ? T("额度没花完，再往上设也没用")
                    : (fill > 1.15f ? T("超出设定（CBR 瞬时溢出）") : T("与设定基本一致"));
            }

            lastBitrateNote = (IsZh ? "上次实际 " : "last ")
                + wallMbps.ToString("F1") + "Mbps" + (IsZh ? "・" : " · ")
                + metric + "  " + verdict;

            // 走 EmitPerfLine → DebugLog，受 DEBUG_LOG 管（发行版静音）。
            // 排查码率时把 DEBUG_LOG 改 true，「实际花了多少」就有一行。
            EmitPerfLine("码率 | 实际 " + lastBitrateNote
                + "（" + frames + " 帧 / " + secs.ToString("F0") + "s，设定 " + streamMbps + "Mbps）");
            RefreshBitrateInfo();
        }

        // 还原 Unity 的时间基准。幂等：没接管过就是空操作。
        void RestoreCaptureFramerate()
        {
            if (savedCaptureFramerate < 0)
                return;
            int back = savedCaptureFramerate;
            savedCaptureFramerate = -1;
            Time.captureFramerate = back;
            // captureFramerate 设回 0，Time.deltaTime 会自动回到真实帧时间 —— 这里
            // 不用（也没法）再清 captureDeltaTime，这套 Unity 里没这个属性。
            EmitPerfLine("帧率锁定 | 还原 captureFramerate = " + back);
        }

        // 开流前把阴影降档。idx 0 = 完整，什么都不动（连字段都不碰）。
        // 数值取「比原值更低」而不是直接赋值：用户机器上 cascades 本来就是 1 的，
        // 写 2 等于加钱。
        void ApplyShadowBudget()
        {
            if (shadowBudgetApplied) return;
            int idx = 0;
            if (shadowBudgetChooser != null)
            {
                int found = SHADOW_BUDGET_NAMES.IndexOf(shadowBudgetChooser.val);
                if (found > 0) idx = found;
            }
            if (idx <= 0) return;

            try
            {
                savedShadowCascades = QualitySettings.shadowCascades;
                savedShadowResolution = (int)QualitySettings.shadowResolution;
                shadowBudgetDistance = QualitySettings.shadowDistance;

                int wantCascades = (idx == 1) ? 2 : 1;
                if (savedShadowCascades > 0 && savedShadowCascades < wantCascades)
                    wantCascades = savedShadowCascades;

                int wantRes = (idx == 1)
                    ? (int)UnityEngine.ShadowResolution.High
                    : (int)UnityEngine.ShadowResolution.Medium;
                if (savedShadowResolution < wantRes) wantRes = savedShadowResolution;

                float factor = (idx == 1) ? 0.85f : 0.6f;

                QualitySettings.shadowCascades = wantCascades;
                QualitySettings.shadowResolution = (UnityEngine.ShadowResolution)wantRes;
                QualitySettings.shadowDistance = shadowBudgetDistance * factor;

                shadowBudgetApplied = true;
                SilentLog("VRLive: 阴影预算 " + SHADOW_BUDGET_NAMES[idx]
                    + " | 层 " + savedShadowCascades + "->" + QualitySettings.shadowCascades
                    + " | 分辨率 " + savedShadowResolution + "->" + (int)QualitySettings.shadowResolution
                    + " | 距离 " + shadowBudgetDistance.ToString("0") + "->"
                    + QualitySettings.shadowDistance.ToString("0"));
            }
            catch (Exception e)
            {
                // 沙箱里 QualitySettings 万一有字段被挡，宁可保持原样也别拦着开流。
                SilentErr("VRLive: 阴影预算设置失败 - " + e.Message);
            }
        }

        // 还原。任何把 streamOn 置 false 的路径都要走到这里 —— 停流、开流中途失败、
        // 场景切换。留着不还原的后果是「录完一次，桌面视图阴影永远变糙」，
        // 而且看不出是谁干的。
        void RestoreShadowBudget()
        {
            if (!shadowBudgetApplied) return;
            shadowBudgetApplied = false;
            try
            {
                QualitySettings.shadowCascades = savedShadowCascades;
                QualitySettings.shadowResolution = (UnityEngine.ShadowResolution)savedShadowResolution;
                QualitySettings.shadowDistance = shadowBudgetDistance;
            }
            catch (Exception) { }
        }

        // 解析「IP:端口」。分隔符只认最后一个冒号，方便以后填 IPv6 也不至于立刻崩。
        // 端口下限定在 1024：低于它的端口在 Windows 上本来就要管理员权限。
        bool ParseHostPort(string s, out string ip, out int port)
        {
            ip = null;
            port = 0;
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim();
            int colon = s.LastIndexOf(':');
            if (colon <= 0 || colon == s.Length - 1) return false;

            string host = s.Substring(0, colon).Trim();
            string portTxt = s.Substring(colon + 1).Trim();
            if (!int.TryParse(portTxt, out port)) return false;
            if (port < 1024 || port > 65535) return false;
            if (port == CONTROL_PORT) return false;     // 控制通道自己用着

            string[] parts = host.Split('.');
            if (parts.Length != 4) return false;
            for (int i = 0; i < parts.Length; i++)
            {
                int v;
                if (!int.TryParse(parts[i], out v) || v < 0 || v > 255) return false;
            }
            ip = host;
            return true;
        }

        // 界面显示 / 复制用的地址。填错了就退回自动检测的那个，不至于显示一串乱码。
        string GetLiveHost()
        {
            string ip;
            int port;
            if (streamHostChooser != null && ParseHostPort(streamHostChooser.val, out ip, out port))
                return ip + ":" + port;
            return GetLanIp() + ":" + DEFAULT_HTTP_PORT;
        }

        // 地址有问题时的统一出口：写 VaM 的错误日志（主界面右上角会亮红），
        // 同时在状态第二行把原因摊开 —— VR 里看不到弹窗，红字比弹窗实在。
        void HostError(string msg)
        {
            SuperController.LogError("VRLive: " + msg);
            SilentErr("VRLive: " + msg);
            hostErrorUntil = Time.unscaledTime + 8f;
            if (streamStatLine2 != null)
                streamStatLine2.val = "<color=#FF5252>" + msg + "</color>";
        }

        // 本机局域网 IP。用 UDP socket 的 Connect 探路由，不发包、不依赖 DNS；
        // 拿不到就退回 127.0.0.1，至少界面上不会出现空地址。
        string GetLanIp()
        {
            if (!string.IsNullOrEmpty(cachedLanIp)) return cachedLanIp;
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                {
                    s.Connect("8.8.8.8", 65530);
                    IPEndPoint ep = s.LocalEndPoint as IPEndPoint;
                    if (ep != null && ep.Address != null)
                        cachedLanIp = ep.Address.ToString();
                }
            }
            catch (Exception)
            {
                cachedLanIp = null;
            }
            if (string.IsNullOrEmpty(cachedLanIp)) cachedLanIp = "127.0.0.1";
            return cachedLanIp;
        }
    }
}
