// VRLive —— 音频采集与送进原生编码器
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

        GameObject originalAudioListener;
        AudioVelocityUpdateMode originalVelocityUpdateMode;

        // ===================== 音轨采集 =====================
        //
        // 首选 UnityEngine.AudioRenderer（和 VRRenderer 原版同一条路）：它每帧报出
        // 「这一帧该出多少样本」，我们照着渲染，音画按构造同步；而且它一启动就把
        // 场景音频从扬声器改道进离线缓冲 —— 所谓「录制中静音」是它的副作用，
        // 不需要压音量、不需要 filter。前提是 Time.captureFramerate 必须已设成
        // 相机帧率，否则它每帧报 0（我们之前就是在没锁帧的版本上测的，误判成
        // 「VaM 不支持」改用了 OnAudioFilterRead，那条路现在只作 fallback 保留）。
        //
        // 采样数据不落 C# 的文件：System.IO 被沙箱整命名空间禁掉，
        // FileManagerSecure 每写一次都要用户点确认（2026-11-17 就是被它逼得
        // 把日志整个废掉的）。所以按原样发给原生层，由它追加进与录像同名的 .wav。
        bool audioCapturing;                // 采集循环在跑（拿到过非零采样）
        bool audioFileOpen;                 // 原生那边的 .wav 已经打开
        int audioChannels = 2;
        int audioSampleRate;
        byte[] audioPcmBytes;               // s16le 扁平缓冲，每帧复用
        int audioBytesSent;

        // 诊断计数：这条路上所有异常都被 SilentErr 吞掉了 —— 结果就是
        // 「录制期间确实静音了、文件却是 44 字节空壳」。所以这几个数要能外部读到。
        int audioOkFrames;                  // 拿到过非零采样的帧数
        int audioFallbackFrames;            // 老逻辑的兜底计数，现在恒为 0（留作面板兼容）
        int audioFailFrames;                // 抛异常的帧数
        // 采集口二选一，见 StartAudioCapture 里的长注释：
        //   true  = AudioRenderer（VRRenderer 那条路，音画按构造同步，且自带静音）
        //   false = OnAudioFilterRead + 环形缓冲（fallback）
        bool audioUseRenderer;
        // Render 的入参长度必须精确等于本帧样本数，而样本数会在 0 / 1600 之间跳
        // （刚开始累积时是 0），所以按长度缓存起来复用，别每帧重建 NativeArray。
        Dictionary<int, Unity.Collections.NativeArray<float>> audioRenderBufs;
        int audioRendererZeroFrames;        // GetSampleCount 报 0 的帧数（只做统计）
        bool audioRendererLogged;
        // 头十帧一直报 0 时 Stop/Start 重启一次，把可能卡死的累积器拉回来。
        // 只试一次：真不支持就老老实实降级，别每帧折腾音频线程。
        bool audioRendererRetried;
        int audioRendererTicks;             // Render 被调用的总帧数（诊断）
        float audioZeroSince = -1f;         // 连续报 0 的起点（墙钟），<0 表示当前有数
        // AudioRenderer 每帧 Render 出来的样本先落这里，喂帧时再按 1/fps 的长度取。
        // 中间必须隔一层：Render 要求**每帧**都调（跳过的帧 Unity 直接丢音频），
        // 而视频只在闸门放行时才喂一帧，两边帧数不必相等。
        VRLiveAudioQueue audioQueue;

        VRLiveAudioTap audioTap;
        AudioListener cachedListener;       // 缓存，别每次开录都全场景扫一遍
        float savedListenerVolume = -1f;

        // 停录后把音量从 0 淡回原值的那段斜坡。
        // AudioRenderer.Stop() 的瞬间，输出从离线缓冲交还硬件，缓冲里存着的东西
        // 会一起涌出来 —— 用户听到的就是「从静音到恢复的那一下冲击声」。
        // 所以切之前先把音量压到 0，切完再淡回来。
        float volRampTarget = -1f;          // <0 = 没在淡入
        float volRampStart;
        const float VOL_RAMP_SEC = 0.25f;   // 淡入时长
        const float VOL_RAMP_HOLD = 0.30f;  // 切换后先闷住这么久再淡入
        float[] audioMixBuf;                // 每帧复用：本帧要写出去的 float 交错样本
        int audioShortFrames;               // 缓冲里样本不够、尾部补静音的帧数
        string audioLastErr;
        int audioNextLog = 120;             // 每 120 帧往外吐一次诊断

        // 存文件期间我们自己接管的时间基准，-1 = 没接管（不必还原）。
        int savedCaptureFramerate = -1;

        // ===================== 音轨 =====================
        //
        // 找一个能挂采样器的 AudioListener。
        //
        // **不要每次都 GameObject.FindObjectOfType**：它遍历场景里每一个
        // GameObject 的每一个组件。VaM 场景动辄十万级对象，实测一次 4.1 秒
        // （2026-11-20 20:26:36 原生 audio open → 20:26:40 C# 才打出 audio start），
        // 整段时间主线程被占住 —— 这就是「开始按钮要等好几秒」的真凶。
        //
        // 快路径：AudioListener 几乎总挂在主相机上，Camera.main 走的是 tag 索引，
        // 毫秒级。缓存住之后后续开录零成本；对象被销毁时会退化成 null 自动重找。
        AudioListener FindListenerFast()
        {
            if (cachedListener != null) return cachedListener;

            Camera cam = Camera.main;
            if (cam != null)
            {
                AudioListener a = cam.GetComponent<AudioListener>();
                if (a == null) a = GameObject.FindObjectOfType<AudioListener>();
                if (a == null)
                {
                    // 场景里一个都没有：主相机上加一个，采集才有落点。
                    // VaM 正常不会走到这里，是兜底。
                    a = cam.gameObject.AddComponent<AudioListener>();
                }
                cachedListener = a;
                return a;
            }

            cachedListener = GameObject.FindObjectOfType<AudioListener>();
            return cachedListener;
        }

        // fallback 路径：把采样器挂到 AudioListener 上，靠环形缓冲硬对齐。
        //
        // 静音在这里也不压 AudioListener.volume —— 2026-11-20 20:26 实测过，
        // volume=0 时 filter 拿到的 data 已经是全 0（音量在 filter 之前乘），
        // 采到的就是静音。所以先把音量拉到 1，让 filter 抄到完整波形，
        // 再由它自己把 data 清零来静音。
        bool AttachAudioTap()
        {
            AudioListener probe = null;
            try { probe = FindListenerFast(); } catch (Exception) { }
            if (probe == null)
            {
                SilentErr("VRLive: 场景里没有 AudioListener，录不了声音");
                EndAudioCapture();
                return false;
            }
            try
            {
                audioTap = probe.gameObject.AddComponent<VRLiveAudioTap>();
                audioTap.Open(audioChannels, 2);      // 2 秒环：够主线程慢一拍也不丢
            }
            catch (Exception e)
            {
                SilentErr("VRLive: 音频采样器挂不上 - " + e.Message);
                audioTap = null;
                EndAudioCapture();
                return false;
            }

            savedListenerVolume = AudioListener.volume;
            if (savedListenerVolume < 0.999f)
            {
                try { AudioListener.volume = 1f; } catch (Exception) { }
            }
            return true;
        }

        // 调用点很要紧：必须在 NativeCommand("START ...") **之后**。原生那边是
        // 用它自己刚生成的 g_st.outPath（Saves/VrLive/日期_时分秒.h265）去掉扩展名
        // 再拼 .wav，早于 START 调过来就没有文件名可用。
        void StartAudioCapture()
        {
            if (audioCapturing || audioFileOpen) return;
            if (recordAudioChooser == null || !recordAudioChooser.val) return;

            // 推流和存文件是两条完全独立的采集路线，分在两个函数里，互不调用：
            //   · 存文件：AudioRenderer + captureFramerate，「录制中静音」是它的
            //     副作用，音画按帧同源。这条路上一个字节都不许动 —— 一次改动就能
            //     换来「录完没静音」或者「声音和画面匀速错开」这种要听半小时才发现的问题。
            //   · 推流：没有 capture frame 的概念，AudioRenderer 必然报 0 样本，
            //     所以走 OnAudioFilterRead 实时采。时间轴交给原生按视频 PTS 校正，
            //     这里只管把样本按真实先后送出去（不能按帧切，见 PumpStreamAudio）。
            if (streamHttp)
            {
                StartAudioCaptureStream();
                return;
            }

            // 上一次停录的淡入还没走完就又开录：先把音量跳回原值再清掉斜坡。
            // 留着它会在录制期间继续压音量，采到的样本跟着变小。
            if (volRampTarget >= 0f)
            {
                float back = volRampTarget;
                volRampTarget = -1f;
                try { AudioListener.volume = back; } catch (Exception) { }
            }

            // AudioRenderer 只保证单/双声道。5.1、7.1 下采样是交错的 6/8 声道，
            // 按 2 声道解读会得到一堆快放噪声，不如直接不录。
            AudioSpeakerMode mode = AudioSettings.speakerMode;
            if (mode != AudioSpeakerMode.Mono && mode != AudioSpeakerMode.Stereo)
            {
                SilentErr("VRLive: 音频只支持单声道/双声道，当前是 " + mode + "，本次不录音");
                return;
            }

            audioChannels = (mode == AudioSpeakerMode.Mono) ? 1 : 2;
            audioSampleRate = AudioSettings.outputSampleRate;
            audioBytesSent = 0;
            audioOkFrames = 0;
            audioFallbackFrames = 0;
            audioFailFrames = 0;
            audioLastErr = null;
            audioNextLog = 120;

            // 音轨按「帧」采：每帧拿到的采样数由 Unity 的 capture rate 决定，
            // 而视频按「帧号 × 1/相机帧率」记时。两个速率必须相等，否则
            // 声音和画面会匀速错开 —— 而且不报错，只是越听越不对劲。
            int cf = Time.captureFramerate;
            if (cf <= 0)
            {
                SilentErr("VRLive: 没开帧率锁定（Time.captureFramerate = 0）。AudioRenderer 在这种状态下"
                    + "必然报 0 个样本，采不到任何声音 —— 把锁定帧率设成 " + activeStreamFps + " 才能录。");
            }
            else if (cf != activeStreamFps)
            {
                SilentErr("VRLive: 帧率锁定 " + cf + " ≠ 相机帧率 " + activeStreamFps
                    + "，音轨时长会是视频的 " + cf + "/" + activeStreamFps + " 倍。两个数改成一样。");
            }

            float openT0 = Time.realtimeSinceStartup;
            string r;
            // 不重发：AUDIOOPEN 在原生那边会新建/截断 wav，重发一次等于把刚开的
            // 那个文件再开一遍。开不起来就走下面的降级路径（硬件时钟采集）。
            try { r = NativeCommand("AUDIOOPEN " + audioSampleRate + " " + audioChannels, 3, true); }
            catch (Exception e)
            {
                SilentErr("VRLive: 音轨打开失败 - " + e.Message);
                return;
            }
            float openMs = (Time.realtimeSinceStartup - openT0) * 1000f;

            string ok = FindLine(r, "AUDIOOK ");
            if (ok == null)
            {
                string err = FindLine(r, "ERR ");
                SilentErr("VRLive: 音轨打开失败 - " + (err != null ? err : r));
                return;
            }
            audioFileOpen = true;

            // ── 采集口：优先 AudioRenderer ────────────────────────────
            //
            // 这条路是从 VRRenderer（Eosin 原版）抄来的，三个条件缺一不可：
            //   1) Time.captureFramerate 已经等于相机帧率（StreamStart 里设好了，
            //      上面 cf 那段检查就是在确认它）；
            //   2) AudioRenderer.Start() 之后才取样本数；
            //   3) 每帧先 GetSampleCountForCaptureFrame() 再 Render()。
            //
            // 我们以前试过同一个 API 拿到恒 0，就断定「VaM 不支持」改去用
            // OnAudioFilterRead。看了原版才发现问题在顺序：**captureFramerate == 0
            // 时它必然返回 0** —— 没有锁帧就不存在「capture frame」这个概念。
            // 那次测试正好在还没加 captureFramerate 的版本上做的，属于误判。
            //
            // 顺带把「录制中静音」也解决了：AudioRenderer 一启动，场景音频就改走
            // 离线缓冲，硬件输出当场挂起。原版那个 "Mute All Sound" 选项只在
            // **不录音频**时用（逐个 AudioSource.volume=0 再还原），录音频时全靠
            // Start() 自带的静音。所以这条路不需要压音量，也不需要 filter 里清零。
            float arT0 = Time.realtimeSinceStartup;
            bool arStarted = false;
            try { arStarted = AudioRenderer.Start(); }
            catch (Exception e) { SilentErr("VRLive: AudioRenderer.Start 抛异常 - " + e.Message); }
            // 这个耗时是「开始按钮慢」的头号嫌疑：离线音频管线要重建一次 device。
            // 打出来才知道 4 秒到底花在它身上还是 NativeCommand 上。
            float arMs = (Time.realtimeSinceStartup - arT0) * 1000f;

            if (arStarted)
            {
                audioUseRenderer = true;
                audioRendererZeroFrames = 0;
                audioRendererLogged = false;
                audioRendererRetried = false;
                audioRendererTicks = 0;
                audioZeroSince = -1f;
                audioTap = null;
                // 4 秒的环形队列（48k×2ch×4s = 384000 样本），喂帧偶尔跟不上也不丢。
                audioQueue = new VRLiveAudioQueue();
                audioQueue.Open(4, audioChannels, audioSampleRate);
            }
            else
            {
                // 真跑不起来再退回硬件时钟采集。音画可能漂，但至少有声。
                SilentErr("VRLive: AudioRenderer 启动失败，退回 OnAudioFilterRead（音画可能有漂移）");
                if (!AttachAudioTap()) return;
            }

            audioCapturing = true;

            // 不再「补齐 START 到 AUDIOOPEN 之间的空白」。
            //
            // 原来的做法是按墙钟秒数补一段静音（实测 4.4~4.5 秒、约 850KB）。
            // 这是错的，两个原因：
            //   1. 视频时间轴是「帧号 / 帧率」，音频是「每帧固定 800 个样本」，
            //      两者按构造同步。补进去的静音按墙钟秒算，跟帧号没有对应关系，
            //      补了多少就错位多少。
            //   2. 实测这段静音根本没落进文件：2026-11-20 20:26 那次日志写着
            //      「补静音 4.49 s (862764 字节)」，而 wav 只有 700800 字节
            //      （= 219 帧 × 3200），补的那一块连一个字节都没进去。
            //
            // 正确的对齐方式是：音频只在「真正喂出去一帧」时取一段（RecordFrameAudio
            // 就是挂在喂帧上的），所以音轨的第一条数据天生对应视频的第一帧。
            // START 到 AUDIOOPEN 之间哪怕隔几秒，只要那时没有帧被喂出去，
            // 就没什么需要补的。真正要担心的是反方向（音频先起来、视频后起来），
            // 那部分会在 ReadLatest 里被当「更早的数据」丢掉，也不会多出来。

            // 这一段是排查「静音了但文件是空壳」的唯一线索，必须写进原生日志：
            // C# 这边的 SilentLog/SilentErr 默认全静音，面板在相机运行时也看不见。
            int dspBuf = 0, dspNum = 0;
            try { AudioSettings.GetDSPBufferSize(out dspBuf, out dspNum); } catch (Exception) { }
            NativeLog("audio start: " + audioSampleRate + "Hz " + audioChannels + "ch"
                + " 源=" + (audioUseRenderer ? "AudioRenderer" : "OnAudioFilterRead")
                + " start=" + arStarted
                + " open=" + openMs.ToString("F0") + "ms"
                + " rendererStart=" + arMs.ToString("F0") + "ms"
                + " 原音量=" + savedListenerVolume.ToString("F2")
                + " 当前音量=" + AudioListener.volume.ToString("F2")
                + " captureFramerate=" + Time.captureFramerate
                + " streamFps=" + activeStreamFps
                + " dspBuffer=" + dspBuf + "/" + dspNum
                + " sampleRateCfg=" + AudioSettings.outputSampleRate
                + " dspTime=" + AudioSettings.dspTime.ToString("F3"));

            SilentLog("VRLive: 开始录音 " + audioSampleRate + "Hz " + audioChannels + "ch -> " + ok);
        }

        // ===================== 推流：实时采集 =====================
        //
        // 和上面那条完全隔开，一行都不共用。差别只有三处：
        //   1) 不碰 Time.captureFramerate、不启 AudioRenderer（推流没有 capture frame）；
        //   2) 不按「每帧固定样本数」取，见 PumpStreamAudio；
        //   3) 音画对齐不归这里管 —— 原生拿视频 PTS 当主时钟，按采样数持续往回收。
        void StartAudioCaptureStream()
        {
            if (audioCapturing || audioFileOpen) return;

            AudioSpeakerMode mode = AudioSettings.speakerMode;
            if (mode != AudioSpeakerMode.Mono && mode != AudioSpeakerMode.Stereo)
            {
                SilentErr("VRLive: 音频只支持单/双声道，当前是 " + mode + "，本次不采声音");
                return;
            }

            audioChannels = (mode == AudioSpeakerMode.Mono) ? 1 : 2;
            audioSampleRate = AudioSettings.outputSampleRate;
            audioBytesSent = 0;
            audioOkFrames = 0;
            audioFallbackFrames = 0;
            audioFailFrames = 0;
            audioShortFrames = 0;
            audioLastErr = null;
            audioNextLog = 120;
            audioUseRenderer = false;      // 明确：这条路上没有离线管线
            audioQueue = null;

            // 原生那边按 outMode 自己选路：存文件写 WAV，推流编 AAC 塞进 TS。
            float openT0 = Time.realtimeSinceStartup;
            string r;
            try { r = NativeCommand("AUDIOOPEN " + audioSampleRate + " " + audioChannels, 3, true); }
            catch (Exception e)
            {
                SilentErr("VRLive: 音轨打开失败 - " + e.Message);
                return;
            }
            float openMs = (Time.realtimeSinceStartup - openT0) * 1000f;

            string ok = FindLine(r, "AUDIOOK ");
            if (ok == null)
            {
                string err = FindLine(r, "ERR ");
                SilentErr("VRLive: 音轨打开失败 - " + (err != null ? err : r));
                return;
            }
            audioFileOpen = true;

            if (!AttachAudioTap()) return;
            // 推流不外放静音：声音要送到头显，PC 这边想听就听。默认值是 true
            // （存文件那条靠它实现「录制中静音」），这里显式关掉，别让推流时
            // PC 突然没声 —— 那个现象和「推流没声音」完全一样，会把人带偏。
            audioTap.muteOutput = false;

            audioCapturing = true;

            // SilentLog 被 DEBUG_LOG 挡着（默认 false），这条必须真进 output_log。
            NativeLog("audio start (ts): " + audioSampleRate + "Hz " + audioChannels + "ch"
                + " open=" + openMs.ToString("F0") + "ms"
                + " captureFramerate=" + Time.captureFramerate
                + " streamFps=" + activeStreamFps
                + " 电平=" + audioTap.LevelDb().ToString("F1") + "dB");
        }

        // 一次最多搬多少（单声道样本数）。8192 @48k = 170ms，
        // 够吃掉主线程卡两三帧的积压，也不至于一口气塞爆原生那条 TCP。
        const int STREAM_PUMP_SAMPLES = 8192;
        const int STREAM_PUMP_PASSES = 8;

        // 推流每帧搬一次：把采样器里攒下的样本按真实先后整段送出去。
        //
        // **不能像存文件那样按 1/fps 取固定长度**。存文件时 captureFramerate 把
        // 每帧的样本数钉死了，按帧取天然等于按时间取；推流没有锁帧，实际出帧率
        // 随场景在 20~40 之间飘，按帧取就是把声音拉长压短 —— 60ms 一帧时音频
        // 变成 0.55 倍速，听感是低沉的慢放。这里只认「采样器里实际攒了多少」。
        void PumpStreamAudio()
        {
            if (audioTap == null) return;
            int ch = audioChannels;
            int perPass = STREAM_PUMP_SAMPLES * ch;
            // 落后超过 1 秒说明主线程被卡住了：快进到最近，别让延迟累积。
            int maxBacklog = Mathf.Max(perPass, audioSampleRate * ch);
            if (audioMixBuf == null || audioMixBuf.Length < perPass) audioMixBuf = new float[perPass];
            if (audioPcmBytes == null || audioPcmBytes.Length < perPass * 2)
                audioPcmBytes = new byte[perPass * 2];

            int total = 0;
            for (int pass = 0; pass < STREAM_PUMP_PASSES; pass++)
            {
                int got = audioTap.ReadOldest(audioMixBuf, perPass, maxBacklog);
                if (got <= 0) break;

                for (int i = 0; i < got; i++)
                {
                    int smp = Mathf.RoundToInt(audioMixBuf[i] * maxShort);
                    if (smp > 32767) smp = 32767;
                    else if (smp < -32768) smp = -32768;
                    audioPcmBytes[i * 2] = (byte)(smp & 0xFF);
                    audioPcmBytes[i * 2 + 1] = (byte)((smp >> 8) & 0xFF);
                }
                SendAudioToNative(got * 2);
                total += got;
                audioOkFrames++;
                if (got < perPass) break;      // 抽干了
            }

            if (total > 0 && audioOkFrames >= audioNextLog)
            {
                audioNextLog = audioOkFrames + 120;
                NativeLog("audio pump (ts): ok=" + audioOkFrames + " fail=" + audioFailFrames
                    + " 本次=" + total + " 样本 bytes=" + audioBytesSent
                    + " 电平=" + audioTap.LevelDb().ToString("F1") + "dB");
            }
        }

        // 收尾必须是幂等的：Stop 和 Abort 都会走到这里，中途出错时
        // audioCapturing 可能已经自己置假，但文件还开着。
        //
        // 而且「audioCapturing 为假」并不代表已经收干净了：采集一旦抛异常就会把它
        // 置假，可采样器还挂在 AudioListener 上、音量还是 0 —— 这些都得在这里还原。
        void EndAudioCapture(bool skipNative = false)
        {
            if (!audioCapturing && !audioFileOpen && audioTap == null && !audioUseRenderer) return;

            audioCapturing = false;
            bool wasRenderer = audioUseRenderer;    // 下面会清零，日志要记原始的
            float eT0 = Time.realtimeSinceStartup;

            // AudioRenderer.Stop() 会把音频输出从离线缓冲交还给硬件 —— 这一步同时
            // 就是「解除静音」。放在最前面，别让异常路径把用户永远留在无声状态。
            //
            // 但直接切会「啵」一下：切回的瞬间硬件拿到的是离线缓冲里剩下的内容，
            // 全音量涌出来。所以先把音量压 0 再切，切完由 Update 里的斜坡淡回去。
            if (audioUseRenderer)
            {
                audioUseRenderer = false;
                float volBefore = 1f;
                try { volBefore = AudioListener.volume; } catch (Exception) { }
                try { AudioListener.volume = 0f; } catch (Exception) { }
                try { AudioRenderer.Stop(); } catch (Exception) { }
                if (volBefore > 0.001f)
                {
                    volRampTarget = volBefore;
                    volRampStart = Time.realtimeSinceStartup + VOL_RAMP_HOLD;
                }
            }
            float eStopMs = (Time.realtimeSinceStartup - eT0) * 1000f;

            DisposeRenderBufs();
            if (audioQueue != null)
            {
                try { audioQueue.Close(); } catch (Exception) { }
                audioQueue = null;
            }

            // 采样器直接摘掉：它内部没有需要抽干的积压，删了就不再收数据。
            // 以前用 AudioRenderer 时必须先抽干再 Stop，否则恢复输出的一瞬间
            // 会把缓冲里剩的几秒一次性倒出来（用户听到「停了之后又响几秒」）——
            // 现在这条路不存在了，摘掉组件即可。
            if (audioTap != null)
            {
                VRLiveAudioTap t = audioTap;
                audioTap = null;
                try { t.Close(); } catch (Exception) { }
                try { Destroy(t); } catch (Exception) { }
            }

            // 静音是采样器在 filter 里清零做的。但如果上面为了采集把音量拉到了 1，
            // 这里必须还原成用户原来的值。
            if (savedListenerVolume >= 0f)
            {
                try { AudioListener.volume = savedListenerVolume; } catch (Exception) { }
                savedListenerVolume = -1f;
            }

            audioMixBuf = null;
            float eCleanMs = (Time.realtimeSinceStartup - eT0) * 1000f;

            // 退出路径（skipNative）不写诊断：那时 NativeCommand 可能正卡在
            // 断开/唤醒上，多一条往返只是给退出加一道可能的阻塞。
            if (!skipNative)
            {
                if (audioBytesSent == 0)
                    NativeLog("audio end: 0 字节 | ok=" + audioOkFrames + " fb=" + audioFallbackFrames
                        + " fail=" + audioFailFrames + " | 停=" + eStopMs.ToString("F0")
                        + " 清=" + eCleanMs.ToString("F0") + "ms"
                        + (audioLastErr != null ? " | err=" + audioLastErr : ""));
                else
                {
                    // 秒数是音画对不对得上的唯一硬指标：应该等于「视频帧数 / 相机帧率」。
                    int bps = audioSampleRate * audioChannels * 2;
                    double sec = bps > 0 ? (double)audioBytesSent / bps : 0.0;
                    NativeLog("audio end: " + audioBytesSent + " 字节 = " + sec.ToString("F2") + " s | 源="
                        + (wasRenderer ? "AudioRenderer" : "OnAudioFilterRead") + " ok="
                        + audioOkFrames + " 补零=" + audioShortFrames + " fail=" + audioFailFrames
                        + " | 停=" + eStopMs.ToString("F0") + " 清=" + eCleanMs.ToString("F0") + "ms");
                }
            }

            if (audioFileOpen)
            {
                audioFileOpen = false;
                // 原生收到这条才会 fseek 回去补 RIFF/data 两个长度，
                // 少了它文件头里的尺寸是 0，多数播放器直接拒播。
                if (!skipNative)
                {
                    // 这里曾经是 NativeSend（只发不收），依据是「原生的 AUDIOCLOSE
                    // 不回包」—— 那条依据过时了：现在的原生分支会回一行 AUDIOCOK。
                    //
                    // 后果不是多一行日志那么轻：AUDIOCLOSE 是停止流程的第一条命令，
                    // 它的 AUDIOCOK 没人读，紧跟着的 STOP 就把这行当成自己的回包
                    // （AUDIOCOK 在终止符白名单里），真正的 STOPOK 留在缓冲区。
                    // 从此每条命令都错位一格 —— 下一次按开始读到的是上一轮的尾巴，
                    // 表现就是「第一次按开始没反应，第二次报回包错位」。
                    // 白名单里早就有 AUDIOCOK 了，说明当时是想读的，只是没改这里。
                    try { NativeCommand("AUDIOCLOSE", 3, true); } catch (Exception) { }
                }
                SilentLog("VRLive: 录音结束，共 " + audioBytesSent + " 字节 PCM");
            }
        }

        // ── AudioRenderer 采集（正路） ──────────────────────────────
        //
        // Unity 文档（2018.1 版）对这两个 API 的原文：
        //   「GetSampleCountForCaptureFrame 返回自上次 Render 以来累积的样本数，
        //     取决于帧捕获率；**引擎不在录制模式时返回 0**。」
        //   「每帧都要调 Render，包括报 0 的帧 —— 跳过的帧 Unity 直接丢弃音频。」
        //
        // 「引擎不在录制模式」才是关键：AudioRenderer.Start() 只有在真的把引擎切进
        // 录制模式时才返回 true，返回 false 就等于这个数永远是 0。
        // 顺带一提，2018.1 里没有 Time.captureDeltaTime（CS117 实测），样本数只看
        // captureFramerate / deltaTime。
        //
        // 之前踩过的两个坑：
        //   1. 把 Render 挂在「喂帧」处。闸门拦掉的帧根本没机会 Render，音频被丢。
        //   2. 怕丢帧就用 rate/fps 顶替 0，传给 Render 的 buffer 长度是 1600，而 Unity
        //      认为这帧该出 0 个 —— 长度对不上，读指针被推过头，累积永远起不来。
        //
        // 现在的口径：
        //   · 每帧（OnPreRender）调一次，报 0 就传长度 0 的 buffer，让它自己攒；
        //   · 连续 3 秒（墙钟）全 0 就 Stop/Start 重启一次（清掉卡死的累积器）；
        //   · 重启后 8 秒还全 0，说明这套 Unity 确实不支持，退回 OnAudioFilterRead；
        //   · 拿到的样本 Push 进队列，喂帧时从队头按 1/fps 取 —— 视频一帧对音频一帧。
        void AudioRendererTick()
        {
            int perFrame = 0;
            try { perFrame = AudioRenderer.GetSampleCountForCaptureFrame(); }
            catch (Exception e)
            {
                audioFailFrames++;
                if (audioLastErr == null)
                {
                    audioLastErr = e.Message;
                    NativeLog("audio 取样本数异常: " + e.Message);
                }
                if (audioFailFrames > 30) audioCapturing = false;
                return;
            }

            audioRendererTicks++;

            // 判「它到底会不会出数」不能按帧数算：8K 一帧要一秒，120 帧就是两分钟，
            // 那段音轨早废了。所以用墙钟 —— 三秒还全是 0 就动作。
            if (perFrame <= 0)
            {
                audioRendererZeroFrames++;
                if (audioZeroSince < 0f) audioZeroSince = Time.realtimeSinceStartup;
            }
            else
            {
                // 只在「卡了半秒以上」时才记一行。AudioRenderer 是按整块 DSP buffer
                // (1024) 交样本的，800/帧 摊下去本来就会隔几帧报一次 0 —— 每帧打一行
                // 会刷出上万行日志，把有用的东西全埋掉。
                if (audioRendererZeroFrames > 0 && audioZeroSince >= 0f
                    && Time.realtimeSinceStartup - audioZeroSince > 0.5f)
                {
                    NativeLog("audio renderer: 报 0 了 " + audioRendererZeroFrames
                        + " 帧后开始出数 perFrame=" + perFrame
                        + "（累计 " + (Time.realtimeSinceStartup - audioZeroSince).ToString("F1") + "s）"
                        + " tick=" + audioRendererTicks);
                }
                audioRendererZeroFrames = 0;
                audioZeroSince = -1f;
            }

            if (audioZeroSince >= 0f)
            {
                float zeroFor = Time.realtimeSinceStartup - audioZeroSince;

                // 三秒一个样本都不给，基本可以断定累积器卡住了：上一轮用超长 buffer
                // 调 Render 会把读指针推过写指针，之后 Unity 只能一直返回 0。
                // 没有 reset 接口，唯一手段是 Stop 再 Start。只试一次。
                if (!audioRendererRetried && zeroFor > 3f)
                {
                    audioRendererRetried = true;
                    bool again = false;
                    try { AudioRenderer.Stop(); } catch (Exception) { }
                    try { again = AudioRenderer.Start(); } catch (Exception) { }
                    audioZeroSince = Time.realtimeSinceStartup;
                    NativeLog("audio renderer: 前 3 秒全 0，重启一次 -> " + again
                        + " dspTime=" + AudioSettings.dspTime.ToString("F3")
                        + " 音量=" + AudioListener.volume.ToString("F2"));
                    return;
                }

                // 重启过还是不出数：这套 Unity 的 AudioRenderer 就是不工作。
                // 别让音轨变成一段纯静音（那比快放更难查），退回硬件时钟采样。
                if (zeroFor > 8f)
                {
                    NativeLog("audio renderer: 重启后仍全 0 captureFramerate=" + Time.captureFramerate
                        + " deltaTime=" + Time.deltaTime.ToString("F5")
                        + " dspTime=" + AudioSettings.dspTime.ToString("F3")
                        + " 音量=" + AudioListener.volume.ToString("F2")
                        + " -> 退回 OnAudioFilterRead");
                    try { AudioRenderer.Stop(); } catch (Exception) { }
                    audioUseRenderer = false;
                    audioQueue = null;
                    DisposeRenderBufs();
                    if (!AttachAudioTap()) audioCapturing = false;
                    return;
                }
            }

            int count = perFrame * audioChannels;
            if (count < 0 || count > 262144) return;

            Unity.Collections.NativeArray<float> buf;
            try { buf = GetRenderBuf(count); }
            catch (Exception e)
            {
                audioFailFrames++;
                if (audioLastErr == null)
                {
                    audioLastErr = e.Message;
                    NativeLog("audio 缓冲区分配失败: " + e.Message);
                }
                if (audioFailFrames > 30) audioCapturing = false;
                return;
            }

            try { AudioRenderer.Render(buf); }
            catch (Exception e)
            {
                audioFailFrames++;
                if (audioLastErr == null)
                {
                    audioLastErr = e.Message;
                    NativeLog("audio Render 抛异常: " + e.Message);
                }
                if (audioFailFrames > 30) audioCapturing = false;
                return;
            }

            if (count <= 0) return;                 // 报 0 的帧：Render 过了就行，没数据可收
            if (audioQueue != null) audioQueue.Push(buf, count);

            if (!audioRendererLogged)
            {
                audioRendererLogged = true;
                NativeLog("audio renderer: perFrame=" + perFrame + " ch=" + audioChannels
                    + " captureFramerate=" + Time.captureFramerate
                    + " deltaTime=" + Time.deltaTime.ToString("F5"));
            }
        }

        // 按长度缓存 NativeArray。样本数会在 0 / rate-fps*ch 之间跳，每帧新建一个
        // Persistent 分配太浪费，而且漏 Dispose 一次就是一块永久泄漏。
        Unity.Collections.NativeArray<float> GetRenderBuf(int count)
        {
            if (audioRenderBufs == null)
                audioRenderBufs = new Dictionary<int, Unity.Collections.NativeArray<float>>();
            Unity.Collections.NativeArray<float> b;
            if (audioRenderBufs.TryGetValue(count, out b) && b.IsCreated) return b;
            b = new Unity.Collections.NativeArray<float>(count, Unity.Collections.Allocator.Persistent);
            audioRenderBufs[count] = b;
            return b;
        }

        void DisposeRenderBufs()
        {
            if (audioRenderBufs == null) return;
            foreach (KeyValuePair<int, Unity.Collections.NativeArray<float>> kv in audioRenderBufs)
            {
                try { if (kv.Value.IsCreated) kv.Value.Dispose(); } catch (Exception) { }
            }
            audioRenderBufs.Clear();
        }

        // 每帧抓一段音频，长度严格等于「视频一帧」的时长。
        //
        // 时间轴是「帧号 / 相机帧率」，所以每帧必须恰好写 rate/fps 个样本 ——
        // 多一个少一个都会让音轨和画面匀速错开，而且不报错，只是越听越不对。
        //
        // 取的是采样器里「最新」的那一段，不是最早的那段。原因：渲染一帧要 60ms
        // 而画面只推进 1/60 秒，音频线程在这 60ms 里照样吐满一整块；取最旧会让
        // 声音越落越远，取最新则永远贴着「此刻」这一帧。
        void RecordFrameAudio()
        {
            if (!audioCapturing) return;
            // 推流走另一条：不按帧切样本数（下面 perFrame 那套只对锁帧的存文件成立）。
            if (streamHttp) { PumpStreamAudio(); return; }
            // renderer 路径也要走这里：AudioRenderer 只负责「把声音按帧渲出来」，
            // 真正写进 wav 还是按视频帧的长度来取（见下面的 ReadOldest）。
            if (!audioUseRenderer && audioTap == null) return;

            int perFrame = Mathf.RoundToInt(audioSampleRate / (float)Mathf.Max(1, activeStreamFps));
            if (perFrame <= 0) return;
            int count = perFrame * audioChannels;
            // 48000/15fps = 3200 样本/帧是正常上界；上万说明帧率配错了，
            // 这时候写下去只会得到一段时长离谱的音轨。
            if (count > 262144)
            {
                if (audioLastErr == null)
                {
                    audioLastErr = "单帧采样数异常 " + count;
                    NativeLog("audio 单帧采样数异常 " + count + "（fps=" + activeStreamFps + "），本帧丢弃");
                }
                return;
            }

            if (audioMixBuf == null || audioMixBuf.Length < count) audioMixBuf = new float[count];

            int got = 0;
            try
            {
                // renderer 路径取「最旧」：队列里是按真实先后排的，取最旧才能保证
                // 音轨第 N 段就是视频第 N 帧那一刻的声音。tap 路径取「最新」，因为
                // 那里的数据是硬件时钟推进的，积压会越落越远。
                if (audioUseRenderer)
                    got = (audioQueue != null) ? audioQueue.ReadOldest(audioMixBuf, count) : 0;
                else
                    got = audioTap.ReadLatest(audioMixBuf, count);
            }
            catch (Exception e)
            {
                audioFailFrames++;
                if (audioLastErr == null)
                {
                    audioLastErr = e.Message;
                    NativeLog("audio 读取抛异常: " + e.Message);
                }
                if (audioFailFrames > 30) audioCapturing = false;
                return;
            }
            if (got < count)
            {
                // 采样器还没吐够（刚开录的头一帧、或音频线程被卡住）。
                // 尾部补静音而不是丢掉这一帧：少写一帧，后面每一帧都会错位。
                for (int k = got; k < count; k++) audioMixBuf[k] = 0f;
                audioShortFrames++;
            }

            audioOkFrames++;

            int n = count * 2;
            if (audioPcmBytes == null || audioPcmBytes.Length < n) audioPcmBytes = new byte[n];

            // float（-1..1）转 s16le。夹到 short 的两端而不是让位截断 ——
            // 后者会把 +1.0 变成 -32768，听感上是「啪」的一声爆音。
            for (int i = 0; i < count; i++)
            {
                int smp = Mathf.RoundToInt(audioMixBuf[i] * maxShort);
                if (smp > 32767) smp = 32767;
                else if (smp < -32768) smp = -32768;
                audioPcmBytes[i * 2] = (byte)(smp & 0xFF);
                audioPcmBytes[i * 2 + 1] = (byte)((smp >> 8) & 0xFF);
            }

            SendAudioToNative(n);

            // 每 120 帧（约 2~7 秒）往外吐一次，开相机时我从外面读原生日志就能看到。
            if (audioOkFrames >= audioNextLog)
            {
                audioNextLog = audioOkFrames + 120;
                NativeLog("audio pump: ok=" + audioOkFrames + " 补零=" + audioShortFrames
                    + " fail=" + audioFailFrames + " perFrame=" + perFrame
                    + " bytes=" + audioBytesSent
                    + " 队列=" + (audioQueue != null ? audioQueue.Backlog.ToString() : "-")
                    + " 电平=" + (audioTap != null ? audioTap.LevelDb().ToString("F1") : "-") + "dB");
            }
        }

        // 只写不读：原生对 AUDIO 不回包（和 FEED 同理），所以这里绝不能等回复。
        // 写失败只把采集关掉，文件句柄留给 EndAudioCapture 收 —— 否则
        // AudioRenderer 会一直停在"静音"状态里，录制结束也不恢复。
        void SendAudioToNative(int n)
        {
            lock (nativeLock)
            {
                try
                {
                    if (nativeStream == null)
                    {
                        if (audioLastErr == null)
                        {
                            audioLastErr = "控制通道已断开";
                            NativeLog("audio 发送失败: nativeStream 为 null");
                        }
                        return;
                    }
                    byte[] head = Encoding.UTF8.GetBytes("AUDIO " + n + "\n");
                    nativeStream.Write(head, 0, head.Length);
                    nativeStream.Write(audioPcmBytes, 0, n);
                    audioBytesSent += n;
                }
                catch (Exception e)
                {
                    audioFailFrames++;
                    if (audioLastErr == null)
                    {
                        audioLastErr = e.Message;
                        NativeLog("audio 写入中断: " + e.Message);
                    }
                    if (audioFailFrames > 30) audioCapturing = false;
                }
            }
        }
    }
}
