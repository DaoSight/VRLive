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
        const int BEP_OK = 1;
        const int BEP_BAD = 2;
        const int BEP_MISSING = 3;

        const int NAT_UNKNOWN = 0;
        const int NAT_OK = 1;
        const int NAT_NOT_LOADED = 2;
        const int NAT_MISSING = 3;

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

        // 探测的连接预算。原生层在跑时 loopback 连接是亚毫秒级的，50 ms 就是
        // 200 倍的余量；没跑时这台机器要 2 秒才回 ECONNREFUSED，所以到点必须
        // 主动放弃 —— 用户实测 150 ms 仍能感觉到「点开 UI 顿一下」，降到 50。
        const int HEALTH_CONNECT_MS = 50;

        // dist 里的相对位置。手工解压部署时它就是磁盘上的文件；
        // VAR 部署时**仍然写这个路径** —— VaM 挂载 var 后会把包内文件挂进虚拟索引，
        // 读取时无需知道包名和版本号，也不需要 AddonPackages/X.var:/... 那种写法。
        const string DIST_BOOT_REL = "/Custom/Scripts/VRLive/dist/VRLiveBootstrap.dll";
        const string DIST_NATIVE_REL = "/Custom/Scripts/VRLive/dist/VRLiveNative.dll";
        // 安装脚本。它和两份 dll 一起导到 PluginData，用户双击即可归位。
        // 之所以要有它：两个 dll 的目标目录不同（plugins / VRLive），
        // 手拖要记两条路径，还容易拖错一层。脚本里写死，出错面小得多。
        const string DIST_BAT_REL = "/Custom/Scripts/VRLive/dist/install.bat";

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
        bool exportFailed;       // 导出失败 → 没 bat 可跑，建议换成「重装插件」
        string exportNote = "";  // 导出过程（成功是目标路径，失败是原因），进 DebugLog

        // ---------------- 对外：UI 用 ----------------

        // 按钮该不该灰。
        // 还没探测出结果一律放行 —— 结果没出来就把按钮锁上，用户只会觉得插件坏了。
        bool HealthBlocksStart()
        {
            if (!healthProbed) return false;
            return bepState != BEP_OK || natState != NAT_OK;
        }

        // ---------------- 建控件 ----------------

        // 三行都必须短：半宽面板里 InfoOneLine 一行就 35px，长了被裁。
        // Suggestion 那行有可能塞下一条完整路径，给 70（两行，自动换行）。
        void HealthInit()
        {
            bepInfo = new JSONStorableString("BepInExHealth", "");
            Utils.SetupInfoOneLine(this, bepInfo, false);

            nativeDllInfo = new JSONStorableString("NativeDllHealth", "");
            Utils.SetupInfoOneLine(this, nativeDllInfo, false);

            adviceInfo = new JSONStorableString("HealthAdvice", "");
            Utils.SetupInfoTextNoScroll(this, adviceInfo, 70f, false);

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
                portTaken = (port == NP_FOREIGN);
                Diagnose();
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
            return "unknown";
        }

        static string NatName(int s)
        {
            if (s == NAT_OK) return "OK";
            if (s == NAT_NOT_LOADED) return "not-loaded";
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

            bepInfo.val = Field("BepInEx: ", bepState == BEP_OK ? "OK" : BepStateText(),
                bepState == BEP_OK ? CLR_OK : (bepState == BEP_UNKNOWN ? CLR_DIM : CLR_BAD));

            nativeDllInfo.val = Field("Native DLL: ", NatStateText(),
                natState == NAT_OK ? CLR_OK
                : (natState == NAT_UNKNOWN ? CLR_DIM
                : (natState == NAT_MISSING ? CLR_WARN : CLR_BAD)));

            // 不带 "Suggestion:" 前缀 —— 面板上就是一句「你现在该干什么」。
            adviceInfo.val = AdviceText();
        }

        // 标签保持控件默认色，只给值上色。
        static string Field(string label, string value, string color)
        {
            return label + color + value + CLR_END;
        }

        // 注意 T() 的 key 一律是**中文原文**（LocEn 是中→英表），
        // 传英文进去在中文界面下会原样显示英文。
        string BepStateText()
        {
            if (bepState == BEP_BAD) return T("异常");
            if (bepState == BEP_MISSING) return T("缺失");
            return "?";
        }

        string NatStateText()
        {
            if (natState == NAT_NOT_LOADED) return T("未加载");
            if (natState == NAT_MISSING) return T("缺失");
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
                return CLR_WARN + T("端口 8899 被占，先关掉占用它的程序") + CLR_END;

            if (bepState != BEP_OK)
                return CLR_BAD + T("请安装 / 修复 BepInEx") + CLR_END;

            if (natState == NAT_OK) return "";

            if (natState == NAT_MISSING)
            {
                // 导出失败时 PluginData 里没有 bat 可跑，让它跑只会白找一趟。
                if (exportFailed)
                    return CLR_BAD + T("dll 缺失，重装插件") + CLR_END;
                // 不写文件名、也不写全路径：那行就在面板里，用户往下一扫就是
                // PluginData 里的 install.bat；写全路径反而在窄面板里折成两行。
                return CLR_WARN + T("运行下方的 .bat 并重启 VAM") + CLR_END;
            }

            // NAT_NOT_LOADED：文件都在，只是这次进程没把 bootstrap 拉起来。
            // 这是唯一「重启就能好」的情况，所以只在这里说重启。
            return CLR_WARN + T("请重启 VAM") + CLR_END;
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
            else bepState = BEP_OK;

            // Native 三态：两个文件都在但端口不通 = Not loaded（这次进程没拉起来）；
            // 缺任何一个 = Missing。bootstrap 是硬前置，native 放对位置它也会自己补。
            bool bootOk = SysFile(bep + "/plugins/VRLiveBootstrap.dll");
            bool nativeOk = SysFile(bep + "/VRLive/VRLiveNative.dll");

            if (bootOk && nativeOk)
            {
                natState = NAT_NOT_LOADED;
                return;
            }

            natState = NAT_MISSING;

            // 导出只做一次。BepInEx 没装也照样导 —— bat 会把 BepInEx 的目录
            // 直接建出来（`mkdir`），用户之后装 BepInEx 时解压覆盖不会删掉
            // 先放进去的 dll，装完直接启动就能用，不必回头再跑一遍。
            if (exportTried) return;
            exportTried = true;
            exportFailed = !ExportAll(root, bootOk, nativeOk);
        }

        // 三份一起导：两份 dll（缺哪个导哪个）+ 安装脚本（每次都刷一遍）。
        bool ExportAll(string root, bool bootOk, bool nativeOk)
        {
            bool ok = true;
            if (!bootOk) ok = ExportOne(root, DIST_BOOT_REL, "/VRLiveBootstrap.dll");
            // 「&& !」是为了让失败也进 ok：原来只调不判，native 那步失败了照样报
            // EXPORTED，用户跑去 PluginData 只会发现少一个文件。
            if (!nativeOk && !ExportOne(root, DIST_NATIVE_REL, "/VRLiveNative.dll")) ok = false;
            // 脚本只有一个字节级动作，重复覆盖没有副作用，却能保证
            // PluginData 里那份永远跟 var 内的一致。
            if (!ExportOne(root, DIST_BAT_REL, "/install.bat")) ok = false;
            return ok;
        }

        // 从 var 或 Custom/Scripts 里取一份文件，写到 Custom/PluginData/VRLive/。
        // 失败时 exportNote 记原因，成功时记目标路径；一次导出可能落三个文件，
        // 所以是累加不是覆盖。
        bool ExportOne(string root, string srcRel, string fileName)
        {
            string src;
            byte[] data = ReadDistFile(root, srcRel, out src);
            if (data == null)
            {
                Note(src);
                return false;
            }

            try
            {
                string dir = root + EXPORT_DIR;
                // PluginData 在插件写白名单里（不需要用户确认），不存在会递归建。
                FileManagerSecure.CreateDirectory(dir);
                string dst = dir + "/" + fileName;
                FileManagerSecure.WriteAllBytes(dst, data);
                Note("exported " + dst);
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

        // 只读这一个路径，**不列目录、不猜包名**。
        //
        // 两种部署走同一条路：
        //   手工解压：磁盘上真有 Custom/Scripts/VRLive/dist/xxx；
        //   VAR     ：VaM 启动时已把包内文件挂进 pathToVarFileEntry，
        //             ReadAllBytes → GetFileEntry 直接命中 VarFileEntry。
        // 都是字典查询，与包的数量无关。
        //
        // 曾经这里有一段「扫 AddonPackages 找 VRLive*.var」的兜底 —— 那是错的：
        // 975 个包 / 58 GB 在主线程上枚举一遍，就是加载时卡一下的来源。而且
        // var 索引本来就是 VaM 自己的活，插件去重扫一遍既慢又可能踩到未完成的挂载。
        // 读不到就是没装，直接把原因写进日志让用户看，不要替 VaM 猜。
        byte[] ReadDistFile(string root, string rel, out string src)
        {
            string disk = root + rel;
            try
            {
                byte[] b = FileManagerSecure.ReadAllBytes(disk);
                if (b != null && b.Length > 0)
                {
                    src = disk;
                    return b;
                }
                src = "empty: " + disk;
            }
            catch (Exception e)
            {
                // 最常见的就是「包没挂载 / 没装」，异常消息里带路径，够定位。
                src = "miss: " + e.Message;
            }
            return null;
        }

        // exists 判断包一层。注意 FileExists 撞到「存在但不在读白名单」的路径时
        // 是**抛异常**而不是返回 false，而且只有 File.Exists 为真才会走到那个检查
        // —— 所以抛就说明文件在。读白名单是 RegisterSecureReadPath(".")，整个
        // VaM 目录都在内，这里正常不会抛。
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
    }
}
