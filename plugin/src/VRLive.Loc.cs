// VRLive —— 界面语言（中文 / English）
// 拆分自 VRLive.cs（partial class）。改这里只需要看这一段职责。
//
// 设计约束（2026-11-29 定）：
//
// 1. **storable 的 name 一律不改。** 那个字符串就是场景存档里的键，也是 VaM 触发器
//    绑定的名字。翻它 = 老场景的设置和触发器全部失效。所以翻译只发生在显示层。
// 2. **控件标题走 UIDynamic.label。** SetupToggle 返回的是 JSONStorableBool，
//    通过 .toggle / .slider / .popup 拿回 UIDynamic 再改 label，键一个字不动。
// 3. **下拉选项走 displayChoices。** JSONStorableStringChooser 的 choices 是存档
//    比对基准（存的就是那串中文），displayChoices 是纯显示层。给英文时换一份
//    等长的英文名列表，.val 仍是中文 —— 所以老场景零迁移。
// 4. 默认英文：VaM 本身是英文软件，Hub 上的读者也是英文用户；中文用户在面板
//    最上面切一下，选择照样存进场景。
using System;
using System.Collections.Generic;
using UnityEngine;
using MeshVR;

namespace VrLive
{
    public partial class VRLive
    {
        // 语言选项本身天然双语，不进翻译表。
        public static readonly List<string> LANG_NAMES = new List<string>() { "English", "中文" };
        public const int LANG_EN = 0;
        public const int LANG_ZH = 1;

        JSONStorableStringChooser uiLangChooser;

        // 控件标题：两条平行列表，下标一一对应。
        readonly List<string> locKeys = new List<string>();
        readonly List<UIDynamic> locUis = new List<UIDynamic>();

        // 下拉选项：chooser + 它的英文显示名（与 choices 等长）。
        readonly List<JSONStorableStringChooser> locChoosers = new List<JSONStorableStringChooser>();
        readonly List<List<string>> locChooserEn = new List<List<string>>();
        // 每个 chooser 的控件本体，以及「顶栏那行当前值」的 Text 缓存。
        //
        // 这两条是踩过坑才有的（2026-11-29 真机第二轮）：UIDynamicPopup 整个类只有
        // 两个字段（popup、labelSpacingRight），它的 label 属性是直接转给
        // UIPopup.label 的 —— 而 UIPopup.label 写的是 labelText，也就是**标题**。
        // 顶栏显示「当前值」的是另一个 Text（topButton 的子节点），只在
        // SetCurrentValue 里被写一次。所以改 displayChoices 之后，标题是新的、
        // 当前值还是老的，必须自己把那个 Text 找出来改。
        readonly List<UIDynamicPopup> locChooserUis = new List<UIDynamicPopup>();
        readonly List<UnityEngine.UI.Text> locChooserTexts = new List<UnityEngine.UI.Text>();

        // 少数控件（文本输入框）的标题是 Text 组件而不是 string，单独一条路。
        readonly List<string> locTextKeys = new List<string>();
        readonly List<UnityEngine.UI.Text> locTexts = new List<UnityEngine.UI.Text>();

        bool IsZh
        {
            get { return uiLangChooser != null && uiLangChooser.val == LANG_NAMES[LANG_ZH]; }
        }

        // 中 → 英。查不到就原样返回，所以漏翻只会露出中文，不会变成空白。
        static readonly Dictionary<string, string> LocEn = new Dictionary<string, string>()
        {
            // ---------- 面板控件标题 ----------
            // 标签一长就被面板截掉（半宽面板约 22 字符），"Cameras" 已经吃过一次，
            // 所以这里用 Cams 而不是 Cameras。
            { "隐藏其他相机（ESC）",                   "Hide Other Cams (ESC)" },
            { "渲染总开关",                           "Render Master Switch" },
            { "显示预览窗口",                         "Show Preview Window" },
            { "复制地址",                             "Copy Address" },
            { "输出方式",                             "Output Mode" },
            { "直播服务器地址",                       "Stream Server Address" },
            { "预览 FOV",                             "Preview FOV" },
            { "相机角分辨率",                         "Angular Resolution" },
            { "相机单眼分辨率",                       "Eye Resolution" },
            { "码率自动（按分辨率×帧率）",            "Auto Bitrate (size × fps)" },
            { "画质档位",                             "Quality Preset" },
            { "相机码率",                             "Bitrate" },
            { "存文件画质 QP",                        "File QP" },
            { "相机帧率（恒定）",                     "Output FPS" },
            { "录制时长（秒）",                       "Seconds To Record" },
            // 桌面 HUD 第三行「已录 / 目标帧数」的单位
            { "帧",                                   "frames" },
            { "全部设置为real time",                  "All → Real Time" },
            { "全部设置为 game time",                 "All → Game Time" },
            { "渲染模式",                             "Render Mode" },
            { "立体模式",                             "Stereo Mode" },
            { "单眼1相机FOV",                         "Single-Cam FOV" },
            { "瞳距（毫米）",                         "IPD (mm)" },
            { "VR 与平面 MSAA",                       "MSAA (VR & Flat)" },
            { "段纹理 mipmap（治锯齿，需 MSAA 关闭）", "Segment mipmap (needs MSAA off)" },
            { "相机目标",                             "Camera Target" },
            { "相机目标（新增 Atom 后请重载插件）",   "Camera Target (reload plugin after adding atoms)" },
            { "目标帧率上限",                         "Frame Rate Cap" },
            { "预览尺寸（%）",                        "Preview Size (%)" },
            { "渲染时恢复视频播放",                   "Resume Video While Rendering" },
            { "VR相机切换为预览模式",                 "Preview Mode Camera" },
            { "全景渲染时关闭实时阴影",               "No Realtime Shadows While Rendering" },
            { "录制阴影预算",                         "Shadow Budget" },
            { "只渲染前半球（VR180 省 40% 像素）",    "Front Hemisphere Only (VR180, -40% px)" },
            { "录制音频（存文件写 WAV，推流混 AAC）",  "Record Audio (WAV file / AAC stream)" },
            { "使用后处理效果",                       "Post Processing" },
            { "从相机位置预览音频",                   "Preview Audio From Camera" },
            { "准星",                                 "Crosshair" },
            { "空物体与目标保持可见",                 "Keep Sphere & Target Visible" },
            { "隐藏其他相机时保留UI",                 "Keep UI When Hiding Cameras" },
            { "界面语言",                             "Language" },

            // ---------- 按钮上的动态文字 ----------
            { "▶ 开始",                               "▶ Start" },
            { "■ 停止",                               "■ Stop" },
            // 热键提示，拼在开始/停止后面（见 UpdateStreamButton）。单独一条是为了
            // 两种语言都能挂上去，而不是写死在某一边。
            { "（F12 切换）",                         " (F12 switch)" },

            // ---------- 下拉选项（只用于 displayChoices，不动存档值） ----------
            { "推流（HTTP 直播）",                    "Stream (HTTP Live)" },
            { "存储到文件",                           "Record to File" },
            { "均衡（推荐）",                         "Balanced (recommended)" },
            { "省空间（约 -28%）",                    "Compact (-28%)" },
            { "画质优先（约 +45%）",                  "Quality (+45%)" },
            { "VR180 立体",                           "VR180 Stereo" },
            { "VR360 立体",                           "VR360 Stereo" },
            { "平面",                                 "Flat" },
            { "VR180 单眼",                           "VR180 Mono" },
            { "VR360 单眼",                           "VR360 Mono" },
            // 每眼几遍渲染 = 每眼几个机位。英文里 "face/eye" 读着像「每只眼几张脸」，
            // 所以统一叫 Cam。中文那边不动（"每眼5面" 是准确的，而且 choices 是存档
            // 比对基准，改一个字老场景的档位就落空）。
            { "每眼5面渲染",                          "5 Cams / Eye" },
            { "每眼2面渲染",                          "2 Cams / Eye" },
            { "每眼1面（固定视角，FOV 见下）",        "1 Cam / Eye (fixed, FOV below)" },
            { "关闭",                                 "Off" },
            { "完整",                                 "Full" },
            { "平衡（远影变糙）",                     "Balanced (rough far shadows)" },
            { "省（近影保留）",                       "Cheap (near shadows only)" },
            { "线性（模糊）",                         "Linear (blurred)" },
            { "Lanczos 3（锐化）",                    "Lanczos 3 (sharp)" },
            { "PNG（无损，大且慢）\n支持透明",        "PNG (lossless, large, slow)\nwith alpha" },
            { "JPEG（有损，小且快）\n不支持透明",     "JPEG (lossy, small, fast)\nno alpha" },

            // ---------- 面板上的错误/状态提示 ----------
            { "纹理探测：预览未启动",                      "Texture probe: preview not running" },
            { "纹理探测失败",                              "Texture probe failed" },
            { "纹理探测异常",                              "Texture probe error" },
            { "喂纹理：预览未启动",                        "Feed: preview not running" },
            { "喂纹理失败",                                "Feed failed" },
            { "喂纹理异常",                                "Feed error" },
            { "喂纹理 OK",                                 "Feed OK" },
            { "纹理有内容",                                "Texture has content" },
            { "START 失败",                                "START failed" },
            { "连不上原生层（8899）——多半是 VRLiveNative.dll 没加载",  "Can't reach native layer (8899) - VRLiveNative.dll probably not loaded" },
            { "相机需要立体渲染",                          "Camera needs stereo rendering" },
            { "相机：先开渲染总开关",                      "Camera: turn on Render Master Switch first" },
            { "相机：SBS 纹理创建失败",                    "Camera: SBS texture creation failed" },
            { "相机：纹理未创建",                          "Camera: texture not created" },
            { "相机：控制通道回包错位",                    "Camera: control reply out of sync" },
            { "相机：共享标志未就绪",                      "Camera: share flag not ready" },
            { "相机：喂帧纹理为空",                        "Camera: feed texture is null" },
            { "相机启动异常",                              "Camera start error" },
            { "相机中断",                                  "Camera interrupted" },
            { "相机 PTR 失败",                             "Camera PTR failed" },
            { "相机 START 失败",                           "Camera START failed" },
            { "相机 SRC 失败",                             "Camera SRC failed" },
            { "相机已停止",                                "Camera stopped" },

            { "CopyTexture 失败",                          "CopyTexture failed" },
            { "喂帧通道异常",                              "Feed channel error" },
            { "连不上原生层（127.0.0.1:8899）。查 <VaM>\\VRLive_bootstrap.log 里的 exists= 那行，是 False 就是 dll 没放对位置。",  "Can't reach native layer (127.0.0.1:8899). Check the exists= line in <VaM>\\VRLive_bootstrap.log - if False, the DLL is in the wrong place." },
            { "相机启动异常：",                            "Camera start error: " },
            { "直播服务器地址填得不对：「",                "Bad stream server address: \"" },
            { "」。应写成 IP:端口，例如 192.168.1.10:8898（端口 1024-65535，且不能是 8899）",  "\". Use IP:port, e.g. 192.168.1.10:8898 (port 1024-65535, not 8899)" },
            { "相机没能干净地起来（控制通道回包错位，已自动复位）。再点一次开始即可；连着两次都这样就把 VRLiveNative.log 发我。",  "Camera didn't start cleanly (control reply out of sync, auto-reset). Press Start again; if it repeats, send VRLiveNative.log." },
            { "直播服务器起不来（端口 ",                   "HTTP server failed to start (port " },
            { " 可能被别的程序占用）。改「直播服务器地址」换一个端口再试。",  " may be taken by another app). Change Stream Server Address to another port." },
            { "相机启动失败：",                            "Camera start failed: " },
            { "编码中…",                                   "Encoding…" },
            { "NVENC 失败",                                "NVENC failed" },
            { "编码器自检异常",                            "Encoder self-test error" },
            { "原生层: ",                                  "Native: " },
            { "原生层 OK",                                 "Native OK" },
            { "连不上原生层端口 ",                         "Can't reach native port " },
            { "原生层异常",                                "Native error" },
            { "渲染材质未加载 —— 正在重新读取 shaderbundle，读不到就一直是黑屏",  "Render material not loaded - reloading shaderbundle, black screen until it works" },
            { "渲染材质已加载",                            "Render material loaded" },
            { "预计显存占用：~",                           "Estimated VRAM: ~" },
            { "编码缓冲：~",                               "Encode buffers: ~" },
            { " GB 内存（",                                " GB RAM (" },
            { "喂纹理中…",                                 "Feeding…" },

            // ---------- 状态行 / HUD 里的固定片段 ----------
            { "相机运行中",                           "Camera running" },
            { "已停止",                               "Stopped" },
            { "送 ",                                  "sent " },
            // HUD 第一行的两个帧率。冒号跟着词一起翻：英文用半角 + 空格，
            // 中文用全角，拼进去之后两边都不用再补分隔符。
            { "相机生成：",                           "camera: " },
            { "码流推送：",                           "stream: " },
            { "写盘推送：",                           "disk: " },
            { "在线",                                 "live" },
            { "写入中",                               "writing" },
            { "▶ 启动中…",                            "▶ Starting…" },
            { "■ 停止中…",                            "■ Stopping…" },
            { "热键：已开始",                          "Hotkey: started" },
            { "热键：已停止",                          "Hotkey: stopped" },
            { "恒定质量，体积只跟画面复杂度走",       "constant quality, size follows complexity" },
            { "额度没花完，再往上设也没用",           "budget not saturated - raising it won't help" },
            { "超出设定（CBR 瞬时溢出）",             "over budget (CBR overshoot)" },
            { "与设定基本一致",                       "matches budget" },
            { "（存文件：恒定质量，体积随内容）",     " (file: constant quality, size follows content)" },
            { "（推流自动，忽略滑块）",               " (auto for streaming, slider ignored)" },
            { "（推流手动，建议 ",                    " (manual, suggest " },
            { "上次实际 ",                            "last actual " },
            { " 写盘",                                " to disk" },
            { "设定 ",                                "set " },
            { "帧 / 秒",                              "fps" },
            { "面",                                   "cams" },
            { "没有可用的 Timeline 插件",             "No Timeline plugin found" },
            { "场景里没有 Timeline 插件",             "No Timeline plugin in this scene" },
            { "读不到",                               "unreadable" },
            { "未知",                                 "unknown" },
            // ---------- 原生层健康检查（VRLive.Health.cs）----------
            // 面板是三行：`BepInEx: <值>` / `Native DLL: <值>` / `Suggestion: <动作>`。
            // 字段名（BepInEx / Native DLL / Suggestion）是技术名词，固定英文不翻。
            // 要翻的只有「值」和「动作」。
            //
            // 「原生层 OK」上面已经有了，这里不能重复 —— LocEn 是 Dictionary，
            // 同一个 key 写两次会在建表时抛 ArgumentException。
            // 措辞对齐 2026-11-30 定的状态表：BepInEx 行三红一橙一绿，
            //   OK（绿）    = 本次进程里原生确实被加载起来
            //   安装存在（橙）= 文件齐、preloader 没崩，但这次没验到原生
            //   安装异常（红）= 目录在但装不全，或 preloader 每次启动都崩
            //   安装缺失（红）= 连 BepInEx 目录都没有
            // Native 行：OK（绿，8899 回 HELLO）/ 已加载（橙，日志证明跑过但端口不通）
            //   / 文件存在（橙，只有文件）/ 文件缺失（红）
            { "安装异常",                             "Broken install" },
            { "安装缺失",                             "Not installed" },
            { "安装存在",                             "Installed" },
            { "已加载",                               "Loaded" },
            { "文件存在",                             "Files found" },
            { "文件缺失",                             "Files missing" },
            { "重装 BepInEx 5.4.23.6",                "Reinstall BepInEx 5.4.23.6" },
            { "原生层不可用，热键已忽略",             "Native layer unavailable - hotkey ignored" },
            { "准备就绪",                             "Ready" },
            { "原生层启动失败，请重启 VaM",            "Native layer failed to start - restart VaM" },
            // 没有 NVENC（A 卡 / 纯核显）。状态行一行，建议行一行 —— 建议行多说的
            // 那半句是给 Hub 上装了才发现不支持的人看的，省得他去重装 BepInEx。
            { "需要 NVIDIA 显卡",                     "Nvidia GPU needed" },
            { "需要 NVIDIA 显卡（插件用 NVENC 编码，A 卡和核显不支持）",
              "Nvidia GPU needed - encoding uses NVENC, AMD/Intel not supported" },
            // 版本比对（HELLO 的 api= 与 NATIVE_API_VER 不符）。
            // 状态行只说**原因**（过旧 / 过新 / 试验版），一个数字都不显示 ——
            // api 号对不上任何下载链接。建议行由 NativeVerHint() 拼出发行包全名
            // （VRLive-Native-v1.4.8，名字在 Health.cs 的 NATIVE_VER_NAME 里）。
            { "版本过旧",                             "Version too old" },
            { "版本过新",                             "Version too new" },
            { "试验版",                               "Experimental" },
            { "更新到",                               "Update to" },
            { "换成",                                 "Switch to" },
            { "换回",                                 "Switch back to" },
            { "无法定位 VaM 目录",                    "Can't locate the VaM folder" },
            { "8899 被占用，关掉那个程序",            "8899 is in use - close that app" },
            { "安装 BepInEx，然后重启 VaM",            "Install BepInEx, then restart VaM" },
            { "解压",                                 "Unzip" },
            { "，把里面的内容复制到 BepInEx\\ 里",
              ", copy its contents into BepInEx\\" },
            { "重启 VaM。若重启后依旧如此，请重新安装 BepInEx 5.4.23.6",
              "Restart VaM. If it still fails, reinstall BepInEx 5.4.23.6" },
            // ---------- 双眼 SBS 截图（VRLive.Shot.cs）----------
            // 按钮标题带 F10，英文那侧也要带上，不然英文界面里看不出还有热键。
            { "截图：双眼 SBS（F10）",                "Snapshot: stereo SBS (F10)" },
            { "截图：先开始录制或推流",               "Snapshot: start streaming or recording first" },
            { "截图：已排队",                         "Snapshot: queued" },
            { "截图：已保存",                         "Snapshot: saved" },
            { "截图失败",                             "Snapshot failed" }
        };

        string T(string zh)
        {
            if (IsZh || string.IsNullOrEmpty(zh)) return zh;
            string en;
            return LocEn.TryGetValue(zh, out en) ? en : zh;
        }

        // ---------- 登记 ----------

        // 注意：label 不在 UIDynamic 基类上（实测 Assembly-CSharp.dll：UIDynamic 一个
        // 方法都没有，get_label/set_label 是四个子类各自定义的）。所以这里必须按
        // 具体类型分发，不能写 ui.label。
        void SetLabelOf(UIDynamic ui, string s)
        {
            UIDynamicToggle t = ui as UIDynamicToggle;
            if (t != null) { t.label = s; return; }
            UIDynamicSlider sl = ui as UIDynamicSlider;
            if (sl != null) { sl.label = s; return; }
            UIDynamicPopup p = ui as UIDynamicPopup;
            if (p != null) { p.label = s; return; }
            UIDynamicButton b = ui as UIDynamicButton;
            if (b != null) { b.label = s; return; }
        }

        void LocReg(UIDynamic ui, string key)
        {
            if (ui == null) return;
            locKeys.Add(key);
            locUis.Add(ui);
            SetLabelOf(ui, T(key));
        }

        // storable 上的反向引用是 UGUI 原生控件，**不是** UIDynamic*。
        // 实测 Assembly-CSharp.dll 的字段签名：
        //   JSONStorableBool.toggle          -> UnityEngine.UI.Toggle
        //   JSONStorableFloat.slider         -> UnityEngine.UI.Slider
        //   JSONStorableStringChooser.popup  -> UIPopup
        // 对应的 UIDynamicToggle/Slider/Popup 挂在这棵控件树的同一处，
        // 往上找回来才能改 label（改 UGUI 的 Toggle 本身没有标题文字）。
        void LocReg(JSONStorableBool s, string key)
        {
            if (s == null || s.toggle == null) return;
            UIDynamicToggle ui = s.toggle.GetComponentInParent<UIDynamicToggle>();
            if (ui == null) { SilentLog("VRLive: 界面文字找不到控件（bool）—— " + key); return; }
            LocReg(ui, key);
        }

        void LocReg(JSONStorableFloat s, string key)
        {
            if (s == null || s.slider == null) return;
            UIDynamicSlider ui = s.slider.GetComponentInParent<UIDynamicSlider>();
            if (ui == null) { SilentLog("VRLive: 界面文字找不到控件（float）—— " + key); return; }
            LocReg(ui, key);
        }

        void LocReg(JSONStorableStringChooser s, string key)
        {
            if (s == null || s.popup == null) return;
            UIDynamicPopup ui = s.popup.GetComponentInParent<UIDynamicPopup>();
            if (ui == null) { SilentLog("VRLive: 界面文字找不到控件（chooser）—— " + key); return; }
            LocReg(ui, key);
        }

        // 文本输入框的标题是 Text 组件（UIDynamicLabelInput.label 是 Text，不是
        // string），传不进上面那个重载，走这条。
        void LocRegText(UnityEngine.UI.Text label, string key)
        {
            if (label == null) return;
            locTextKeys.Add(key);
            locTexts.Add(label);
            label.text = T(key);
        }

        // 选项显示名。enNames 必须与 choices 等长，否则放弃这次登记（宁可不翻，
        // 也不能让下拉对错位）。
        void LocChooser(JSONStorableStringChooser c, UIDynamicPopup ui, params string[] enNames)
        {
            if (c == null || c.choices == null || enNames == null) return;
            if (enNames.Length != c.choices.Count) return;

            locChoosers.Add(c);
            locChooserEn.Add(new List<string>(enNames));
            locChooserUis.Add(ui);
            locChooserTexts.Add(null);
            SyncChooserDisplay(locChoosers.Count - 1);
        }

        // 顶栏那行当前值：在控件子树里找「文字正好等于当前值」的那个 Text。
        //
        // 为什么不用 topButton.GetComponentInChildren<Text>() 直接取第一个：
        // labelText（标题）也可能挂在这棵子树里，取错就把标题写成选项名了。
        // 按内容匹配最稳 —— 标题此刻是另一种语言的词，列表按钮是别的选项值，
        // 只有顶栏那一处等于当前值。找不到就返回 null，交给每秒对账重试。
        UnityEngine.UI.Text FindValueText(UIDynamicPopup ui, string raw)
        {
            if (ui == null || string.IsNullOrEmpty(raw)) return null;
            UnityEngine.UI.Text[] ts = ui.GetComponentsInChildren<UnityEngine.UI.Text>(true);
            for (int i = 0; i < ts.Length; i++)
                if (ts[i] != null && ts[i].text == raw) return ts[i];
            return null;
        }

        // displayChoices 只换「展开列表里的字」。顶栏当前值由 UIPopup 的
        // topButton 那个 Text 画，只有 SetCurrentValue 会写它 —— 而
        // SetCurrentValue 会 Invoke onValueChangeHandlers，等于把 chooser 的
        // 回调引爆（换渲染模式那种有副作用的回调不能这么碰）。
        // 所以这里直接改显示文字，值、下标、回调全都不动。
        void SyncChooserDisplay(int i)
        {
            if (i < 0 || i >= locChoosers.Count) return;
            JSONStorableStringChooser c = locChoosers[i];
            List<string> en = locChooserEn[i];
            if (c == null || c.choices == null || en == null) return;
            if (en.Count != c.choices.Count) return;

            List<string> shown = IsZh ? new List<string>(c.choices) : en;
            c.displayChoices = shown;

            UIPopup p = locChooserUis[i] != null ? locChooserUis[i].popup : c.popup;
            if (p != null && p.numPopupValues > 0)
            {
                int n = Mathf.Min(shown.Count, p.numPopupValues);
                for (int k = 0; k < n; k++)
                    p.setDisplayPopupValue(k, shown[k]);
            }

            int idx = c.choices.IndexOf(c.val);
            if (idx < 0 || idx >= shown.Count) return;

            UnityEngine.UI.Text t = locChooserTexts[i];
            if (t == null)
            {
                t = FindValueText(locChooserUis[i], c.val);
                locChooserTexts[i] = t;
            }
            if (t != null && t.text != shown[idx]) t.text = shown[idx];
        }

        string GetLabelOf(UIDynamic ui)
        {
            UIDynamicToggle t = ui as UIDynamicToggle;
            if (t != null) return t.label;
            UIDynamicSlider sl = ui as UIDynamicSlider;
            if (sl != null) return sl.label;
            UIDynamicPopup p = ui as UIDynamicPopup;
            if (p != null) return p.label;
            UIDynamicButton b = ui as UIDynamicButton;
            if (b != null) return b.label;
            return null;
        }

        // 一次性自检：英文模式下还带中文的标题就是没翻到，直接写进日志，
        // 省掉「猜哪个控件没生效」那一轮。只在建完 UI 后跑一次。
        void AuditLabels()
        {
            if (IsZh) return;
            locSettledAt = Time.unscaledTime;
            int n = 0;
            string bad = "";
            for (int i = 0; i < locUis.Count; i++)
            {
                string s = GetLabelOf(locUis[i]);
                if (string.IsNullOrEmpty(s)) continue;
                for (int k = 0; k < s.Length; k++)
                {
                    if (s[k] >= '\u4e00' && s[k] <= '\u9fff')
                    {
                        n++;
                        if (n <= 8) bad += " [" + locKeys[i] + "]";
                        break;
                    }
                }
            }
            int badc = 0;
            string badk = "";
            for (int i = 0; i < locChoosers.Count; i++)
            {
                if (locChooserTexts[i] == null)
                {
                    badc++;
                    if (badc <= 6) badk += " [" + (locChoosers[i] != null ? locChoosers[i].val : "?") + "]";
                }
            }

            // 把每个下拉顶栏此刻的文字也打出来，一眼能看出是「没找到」还是「找到了但没写对」。
            string vals = "";
            for (int i = 0; i < locChoosers.Count && i < 8; i++)
                vals += " [" + (locChooserTexts[i] != null ? locChooserTexts[i].text : "-") + "]";

            // 走 DebugLog（DEBUG_LOG=false 即发行版时静音）；排查界面残留中文时改 true。
            DebugLog("VRLive | 界面自检：标题残留中文 " + n + " 条" + bad
                + " ｜ 下拉当前值未定位 " + badc + " 个" + badk
                + " ｜ 顶栏现文：" + vals);
        }

        // ---------- 每秒对账 ----------
        // 真机出现过「渲染模式」一个下拉的标题停在中文，同一批的其他下拉都正常，
        // 说明有东西在建完之后又把它写回去了（UIDynamicPopup 的 popup 面板是在
        // 第一帧 Start 里才建好的）。与其追那一处，不如每秒对一次账。
        //
        // 只查 toggle / slider / popup：
        //   按钮的文字是动态的（开始 / 停止 / 启动中…），拿固定标题去对会把状态覆盖掉。
        float locWatchAt;
        // 建完 UI 那一刻顶栏文字可能还没填，自检会误报「未定位」。隔 3 秒再看一次。
        float locSettledAt;
        bool locSettledLogged;

        void LocWatch()
        {
            if (Time.unscaledTime < locWatchAt) return;
            locWatchAt = Time.unscaledTime + 1f;

            if (!locSettledLogged && locUis.Count > 0 && Time.unscaledTime > locSettledAt + 3f)
            {
                locSettledLogged = true;
                AuditLabels();
            }

            for (int i = 0; i < locUis.Count; i++)
            {
                UIDynamic ui = locUis[i];
                if (ui == null) continue;
                if (!(ui is UIDynamicToggle) && !(ui is UIDynamicSlider) && !(ui is UIDynamicPopup)) continue;

                string want = T(locKeys[i]);
                if (GetLabelOf(ui) != want) SetLabelOf(ui, want);
            }

            // 下拉顶栏那行当前值。注意不能走 UIPopup.label（那是标题）、也不能走
            // SetCurrentValue（会 Invoke onValueChangeHandlers），只能自己改 Text。
            for (int i = 0; i < locChoosers.Count; i++)
            {
                JSONStorableStringChooser c = locChoosers[i];
                if (c == null || c.choices == null) continue;
                List<string> en = locChooserEn[i];
                List<string> shown = IsZh ? c.choices : en;
                if (shown == null || shown.Count != c.choices.Count) continue;

                int idx = c.choices.IndexOf(c.val);
                if (idx < 0 || idx >= shown.Count) continue;

                UnityEngine.UI.Text t = locChooserTexts[i];
                if (t == null)
                {
                    // 还没定位到（第一次建控件时 popup 面板可能还没建好），再试一次。
                    SyncChooserDisplay(i);
                    continue;
                }
                if (t.text != shown[idx]) t.text = shown[idx];
            }
        }

        // ---------- 切语言 ----------

        void ApplyLanguage()
        {
            for (int i = 0; i < locUis.Count; i++)
            {
                if (locUis[i] != null)
                    SetLabelOf(locUis[i], T(locKeys[i]));
            }

            for (int i = 0; i < locChoosers.Count; i++)
                SyncChooserDisplay(i);

            for (int i = 0; i < locTexts.Count; i++)
            {
                if (locTexts[i] != null)
                    locTexts[i].text = T(locTextKeys[i]);
            }

            // 这些文字是拼接出来的，切语言要把它们重算一遍。
            UpdateStreamButton();
            RefreshBitrateInfo();
            RefreshStreamTargetLines();
            RefreshTimelineInfo();
            // 原生层那三行也是拼出来的（带颜色标签），不重算会停在旧语言。
            if (healthProbed) ApplyHealthText();
        }

        void OnLanguageChanged()
        {
            ApplyLanguage();
            SilentLog("VRLive: 界面语言 -> " + uiLangChooser.val);
        }

        // ---------- 建控件并顺手登记 ----------
        //
        // 为什么不用 Utils.SetupXxx：它们内部 CreateToggle/CreateSlider 的返回值
        // 被丢掉了，而 storable 的 toggle/slider/popup 反向引用指向的是 UGUI 原生
        // 控件（Toggle / Slider / UIPopup），父链上根本没有 UIDynamicX，
        // GetComponentInParent 一律返回 null。要拿到能改 label 的控件，
        // 只有自己调 Create* 接返回值这一条路。
        JSONStorableBool SetupToggleLoc(string label, bool def, bool rightSide, string key)
        {
            JSONStorableBool s = new JSONStorableBool(label, def);
            s.storeType = JSONStorableParam.StoreType.Full;
            UIDynamicToggle ui = CreateToggle(s, rightSide);
            RegisterBool(s);
            LocReg(ui, key);
            return s;
        }

        JSONStorableFloat SetupSliderLoc(string label, float def, float min, float max,
                                         bool rightSide, string key)
        {
            JSONStorableFloat s = new JSONStorableFloat(label, def, min, max, true, true);
            s.storeType = JSONStorableParam.StoreType.Full;
            UIDynamicSlider ui = CreateSlider(s, rightSide);
            RegisterFloat(s);
            LocReg(ui, key);
            return s;
        }

        // 带范围调节按钮的那档（瞳距那种）
        JSONStorableFloat SetupSliderLocRange(string label, float def, float min, float max,
                                              bool rightSide, string key)
        {
            JSONStorableFloat s = new JSONStorableFloat(label, def, min, max, true, true);
            s.storeType = JSONStorableParam.StoreType.Full;
            s.constrained = false;
            UIDynamicSlider ui = CreateSlider(s, rightSide);
            ui.rangeAdjustEnabled = true;
            RegisterFloat(s);
            LocReg(ui, key);
            return s;
        }

        JSONStorableStringChooser SetupChooserLoc(string label, List<string> entries, int defIdx,
                                                  bool rightSide, string key, params string[] enNames)
        {
            string defEntry = (defIdx >= 0 && defIdx < entries.Count) ? entries[defIdx] : "";
            JSONStorableStringChooser s = new JSONStorableStringChooser(label, entries, defEntry, label);
            UIDynamicPopup ui = CreateScrollablePopup(s, rightSide);
            RegisterStringChooser(s);
            LocReg(ui, key);
            if (enNames != null && enNames.Length == entries.Count) LocChooser(s, ui, enNames);
            return s;
        }
    }
}
