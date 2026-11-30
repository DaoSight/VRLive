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
        //   因此这里不搬，只「导出」：把 dist 里的两份 dll **连同安装脚本**复制到
        //   Custom/PluginData/VRLive/（白名单内、且不需用户确认），然后提示跑一次 bat。
        //   脚本替用户记住两个目标路径，拖一次之后所有升级都不再需要动 BepInEx。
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
        // 不进 LocEn 表。第三行控件高度 70px，装得下两行。
        const string BAT_REL = "Custom\\PluginData\\VRLive\\install.bat";

        // 探测的连接预算。原生层在跑时 loopback 连接是亚毫秒级的，50 ms 就是
        // 200 倍的余量；没跑时这台机器要 2 秒才回 ECONNREFUSED，所以到点必须
        // 主动放弃 —— 用户实测 150 ms 仍能感觉到「点开 UI 顿一下」，降到 50。
        const int HEALTH_CONNECT_MS = 50;

        // 安装脚本内嵌在源码里（见本文件末尾 INSTALL_BAT），**不读 dist/**。
        //
        // 曾经的做法是从 Custom/Scripts/VRLive/dist/ 读两份 dll + 一个 bat，
        // 再写到 PluginData 让用户双击。那套只在**解压版**成立：var 部署时
        // 包内文件只存在于 MVR.FileManagement 的虚拟索引（pathToVarFileEntry），
        // 而 MVR.FileManagementSecure.FileManagerSecure 只认磁盘路径 + 写白名单，
        // 对包内路径一律回「不存在」—— 2026-11-30 三份环境实测：
        // 解压版导出成功、1.20.77.3 与 1.22 两份纯 var 环境都一个字节写不出。
        //
        // 分工改成：C# 只写这一个文本文件（写 PluginData 是通的），
        // 取 dll 的活交给 bat —— 它有完整文件权限，能把 .var 当 zip 直接解开。
        // 于是「缺 dll」永远有一条走得通的路，不再是死胡同。

        // 导出落地处。Custom/PluginData 是插件白名单里唯一「写了不弹确认」的目录，
        // 用 Custom/VRLive 每次都会弹框问用户，太吵。
        const string EXPORT_DIR = "/Custom/PluginData/VRLive";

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
        bool exportTried;        // 导出只做一次，别每轮探测都重来
        bool exportFailed;       // 写 install.bat 失败 → 只能提示用户手动复制 dll
        string exportNote = "";  // 导出过程（成功是目标路径，失败是原因），进 DebugLog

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
                natState = NAT_OK;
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
                + (exportNote.Length > 0 ? "  [" + exportNote + "]" : ""));

            // 通了就不用再探；没通就把 6 次机会用完好让用户早点看到红字。
            if (natState == NAT_OK) healthProbes = HEALTH_MAX_PROBES;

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
            if (natState == NAT_LOADED) return T("已加载");
            if (natState == NAT_PRESENT) return T("文件存在");
            if (natState == NAT_MISSING) return T("文件缺失");
            if (natState == NAT_OK) return "OK";
            return "?";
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
            // 这一档不再提 .bat：装好之后重新加载插件，会自己落到「文件缺失」那档
            // 再提示跑 bat，不必在一条红字里塞两件事。
            if (bepState == BEP_CRASHED)
                return CLR_BAD + T("重装 BepInEx 5.4.23.6") + CLR_END;

            // BepInEx 没好时，按「dll 现在是什么状态」分两种说法。
            // dll 已经就位时说「跑 bat」是废话；反过来只说「装 BepInEx」，
            // 用户装完重启才发现还要拷 dll，就是白重启一次。
            if (bepState == BEP_MISSING || bepState == BEP_BAD)
            {
                if (natState == NAT_MISSING)
                {
                    // 写不进 PluginData 时没有 bat 可跑，只能让用户手动搬。
                    if (exportFailed)
                        return CLR_BAD + T("安装 BepInEx，然后手动复制 dll") + CLR_END;
                    return CLR_BAD + T("安装 BepInEx，并运行下方的 .bat") + "\n" + BAT_REL + CLR_END;
                }
                return CLR_BAD + T("安装 BepInEx，然后重启 VaM") + CLR_END;
            }

            // 到这里只剩 BEP_OK / BEP_PRESENT 两种。
            if (bepState == BEP_OK)
            {
                // 8899 回 HELLO 是唯一 100% 的正面证据，其它什么都不用看。
                if (natState == NAT_OK) return CLR_OK + T("准备就绪") + CLR_END;
                // 日志说它加载过、端口却不回话 —— 控制线程没起来 / 被别的东西顶了。
                return CLR_WARN + T("原生层启动失败，请重启 VaM") + CLR_END;
            }

            // 剩下的是 BEP_PRESENT：BepInEx 看着没毛病，但这次没验到原生。
            if (natState == NAT_MISSING)
            {
                // 写 bat 失败只有一种情况：Custom/PluginData 本身写不进去
                // （目录只读、杀软拦截、整盘权限异常）。这时确实没有可跑的
                // 东西，才直说「手动复制」。别写成「重装插件」—— 重装一百次
                // 也是同一个结果，那是条死胡同。
                if (exportFailed)
                    return CLR_BAD + T("无法写入 PluginData，请手动复制 dll") + CLR_END;
                // 两行：第一行说做什么（这行短，不会折），第二行给路径。
                // 早期只写「运行下方的 .bat」，面板下面根本没东西，用户找不到；
                // 后来把路径塞进同一行，又变成「Run」单独占一行。分开写两头都顾上。
                return CLR_WARN + T("运行下方的 .bat，然后重启 VaM") + "\n" + BAT_REL + CLR_END;
            }

            // 文件都在、preloader 也没崩，端口就是不通 —— 只能先重启试。
            // 第二步给「重装 BepInEx」而不是「重跑 .bat」：dll 已经在位，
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

            // 写 bat 只做一次。BepInEx 没装也照样写 —— bat 会把 BepInEx 的目录
            // 直接建出来（mkdir），用户之后装 BepInEx 时解压覆盖不会删掉先放进去
            // 的 dll，装完直接启动就能用，不必回头再跑一遍。
            if (exportTried) return;
            exportTried = true;
            exportFailed = !WriteInstaller(root);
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
                // 「哪种好用 / 返回几条 / 报什么错」全部记进 exportNote —— 排查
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

        // 只写一个文件：内嵌的 install.bat。dll 既不在这里读、也不在这里写。
        //
        // 为什么每次都重写：它就 3 KB，纯文本覆盖没有副作用，却能保证用户手里
        // 那份脚本永远跟当前插件版本一致（以后 bat 里的匹配规则要是变了，
        // 老用户不会拿到一个过期的副本）。
        bool WriteInstaller(string root)
        {
            try
            {
                string dir = root + EXPORT_DIR;
                // PluginData 在插件写白名单里（不需要用户确认），不存在会递归建。
                FileManagerSecure.CreateDirectory(dir);
                string dst = dir + "/install.bat";
                FileManagerSecure.WriteAllText(dst, INSTALL_BAT);
                Note("wrote " + dst);
                return true;
            }
            catch (Exception e)
            {
                Note("write: " + e.Message);
                return false;
            }
        }

        void Note(string s)
        {
            exportNote = exportNote.Length == 0 ? s : exportNote + " | " + s;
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
                return line.StartsWith("HELLO") ? NP_OK : NP_FOREIGN;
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

        // 只读握手那一行，最多 64 字节。ReadByte 会遵守 ReceiveTimeout，
        // 到点抛异常 —— 由外层 catch 收拾，不在这里死等。
        static string ReadLineShort(NetworkStream ns)
        {
            byte[] buf = new byte[64];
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

        // ================= install.bat（内嵌） =================
        // 单一真相源是 dist/install.bat。改完那份，跑一遍
        //     python tools/gen_install_bat.py
        // 重新生成本段，**不要手改这里** —— 两边不一致时，解压版用户跑的是
        // dist 里那份、var 版用户跑的是这里这份，出的错会完全无法复现。
        //
        // 存成字符串数组而不是一个字面量：bat 有近百行，写成一个大字符串既
        // 没法读，也看不出漏没漏行。
        // <BAT-BEGIN>
        static readonly string[] INSTALL_BAT_LINES = new string[] {
            "@echo off",
            "setlocal",
            "REM ---------------------------------------------------------------------------",
            "REM  VRLive install helper.",
            "REM",
            "REM  Puts the two native DLLs where BepInEx looks for them:",
            "REM      VRLiveBootstrap.dll  ->  BepInEx\\plugins\\",
            "REM      VRLiveNative.dll     ->  BepInEx\\VRLive\\",
            "REM",
            "REM  Both target folders are created if missing, so this also works before",
            "REM  BepInEx itself is installed - the DLLs just sit there until it is.",
            "REM  Run it once, then restart VaM.",
            "REM",
            "REM  Source of the DLLs, in this order:",
            "REM    1. Custom\\Scripts\\VRLive\\dist\\          (zip or manual install)",
            "REM    2. AddonPackages\\DaoSight.VRLive.*.var  (Hub / Package Manager install)",
            "REM ---------------------------------------------------------------------------",
            "",
            "set \"HERE=%~dp0\"",
            "for %%I in (\"%HERE%..\\..\\..\") do set \"ROOT=%%~fI\"",
            "",
            "if not exist \"%ROOT%\\Custom\" goto :noroot",
            "",
            "set \"SRC=%ROOT%\\Custom\\Scripts\\VRLive\\dist\"",
            "if exist \"%SRC%\\VRLiveNative.dll\" goto :have",
            "",
            "REM ---------- dist is not on disk: the plugin lives inside a .var ----------",
            "echo [VRLive] dist\\ not on disk, reading the DLLs out of the package...",
            "set \"VAR=\"",
            "for %%F in (\"%ROOT%\\AddonPackages\\DaoSight.VRLive.*.var\") do set \"VAR=%%~fF\"",
            "if \"%VAR%\"==\"\" goto :novar",
            "REM without a match, for hands back the literal pattern with the *, so re-check",
            "if not exist \"%VAR%\" goto :novar",
            "echo [VRLive] package: %VAR%",
            "",
            "set \"TMP=%TEMP%\\vrlive_pkg\"",
            "if exist \"%TMP%\" rd /s /q \"%TMP%\"",
            "mkdir \"%TMP%\" 2>nul",
            "",
            "REM tar ships with Windows 10 1803+ and reads .var fine (it is a zip)",
            "tar -xf \"%VAR%\" -C \"%TMP%\" >nul 2>&1",
            "if exist \"%TMP%\\Custom\\Scripts\\VRLive\\dist\\VRLiveNative.dll\" goto :unpacked",
            "",
            "REM older systems: hand it to PowerShell instead",
            "powershell -NoProfile -ExecutionPolicy Bypass -Command \"Expand-Archive -LiteralPath '%VAR%' -DestinationPath '%TMP%' -Force\" >nul 2>&1",
            "if not exist \"%TMP%\\Custom\\Scripts\\VRLive\\dist\\VRLiveNative.dll\" goto :badpkg",
            "",
            ":unpacked",
            "set \"SRC=%TMP%\\Custom\\Scripts\\VRLive\\dist\"",
            "",
            ":have",
            "mkdir \"%ROOT%\\BepInEx\\plugins\" 2>nul",
            "mkdir \"%ROOT%\\BepInEx\\VRLive\" 2>nul",
            "",
            "copy /y \"%SRC%\\VRLiveBootstrap.dll\" \"%ROOT%\\BepInEx\\plugins\\\" >nul",
            "if errorlevel 1 goto :locked",
            "copy /y \"%SRC%\\VRLiveNative.dll\" \"%ROOT%\\BepInEx\\VRLive\\\" >nul",
            "if errorlevel 1 goto :locked",
            "",
            "echo.",
            "echo    VRLiveBootstrap.dll  ->  BepInEx\\plugins\\",
            "echo    VRLiveNative.dll     ->  BepInEx\\VRLive\\",
            "echo.",
            "echo Done. Restart VaM.",
            "",
            "if exist \"%ROOT%\\BepInEx\\core\\BepInEx.Preloader.dll\" goto :end",
            "echo.",
            "echo NOTE: BepInEx itself is not installed yet. The DLLs above are already in",
            "echo       place and will be used as soon as you install BepInEx.",
            "goto :end",
            "",
            ":novar",
            "echo.",
            "echo [VRLive] Neither AddonPackages\\DaoSight.VRLive.*.var nor dist\\ was found.",
            "echo          Reinstall the plugin first.",
            "goto :end",
            "",
            ":badpkg",
            "echo.",
            "echo [VRLive] Could not unpack the .var (tar and PowerShell both failed).",
            "echo          Unzip DaoSight.VRLive.*.var by hand and copy dist\\VRLive*.dll",
            "echo          into BepInEx yourself.",
            "goto :end",
            "",
            ":locked",
            "echo.",
            "echo [VRLive] Copy failed - the target DLL is probably in use.",
            "echo          Close VaM completely and run this again.",
            "goto :end",
            "",
            ":noroot",
            "echo.",
            "echo [VRLive] Unexpected layout: \"%ROOT%\" has no Custom folder.",
            "echo          Put this file back into Custom\\PluginData\\VRLive and run it.",
            "goto :end",
            "",
            ":end",
            "echo.",
            "pause",
        };
        // <BAT-END>

        static readonly string INSTALL_BAT =
            string.Join("\r\n", INSTALL_BAT_LINES) + "\r\n";
    }
}
