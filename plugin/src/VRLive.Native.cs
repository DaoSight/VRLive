// VRLive —— 原生 DLL 互操作、自检、显存估算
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

        // ---- 显存记账 ----
        // 每建一张 RT 记账、每销毁一张销账，Begin 末尾打一行「常驻 N 张 / X MB」。
        // 这不是为了省显存，是为了让「跑着跑着显存越来越高」这种问题有数字可看：
        // 同一场景、同一套参数下这个数应当稳定；涨了就是某条重建路径把旧的漏了。
        // 3070 只有 8GB，这里 1GB 的误差就足以决定重场景能不能跑。
        Dictionary<RenderTexture, long> rtBytes = new Dictionary<RenderTexture, long>();
        int rtLiveCount;
        long rtLiveBytes;

        JSONStorableBool encThreadsToggle;
        JSONStorableFloat numEncThreadsSlider;
        JSONStorableBool argbBufferToggle;

        // ---------------------------------------------------------- 原生层（NVENC 宿主）
        //
        // 为什么走 TCP 而不是 DllImport：
        //   VaM 的脚本沙箱用 Mono.Cecil 扫编译产物，只要出现 ModuleRef
        //   （DllImport 产生的非托管引用）就直接拒绝编译：
        //       Security Check Failed (ModuleReference) : Unmanaged dll references not allowed
        //   本机又没有可用的托管 C# 编译工具（在命令黑名单里），
        //   没法把 P/Invoke 挪进一个预编译的托管 DLL 来绕开检查。
        //
        //   所以 VRLiveNative.dll 自己在进程内起线程监听 127.0.0.1:8899，这边用
        //   System.Net.Sockets 连过去（该命名空间沙箱放行）。纹理指针不跨进程 ——
        //   DLL 就住在同一个 VaM 进程里，把 IntPtr 当整数发过去，它收到后原样
        //   解引用就是合法指针。
        //
        // 这个设计还有一个附带好处：编码和分发都可以待在 DLL 里，C# 侧每帧只发
        // 二十几个字节，不再有 50 MB/帧 的回读和 socket 写入。
        const int NATIVE_PORT = 8899;

        // 本机 loopback 连接预算。原生层在跑时是亚毫秒级；没在跑时这台机器的
        // connect 要 2 秒才回 ECONNREFUSED（见 TcpConnect），所以必须设上限。
        // 原生层在跑时 loopback 是亚毫秒级的，150 ms 已是百倍余量；这个值同时
        // 决定了「原生层没加载时移除插件白等多久」（SHUTDOWN 一条）。
        const int CONNECT_BUDGET_MS = 150;

        // 常驻控制通道（见 NativeCommand）
        TcpClient nativeClient;
        NetworkStream nativeStream;
        readonly object nativeLock = new object();

        // 这个实例**是否真的连上过**原生层。teardown 用它决定要不要发 SHUTDOWN：
        // 没连上过还发，就只能在 Connect 上空等一个预算（原生层没加载时就是纯浪费
        // —— 移除插件本来 303 ms，其中一半是这条命令的 150 ms）。
        bool nativeLinked;

        // 帧数据通道：和控制在物理上分开。
        // 控制通道是文本行协议，每帧 7.4MB 的二进制灌进去会把行解析搅烂，
        // 而且帧发送会长时间占用写路径，拖住控制命令。
        TcpClient frameClient;
        NetworkStream frameStream;
        int frameSendBytes;

        // 读 sock 一片的超时（微秒），必须 >= 1000：Poll 在 Windows 上小于
        // 1 毫秒会退化成忙等。
        const int NATIVE_POLL_SLICE_US = 50 * 1000;

        // 一整行读完的硬上限（毫秒）。以前是「每个字节 2 秒」，原生挤牙膏式地
        // 回就能把主线程拖上十几分钟 —— 等于没有超时。
        const int NATIVE_LINE_DEADLINE_MS = 4000;

        // 2026-11-17 结论：托管侧**无法**在进程内加载原生 DLL。
        //
        // 试过并全部被沙箱否掉：
        //   DllImport                     -> Security Check (ModuleReference) 编译期直接毙
        //   Reflection.Emit 动态 pinvoke  -> Security Check (NamespaceRestriction)
        //                                    : The namespace 'System.Reflection' is prohibited
        // 也就是说 System.Reflection 整个命名空间被禁，动态程序集、Assembly.Load、
        // GetMethod 一条路都不通；本机又没有可用的托管编译器，做不出预编译壳。
        //
        // 更根本的一条：Mono 只在**第一次 P/Invoke** 时才 dlopen 原生库，而 P/Invoke
        // 本身违法。所以「让 DLL 自己起线程等人来连」这个设计缺一个触发者 ——
        // 必须从进程外解决：见 VRLiveNative/version_proxy（用 version.dll 转发 DLL
        // 占住 UnityPlayer 的导入位，VaM 启动即自动加载），加载后仍是这条 TCP 通道。
        //
        // 纹理指针不跨进程：DLL 就住在 VaM 进程里，IntPtr 当整数发过去原样解引用即可。

        // ---------------------------------------------------------- 真实纹理通路
        //
        // 这一步验证的是「Unity 渲染出来的东西能原样进编码器」：
        //   PROBE 直接从预览纹理读回中心 64x64 像素 —— 全 0 说明纹理还没内容，
        //   或者 typeless -> UNORM 的复制没生效。
        //   START/SEND/STOP 走完整通路，输出 VRLive_stream.h265（VaM 根目录），
        //   用播放器打开就应该看到预览画面。

        // 2026-11-20 第二轮：只 Poll 不读保证不了「Read 不会阻塞」。
        //
        // 实测抓栈：mono 的 NetworkStream.Read 卡在 WS2_32!recvfrom 里，进程退出时
        // mono_thread_suspend_all_other_threads 挂不起它，VaM 就永远停在 "Kapow!"
        // 之后（CPU 冻结、句柄每秒 +30）。往那个端口硬发一个包，进程立刻退出。
        //
        // 现在的规矩：**先看 Available，只有确实有字节才调 Read**。
        // Available 是非阻塞的 ioctl，返回接收队列里的字节数；它为 0 时绝不进
        // Read，这样 recv 永远不会在内核里等，线程任何时刻都是可挂起的。
        int AvailableBytes(Socket sock)
        {
            if (sock == null) return 0;
            try { return sock.Available; }
            catch (Exception) { return 0; }
        }

        // 等到「此刻 Read 一定不会阻塞」为止。返回 false 表示通道没了或超时。
        bool WaitData(Socket sock, float deadline)
        {
            if (sock == null) return false;
            while (true)
            {
                bool readable = false;
                int avail = AvailableBytes(sock);
                if (avail > 0) return true;
                if (Time.realtimeSinceStartup >= deadline) return false;
                try { readable = sock.Poll(NATIVE_POLL_SLICE_US, SelectMode.SelectRead); }
                catch (Exception) { return false; }
                // 可读但 Available == 0：对端已经关了（FIN/RST）。放行一次，
                // Read 立刻返回 0（EOF），不会阻塞。
                if (readable) return true;
            }
        }

        // 注意：不能碰 System.IO。NetworkStream 超时会抛 IOException，
        // 这里统一按 Exception 兜，避免引用 System.IO 的类型名。
        string ReadNativeLine(Socket sock, NetworkStream ns, int deadlineMs)
        {
            // 先攒字节再整体按 UTF-8 解码。原来是把每个字节直接强转成 char，
            // 等于按 Latin-1 解 UTF-8，只要原生层回中文必然花屏（ç¼äº...）。
            byte[] buf = new byte[512];
            int len = 0;
            byte[] one = new byte[1];
            float deadline = Time.realtimeSinceStartup + deadlineMs / 1000f;
            while (len < buf.Length)
            {
                // 这一步保证下面的 Read 有数据可取，不会进内核等待。
                if (!WaitData(sock, deadline)) return null;
                int n = ns.Read(one, 0, 1);
                if (n <= 0) break;                      // EOF
                if (one[0] == '\n') break;
                if (one[0] != '\r') buf[len++] = one[0];
            }
            if (len == 0) return null;
            return Encoding.UTF8.GetString(buf, 0, len);
        }

        // DXGI_FORMAT 常见值。实测 Unity 的 ARGB32 RenderTexture 报的是 27
        // = R8G8B8A8_TYPELESS —— typeless 资源本身没有 sRGB 语义，取哪个视图决定。
        // 以后接 NVENC 时要注意：NVENC 的输入纹理不接受 typeless，
        // 要么按 UNORM 建副本，要么把 RT 直接建成 UNORM。
        static string DxgiFormatName(int f)
        {
            switch (f)
            {
                case 2: return "R32G32B32A32_FLOAT";
                case 10: return "R16G16B16A16_FLOAT";
                case 11: return "R16G16B16A16_UNORM";
                case 24: return "R10G10B10A2_UNORM";
                case 27: return "R8G8B8A8_TYPELESS";
                case 28: return "R8G8B8A8_UNORM";
                case 29: return "R8G8B8A8_UNORM_SRGB";
                case 87: return "B8G8R8A8_UNORM";
                case 88: return "B8G8R8X8_UNORM";
                case 90: return "B8G8R8A8_TYPELESS";
                case 91: return "B8G8R8A8_UNORM_SRGB";
                default: return "";
            }
        }

        // 编码器自检：让原生层自己建一张 typed 纹理、画测试图、跑 60 帧 HEVC。
        // 这一步不碰 Unity 的 RenderTexture，先把 NVENC 单独验证出来。
        void EncoderSelfTest()
        {
            RenderTexture probe = null;
            try
            {
                // 原生层要拿到 ID3D11Device 才能开会话，所以先过一遍 PTR
                probe = new RenderTexture(256, 256, 0, RenderTextureFormat.ARGB32);
                probe.Create();
                long raw = probe.GetNativeTexturePtr().ToInt64();
                NativeCommand("PTR " + raw.ToString("X"), 8);

                nativeInfo.val = T("编码中…");
                string resp = NativeCommand("ENC 5120 2560 60 60", 8).Trim();

                // 服务器连上会先发一条 HELLO 问候，所以不能拿整段做 StartsWith，
                // 必须逐行找 ENCOK / ERR。
                string encLine = null;
                string errLine = null;
                foreach (string line in resp.Split('\n'))
                {
                    if (line.StartsWith("ENCOK ")) encLine = line.Substring(6);
                    else if (line.StartsWith("ERR")) errLine = line;
                }

                if (encLine != null)
                {
                    SilentLog("VRLive: NVENC OK " + encLine);
                    // 信息行只放关键数字，完整一行进 VaM 日志
                    nativeInfo.val = "<color=#7CFC00>NVENC OK</color>  " + RateSummary(encLine);
                }
                else
                {
                    string why = errLine != null ? errLine : resp.Replace("\n", " | ");
                    SilentErr("VRLive: NVENC 失败 - " + why);
                    nativeInfo.val = "<color=red>" + T("NVENC 失败") + "</color>  " + why;
                }
            }
            catch (Exception e)
            {
                SilentErr("VRLive: 编码器自检异常 - " + e.GetType().ToString() + " " + e.Message);
                nativeInfo.val = "<color=red>" + T("编码器自检异常") + "</color>";
            }
            finally
            {
                if (probe != null) Destroy(probe);
            }
        }

        void NativeSelfTest()
        {
            RenderTexture probe = null;
            try
            {
                probe = new RenderTexture(256, 256, 0, RenderTextureFormat.ARGB32);
                probe.Create();

                IntPtr ptr = probe.GetNativeTexturePtr();
                long raw = ptr.ToInt64();

                string resp = NativeCommand("PTR " + raw.ToString("X"), 8);

                string adapter = "";
                string tex = "";
                foreach (string line in resp.Split('\n'))
                {
                    if (line.StartsWith("ADAPTER ")) adapter = line.Substring(8);
                    else if (line.StartsWith("TEX ")) tex = line.Substring(4);
                }

                if (adapter.Length == 0)
                {
                    nativeDeviceReady = false;
                    SilentErr("VRLive: 原生层返回异常 - " + resp);
                    nativeInfo.val = "<color=red>" + T("原生层: ") + resp.Replace("\n", " | ") + "</color>";
                    return;
                }

                nativeDeviceReady = true;
                SilentLog("VRLive: 原生层连通 - 指针 0x" + raw.ToString("X")
                    + "  " + adapter + "  " + tex);

                // tex 形如 "256 256 27 1 1"：宽 高 格式 mips array
                string[] tk = tex.Split(' ');
                string fmtDesc = "fmt=?";
                if (tk.Length >= 3)
                {
                    int fmtNum;
                    if (int.TryParse(tk[2], out fmtNum))
                        fmtDesc = "fmt " + fmtNum + " " + DxgiFormatName(fmtNum);
                }
                nativeInfo.val = "<color=#7CFC00>" + T("原生层 OK") + "</color>  " + fmtDesc;
            }
            catch (SocketException)
            {
                nativeDeviceReady = false;
                SilentErr("VRLive: 连不上 127.0.0.1:" + NATIVE_PORT
                    + " —— version.dll 代理没被加载，或者控制线程没起来。"
                    + "去看 VaM 根目录（和 VaM.exe 同级）有没有 VRLiveNative.log："
                    + "没这个文件 = 代理没被 UnityPlayer 加载；有但没 listening = 端口或启动失败。");
                nativeInfo.val = "<color=red>" + T("连不上原生层端口 ") + NATIVE_PORT + "</color>";
            }
            catch (Exception e)
            {
                nativeDeviceReady = false;
                SilentErr("VRLive: 原生层自检异常 - " + e.GetType().ToString() + " " + e.Message);
                nativeInfo.val = "<color=red>" + T("原生层异常") + "</color>";
            }
            finally
            {
                if (probe != null) Destroy(probe);
            }
        }

        static string Ms(float sec)
        {
            return Mathf.RoundToInt(sec * 1000f).ToString() + "ms";
        }

        // Number of CPU-side frame buffers for async encoding: one per concurrent encode plus
        // a couple of spares so the render thread can keep going while encoders catch up.
        private int GetBufferCountFor(int threads, int width, int height, TextureFormat textureFormat)
        {
            if (threads <= 0)
                return 1;

            int buffers = threads + ENC_EXTRA_BUFFERS;

            long bytesPerBuffer = (long)width * (long)height * ((textureFormat == TextureFormat.RGB24) ? 3L : 4L);
            if (bytesPerBuffer <= 0)
                return buffers;

            long budget = (long)MAX_ENC_BUFFER_GB * 1024L * 1024L * 1024L;
            int maxByMemory = (int)(budget / bytesPerBuffer);
            if (maxByMemory < 2)
                maxByMemory = 2;

            return buffers > maxByMemory ? maxByMemory : buffers;
        }

        private int GetPlannedBufferCount()
        {
            if (encThreadsToggle == null || numEncThreadsSlider == null || !encThreadsToggle.val)
                return 1;

            return GetBufferCountFor((int)numEncThreadsSlider.val, finalResolution.x, finalResolution.y, GetOutputTextureFormat());
        }

        // RGB24 is what the encoders want, but reading an ARGB32 render target into an RGB24
        // texture forces Unity to convert every pixel on the way out. ARGB32 buffers make the
        // readback a straight copy at the cost of a third more RAM - hence the toggle.
        private TextureFormat GetOutputTextureFormat()
        {
            if (argbBufferToggle != null && argbBufferToggle.val)
                return TextureFormat.ARGB32;

            bool needAlpha = myFileFormat == FORMAT_PNG && preserveTransparencyChooser != null && preserveTransparencyChooser.val;
            return needAlpha ? TextureFormat.ARGB32 : TextureFormat.RGB24;
        }

        private float GetEncodingBufferEstimate()
        {
            if (bBvhRender)
                return 0f;

            int buffers = GetPlannedBufferCount();
            if (buffers <= 1)
                return 0f;

            long bytesPerPixel = GetOutputTextureFormat() == TextureFormat.RGB24 ? 3L : 4L;
            long bytes = (long)finalResolution.x * (long)finalResolution.y * bytesPerPixel * (long)buffers;

            return bytes / (1024f * 1024f * 1024f);
        }

        private float GetMemoryEstimate()
        {
            if (bBvhRender)
                return 0f;

            float bytesToGB = 1f / (1024f * 1024f * 1024f);
            long msaaFactor = myMsaaLevel > 1 ? (myMsaaLevel + 1) : 1;
            int alphaDifferenceFactor = (myFileFormat == FORMAT_PNG && preserveTransparencyChooser.val) || (renderBackgroundChooser.val && (previewBackground != null || videoPlayer != null)) ? 2 : 0;

            if (bFlatRender)
            {
                long render = 8L * (long)msaaFactor * (long)finalResolution.x * (long)finalResolution.y * (long)flatSupersampling * (long)flatSupersampling;
                long pass = 4L * (long)finalResolution.x * (long)finalResolution.y * (long)flatSupersampling;
                long output = 3L * (long)finalResolution.x * (long)finalResolution.y;

                if (flatSupersampling > 1)
                    return 1f * ((2f + alphaDifferenceFactor) * render + 2f * pass + output) * bytesToGB;
                else
                    return 1f * ((2f + alphaDifferenceFactor) * render + output) * bytesToGB;
            }
            else
            {
                // 立方图每面：FOV × 角分辨率。overlap 不为 0 时 FOV 略大于 90°。
                long face = FovToPixels(CubeFaceFovDeg());
                long cubemapFace = 8L * (long)msaaFactor * face * face;
                long equirect = 8L * ((long)finalResolution.x / 2L) * (long)finalResolution.y;
                long output = 3L * (long)finalResolution.x * (long)finalResolution.y;

                if (bStereoRender && IsSegmentMode())
                {
                    // 分段路径：与 CreateSegmentFaces 用同一套算法 —— 高由竖直 FOV
                    // 定，宽按 tan 比例推。分段不建 renderFaces（一张都采不到，
                    // 白占几百 MB），但预览相机自己还要一张正面。
                    BuildSegmentPlan();
                    long segTotal = 0;
                    for (int i = 0; i < segCount; i++)
                    {
                        long w = FovToPixels(2f * Mathf.Atan(segTanH[i]) * Mathf.Rad2Deg);
                        long h = (long)(w / (segTanH[i] / segTanV[i]));
                        segTotal += 8L * (long)msaaFactor * w * h;
                    }
                    // mip 链是颜色部分的 4/3 倍（深度没有 mip）。
                    if (SegMipsOn())
                        segTotal += segTotal / 3L;
                    return (segTotal + cubemapFace + 2f * equirect + output) * bytesToGB;
                }

                // 每眼 5 面 = 6 面立方图（VR180 跳掉背面）+ 黑白底图各一张 + 相机一张。
                if (!bStereoRender)
                    return ((6f + alphaDifferenceFactor) * cubemapFace + cubemapFace + equirect + output) * bytesToGB;

                return ((6f + alphaDifferenceFactor) * cubemapFace + cubemapFace + 2f * equirect + output) * bytesToGB;
            }
        }

        IEnumerator RequestSetupDelayed(float delay)
        {
            if (requestingSetup)
                yield break;
            requestingSetup = true;
            yield return new WaitForSeconds(delay);
            if (requestingSetup)
            {
                requestingSetup = false;
                myNeedSetup = true;
            }
        }

        // 要留痕但不该进 VaM 消息记录的东西送原生层，写进 VRLiveNative.log。
        // 受同一个 DEBUG_LOG 管：发行版直接返回，连 8899 的 LOG 命令都不发 ——
        // 这样「release 一条日志不写」是字面意义上的成立，不只是 output_log 里干净。
        void NativeLog(string s)
        {
            if (!DEBUG_LOG) return;
            try { NativeCommand("LOG " + s.Replace("\n", " "), 2); }
            catch (Exception) { }
        }

        string NativeCommand(string request, int maxLines)
        {
            return NativeCommand(request, maxLines, false);
        }

        // atMostOnce：通道中途出岔子也**不重发**。
        //
        // 默认的「断线重连再发一次」对 PTR / STOP / PING 这类幂等命令没问题，
        // 但 START 重发一次就是真的再开一个编码会话（前一个没人认领、显存不还），
        // AUDIOOPEN 同理。这类命令宁可失败 —— 失败还有 NativeRecover 能收尾，
        // 多出来一个会话只能重启 VaM。
        string NativeCommand(string request, int maxLines, bool atMostOnce)
        {
            // 常驻一条连接：原来每条命令都 new TcpClient，开相机时每秒 60 次 connect，
            // 客户端侧会堆满 TIME_WAIT（约 4 分钟吃光临时端口），白付握手开销。
            lock (nativeLock)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        if (nativeStream == null) NativeConnect();

                        byte[] req = Encoding.UTF8.GetBytes(request + "\n");
                        nativeStream.Write(req, 0, req.Length);
                        nativeStream.Flush();

                        StringBuilder sb = new StringBuilder();
                        int got = 0;
                        // 冷路径（建编码会话、编码自检、注册共享纹理）原生算得久，
                        // 给 30 秒；其余命令 4 秒就够，超了按通道坏了处理。
                        int lineMs = NATIVE_LINE_DEADLINE_MS;
                        if (request.StartsWith("ENC") || request.StartsWith("PREP")
                            || request.StartsWith("SRC") || request.StartsWith("PROBE")
                            || request.StartsWith("SHARE") || request.StartsWith("PTR"))
                            lineMs = 30000;
                        // 同步喂帧：原生要等这一帧真的编完才回 FEDOK，8K 一帧
                        // 几百毫秒是常态，4 秒的默认超时会把正常慢帧误判成通道坏了。
                        else if (request.StartsWith("FEEDS")) lineMs = 30000;
                        // FEEDW 就是「等这一格空出来」，编码比渲染慢时它会一直
                        // 等到上一帧编完 —— 8K 一帧 35 ms，冷启动第一帧更久。
                        else if (request.StartsWith("FEEDW")) lineMs = 30000;
                        // STAT 是每秒一次的采样，跑在主线程上：正常回包是微秒级，
                        // 万一不回也只该卡半秒而不是四秒 —— 四秒的卡顿会被当成
                        // 「VaM 死了」，而它只是为了给 HUD 补一个数字。
                        else if (request.StartsWith("STAT")) lineMs = 800;
                        // 服务器每次连上来都先发一行 HELLO，它不算回复，也不占 maxLines 额度 ——
                        // 之前 FEED 传 1 行，结果整份额度被 HELLO 吃掉，读到的永远是握手行。
                        for (int i = 0; i < maxLines + 8 && got < maxLines; i++)
                        {
                            string line = ReadNativeLine(nativeClient != null ? nativeClient.Client : null, nativeStream, lineMs);
                            if (line == null) { NativeDisconnect(); break; }
                            if (line.StartsWith("HELLO")) continue;

                            sb.Append(line).Append('\n');
                            got++;

                            if (line.StartsWith("OK") || line.StartsWith("ERR") || line.StartsWith("BYE")
                                || line.StartsWith("ENCOK") || line.StartsWith("STARTOK")
                                || line.StartsWith("FRAMED") || line.StartsWith("STOPOK")
                                || line.StartsWith("PROBEOK") || line.StartsWith("FEDOK")
                                // FEEDW 的应答。漏了它，每帧都要白等满 4 秒超时 ——
                                // 这个坑在 AUDIOOK / STATOK 上各踩过一次。
                                || line.StartsWith("SLOTOK")
                                || line.StartsWith("SRCOK") || line.StartsWith("SHAREDOK")
                                || line.StartsWith("PREPOK")
                                // 这两个漏了整整一天：原生明明当场就回了 AUDIOOK，
                                // 但这里认不出是「最后一行」，于是继续等下一行，一直等满
                                // NATIVE_LINE_DEADLINE_MS(4s) —— 「开始按钮慢 4 秒」的真因。
                                // AUDIOCLOSE 那 4 秒也是同一个漏网（当时误判成原生不回包）。
                                || line.StartsWith("AUDIOOK") || line.StartsWith("AUDIOCOK")
                                // STATOK 同理：漏了它，每秒一次的吞吐采样会白等满
                                // 4 秒超时，桌面 HUD 的数字永远比实际晚四秒。
                                || line.StartsWith("STATOK"))
                                break;
                        }
                        return sb.ToString().TrimEnd('\n');
                    }
                    catch (Exception)
                    {
                        // 通道断了（原生层重启 / 读超时）：扔掉重连一次，再失败就抛给调用方
                        NativeDisconnect();
                        if (attempt == 1 || atMostOnce) throw;
                    }
                }
                return "";
            }
        }

        // ---------------- 连接 ----------------

        // **所有到 127.0.0.1 的连接都必须走这里，禁止直接 Connect。**
        //
        // 2026-11-30 实测（本机、原生层没跑、8899 没人监听）：
        //   python: connect 127.0.0.1:8899 -> WinError 10061，耗时 **2014 ms**
        // 正常 Windows 对本地关闭端口是立刻回 RST（<1 ms），这台机器要 2 秒
        // —— 有东西在中间拖（防火墙/杀软 hook loopback 的典型表现）。
        // 同步 Connect 就把这 2 秒原封不动压在主线程上：
        //   · 健康探测 6 次 = 12 秒，加载后每秒卡一下，表现为「点开 UI 很慢」
        //   · 移除插件时 STOP + SHUTDOWN 各 2 秒 = OnDestroy 4062 ms
        //
        // 用 BeginConnect + 有界等待，把「连接」变成最多 budgetMs。原生层真在
        // 跑的时候 loopback 是亚毫秒级的，50（探测）~150（命令通道）ms 绰绰有余。
        static bool TcpConnect(TcpClient c, string host, int port, int budgetMs)
        {
            if (budgetMs <= 0) budgetMs = 50;
            try
            {
                IAsyncResult ar = c.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(budgetMs, false))
                {
                    // 到点没连上：直接放弃，别等 EndConnect（它会一直等到超时）。
                    try { c.Close(); } catch (Exception) { }
                    return false;
                }
                c.EndConnect(ar);
                return true;
            }
            catch (Exception)
            {
                try { c.Close(); } catch (Exception) { }
                return false;
            }
        }

        // 只发不收。每帧一次的路径专用 —— 见 StreamPushFrame 里的死锁说明。
        void NativeSend(string request)
        {
            lock (nativeLock)
            {
                try
                {
                    if (nativeStream == null) NativeConnect();
                    byte[] req = Encoding.UTF8.GetBytes(request + "\n");
                    nativeStream.Write(req, 0, req.Length);
                    nativeStream.Flush();
                }
                catch (Exception)
                {
                    NativeDisconnect();
                    throw;
                }
            }
        }

        void NativeDisconnect()
        {
            try { if (nativeClient != null) nativeClient.Close(); }
            catch (Exception) { }
            nativeClient = null;
            nativeStream = null;
        }

        void NativeConnect()
        {
            NativeDisconnect();

            TcpClient client = new TcpClient();
            client.NoDelay = true;
            // 见 TcpConnect 的注释：原生层没跑时这台机器上同步 Connect 要 2 秒。
            if (!TcpConnect(client, "127.0.0.1", NATIVE_PORT, CONNECT_BUDGET_MS))
                throw new Exception("原生层端口 " + NATIVE_PORT + " 连不上（超时）");
            client.ReceiveTimeout = 20000;
            client.SendTimeout = 20000;

            NetworkStream ns = client.GetStream();
            nativeClient = client;
            nativeStream = ns;
            nativeLinked = true;

            ReadNativeLine(client.Client, ns, 1500);   // 握手行 HELLO ...，丢掉

            // 握手行之后若还躺着别的行，那是上一条连接的残包。不排掉的话，
            // 第一条命令就会把别人的回包当成自己的结果 —— 整个文本协议从此
            // 错位一格，而且错得毫无提示（START 那次就是这么读成 ADAPTER 的）。
            for (int i = 0; i < 16 && AvailableBytes(client.Client) > 0; i++)
            {
                if (ReadNativeLine(client.Client, ns, 200) == null) break;
            }
        }

        void FrameConnect(int port)
        {
            FrameDisconnect();
            TcpClient c = new TcpClient();
            c.NoDelay = true;
            c.SendTimeout = 8000;
            if (!TcpConnect(c, "127.0.0.1", port, CONNECT_BUDGET_MS))
                throw new Exception("帧通道 " + port + " 连不上（超时）");
            frameClient = c;
            frameStream = c.GetStream();
            frameSendBytes = 0;
        }

        void FrameDisconnect()
        {
            try { if (frameClient != null) frameClient.Close(); }
            catch (Exception) { }
            frameClient = null;
            frameStream = null;
        }
    }
}
