# VRLive

[English](README.md) | 简体中文

Virt-a-Mate 的 VR 视频渲染插件。把场景渲成 VR180 / VR360 / 平面的立体画面，送进 HEVC 编码器，
去处有两个：**实时推流**（HLS，带音轨）或**存文件**（`.h265` 裸流）。

## 来历

[Eosin 的 VRRenderer](https://hub.virtamate.com/resources/video-renderer-for-3d-vr180-vr360-and-flat-2d-audio-bvh-animation-recorder.11994/)
（CC BY-SA）是起点。VRLive 在它之上重写：立体分面、采样重映射、编码与封装全部搬到原生
（NVENC + HLS 分片），界面、状态机、路径、命名空间也都不再沿用。

插件里仍留有 Eosin 的原作，以及他引用的 **MacGruber** Essentials 和 **Élie Michel** 的
LilyRender360 shader（MIT）。许可见文末。

## 安装

三种装法，选一种：

**一次到位** —— 把 `Release/v1.5.0.zip` 解压到 VaM 的根目录（VaM.exe 所在的那一层）。
包里的路径就是相对根目录排的，两个 DLL、插件本体、转 mp4 的批处理会各自归位，
不用手动挪任何文件。

**只要插件，从 Hub 装** —— 把 `DaoSight.VRLive.12.var` 丢进 `AddonPackages`。这个
`.var` 里只有 C# 那一半，原生层是另一个下载，见下。

**从源码构建** —— 见文末「构建」。

### 原生层为什么是单独的下载

两条原因，缺一不可：

- VaM 的 `.var` 只能往 `Custom/` 里放东西，而 BepInEx 只认根目录的 `winhttp.dll`
  和 `BepInEx/`。
- VaM Hub 明令禁止插件包携带 DLL 或安装脚本。这条是安全规定，不是形式：能塞进包的
  可执行文件，就能被放到任何地方。

另外原生层必须在 Unity 建 D3D11 device **之前**注入进程，所以只能走 BepInEx，
不能在运行时加载。

因此它单独打成 `VRLive-Native-v<版本>.zip`，包内目录是相对 **BepInEx** 根排的，
不是相对 VaM 根：

```
plugins\VRLiveBootstrap.dll  ->  放进 BepInEx\plugins\
VRLive\VRLiveNative.dll      ->  放进 BepInEx\VRLive\
```

解压，把这两个文件夹整个复制进 `BepInEx\`，重启 VaM。VaM 根目录不新增任何东西，
也没有安装脚本要跑 —— 搬两个文件夹就是全部安装动作。

面板第二行会告诉你缺的是哪一个。插件只报告，从不写盘。

### 需要先有 BepInEx

BepInEx **5.4.23.6**（x64，Unity Mono 版），带 UnityDoorstop 4.6。装好之后 VaM 根目录应该有：

```
<VaM>\winhttp.dll              Doorstop 注入器
<VaM>\doorstop_config.ini      target_assembly = BepInEx\core\BepInEx.Preloader.dll
<VaM>\BepInEx\core\            BepInEx 本体
```

**VaM 1.22 上有个必踩的坑**：`VaM_Data\Managed` 里自带 Mono.Cecil 0.9.6（脚本编译器的
安全检查要用），而 BepInEx 5.4 编译时针对 0.10.4，Mono 默认先搜 `Managed` 就拿到 0.9.6，
一进预加载 `MissingMethodException`。在 `doorstop_config.ini` 加一段：

```ini
[UnityMono]
dll_search_path_override = BepInEx\core
```

让 Mono 先搜 `BepInEx\core`（那里有 0.10.4），VaM 自己的编译器仍回落到 `Managed` 拿 0.9.6，
两边各取所需。写错段名不会报错，只会静默地什么都不加载。

### 安装插件文件

| 放到                                          | 文件                                                               |
| ------------------------------------------- | ---------------------------------------------------------------- |
| `<VaM>\BepInEx\plugins\VRLiveBootstrap.dll` | 加载器。整个进程里唯一被允许调 `LoadLibrary` 的地方                                |
| `<VaM>\BepInEx\VRLive\VRLiveNative.dll`     | 原生层（NVENC + HLS + HTTP 服务）                                       |
| `<VaM>\Custom\Scripts\VRLive\`              | `VRLive.cslist` + `src\*.cs` + 三个 `*.shaderbundle` + `meta.json` |

```
<VaM>\
├─ winhttp.dll                          Doorstop
├─ doorstop_config.ini
├─ BepInEx\
│  ├─ core\                             BepInEx 5.4.23.6
│  ├─ plugins\
│  │  └─ VRLiveBootstrap.dll            ← 放这里
│  └─ VRLive\
│     └─ VRLiveNative.dll               ← 放这里（注意不是 plugins 底下）
└─ Custom\Scripts\VRLive\
   ├─ VRLive.cslist
   ├─ meta.json
   ├─ VRLiveSegments.shaderbundle
   ├─ VRRenderer.shaderbundle
   ├─ MacGruber_Convolution.shaderbundle
   └─ src\  （13 个 .cs）
```

为什么非要一个 BepInEx 插件当中间人：VaM 的脚本沙箱禁 `DllImport` 也禁反射，插件自己
没法加载原生库。BepInEx 在沙箱外面，所以这几十行 `LoadLibrary` 只能由它来做。

### 确认装上了

启动一次 VaM，查两处：

1. `<VaM>\VRLive_bootstrap.log` 出现，里面有
   `native dll=… exists=True` → `LoadLibraryW ok` → `VRLive_Init -> 1`
2. `BepInEx\LogOutput.log` 里有 `Loading [VRLive Native Loader 1.0.0]` 和 `native ping = 12345`

**`VRLive_bootstrap.log` 不存在** = 这个 BepInEx 插件压根没被实例化（BepInEx 没起来、
或者 dll 没放进 `plugins`），跟"原生 DLL 加载失败"是两码事，别往 NVENC 上查。

## 使用

1. 进场景，选中相机 atom → **Plugin Manager → Add Plugin** →
   `Custom/Scripts/VRLive/VRLive.cslist`
2. 「立体模式」选档：`每眼5面渲染` / `每眼2面渲染` / `每眼1面（固定视角，FOV 见下）`。
   选 1 面时用「单眼1面FOV」调视锥（90~170，步长 10）
3. 「相机角分辨率」默认 22。透视相机的投影密度不均匀，建议按下面那张表里的
   「相机角分辨率」一列设定
4. 「输出方式」选 **推流（HTTP 直播）** 或 **存储到文件**，然后点「▶ 开始」
   - 推流：头显里用播放器打开 `http://<本机局域网 IP>:8898/tst_hevc_hls/vr180.m3u8`
     （4XVR、Pico 自带播放器等）
   - 存文件：落盘到 `<VaM>\Saves\VrLive\日期_时分秒.h265`
5. 运行中每秒一行采样写进 `output_log.txt`（搜 `VRLive |`），判读见下面「性能采样」

推流地址里的 IP 是运行 VaM 这台机器的**局域网**地址，头显要和它同一个网段。
8899 是控制通道，不对外服务——别把它填进播放器。

## 相机角分辨率：每种 FOV 需要多少才不欠采样

`相机角分辨率` 的单位是源图每度多少像素。它只有一个最优点，由 FOV 自己决定，不需要试。
改 FOV 之前对着这张表看一眼。

输出画布固定 4096 宽铺 180°，即 **22.76 px/度**，与 FOV 无关。源图在视锥中心的角密度是
`FOV × res / (2·tan(FOV/2))` px/rad。中心是透视投影密度最低的地方（往外按 sec²θ 涨），
所以中心不欠采样就等于全画幅不欠采样：

```
res_min = 1303.7 × 2·tan(FOV/2) / FOV
```

| 档位     | 视锥（H×V）  | res_min | 源图        | 显存                |
| ------ | -------- | ------- | --------- | ----------------- |
| 每眼 5 面 | 90°×90°  | 29      | 2608²     | 54 MB ×5 = 272 MB |
| 每眼 2 面 | 120°×90° | 38      | 4560×2632 | 96 MB ×2 = 192 MB |
| 每眼 1 面 | 90°      | 29      | 2608²     | 54 MB             |
| 每眼 1 面 | 100°     | 32      | 3200²     | 82 MB             |
| 每眼 1 面 | 110°     | 34      | 3736²     | 112 MB            |
| 每眼 1 面 | 120°     | 38      | 4560²     | 166 MB            |
| 每眼 1 面 | 130°     | 44      | 5720²     | 262 MB            |
| 每眼 1 面 | 140°     | 52      | 7280²     | 424 MB            |
| 每眼 1 面 | 150°     | 65      | 9744²     | 760 MB            |
| 每眼 1 面 | 160°     | 93      | 14880²    | 1771 MB           |
| 每眼 1 面 | 170°     | 176     | 29920²    | 超纹理上限             |

读法：

- 边长 = `FOV × res` 向下对齐到 8；高按 `tanH/tanV` 推，方形视锥（单面档 H = V）两者相等。
- 显存按插件自己的统计口径：颜色 + 24 位深度（按 32 位分配）= 每像素 8 B，不含 MSAA。
  开 MSAA 再乘样本数。左右眼复用同一套源 RT，不翻倍。
- 160° 要 1.7 GB，8 GB 卡上没法用；170° 的 29920 px 超过 Unity 的 16384 纹理上限，
  建不出来。所以 150° 是实际可用的上限。

**超过 res_min 只会多出抗锯齿，画质不再变好** —— 清晰度上限被画布钉死在 22.76 px/度，
多出来的源像素全被丢掉。低于 res_min 则是放大插值，中心也软。

三个容易错的地方：

- **5 面（90°×90°）和单面 90° 算式完全一样**，都是 tan45 = 1 的方形视锥，临界值都是 29。
- **单面 140° 在默认 res=22 时只有 0.43×** —— 画布每个像素只有 0.43 个源像素。5 面是
  0.76×，2 面是 0.58×。三档之间画质不一样的老问题，这就是它的定量解释。
- 默认值 22（= 0.966×，为省显存定的）在三档里都偏软：5 面中心只有 17.2 px/度，
  单面 140° 只有 9.8。要贴住画布就按表往上调。

## 输出画面的两种途径

|    | 推流                                         | 存文件                              |
| -- | ------------------------------------------ | -------------------------------- |
| 落点 | `http://<本机>:8898/tst_hevc_hls/vr180.m3u8` | `<VaM>/Saves/VrLive/日期_时分秒.h265` |
| 封装 | HLS 分片，HEVC 与 AAC-LC 复用同一个 TS              | 裸 HEVC 流，无封装                     |
| 音轨 | 有（AAC-LC 128k / 48k / 2ch，PID 0x101）       | 落成同名 `.wav`（录制中静音，帧同步走原版那套）      |
| 码率 | CBR，必须                                     | 恒定 QP                            |

分片和索引由原生层直接产出，不经过 ffmpeg。音轨在同一个 TS 分片里复用，PMT 挂两条 ES，
播放器（4XVR、Pico 等）不需要额外操作。

**关于 FOV**：HLS/TS 里没有 FOV 字段，播放器只能按宽高比猜投影。1:1 的画布会被当成
180×180 —— 所以单面 140° 时那两侧各 455 px 的背景色会一起进头显画面，得靠播放器自己裁。

## 不要和 VRRenderer 同时加载

两个同时启用会互相破坏，不是偶发。它们争的是同一套**进程级**状态，谁也没有仲裁：

| 争什么                             | VRLive                              | VRRenderer           |
| ------------------------------- | ----------------------------------- | -------------------- |
| `Camera.onPreRender`（全局静态事件）    | `VRLive.cs:590` 订阅                  | 原版 `:690` 订阅         |
| `Time.captureFramerate`（全局时间系统） | `VRLive.Stream.cs:744` 设、`:1198` 还原 | 原版 `:3754` / `:3810` |
| `AudioRenderer`（Unity 静态 API）   | 存文件路径 Start / Stop                  | 原版 `:2236`           |
| 屏幕相机的 `cullingMask`             | 「隐藏其他相机」把它们全置 0                     | 没这项，但它的驱动相机正是屏幕相机之一  |

后果是具体的：

- **`captureFramerate` 会互相撤锁。** 两边各存一份「开始前的值」。A 先开（存 0，设 60），
  B 后开（存 60，设 30）；A 先停就把时间解锁成 0，B 还在录但帧时序已经没了；B 停的时候
  还原成 60，游戏卡在帧率锁定里出不来。
- **「隐藏其他相机」会顺带灭掉对方的驱动相机。** 它把每台 `targetTexture` 为空的相机
  `cullingMask` 置 0，VRRenderer 靠屏幕相机驱动 `onPreRender`，被灭之后照常跑、照常不报错，
  就是不出帧。VRLive 的自愈只认自己的相机，救不了对方。
- **两个 `Camera.onPreRender` 回调每帧都会跑。** 各自那个 `handledPre` 标志只能保证自己
  一帧跑一次，拦不住另一个实例。

所以只能二选一。注意冲突**只在两边同时开始渲染时**才触发 —— 挂着不打勾不会出错，但两份
`onPreRender` 回调仍然每帧在跑，只留一个更干净。

## 小贴士

1. 要取得最大性能：把 PC 端界面上的显示全部隐藏 —— 取消勾选「显示预览窗口」，按 F1 隐藏菜单。
   两者都不经过采集相机，但都在桌面这条路上占着 GPU 队列，清掉之后帧率会往上走。
2. 先把 VaM 的画质设为 Max，再把 render scale 调成 0.5 —— 实测对推流或录制的帧率都没有明显影响。
3. 立体模式推荐先用「每眼 1 面」：每帧只做两次相机拍摄，同等画质下速度最快。其他参数保持默认。
4. 场景如果带房间或天空盒，推荐先隐藏。实测会极大增加渲染负担。
5. 用「每眼 1 面」+「相机角分辨率 22」点「开始」后，帧率应该能到 60 fps 以上。如果这时就偏低，
   先考虑简化场景，而不是降 FOV 和角分辨率。之后可以慢慢往上调角分辨率，直到画面清晰度和帧率
   达到平衡。不建议设太高的角分辨率 —— 上限值仅供测试，会极大加重 GPU 负载。
6. 「相机单眼分辨率」指合成后视频画面的单眼分辨率，它决定视频流需要的码率（面板上有实时显示）。
   注意别让码率超过本地网络能承载的量。提高它会提升观看效果，但同时意味着更高的 GPU 负载。
7. 勾上「隐藏其他相机（ESC 恢复）」（面板最上方）可以提帧率，勾上之后除预览窗口外画面全部变黑，
   这是正常的。推流时会自动勾上、停流时自动取消。按 ESC 也能恢复显示，但 ESC 不结束视频流 ——
   要停请按 F12（或 F11，F12 常被 Steam 的截图键先吃掉），或者点「停止」。
8. 用推流模式请先记好地址。点「开始」之后主窗口相机被隐藏，界面里的地址就看不见了。
9. 推流模式没有处理帧率实时跳变。如果头显播放器也不处理跳变（比如 Pico Neo3 的直播流），
   跳变时会出现「视频加载中」并拖慢后续播放。建议用支持自适应帧率跳变的播放器；有些播放器
   自带 PC 端抓流功能，更推荐。
10. 「只渲染前半球（VR180 省 40% 像素）」**默认勾上**：VR180 里后半球永远不会出现在画面上，
   白渲一遍纯属浪费。VR360 下这个开关不参与（渲染模式是 VR360 时整条半面分支不生效）。

## 架构

| 层                                             | 在哪             | 干什么                            |
| --------------------------------------------- | -------------- | ------------------------------ |
| 托管（`src/` 下 13 个文件，全是 `partial class VRLive`） | VaM 插件沙箱内      | 相机渲染、立体分面、重投影、UI、状态机           |
| 原生（`VRLiveNative.dll`）                        | BepInEx 注入，同进程 | NVENC 编码、HLS 分片、AAC 封装、HTTP 服务 |

两侧**不用 `DllImport`**：VaM 的沙箱把非托管引用在编译期就拒了（`Security Check (ModuleReference)`），
所以控制走本机 TCP 通道（8899），码流走 HTTP（8898）。

C# 侧不做 `ReadPixels`，也不跑托管编码线程 —— 渲染出的 RenderTexture 直接交给原生，
CPU 副本一次都不落地。原件那条「多线程图像序列 → 磁盘」的路已经整条拆掉。

## 性能采样

界面上的只读信息框每秒刷新一行，同一行同时写进 VaM 的 `output_log.txt`（搜 `VRLive |`）。
开相机时主界面看不见，所以必须能从日志读。

格式：

```
# 时间 | fps | 投影 | 立体 | 预览贴图 | 角分辨率 | 等距柱状 | 输出 SBS | MSAA | 阴影 | 后处理 | 命令缓冲 | 渲 N 遍 | 渲 ms 占 % 峰
14:22:07 | 95.9 | VR180 | 2面 | 2640x1520 | 22px/° | 4096x4096 | 1920x1920 | MSAA 0 | 阴影 开/预算平衡 层4 影2048 距150 | 后处理 关 | 命令缓冲 关 | 渲 4 遍 | 渲 1.8ms 占 17% 峰 3.4
```

判读只看两块自有开销（行尾的 `渲` 和 `推`）：

- **`渲 + 推` 接近帧时间** → 瓶颈在我们，可以继续砍；
- **两块加起来只占一小半** → 剩下的是 VaM 自己（物理、主相机、UI），再怎么优化渲染都是徒劳。

三处容易读错：

- **`角分辨率` 打的是 px/度，不是「每面边长」。** 边长只在立方图上等于 `90°×角分辨率`，
  2 面/单面档的边长含义不同，跨模式没法比。
- **`输出 SBS` 是相机真正写出的尺寸，不是「输出分辨率」那个隐藏项。** 后者只影响内存估算，
  跟相机负载毫无关系；以前打的是它，`7680x3840` 看着压力山大，实际每帧只动 1920×1920。
- **`阴影` 后面可能跟预算档位**（`/预算平衡 层4 影2048 距150`）。帧率变了先看这一列和
  `渲 N 遍`，别把「改了预算」当成「改了场景」。

## 界面语言

界面**中英双语、运行时切换**：面板最上面那个控件就是 `Language / 界面语言`，选择随场景存档，
默认英文。

切语言只动**显示层**：

- 控件的 `label` 只是显示。它背后的 **storable 名**仍是历史上那串中文
  （`相机角分辨率`、`相机单眼分辨率`…）—— 那串才是场景里存的键，也是 VaM 触发器绑的 action 名。
  改名等于让所有老场景的设置和触发器失效，所以永远不改。
- 下拉项走 `displayChoices`，存的 `val` 仍是中文，理由同上。所以老场景换语言后设置全在。
- 因此这份 README 即使在英文段落里也照抄中文标签（放在 `code style` 里）：
  那才是存档和触发器里真实存在的字符串。

从 VRRenderer 带过来的场景是另一回事：它们存的是英文键，插件路径也是旧的
（`Custom/Scripts/VRLive/VRLive.cslist`），所以先报插件缺失；手动换成新 cslist 之后，
那些值是默认的 —— 重设一遍、存一次场景就固定。按钮背后的 action 名同理，
VRRenderer 时代绑的触发器（`TakeSingleScreenshot` 之类）会失效，需要重绑一次。

## 仓库结构

```
plugin/      整个目录拷进 <VaM>\Custom\Scripts\VRLive\
native/      原生层源码，编译产物 = <VaM>\BepInEx\VRLive\VRLiveNative.dll
bootstrap/   加载器源码，编译产物 = <VaM>\BepInEx\plugins\VRLiveBootstrap.dll
dist/        上面两个 DLL 的预编译版本；VRLive-Native-*.zip 就是用它打的
docs/        原生层设计笔记（NVENC 零拷贝那段走过的弯路）
tools/       .h265 / .h264 转 mp4 的批处理，用法见 tools/readme.txt
Release/     v1.5.0.zip（解压到 VaM 根目录即装好）、DaoSight.VRLive.12.var（Hub）、
             VRLive-Native-v1.5.0.zip（只有原生层）
```

`plugin/` 是 VaM 直接加载的那一份；`native/` 和 `bootstrap/` 只负责把原生层塞进进程，
装好之后不再参与运行。三层各自的去向见上面「安装」一节。

没有收录的：`version.dll` 转发（proxy）分支和 Doorstop 3 时代的 `VRLiveBootstrap.exe`，
两者都已废弃 —— 作为 proxy 部署的那份 DLL 从未被加载过；`src/tests/` 下的离线测试台
（AAC / HLS / 共享纹理探针）只用于开发期定位，不参与构建。

## 从源码构建

前提：VS 2022 Build Tools（MSVC）+ Windows SDK 10；编译加载器用的是 .NET Framework
自带的 `csc.exe`，不需要额外装 SDK。

```
native\build_bepinex.bat   "D:\path\to\VaM"
bootstrap\build_bootstrap.bat "D:\path\to\VaM"
```

参数给了就直接装进那个 VaM；不给只编译，产物留在各自目录。工具链版本写死在脚本头部
（`MSVCVER` / `SDKVER` / `VSDIR`），对不上改那三行。

C# 那一层不用编译 —— VaM 加载场景时按 `VRLive.cslist` 现场编译，改完存盘重载场景即生效。
所以仓库里也没有 `.csproj`：它只是 IDE 补全用的，里面的 `HintPath` 是按 `Custom/Scripts/VRLive`
这个位置写的相对路径，挪出来就是错的。

`dist/` 里那两份 DLL 是 v1.5.0 的构建产物，不想装编译器的直接拷
（`make_native_zip.py` 会把它们按 BepInEx 布局（`plugins\` / `VRLive\`）打成
`VRLive-Native-v1.5.0.zip`）：

| 文件                    | sha256 前 16 位      |
| --------------------- | ------------------ |
| `VRLiveNative.dll`    | `172e7c3302913949` |
| `VRLiveBootstrap.dll` | `05d48bccef0df13a` |

## 验证过的运行环境

- **VaM** 1.22.0.13
- **Unity** 2018.1.9f2（VaM 自带）
- **系统** Windows 11
- **显卡** RTX 3070 8 GB，驱动 610.88
- **注入** BepInEx 5.4.23.6 + Doorstop
- **图形 API** Direct3D 11

只在上面这一套上跑过。别的显卡、别的 VaM 版本没有测过 —— 原生层的 NVENC 调用
（`VRLiveNative.dll`）是按 HEVC 通用参数写的，但实际可用性取决于驱动。

## 许可

**CC BY-SA 2.0。** 这是 Eosin 原版的许可（全文见 `LICENSE`）。插件里仍有他的原作，
所以这里是沿用，不是另选。

## 致谢

- **Eosin** —— 原版 VRRenderer，本插件由它重写而来
- **MacGruber** —— Essentials 的代码，渲染与工具函数大量依赖
- **Élie Michel** —— LilyRender360 shader，相比 CPU 实现带来约 15 倍性能提升
- **kuler** —— 提供了在 VaM 里做透明渲染的正确方法
- **ragingsimian**、**morkork**、**VAMguy**、**3115062**、**Cleo**、**Vezezepu** —— 改进建议
