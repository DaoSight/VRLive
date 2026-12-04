// VRLive —— 原生层健康检查：DLL 到底加载没有，没加载就导出一份给用户摆
// 拆分自 VRLive.cs（partial class）。改这里只需要看这一段职责。
//
// 为什么需要这一段：
//   插件（VaM 托管脚本，走 cslist）和原生层（BepInEx 加载的 DLL）是**两条独立的
//   加载链**。用户漏装 BepInEx、只解压了 Custom/Scripts 那一半、或者 DLL 版本不对，
//   面板照样出现、按钮照样能点 —— 点下去才在状态行里冒一句红字。
//   这里把「能不能点」提前到加载时判断。
//
// ⚠ 禁令表：源码 DynamicCSharp.cs 里只写了 System.IO / System.Reflection 两条，
//   那是**默认值**，实际生效的是 VaM_Data/resources.assets 里序列化的
//   DynamicCSharp_Settings，内容长得多（2026-11-30 从资产里扒出来的）：
//
//     namespace（精确相等，不是前缀）：
//       System.IO           例外：System.IO.Stream / System.IO.IOException
//       System.Reflection
//       MVR.FileManagement  ← 踩过：RegisterPluginSecureWritePath 就在里面
//       DynamicCSharp / System.Configuration / System.Data / System.Deployment
//       System.Dynamic / System.Management / System.Resources / System.Security
//       System.Runtime      例外：GuidAttribute / ComVisibleAttribute
//       System.Runtime.InteropServices   ← P/Invoke 死路
//       System.Net.Mail
//     type（全名精确）：
//       System.Diagnostics.Process / System.Environment / System.AppDomain
//       System.AppContext / System.AppDomainManager / UnityEngine.PlayerPrefs
//       UnityEngine.Networking.DownloadHandlerFile / UploadHandlerFile
//       System.Xml.XmlReader / XmlWriter / XmlTextReader / XmlTextWriter
//       System.Xml.XPathDocument / System.Net.WebRequest / System.Net.WebClient
//     member：
//       UnityEngine.Application::OpenURL / System.Delegate::CreateDelegate …
//
//   注意 **MVR.FileManagementSecure 不在表里**（表里只有 MVR.FileManagement），
//   所以 FileManagerSecure 这一套可以用。它的读写都在 Assembly-CSharp.dll 内部，
//   我们这边只产生 MVR.FileManagementSecure.* 的 TypeRef。
//
// ⚠ 但写有一个绕不过去的白名单（SuperController.cs 里注册）：
//     读：RegisterSecureReadPath(".") → 整个 VaM 目录可读，BepInEx 也在内。
//     写：插件只有 Saves / Custom / Saves/PluginData / Custom/PluginData。
//   注册白名单的方法 RegisterPluginSecureWritePath 在 MVR.FileManagement（禁用），
//   自己扩不了一条。所以**托管侧写不了 BepInEx**，这不是懒，是沙箱堵死的。
//
// ⚠ 而且**不许写可执行文件**，哪怕目标目录在白名单内：
//   2026-12-01 VaM Hub 驳回时说得很直白 ——「插件绕过沙箱、或把可执行指令
//   塞进 var」属于违规，措辞是 "up to and including a permanent ban"。
//   所以 v1.4.7 起本文件**对磁盘零写入**：只读日志、只连 8899 做诊断。
//   装 dll 一律由用户从单独的 VRLive-Native.zip 解压复制，面板只负责说
//   「缺什么、该放哪」，不替用户搬一个字节。
using System;
using System.Net.Sockets;
using UnityEngine;
using MeshVR;
using MacGruber;                    // Utils.SetupInfoOneLine
using MVR.FileManagementSecure;     // FileManagerSecure：沙箱放行，见上面

namespace VrLive
{
    public partial class VRLive
    {
        // 状态用 const int 而不是 enum —— 见 HARD_RULES 58：动态编译这条链上
        // 每多一个自建类型就多一次 mono 建类型的机会，踩空就是整只 VaM 消失。
        //
        // 面板分三个字段显示，所以内部也拆成两套状态 + 一个由两者推导的建议：
        //   BepInEx   : OK / Bad（装了但不完整）/ Missing（目录都没有）
        //   Native DLL: OK / Not loaded（文件在、端口不通）/ Missing（文件不在）
        //   Suggestion: 由上面两项算出来，只有一句「你现在该干什么」。
        //
        // 拆开的好处：以前一个状态码要把两件事压在一起，用户看到「未加载」
        // 分不出是没放 dll 还是放了没生效，得去翻 bootstrap.log。
        const int BEP_UNKNOWN = 0;
        // 绿只有一种情况：**本次进程里原生确实被加载起来过**。
        // 「文件齐」和「上次日志通过」都不算数 —— 上次能跑不等于这次能跑，
        // 文件齐也可能被 AV 拦、被别的插件顶掉。没有加载证据就一律橙。
        const int BEP_OK = 1;
        // 红：目录在，但缺 winhttp.dll 或 BepInEx.Preloader.dll（装不全）
        const int BEP_BAD = 2;
        // 红：连 BepInEx 目录都没有
        const int BEP_MISSING = 3;
        // 红：文件全在、但 preloader 每次启动都挂。这是真实用户最常踩的一种：
        // 网上随便找了个 BepInEx 包丢进根目录，文件一个不缺，Chainloader 却
        // 一次都没起来（2026-11-30 实测那台 E 盘：5.1 + doorstop 3.0.1，
        // 从 7 月到今天 20 份 preloader 日志全是同一条 MissingMethodException）。
        // 光看「文件在不在」永远判不出这一种，所以要看 preloader 自己的日志。
        const int BEP_CRASHED = 4;
        // 橙：文件齐、preloader 没崩，但这次没拿到「原生已加载」的证据。
        // 面板写「安装存在」—— 装了、看着没毛病，就是没验过。不能报绿。
        const int BEP_PRESENT = 5;

        const int NAT_UNKNOWN = 0;
        // 绿：8899 回了 HELLO。这是唯一 100% 的正面证据：只有我们那份 native
        // 会在这个端口上说 HELLO，别的程序不可能碰巧回这句话。
        const int NAT_OK = 1;
        // 橙：原生日志证明它在**本次进程**里被 LoadLibrary 起来了（有 loaded 行，
        // 时间戳也落在本次会话），但 8899 没通 —— 端口被占 / 控制线程没起来。
        const int NAT_LOADED = 2;
        // 橙：两份 dll 都在位，仅此而已。没加载证据。
        const int NAT_PRESENT = 3;
        // 红：缺 dll
        const int NAT_MISSING = 4;
        // 橙：端口通了、HELLO 也回了，但它报的 api 号跟这份脚本要求的不一样 ——
        // 用户手里是旧版（或试验版）的 dll。**不能标绿**：接口对不上时，
        // 最可能的后果不是「少个功能」，而是喂帧/FEEDS 这类命令被当成未知命令，
        // 录制悄悄出空文件。宁可让用户先更新 dll。
        const int NAT_STALE = 5;
        // 橙：8899 通了、api 也对，但原生说 **nvenc=0** —— 这台机器没有 NVIDIA
        // 那套编码 API（A 卡 / 纯核显）。文件全对、程序也跑着，就是编不了。
        // 这一档必须单独存在：报「OK」然后点开始等来一句 LoadLibrary 失败，
        // 是把用户往排查方向带（他会以为 dll 放错了地方）。
        const int NAT_NOGPU = 6;

        // 原生层接口版本。**必须与 VRLiveNative.cpp 的 VRLIVE_API_VER 相同。**
        //
        // 它不是 HELLO 里的 version=101 —— 那是协议版本，永远不变，判不了新旧
        // （HARD_RULES 68：新旧只能靠能力探测）。这个数字专门回答一个问题：
        // 「这份 C++ 和这份 C# 是不是同一次发的」。改命令集、改回包格式、
        // 改某个命令的语义，两边一起 +1。
        //
        // 单一真相放在这里（托管侧）：C++ 那边只有一行 #define，照着这里抄。
        // 109：FEEDS 改成「投递即返回」，新增 FEEDW（覆盖某一格之前等它上一轮
        // 编完）。108 上存文件是「推一帧等编完」，3D 引擎和编码器串行，8K 只有
        // 18 fps。脚本必须和 109 配对：对着 108 的 dll 发 FEEDW 会被当未知命令，
        // 录制直接丢全部帧。
        const int NATIVE_API_VER = 109;

        // 试验版（VRLiveExperimental）的原生层号。**故意跟正式版不同号**：
        // 它多一条 NR 命令、默认开着 DLSS-NR，混装到正式版脚本上会把录制拖到个位数 fps。
        // 只用来在建议行里点名「你装的是试验版那份」，不是一个需要维护的协议版本。
        const int NATIVE_API_VER_EXP = 110;

        // ---- 界面上给用户看的东西：发行包全名，不是 api 号 ----
        //
        // api 号是给机器比的（105 / 108 / 109 这种），对用户毫无意义 —— 他手上只有
        // 一个解压出来的 zip，面板上写「105/108」他没法对应到任何下载链接。
        // 所以界面一个数字都不显示，只说「更新到 VRLive-Native-v1.4.8」。
        //
        // 改版本时必须跟 native/VRLiveNative.cpp 的 VRLIVE_API_VER 一起动：
        // api 数字变了（以及发行包改名了），这里的名字也要换。
        // 已发布的上一份是 v1.4.7，它的 HELLO 里连 api= 都没有，报不出号 ——
        // 面板只能笼统说「版本过旧」，那是对的，我们确实无从判断它是 v1.4.5 还是 v1.4.7。
        // v1.5.1：原生 STAT 回包末尾加了「已编码帧数」（HUD 的「码流推送/写盘推送」）。
        // 只是追加字段、不改前三段，所以 **api 号不动**（仍是 109）：v1.5.0 的 dll
        // 配这份脚本照样能录，只是 HUD 那一项显示 —。api 只留给「不换 dll 就会出错」
        // 的改动，显示项不够格。
        const string NATIVE_VER_NAME = "VRLive-Native-v1.5.1";

        // ProbeNative 的返回码，跟上面两套状态无关：它只回答「8899 那头是什么」。
        const int NP_OK = 0;        // 通，握手是 HELLO
        const int NP_REFUSED = 1;   // 连不上（没人监听）
        const int NP_FOREIGN = 2;   // 有人在监听，但不是 VRLive

        // 探测节奏：启动后 1 秒起，每秒一次，最多 3 次。
        // 为什么要重试：BepInEx chainloader 在场景加载之前就 Init 了原生层，正常情况
        // 第一次就该通；但机器慢的时候控制线程可能还没 listen（CreateThread 之后
        // 才 bind），一次就判死会把好机器当成坏的。
        //
        // 为什么从 6 次降到 3 次：原生层只可能在**进程启动**时被加载，第二次探测之后
        // 就不会再变好，多探 3 次只是让用户多看 3 秒红字。而且每次探测都要在主线程
        // 上等一个连接预算（50 ms），6 次 = 0.3 秒的白等。
        const int HEALTH_MAX_PROBES = 3;
        const float HEALTH_PROBE_GAP = 1f;

        // 面板第三行是两行文本：第一行动作，第二行给路径。路径不参与翻译
        // （它就是个磁盘位置，翻成英文反而更难找），所以单独拎出来拼，
        // 不进 LocEn 表。第三行控件高度 105px，装得下两到三行。
        //
        // ⚠ v1.4.7 起：**插件不再生成安装脚本，也不往磁盘写任何文件。**
        //
        // 2026-12-01 VaM Hub 驳回的第一个原因就是旧做法：
        //   "Insecure installation method. You are not allowed to circumvent
        //    VaM's sandbox or to include executable instructions inside the VAR."
        // 旧链路是「var 里带 dll + bat → 插件把内嵌 bat 写到 Custom/PluginData
        // → 用户双击 → bat 把 dll 搬进 BepInEx」。审核把「包内藏 bat」和
        // 「插件往磁盘投放可执行文件」当同一件事，后果写到永久封号，所以整条
        // 链拆干净：var 只含脚本，dll 与安装脚本单独一个 zip，用户自己解压。
        //
        // 面板从此只做只读诊断 —— 说清缺什么、该放哪，不替用户搬。这条线不要
        // 再为了「体验好一点」往回加：任何自动铺文件的行为都是同一个驳回理由。
        // 原生 zip 内的目录布局是**相对 BepInEx 根**的（plugins\ 与 VRLive\），
        // 用户解压后整体复制进 BepInEx\ 就位，谁都不用往 VaM 根目录丢东西。
        // 所以建议行不再需要「两个长路径」那个常量 —— 目标只剩一个 BepInEx\，
        // 直接写在句子里。
        // 2026-12-01 之前 zip 里放的是 install.bat，让用户双击去搬 —— 那也是
        // 「交付脚本让用户执行」，与驳回信的口径太近，v1.4.7 一并去掉。

        // 探测的连接预算。原生层在跑时 loopback 连接是亚毫秒级的，50 ms 就是
        // 200 倍的余量；没跑时这台机器要 2 秒才回 ECONNREFUSED，所以到点必须
        // 主动放弃 —— 用户实测 150 ms 仍能感觉到「点开 UI 顿一下」，降到 50。
        const int HEALTH_CONNECT_MS = 50;

        // 顺带一条别再试的老路：**从 var 里读 dll 自行复制是死路**。var 内文件
        // 对插件完全不可见 —— pathToVarFileEntry 属于被禁的 MVR.FileManagement，
        // FileManagerSecure 只认磁盘 + 写白名单，包内路径 FileExists 恒 false、
        // ReadAllBytes 抛「找不到文件」。2026-11-30 三环境实测：解压版全绿，
        // 两份纯 var 环境一个字节都读不出。所以「装 dll」只能是用户的动作。

        // 面板三行：BepInEx / Native DLL / Suggestion。
        JSONStorableString bepInfo;
        JSONStorableString nativeDllInfo;
        JSONStorableString adviceInfo;

        int bepState = BEP_UNKNOWN;
        int natState = NAT_UNKNOWN;
        int healthProbes;
        float healthNextAt;
        bool healthProbed;       // 至少出过一次结果；没结果前不锁按钮
        bool portTaken;          // 8899 被别的程序占着（不是我们的 native）
        int healthNativeApi = -1; // HELLO 里报的 api=，-1 = 老 dll 不报
        // HELLO 里的 nvenc=：1 = 有 NVIDIA 编码 API，0 = 没有（A 卡/核显），
        // -1 = 老 dll 不报这个字段（那就当有处理，绝不因为探测不到就把人锁死）。
        int healthNvEnc = -1;
        string diagNote = "";    // 诊断过程（preloader / native 日志读到了什么），进 DebugLog

        // preloader 崩溃检查只做一次：它要列一次根目录（约 40 个文件），
        // 每轮探测都列就是白白多两次目录扫描。
        // 0 = 还没查，1 = 正常，2 = 崩溃
        int preloaderCheck;

        // 原生日志只看一次。0 = 还没查，1 = 本次进程加载过，2 = 本次进程 bind 失败
        // （端口被别人占了），3 = 没有这份日志 / 是上次开机留下的。
        //
        // 为什么它比「文件在不在」值钱：VRLiveNative.log 第一行是
        //   [11:03:25.377] === loaded, pid=2764, mode=standalone, dir=...
        // 由 native 自己在 DllMain/Init 里写，**每次启动覆盖写**。内容的时间戳
        // 落在本次会话里，就等于「这次它真的被加载起来过」。
        int nativeLogCheck;

        // 原生日志路径（相对 VaM 根）。只读它自己写的那份。
        const string NAT_LOG_REL = "/VRLiveNative.log";

        // ---------------- 对外：UI 用 ----------------

        // 按钮该不该灰。
        // 还没探测出结果一律放行 —— 结果没出来就把按钮锁上，用户只会觉得插件坏了。
        //
        // NAT_STALE（版本不符）**也锁**。2026-12-03 改的口径：全绿才允许开工。
        // 之前放行是因为推流走老命令 FEED、旧 dll 照样能推，但那条「只锁一半」的
        // 折中在界面上没法表达 —— 用户看到的是橙字、按钮却是亮的，点下去到底行不行
        // 只能靠试。而存文件那条路更糟：FEEDS 会被旧 dll 当未知命令回 ERR 100，
        // C# 不检查返回值，HUD 的送帧数照涨，录完是个空文件 —— 三十分钟后才发现。
        // 现在一律锁，理由写在建议行里，用户照着换 dll 就好。
        bool HealthBlocksStart()
        {
            if (!healthProbed) return false;
            return bepState != BEP_OK || natState != NAT_OK;
        }

        // ---------------- 建控件 ----------------

        // 三行的字号/行高。原本三行都用弹窗按钮的默认字号，在面板里偏小，
        // 状态值又是纯文字、没有层级。这里统一 +2 号、值加粗（见 Field()）。
        // 行高必须跟着字号涨，否则底部会被 LayoutElement 裁掉。
        // 建议行给 105：最多三行（动作 / 续行 / 路径），70 会把第三行裁掉。
        const int HEALTH_FONT_BUMP = 2;
        const float HEALTH_LINE_H = 40f;      // 两行状态
        const float HEALTH_ADVICE_H = 105f;   // 建议行：最多三行（动作 / 续行 / 路径）

        // SetupInfoOneLine / SetupInfoTextNoScroll 都会把 UIDynamicTextInfo 交回来，
        // 早期直接丢掉了，于是只能吃 prefab 默认字号。接住它就能改字号和行高。
        // 每个元素是独立 Instantiate 出来的，改实例不会影响别的控件。
        static void StyleHealthLine(UIDynamicTextInfo uid, float height)
        {
            if (uid == null) return;
            if (uid.layout != null)
            {
                uid.layout.minHeight = height;
                uid.layout.preferredHeight = height;
            }
            if (uid.text != null)
            {
                uid.text.fontSize = uid.text.fontSize + HEALTH_FONT_BUMP;
            }
        }

        void HealthInit()
        {
            bepInfo = new JSONStorableString("BepInExHealth", "");
            StyleHealthLine(Utils.SetupInfoOneLine(this, bepInfo, false), HEALTH_LINE_H);

            nativeDllInfo = new JSONStorableString("NativeDllHealth", "");
            StyleHealthLine(Utils.SetupInfoOneLine(this, nativeDllInfo, false), HEALTH_LINE_H);

            adviceInfo = new JSONStorableString("HealthAdvice", "");
            StyleHealthLine(Utils.SetupInfoTextNoScroll(this, adviceInfo, HEALTH_ADVICE_H, false),
                HEALTH_ADVICE_H);

            // 先画一遍灰色占位（"BepInEx: ?" / "Native DLL: ?" / "..."），
            // 否则这三行在首次探测（1 秒后）之前是空白，面板会突然长高一块。
            ApplyHealthText();
        }

        // ---------------- 每帧（实际按秒）----------------

        void HealthTick()
        {
            if (healthProbes >= HEALTH_MAX_PROBES) return;
            // 原生层控制通道是**串行**的（一次只服务一个客户端），正在开流的时候
            // 去握手会把它顶掉。开流时一律不探。
            if (streamOn || streamBusy) return;
            if (Time.realtimeSinceStartup < healthNextAt) return;
            healthNextAt = Time.realtimeSinceStartup + HEALTH_PROBE_GAP;
            healthProbes++;

            float tProbe = Time.realtimeSinceStartup;
            int port = ProbeNative();

            // 记下旧值：三行文本只在**真的变了**的时候重写。
            // 每秒无条件重写一次会白白触发三次 Text.text 赋值，而 VaM 里任何
            // Text 赋值都会被其他插件（AutoTranslator）hook 一遍 —— 那玩意儿
            // 每 hook 一次抛一个 NRE 再写 6 行日志，6 轮探测就是几百行磁盘 IO。
            int oldBep = bepState;
            int oldNat = natState;
            bool oldPort = portTaken;

            if (port == NP_OK)
            {
                // 端口通了就等于两层都好：8899 在回 HELLO，说明 BepInEx 加载了
                // bootstrap、bootstrap 加载了 native。此时**一个文件都不用查** ——
                // 正常启动走的就是这条路，所以正常启动永远不碰文件系统。
                bepState = BEP_OK;
                // 但「加载起来了」不等于「是和这份脚本配套的那份」。api 号对不上
                // 就不给绿 —— 见 NAT_STALE 的注释。
                // api 对得上还要再看一眼显卡：nvenc=0 说明这台机器根本没有
                // NVIDIA 的编码 API，文件全对也没用（见 NAT_NOGPU）。
                if (healthNativeApi != NATIVE_API_VER) natState = NAT_STALE;
                else if (healthNvEnc == 0) natState = NAT_NOGPU;
                else natState = NAT_OK;
                portTaken = false;
            }
            else
            {
                Diagnose();
                // 端口被占的正解：native 自己 bind 失败过（它会把
                // "bind failed 10048 (port 8899 busy?)" 写进日志），或者
                // 连上了但回的不是 HELLO。50 ms 连不上**不算** —— 最常见的
                // 故障是压根没人监听，那种情况报「端口被占」会把用户带偏。
                portTaken = (port == NP_FOREIGN) || (nativeLogCheck == 2);
            }
            healthProbed = true;

            float probeMs = (Time.realtimeSinceStartup - tProbe) * 1000f;
            if (bepState != oldBep || natState != oldNat || portTaken != oldPort)
                ApplyHealthText();

            // 面板只放「是什么 + 该干什么」，细节走 DebugLog（DEBUG_LOG=true 才落盘）。
            // 带上耗时：出现「加载卡一下」时，这句能直接指出是不是探测干的。
            DebugLog("VRLive: 原生层检测 #" + healthProbes + " -> " + HealthName()
                + " (" + probeMs.ToString("F0") + " ms)"
                + (diagNote.Length > 0 ? "  [" + diagNote + "]" : ""));

            // 通了就不用再探；没通就把 6 次机会用完好让用户早点看到红字。
            // 版本陈旧也一样：同一个进程里，dll 不会自己变新。
            // 没有 NVENC 更是一样：显卡不会在运行中变成 N 卡。
            if (natState == NAT_OK || natState == NAT_STALE || natState == NAT_NOGPU)
                healthProbes = HEALTH_MAX_PROBES;

            UpdateStreamButton();
        }

        static string BepName(int s)
        {
            if (s == BEP_OK) return "OK";
            if (s == BEP_BAD) return "bad";
            if (s == BEP_MISSING) return "missing";
            if (s == BEP_CRASHED) return "crashed";
            if (s == BEP_PRESENT) return "present";
            return "unknown";
        }

        static string NatName(int s)
        {
            if (s == NAT_OK) return "OK";
            if (s == NAT_STALE) return "stale";
            if (s == NAT_NOGPU) return "no-nvenc";
            if (s == NAT_LOADED) return "loaded";
            if (s == NAT_PRESENT) return "present";
            if (s == NAT_MISSING) return "missing";
            return "unknown";
        }

        string HealthName()
        {
            return "bep=" + BepName(bepState) + " nat=" + NatName(natState)
                + (portTaken ? " port-taken" : "");
        }

        // 颜色常量集中放，方便一眼看出三行是不是同一套语义：
        // 绿=好、红=坏了、橙=还有一步要做、灰=未知。
        // ⚠ 标签**不上色**：VaM 面板底色是浅灰紫，灰色字（#9E9E9E）在上面
        //   几乎看不见，真机截图上「BepInEx:」「Native DLL:」直接糊掉了。
        //   标签用控件默认色（黑），只有「值」上色。
        const string CLR_OK = "<color=#7CFC00>";
        const string CLR_BAD = "<color=#FF5252>";
        const string CLR_WARN = "<color=#FFB300>";
        const string CLR_DIM = "<color=#7A7A7A>";
        const string CLR_END = "</color>";

        void ApplyHealthText()
        {
            if (bepInfo == null || nativeDllInfo == null || adviceInfo == null) return;

            // 绿只留给「确实加载起来了」；装了但没验过 = 橙，别让用户以为万事大吉。
            bepInfo.val = Field("BepInEx: ", BepStateText(),
                bepState == BEP_OK ? CLR_OK
                : (bepState == BEP_UNKNOWN ? CLR_DIM
                : (bepState == BEP_PRESENT ? CLR_WARN : CLR_BAD)));

            nativeDllInfo.val = Field("Native DLL: ", NatStateText(),
                natState == NAT_OK ? CLR_OK
                : (natState == NAT_UNKNOWN ? CLR_DIM
                : (natState == NAT_MISSING ? CLR_BAD : CLR_WARN)));

            // 不带 "Suggestion:" 前缀 —— 面板上就是一句「你现在该干什么」。
            adviceInfo.val = AdviceText();
        }

        // 标签保持控件默认色，只给值上色；值加粗，让状态一眼能扫到。
        static string Field(string label, string value, string color)
        {
            return label + color + "<b>" + value + "</b>" + CLR_END;
        }

        // 注意 T() 的 key 一律是**中文原文**（LocEn 是中→英表），
        // 传英文进去在中文界面下会原样显示英文。
        //
        // 措辞对齐用户 2026-11-30 定的表：
        //   安装缺失（连目录都没有）/ 安装异常（目录在、装不全、或 preloader 崩）
        //   / 安装存在（文件齐但这次没验到）/ OK（确认加载起来，绿）
        string BepStateText()
        {
            // BEP_OK 这一行曾经漏掉：改版时把 ApplyHealthText 里的
            // `bepState == BEP_OK ? "OK" : ...` 特例删了，却忘了给这里补分支，
            // 于是万事正常时 BepInEx 行显示成绿色的「?」—— 2026-11-30 实机截图
            // 抓到的就是这个。所有状态都必须在这张表里有一句话，别再靠调用方特判。
            if (bepState == BEP_OK) return "OK";
            if (bepState == BEP_BAD) return T("安装异常");
            if (bepState == BEP_CRASHED) return T("安装异常");
            if (bepState == BEP_MISSING) return T("安装缺失");
            if (bepState == BEP_PRESENT) return T("安装存在");
            return "?";
        }

        string NatStateText()
        {
            // 没有 NVENC：dll 和 BepInEx 都好好的，缺的是显卡。这话必须写在
            // Native DLL 这一行 —— 用户看到的是「这一层不通」，而「不通」的原因
            // 就是这条路根本长不到 A 卡上。建议行再补一句为什么。
            if (natState == NAT_NOGPU) return T("需要 NVIDIA 显卡");
            if (natState == NAT_LOADED) return T("已加载");
            if (natState == NAT_PRESENT) return T("文件存在");
            if (natState == NAT_MISSING) return T("文件缺失");
            // 版本不符时状态行只说**原因**，不说数字：api 号用户对不上任何下载链接。
            // 「具体装哪一份」由下面的 NativeVerHint 出全名。
            // 老 dll 的 HELLO 里根本没有 api=，报不出号 —— 那也是陈旧，
            // 只是没法告诉用户「你是 v1.4.7 还是更早」。
            if (natState == NAT_STALE)
            {
                if (healthNativeApi == NATIVE_API_VER_EXP) return T("试验版");
                if (healthNativeApi < 0 || healthNativeApi < NATIVE_API_VER) return T("版本过旧");
                return T("版本过新");
            }
            if (natState == NAT_OK) return "OK";
            return "?";
        }

        // 版本不符时到底该装哪一份 —— 只写「版本不符」等于让用户自己猜，而两套 dll
        // 长得一模一样、只差在文件大小。这里必须给出**能对应到下载文件的全名**。
        //
        // 动词按情况分开（更新到 / 换成 / 换回），因为动作不同：
        //   旧版（含不报 api 的 v1.4.7 及更早）→ 更新到新版
        //   试验版原生层                       → 换成正式版（同时装过两套时最常见）
        //   比脚本新的未知版本                  → 换回配套那份
        // 原因已经在状态行写了（版本过旧 / 试验版 / 版本过新），这里不重复。
        string NativeVerHint()
        {
            if (healthNativeApi == NATIVE_API_VER_EXP)
                return T("换成") + " " + NATIVE_VER_NAME;
            if (healthNativeApi > NATIVE_API_VER)
                return T("换回") + " " + NATIVE_VER_NAME;
            return T("更新到") + " " + NATIVE_VER_NAME;
        }

        // 建议只有一个判断顺序：先把 BepInEx 修好，再谈 dll，最后才是重启。
        // 反过来提示没有意义 —— BepInEx 都没有，往 BepInEx 里放 dll 是空的。
        string AdviceText()
        {
            if (!healthProbed) return CLR_DIM + "..." + CLR_END;

            // 端口被别的程序占着时，文件对不对都不重要，先让用户把冲突解决掉。
            if (portTaken)
                return CLR_WARN + T("8899 被占用，关掉那个程序") + CLR_END;

            // 连 VaM 根都拿不到（GetVAMPath 失败），后面那些判断全都没依据。
            // 早期这里写「请安装 / 修复 BepInEx」—— 那是错的方向。
            if (bepState == BEP_UNKNOWN || natState == NAT_UNKNOWN)
                return CLR_BAD + T("无法定位 VaM 目录") + CLR_END;

            // preloader 崩了跟「没装」「装不全」是两回事：文件一个不缺，重装插件
            // 也没用，插件根本进不来。唯一出路是换一套跟这台 VaM 的 Mono 对得上的
            // BepInEx（2026-11-30 那台是 5.1 + doorstop 3.0.1，Cecil 0.9.6 顶掉
            // 0.10.4，每次启动都 MissingMethodException）。
            // 这一档只说换 BepInEx：装好之后重新加载插件，会自己落到「文件缺失」
            // 那档再提示复制 dll，不必在一条红字里塞两件事。
            if (bepState == BEP_CRASHED)
                return CLR_BAD + T("重装 BepInEx 5.4.23.6") + CLR_END;

            // BepInEx 没好时只修 BepInEx。dll 的事让下一档说：装好重启、重新加载
            // 插件，面板自然停在「文件缺失」并把复制路径打出来。一条红字里塞
            // 两件事，既挤（面板窄）又容易让用户跳过前半句。
            if (bepState == BEP_MISSING || bepState == BEP_BAD)
                return CLR_BAD + T("安装 BepInEx，然后重启 VaM") + CLR_END;

            // 到这里只剩 BEP_OK / BEP_PRESENT 两种。
            if (bepState == BEP_OK)
            {
                // 8899 回 HELLO 是唯一 100% 的正面证据，其它什么都不用看。
                // 版本不符时要说清装哪一份，不能只报「不符」—— 见 NativeVerHint。
                if (natState == NAT_STALE) return CLR_WARN + NativeVerHint() + CLR_END;
                // 没有 NVENC：不是装错了东西，是这台机器编不了。写清楚原因，
                // 否则用户会去重装 BepInEx、重拷 dll，折腾一整晚。
                if (natState == NAT_NOGPU)
                    return CLR_WARN + T("需要 NVIDIA 显卡（插件用 NVENC 编码，A 卡和核显不支持）") + CLR_END;
                if (natState == NAT_OK) return CLR_OK + T("准备就绪") + CLR_END;
                // 日志说它加载过、端口却不回话 —— 控制线程没起来 / 被别的东西顶了。
                return CLR_WARN + T("原生层启动失败，请重启 VaM") + CLR_END;
            }

            // 剩下的是 BEP_PRESENT：BepInEx 看着没毛病，但这次没验到原生。
            if (natState == NAT_MISSING)
            {
                // 一句话说完，不拆行：面板建议行高只够三行，拆成「动作 + 路径」
                // 两段再叠一个 BepInEx\ 会溢出去。zip 名、动作、目标目录全在一句
                // 里，UI 自己折行。
                // 说「里面的内容」而不是点名两个文件夹：解压出来是什么样，复制
                // 过去就是什么样，用户不用先理解 plugins\ / VRLive\ 谁归谁。
                // README.txt 被顺手拷进 BepInEx\ 也无害，包内那句已经写明不用管它。
                // 旧版这里让用户去双击 PluginData 里的 bat —— 那条路已经被 Hub
                // 审核判违规（插件投放可执行文件），现在连 zip 里的 bat 也不要了：
                // 包内目录直接按 BepInEx 布局排好，解压、复制、重启，三步全是
                // 用户自己的动作，我们不交付任何可执行脚本。
                // 包名带版本号（下载页上就是 VRLive-Native-v1.4.8.zip 这个文件名），
                // 所以用常量拼，不写死在 Loc 表里 —— 否则每次发版都要改一条翻译。
                return CLR_WARN + T("解压") + " " + NATIVE_VER_NAME + ".zip"
                    + T("，把里面的内容复制到 BepInEx\\ 里") + CLR_END;
            }

            // 文件都在、preloader 也没崩，端口就是不通 —— 只能先重启试。
            // 第二步给「重装 BepInEx」而不是「重拷 dll」：dll 已经在位，
            // 再拷一遍同样的字节没有意义。
            return CLR_WARN + T("重启 VaM。若重启后依旧如此，请重新安装 BepInEx 5.4.23.6") + CLR_END;
        }

        // ---------------- 文件诊断与导出 ----------------

        // 端口不通时才走到这里：填 bepState / natState，缺文件就导出一份。
        //
        // 全部是 O(1) 定点查询：1 次目录存在 + 4 次文件存在。**不列任何目录** ——
        // 2026-11-30 为了找 var 包名枚举过 AddonPackages（975 个 / 58 GB），
        // 那就是「加载卡一下」的来源。路径全都写死，不确定就报缺，不猜。
        void Diagnose()
        {
            bepState = BEP_UNKNOWN;
            natState = NAT_UNKNOWN;

            string root = GetVAMPath();
            if (root == null || root.Length == 0) return;
            root = root.Replace('\\', '/');

            string bep = root + "/BepInEx";

            // BepInEx 三态：目录都没有 = Missing；目录在但关键文件缺 = Bad。
            // winhttp.dll 是 Doorstop 的代理入口（必须在 VaM 根目录），
            // core 里的 preloader 才是真正扫 plugins 的那一环。
            bool bepDir = SysDir(bep);
            bool hasWinhttp = SysFile(root + "/winhttp.dll");
            bool hasPreloader = SysFile(bep + "/core/BepInEx.Preloader.dll");

            if (!bepDir) bepState = BEP_MISSING;
            else if (!hasWinhttp || !hasPreloader) bepState = BEP_BAD;
            else
            {
                // 文件齐 ≠ 能用。两级证据按顺序查：
                //   1) preloader 自己的日志：它每次启动都崩的话，plugins 一个都不会加载；
                //   2) 原生的日志：它在本次进程里被 LoadLibrary 起来过。
                // 两条都过才敢给绿。查不到就报「安装存在」—— 装了、看着没毛病、
                // 就是没验过，不能让用户以为已经好了。
                CheckPreloader(root);
                if (preloaderCheck == 2) bepState = BEP_CRASHED;
                else
                {
                    CheckNativeLog(root);
                    bepState = (nativeLogCheck == 1 || nativeLogCheck == 2)
                        ? BEP_OK : BEP_PRESENT;
                }
            }

            // Native 四态：缺任何一个文件 = Missing；文件齐又没加载证据 = Present；
            // 日志证明本次进程加载过、但端口没通 = Loaded；端口回了 HELLO 才是 OK
            // （OK 那条在 HealthTick 里直接给，不走这里）。
            bool bootOk = SysFile(bep + "/plugins/VRLiveBootstrap.dll");
            bool nativeOk = SysFile(bep + "/VRLive/VRLiveNative.dll");

            if (bootOk && nativeOk)
            {
                natState = (nativeLogCheck == 1 || nativeLogCheck == 2)
                    ? NAT_LOADED : NAT_PRESENT;
                return;
            }

            natState = NAT_MISSING;
        }

        // preloader 崩没崩，只信它自己写的日志。
        //
        // BepInEx 的 preloader 一旦挂掉，会在 VaM 根目录留一份
        // preloader_YYYYMMDD_HHMMSS_mmm.log，里面固定有
        //   [Fatal] Could not run preloader!
        // 而 Chainloader 根本没起来 —— plugins 里的 dll 一个都不会被加载，原生层
        // 永远「未加载」，用户重装插件一万次也没用。只看文件在不在，永远判不出来。
        //
        // ⚠ 不能只看「有没有崩溃日志」：F 盘那台早修好了，根目录里还躺着 11-19 的
        //   三份老崩溃日志，照这么判会把好机器判成坏的。真正的判据是**新旧**：
        //   崩掉的那次启动不会写 BepInEx\LogOutput.log（那是 Chainloader 起来之后
        //   才有的），所以
        //       最新的 preloader 日志 比 LogOutput.log 新  → 本次启动崩了
        //       反过来                                      → 后来已经修好
        //   2026-11-30 三份环境实测都符合：E 盘 12:37 > 07-21（崩），
        //   F 盘 11-19 < 11-30 11:03（好）。
        void CheckPreloader(string root)
        {
            if (preloaderCheck != 0) return;
            preloaderCheck = 1;         // 先当作正常：查不出来就不要冤枉人家
            try
            {
                // 1.20.77.3 上 GetFiles 的实参要求没有文档（1.22 反编译都没法做，
                // 反射只能看签名），所以两种写法都试，谁出结果用谁，并且把
                // 「哪种好用 / 返回几条 / 报什么错」全部记进 diagNote —— 排查
                // 时直接看日志，不要再靠猜。
                string[] logs = ListPreloaderLogs(root);
                if (logs == null || logs.Length == 0)
                {
                    Note("no preloader log");
                    return;
                }

                // 文件名带定宽时间戳，按字符串取最大就是最新，不用逐个读时间。
                string newest = logs[0];
                for (int i = 1; i < logs.Length; i++)
                    if (string.CompareOrdinal(logs[i], newest) > 0) newest = logs[i];

                string body = FileManagerSecure.ReadAllText(newest);
                if (body == null || body.IndexOf("Could not run preloader") < 0)
                {
                    Note("log ok: " + newest);
                    return;
                }

                // 判新旧不用 FileLastWriteTime —— 1.20.77.3 的 FileManagerSecure
                // 没有这个方法（1.22 才加，2026-11-30 反射对过两份 Assembly-CSharp），
                // 用了就是 CS117。日志文件名本身就带秒级时间戳，比读文件时间还准。
                //
                // 比的是「本次进程启动时刻」：VaM 已经跑了 X 秒，于是
                //   启动时刻 ≈ DateTime.Now - realtimeSinceStartup
                // 崩溃日志比它还新 → 就是本次启动崩的；比它旧 → 那是历史，早修好了。
                DateTime tLog;
                if (!TryLogTime(newest, out tLog))
                {
                    Note("name unparsable: " + newest);
                    return;
                }
                DateTime sessionStart = SessionStart();
                if (tLog < sessionStart.AddSeconds(-60))
                {
                    // 留 60 秒给慢机器
                    Note("old log " + tLog.ToString("MM-dd HH:mm:ss")
                        + " < start " + sessionStart.ToString("MM-dd HH:mm:ss"));
                    return;
                }

                preloaderCheck = 2;
                Note("preloader crashed: "
                    + (body.IndexOf("Mono.Cecil") >= 0 ? "cecil conflict" : newest));
            }
            catch (Exception e)
            {
                Note("preloader check: " + e.Message);
            }
        }

        // 取根目录下的 preloader_*.log。
        //
        // ⚠ 2026-11-30 第一次真机测试：面板仍报 BepInEx: OK，说明这条链在
        //   GetFiles 那里就没出结果。两种写法都试一遍，顺带把结果记进日志。
        string[] ListPreloaderLogs(string root)
        {
            string[] a = KeepPreloaderLogs(TryGetFiles(root, "preloader_*.log"));
            if (a != null && a.Length > 0) { Note("gf-dir:" + a.Length); return a; }
            string[] b = KeepPreloaderLogs(TryGetFiles(root + "/", "preloader_*.log"));
            if (b != null && b.Length > 0) { Note("gf-slash:" + b.Length); return b; }
            return a;
        }

        // pattern 有没有被 strict 执行没有保证（1.20.77.3 实测回 23 条，刚好等于
        // 目录里 preloader 日志的总数，说不好是筛过还是没筛），这里按文件名再筛
        // 一遍：别的文件混进来就可能抢到「最新」那个位置，判定直接跑偏。
        static string[] KeepPreloaderLogs(string[] files)
        {
            if (files == null || files.Length == 0) return files;
            int n = 0;
            for (int i = 0; i < files.Length; i++)
                if (FileName(files[i]).IndexOf("preloader_") == 0) n++;
            if (n == files.Length) return files;         // 全合格，不折腾
            string[] keep = new string[n];
            n = 0;
            for (int i = 0; i < files.Length; i++)
                if (FileName(files[i]).IndexOf("preloader_") == 0) keep[n++] = files[i];
            return keep;
        }

        // GetFiles 回来的是混斜杠路径（调用方的 root 已转成 '/'，文件名这段却是
        // 原生 '\\'），取最后一段必须两种分隔符一起比。
        static string FileName(string path)
        {
            int slash = path.LastIndexOf('/');
            int bslash = path.LastIndexOf('\\');
            int cut = slash > bslash ? slash : bslash;
            return cut >= 0 ? path.Substring(cut + 1) : path;
        }

        string[] TryGetFiles(string dir, string pattern)
        {
            try { return FileManagerSecure.GetFiles(dir, pattern); }
            catch (Exception e)
            {
                Note("gf fail '" + dir + "': " + e.Message);
                return null;
            }
        }

        // preloader_20261130_123713_730.log → 2026-11-30 12:37:13
        //
        // 手工切串，不用 DateTime.ParseExact：那个要传 IFormatProvider，还会受
        // 区域设置影响（这台机器上的 VaM 未必跑在 zh-CN）。名字是定宽的，自己
        // 取位数最稳，出错就 return false，让调用方当作「判断不出来」。
        //
        // ⚠ FileManagerSecure.GetFiles 回来的是**混斜杠**路径：
        //     E:/temp/pico/VaM 1.20.77.3\preloader_20261130_135621_710.log
        //   前面一段是调用方传进去的 root（Diagnose 里 Replace('\\','/') 过），
        //   文件名这段却是原生 '\\'。只认 '/' 会在 "VaM 1.20.77.3" 中间切断，
        //   留下的串再按位取值必然解析失败 → "name unparsable" → 崩溃判不出来，
        //   面板一路显示 OK。两种分隔符取**更靠右**的那个才对。
        static bool TryLogTime(string path, out DateTime t)
        {
            t = DateTime.MinValue;
            string name = FileName(path);
            if (name.Length < 29) return false;
            // 名字对不上就不是 preloader 日志（GetFiles 的 pattern 未必被严格
            // 执行，可能把别的文件也交出来），别硬解析成某个年份。
            if (name.IndexOf("preloader_") != 0) return false;

            int y, mo, d, h, mi, s;
            if (!int.TryParse(name.Substring(10, 4), out y)) return false;
            if (!int.TryParse(name.Substring(14, 2), out mo)) return false;
            if (!int.TryParse(name.Substring(16, 2), out d)) return false;
            if (!int.TryParse(name.Substring(19, 2), out h)) return false;
            if (!int.TryParse(name.Substring(21, 2), out mi)) return false;
            if (!int.TryParse(name.Substring(23, 2), out s)) return false;

            try { t = new DateTime(y, mo, d, h, mi, s); }
            catch (Exception) { return false; }
            return true;
        }

        // 本次进程的启动时刻 ≈ 现在 - 已经跑了多久。
        // 「这份日志是不是本次写的」全靠它，写成方法免得两处各算一遍、门限还不一样。
        static DateTime SessionStart()
        {
            return DateTime.Now.AddSeconds(-(double)Time.realtimeSinceStartup);
        }

        // 原生层到底有没有在**本次进程**里被加载 —— 读它自己写的 VRLiveNative.log。
        //
        // 第一行固定是：[11:03:25.377] === loaded, pid=2764, mode=standalone, dir=...
        // 这份文件每次启动**覆盖写**（native 侧 CREATE_ALWAYS），所以内容永远只对应
        // 最近一次加载；「是不是这次的」只能靠时间戳比进程启动时刻。
        //
        // 另外两行是判端口冲突的正解，比自己连一次 8899 靠谱：
        //   bind failed 10048 (port 8899 busy?)   → 端口被别人占了
        //   listening on 127.0.0.1:8899           → 它在监听
        //
        // ⚠ 这只是**证据**，不是证明：文件可能被杀软改写，时间戳也可能撞上上一次
        //   会话。所以它只把「文件齐、没验过」抬到「已加载」；真正给绿的那一条
        //   永远只有 8899 回 HELLO。
        void CheckNativeLog(string root)
        {
            if (nativeLogCheck != 0) return;
            nativeLogCheck = 3;
            try
            {
                string body = FileManagerSecure.ReadAllText(root + NAT_LOG_REL);
                if (body == null || body.IndexOf("=== loaded") < 0)
                {
                    Note("no native log");
                    return;
                }
                TimeSpan clock;
                if (!TryClockTime(body, out clock))
                {
                    Note("native log: no timestamp");
                    return;
                }
                // 日志只写时分秒，日期用「进程启动那天」；跨午夜会算出未来时刻，减一天。
                DateTime tLog = SessionStart().Date + clock;
                if (tLog > DateTime.Now.AddMinutes(5)) tLog = tLog.AddDays(-1);
                if (tLog < SessionStart().AddSeconds(-60))
                {
                    Note("old native log " + clock.ToString());
                    return;
                }
                if (body.IndexOf("bind failed") >= 0)
                {
                    nativeLogCheck = 2;
                    Note("native: bind failed (port busy)");
                    return;
                }
                nativeLogCheck = 1;
                Note("native: loaded, "
                    + (body.IndexOf("listening on 127.0.0.1") >= 0 ? "listening" : "no listen line"));
            }
            catch (Exception e)
            {
                Note("native log: " + e.Message);
            }
        }

        // "[11:03:25.377] === loaded ..." → 11:03:25
        static bool TryClockTime(string body, out TimeSpan t)
        {
            t = TimeSpan.Zero;
            if (body == null || body.Length < 15) return false;
            if (body[0] != '[') return false;
            int h, mi, s;
            if (!int.TryParse(body.Substring(1, 2), out h)) return false;
            if (!int.TryParse(body.Substring(4, 2), out mi)) return false;
            if (!int.TryParse(body.Substring(7, 2), out s)) return false;
            if (h < 0 || h > 23 || mi < 0 || mi > 59 || s < 0 || s > 59) return false;
            t = new TimeSpan(h, mi, s);
            return true;
        }

        // v1.4.7：WriteInstaller() 已删除。
        //
        // 它原来是「插件把内嵌的 install.bat 写进 Custom/PluginData，让用户双击」。
        // 技术上完全可行（PluginData 在写白名单里），但 VaM Hub 2026-12-01 明确定为
        // 违规：插件向磁盘投放可执行文件 = 绕过沙箱。整条链拆掉，插件现在对磁盘
        // **零写入**，只读日志、只连端口。
        //
        // 别用「写到别的白名单目录」「改成 .cmd」「拆成几段文本让用户自己拼」
        // 之类的变体回来，审核的措辞是 "up to and including a permanent ban"。

        void Note(string s)
        {
            diagNote = diagNote.Length == 0 ? s : diagNote + " | " + s;
        }

        // exists 判断包一层。注意 FileExists 撞到「存在但不在读白名单」的路径时
        // 是**抛异常**而不是返回 false，而且只有 File.Exists 为真才会走到那个检查
        // —— 所以抛就说明文件在。读白名单是 RegisterSecureReadPath(".")，整个
        // VaM 目录都在内，这里正常不会抛。
        //
        // ⚠ 它只认磁盘。var 内文件（包内路径）在这里恒为 false —— 这正是
        //    「不能靠读包自愈」的原因，见文件开头常量那段的说明。
        static bool SysFile(string p)
        {
            try { return FileManagerSecure.FileExists(p, true); }
            catch (Exception) { return true; }
        }

        // 只判断目录存不存在，不枚举内容。onlySystemDirectories:true 让
        // FileManager 跳过 var 虚拟目录的字典查询，直接 Directory.Exists —— 一次
        // 系统调用，跟整个目录里有什么东西无关。用它区分「BepInEx 没装」和
        // 「装了但不完整」，比只看两个文件准。
        static bool SysDir(string p)
        {
            try { return FileManagerSecure.DirectoryExists(p, true); }
            catch (Exception) { return true; }
        }

        // ---------------- 探测 ----------------

        // 返回 NP_OK / NP_REFUSED / NP_FOREIGN
        //
        // 只连一次、读一行 HELLO 就走。原生层的控制线程是**串行**的
        // （ServeClient 返回后才 accept 下一个），所以这个探测只能在空闲时做；
        // 探测完立刻关，原生层那边 ServeClient 读到断开就回到 accept。
        //
        // 顺手把 HELLO 里的 api= 抠出来：这一行是唯一一次「不用额外发包就能
        // 问到版本」的机会。老 dll 没有这个字段，抠不到就留 -1，按陈旧处理。
        int ProbeNative()
        {
            TcpClient c = new TcpClient();
            try
            {
                c.NoDelay = true;
                // **不能同步 Connect**：这台机器上原生层没跑时，连 127.0.0.1:8899
                // 要 2 秒才回 ECONNREFUSED（见 TcpConnect 的实测）。健康探测在主线程
                // 的 Update 里，同步连一次就是整整 2 秒的卡顿。这里给 50 ms 预算。
                if (!TcpConnect(c, "127.0.0.1", NATIVE_PORT, HEALTH_CONNECT_MS))
                    return NP_REFUSED;

                c.ReceiveTimeout = 800;
                NetworkStream ns = c.GetStream();
                string line = ReadLineShort(ns);
                if (line == null) return NP_REFUSED;
                if (!line.StartsWith("HELLO")) return NP_FOREIGN;

                healthNativeApi = ParseIntField(line, "api=", -1);
                // nvenc=0 表示这台机器没有 NVIDIA 的编码 API。老 dll 不报这个字段，
                // 抠不到就留 -1 —— 按「有」处理，绝不能因为探测不到就把能用的机器锁死。
                healthNvEnc = ParseIntField(line, "nvenc=", -1);
                return NP_OK;
            }
            catch (Exception)
            {
                // 注意：超时抛的是 IOException，但**不能**写 catch (IOException) ——
                // 那是 System.IO 的类型，引用即编译失败。统一按 Exception 兜。
                return NP_REFUSED;
            }
            finally
            {
                try { c.Close(); } catch (Exception) { }
            }
        }

        // 从 "HELLO VRLiveNative version=101 api=108 nvenc=1" 里抠某个 key 后面的数字。
        // 取不到返回 dflt —— 老 dll 没有 api= / nvenc=，那正是「不知道」的证据，
        // 调用方分别按「陈旧」和「有」处理。
        static int ParseIntField(string hello, string key, int dflt)
        {
            int at = hello.IndexOf(key, StringComparison.Ordinal);
            if (at < 0) return dflt;
            at += key.Length;
            int end = at;
            while (end < hello.Length && hello[end] >= '0' && hello[end] <= '9') end++;
            if (end == at) return dflt;
            int v;
            return int.TryParse(hello.Substring(at, end - at), out v) ? v : dflt;
        }

        // 只读握手那一行，最多 128 字节。ReadByte 会遵守 ReceiveTimeout，
        // 到点抛异常 —— 由外层 catch 收拾，不在这里死等。
        // 128 而不是 64：HELLO 现在带两个字段（api= / nvenc=）已经 48 字节，
        // 再往里加字段时 64 会在字段中间静默截断，抠出来的就是个错值。
        static string ReadLineShort(NetworkStream ns)
        {
            byte[] buf = new byte[128];
            int n = 0;
            while (n < buf.Length)
            {
                int b = ns.ReadByte();
                if (b < 0) break;
                if (b == '\n') break;
                buf[n++] = (byte)b;
            }
            if (n == 0) return null;
            return System.Text.Encoding.UTF8.GetString(buf, 0, n).TrimEnd('\r');
        }

    }
}
