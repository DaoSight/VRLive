// VRLive —— 独立的辅助类：音频采样器、AudioRenderer 中间队列。
// 这两个类是挂在 GameObject 上的 MonoBehaviour / 纯缓冲区，不属于 VRLive 本体。
// 原始文件里它们就在 namespace 之外，保持原样以免改全名。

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

// ===================== 音频采样器 =====================
//
// 挂在带 AudioListener 的 GameObject 上，OnAudioFilterRead 拿到的是整个游戏的
// 最终混音 —— 这是唯一在这套环境里稳定可用的采集口。
//
// 环形缓冲只留最近一小段，主线程每帧取最新的 N 个样本。取最新而不是最旧：
// 渲染一帧要 60ms 而画面只推进 1/60 秒，取最旧会让声音越落越远，
// 取最新则永远贴着「此刻」这一帧。
public class VRLiveAudioTap : MonoBehaviour
{
    float[] ring;
    int mask;                    // 容量 - 1（容量取 2 的幂，取模退化成按位与）
    int wr, rd;                  // 单调递增的读写游标
    long absSum;                 // 采样绝对值累加，用来算电平（诊断）
    long absCount;
    int dropped;                 // 缓冲满被丢弃的样本数

    readonly object gate = new object();

    public void Open(int channels, int seconds)
    {
        int want = 8192;
        int target = 48000 * Mathf.Max(1, seconds) * Mathf.Max(1, channels);
        while (want < target) want <<= 1;
        ring = new float[want];
        mask = want - 1;
        wr = 0; rd = 0;
        absSum = 0; absCount = 0; dropped = 0;
    }

    public void Close()
    {
        lock (gate) { ring = null; }
    }

    // 录制期间把扬声器静音。**必须在这里做，不能压 AudioListener.volume**：
    // 实测 volume=0 时 filter 拿到的 data 已经是全 0（音量在 filter 之前乘），
    // 那样采到的是静音，录出来的 wav 无声。
    // 先抄进环形缓冲，再清零 —— 拿到的永远是完整波形。
    public bool muteOutput = true;

    void OnAudioFilterRead(float[] data, int channels)
    {
        if (ring == null) return;
        int n = data.Length;
        lock (gate)
        {
            if (ring == null) return;
            for (int i = 0; i < n; i++)
            {
                float v = data[i];
                ring[wr & mask] = v;
                wr++;
                if (v < 0f) v = -v;
                absSum += (long)(v * 1000f);
                absCount++;
            }
            // 音频线程按硬件时钟每 21ms 吐一块，主线程一帧可能要 60ms ——
            // 缓冲迟早会满，满了丢最旧的，保证读端拿到的总是最近的。
            if (wr - rd > ring.Length)
            {
                int over = (wr - rd) - ring.Length;
                rd += over;
                dropped += over;
            }
        }
        // 抄完了才清：这一步就是「录制时听不到声音」的全部实现。
        if (muteOutput) Array.Clear(data, 0, n);
    }

    // 取最近 n 个交错样本，返回实际取到的数量（读完即丢弃更早的）。
    public int ReadLatest(float[] dst, int n)
    {
        lock (gate)
        {
            if (ring == null) return 0;
            int used = wr - rd;
            if (used <= 0) return 0;
            int take = used < n ? used : n;
            int start = wr - take;
            for (int i = 0; i < take; i++) dst[i] = ring[(start + i) & mask];
            rd = wr;
            return take;
        }
    }

    // 推流专用：按真实先后取最旧的 n 个。
    //
    // 和 ReadLatest 的区别是「不能跳」。推流没有锁帧，主线程一帧可能 20ms 也可能
    // 80ms，取最新会把中间那段丢掉、音频出现断口；取最旧才能保证送出去的样本
    // 连续。只有积压超过 maxBacklog（主线程被卡住好几帧）才快进一次，
    // 宁可丢一点也不要让延迟一直累积 —— 直播里累积的延迟是修不回来的。
    public int ReadOldest(float[] dst, int n, int maxBacklog)
    {
        lock (gate)
        {
            if (ring == null) return 0;
            int used = wr - rd;
            if (used <= 0) return 0;
            if (maxBacklog > 0 && used > maxBacklog) rd = wr - maxBacklog;
            used = wr - rd;
            int take = used < n ? used : n;
            for (int i = 0; i < take; i++) dst[i] = ring[(rd + i) & mask];
            rd += take;
            return take;
        }
    }

    // 最近这段的平均电平（dBFS），用来在日志里判断「到底录到声音没有」。
    public float LevelDb()
    {
        lock (gate)
        {
            if (absCount <= 0) return -120f;
            float avg = (float)((double)absSum / absCount) / 1000f;
            if (avg < 0.00001f) return -120f;
            return 20f * Mathf.Log10(avg);
        }
    }
}

// ===================== AudioRenderer 的中间队列 =====================
//
// AudioRenderer 每帧渲出来的样本先落到这里，等「喂一帧视频」时再按 1/fps 的长度取。
//
// 为什么非得隔这一层：AudioRenderer 要求每帧都 Render（跳过的帧 Unity 直接丢音频），
// 而视频只在渲染闸门放行时才喂一帧 —— 两边帧数不一定相等。中间放个环形队列，
// 采样按渲染帧走、取用按喂帧走，谁快了都不会污染另一条时间轴。
//
// 读端取「最旧」而不是「最新」：队列里的先后就是真实时间先后，取最旧才能保证
// 音轨第 N 段对得上视频第 N 帧。只有积压超过容量才丢最旧的（那说明喂帧大幅落后，
// 此时保连续性比保绝对位置更重要）。
//
// Push 在 OnPreRender、ReadOldest 在 Update，都是主线程，不需要加锁。
public class VRLiveAudioQueue
{
    float[] ring;
    int mask;
    long wr, rd;

    public void Open(int seconds, int channels, int sampleRate)
    {
        int want = 4096;
        long target = (long)Mathf.Max(1, sampleRate) * Mathf.Max(1, seconds) * Mathf.Max(1, channels);
        while (want < target && want < (1 << 26)) want <<= 1;
        ring = new float[want];
        mask = want - 1;
        wr = 0;
        rd = 0;
    }

    public void Close()
    {
        ring = null;
    }

    public void Push(Unity.Collections.NativeArray<float> src, int n)
    {
        if (ring == null || n <= 0) return;
        for (int i = 0; i < n; i++) ring[(int)(wr++ & mask)] = src[i];
        long over = (wr - rd) - ring.Length;
        if (over > 0) rd += over;
    }

    // 取最早攒下的 n 个交错样本；不够就返回实际数量，由调用方补静音。
    public int ReadOldest(float[] dst, int n)
    {
        if (ring == null) return 0;
        long used = wr - rd;
        if (used <= 0) return 0;
        int take = used < n ? (int)used : n;
        for (int i = 0; i < take; i++) dst[i] = ring[(int)((rd + i) & mask)];
        rd += take;
        return take;
    }

    // 当前积压的样本数。写进日志：持续增长说明喂帧跟不上渲染帧。
    public int Backlog
    {
        get
        {
            if (ring == null) return 0;
            long d = wr - rd;
            return d > int.MaxValue ? int.MaxValue : (int)d;
        }
    }
}

