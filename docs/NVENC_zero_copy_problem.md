# VaM + Unity 2018 + NVENC 零拷贝串流：跨设备共享纹理卡在 E_INVALIDARG

> **发布时补注（v1.4.1）**：这份札记写于早期探索阶段。当时原生层的注入方式是
> `version.dll` 转发，现在改成了 BepInEx + 独立 DLL（见 README「安装」），所以第 1 节
> 第 3 条硬约束和末尾「关键代码位置」已过时。
>
> 第 7 节问的两个问题后来自己解掉了，结论是**顺序反了**：先在自有设备上把 Unity 的共享
> 纹理 `OpenSharedResource1` 全部打开，**再**建 NVENC 会话，整条路就通了；反过来先建会话
> 再 open，稳定挂 `E_INVALIDARG 0x80070057`。落点在 `VrlNvencUp`
> （`native/VRLiveNative.cpp:3063`）与 `VrlRegisterSource` 的最后一步。
> 其余关于驱动行为、探针实测的记录仍然成立。


> 给人/AI 看的完整技术简报。所有结论都有实测日志或探针程序支撑，已排除的假设单独列出。

## 1. 目标

在 VaM（Virt-A-Mate，Unity 2018.1.9f2 / D3D11 / Windows 11）里做一个插件：把每帧渲染出的 180° 3D 全景（SBS，1920×960）实时用 NVENC 编码成 HEVC，供 Pico Neo3 串流播放。

**硬约束：**

1. **不能有每帧 CPU 拷贝**（用户明确拒绝；已验证 CPU 中转方案能跑，但帧率从 40 掉到 20~30fps）。
2. **不能阻塞 Unity 渲染线程**，否则主线程冻结。
3. **不能给游戏装额外组件**。原生代码只有一个注入点：用 `version.dll` 代理（Windows DLL 搜索顺序 + 不在 KnownDLLs），在 `DllMain` 里起线程、监听 `127.0.0.1:8899` 文本协议。
4. **C# 侧禁止 `DllImport`**——VaM 的脚本沙箱在编译期就拒绝，`System.IO` 同样被禁。所以 C# 与原生之间只能走 localhost TCP（UTF-8 文本命令 + 十六进制指针）。
5. 允许 hook：因为 `version.dll` 是进程里最早跑的代码，可以 patch `ID3D11Device` vtable（槽 5 = `CreateTexture2D`）。

## 2. 环境

| 项 | 值 |
|---|---|
| GPU | NVIDIA GeForce RTX 3070，8192 MiB |
| 驱动 | 610.88 |
| OS | Windows 11 家庭版 中文版，build 26300 |
| 引擎 | Unity 2018.1.9f2/2018.1.9，`GfxDevice: creating device client; threaded=1`（多线程渲染） |
| NVENC | nvEncodeAPI64，HEVC，1920×960，40 Mbps，`NV_ENC_DEVICE_TYPE_DIRECTX` |
| 输入格式 | `new Texture2D(w,h,TextureFormat.RGBA32,false,true)` → `DXGI_FORMAT_R8G8B8A8_UNORM(28)`；NVENC `bufferFormat = NV_ENC_BUFFER_FORMAT_ABGR` |

已知：`AsyncGPUReadback` 不可用（2018.2 才有）。`-force-gfx-direct`、`-gfx-disable-mt-rendering`、`-force-d3d11-nothreads` 三个启动参数实测都改不了 `threaded=1`（只有 `-force-gfx-direct` 改变了初始化路径但行为未验证）。

## 3. 已经验证可行的部分

**A. NVENC 参数、纹理格式、注册、码流提取全部正确。**

`SRC <ptr>` 注册 Unity 自己创建的 `Texture2D`（R8G8B8A8_UNORM），编码线程异步 `nvEncEncodePicture`：

```
SRC 0x1BB1B045220 rc=0 0
SRC 0x1BB1B0449E0 rc=1 1
FEED#1 slot=0 → enc#0 leave st=0 → bitstream 85171 bytes
FEED#2 slot=1 → enc#0/1 ... st=0
FEED#3 slot=0 → enc#1 leave st=0
FEED#4 slot=1 → enc#2 leave st=0
FEED#5 slot=0
        ↑ 到这里彻底停住，没有 enc#3，没有 FEED#6，Unity 帧率日志同时停
```

**第 5 帧、正好是双缓冲第一次绕回（要复写编码器刚读过的槽）时冻结。**

**B. 「原生自建 D3D11 设备 + CPU 中转」能稳定跑**：`ReadPixels` → `GetRawTextureData` → socket → 自有设备 `UpdateSubresource` → NVENC。稳定、不冻结、不丢设备，但每帧 7.4MB GPU→CPU 同步回读 + 7.4MB 翻转拷贝，帧率 20~30fps。**这是唯一跑通的版本，现在被当作基线保留。**

## 4. 各种尝试与结果（全部实测）

| 方案 | 结果 |
|---|---|
| NVENC 会话挂在 **Unity 的 D3D 设备**上，异步线程编码 | 冻结在第 5~6 帧（两次复现：15:44、17:52） |
| 同上，但编码改成 C# 在渲染线程同步 `ENCNOW` 调用 | 跑 300 帧后 `DXGI_ERROR_DEVICE_REMOVED (0x887A0005)`，Unity 仍在输出但所有 D3D 创建失败；系统日志**无 TDR**，显存还剩 2.7GB |
| NVENC 挂自有设备，C# 用 `ReadPixels` 回读 + socket 传字节 | **稳定可跑**，20~30fps，用户不接受 CPU 拷贝 |
| 自有设备建 `MISC_SHARED` 纹理，把 **legacy handle** 交给 `Texture2D.CreateExternalTexture` | 进程立即 AV 崩溃（`CreateExternalTexture` 第 6 参数要的是 Unity 设备上的 `ID3D11Texture2D*`，不是内核 handle） |
| 自有设备建 `MISC_SHARED` 纹理，原生在 Unity 设备上 `OpenSharedResource` 后把**纹理指针**交给 `CreateExternalTexture` | 已实现但**从未测试**（当时改道了） |
| hook `CreateTexture2D` 给 Unity 纹理加 `MISC_SHARED_NTHANDLE`，原生 `CreateSharedHandle` + 自有设备 `OpenSharedResource1` 注册 NVENC | **卡住，见第 5 节** |

## 5. 当前卡点

### 5.1 驱动行为（`ntshare_probe.exe` 实测，独立进程）

| 纹理 `MiscFlags` | `CreateTexture2D` | `CreateSharedHandle`（`IDXGIResource1`） | 另一台设备 `OpenSharedResource1` |
|---|---|---|---|
| 无 | OK | `E_INVALIDARG` | — |
| `MISC_SHARED (0x2)` | OK | `E_INVALIDARG` | （`GetSharedHandle` 可用） |
| `MISC_SHARED_NTHANDLE (0x800)` 单独 | **`E_INVALIDARG` 直接拒建** | — | — |
| `NTHANDLE \| KEYEDMUTEX (0x900)` | **OK** | OK | **OK** |
| `KEYEDMUTEX (0x100)` 单独 | OK | `E_INVALIDARG` | （legacy `GetSharedHandle` + `OpenSharedResource` **OK**） |

即：这版驱动要求 `NTHANDLE` 必须与 `KEYEDMUTEX` 同时给；跨设备共享本身在这台机器上是可用的。

### 5.2 进程内（VaM）实际发生的事

hook 生效，Unity 创建的两张喂帧纹理带上了 `misc=0x900`：

```
hook: CreateTexture2D 1920x960 usage=0 bind=0x8 cpu=0x0 misc=0x900 -> SHARED_NTHANDLE
hook: CreateTexture2D ok hr=0x00000000 tex=000001BC202D7FE0
（紧接着 Unity 还会建一张 usage=3 STAGING 的纹理做上传，带 0x900 被拒，hook 已退回原参数重试成功）
```

然后：

```
unity adapter: NVIDIA GeForce RTX 3070 vendor=0x10DE dev=0x2488 luid=00000000:0000CD80
own   adapter: NVIDIA GeForce RTX 3070 vendor=0x10DE dev=0x2488 luid=00000000:0000CD80   ← 同一块卡
SRC: CreateSharedHandle ok handle=00000000000028B0
SRC: OpenSharedResource1(same dev)      hr=0x00000000      ← 在 Unity 自己设备上开，成功
probe fresh/default:                    hr=0x00000000      ← 现场新建的默认设备，同一份 handle，成功
probe fresh/adapter+bgra:               hr=0x00000000      ← 完全照自有设备参数新建，也成功
probe own(g_ownDev):                    hr=0x80070057      ← 只有它失败（E_INVALIDARG）
```

**结论：handle 是好的，跨设备共享在这台机器、这个进程里是可行的；唯独「NVENC 会话已经挂在上面的那台设备」打不开这份共享资源。**

`g_ownDev` 的构造：`D3D11CreateDevice(adapterFromUnityLuid, D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, {11_1, 11_0}, ...)`，拿到 feature level 0xB100。NVENC 会话是 `nvEncOpenEncodeSessionEx` 以 `NV_ENC_DEVICE_TYPE_DIRECTX` 挂在这台设备上，在 `START` 阶段（纹理还不存在时）就打开了。

## 6. 已排除的假设

- **不是适配器不同**：两边 LUID 完全一致（`0000CD80`），且现场新建的同参数设备能打开同一份 handle。
- **不是 handle 损坏**：同设备能开，两台新设备都能开。
- **不是标志组合问题**：0x900 在探针里跨设备成功。
- **不是设备创建参数（SINGLETHREADED / BGRA / PREVENT_INTERNAL_THREADING_OPTIMIZATIONS / 显式适配器 vs 默认）**：探针逐个试过，全部不影响。
- **不是显存耗尽 / TDR**：系统事件日志在崩溃时段无 `nvlddmkm`/TDR 记录，`nvidia-smi` 显存剩余 2.7GB。
- **不是两个相机互锁**：所有 Unity 回调（`Update`/`OnPreRender`/`OnGUI`）都在主线程串行；失败发生在第一帧之前（`0 frames`）；`OnPreRender` 里还有 `handledPre` 判重，每帧只跑一次。
- **不是 C# 每帧 `GetNativeTexturePtr()` 强制同步**：已改成开流时取一次缓存，仍冻结。

## 7. 想请教的问题

1. `ID3D11Device1::OpenSharedResource1` 对一台**已打开 NVENC 会话（`nvEncOpenEncodeSessionEx`, `NV_ENC_DEVICE_TYPE_DIRECTX`）** 的 D3D11 设备返回 `E_INVALIDARG`，而同一进程内新建的同参数设备能成功——这是 NVIDIA 驱动的已知限制吗？NVENC 是否会对设备做独占/降级的处理（例如内部创建 `ID3D11VideoDevice`、或改变 device 的 sharing 能力）？
2. 反过来的顺序能否规避：**先**用自有设备 `OpenSharedResource1` 打开共享纹理、**再**创建 NVENC 会话、**最后** `nvEncRegisterResource`？NVENC 是否接受「不是这台设备自己创建、而是 `OpenSharedResource1` 导入」的纹理作为输入？
3. 是否存在「NVENC 会话必须与输入纹理的创建设备是同一个 device 对象」的硬性要求？如果是，跨设备零拷贝就只剩「让 Unity 写入自有设备的纹理」一条路，那么：
   - Unity 2018.1 的 `Texture2D.CreateExternalTexture` 最后一个参数在 D3D11 下要的是**本设备上的 `ID3D11Texture2D*`**。如果这个指针来自「在 Unity 设备上 `OpenSharedResource1(共享 handle)`」，Unity 会接受吗？（我们实现过但还没测）
   - 还是必须 hook 更上层（如 `ID3D11Device::CreateTexture2D` 的返回对象替换）？
4. 游戏侧插件做零拷贝 NVENC 的**已知可行范式**是什么？OBS game capture / Virtual Desktop / ALVR 这类工具：
   - 是 hook `IDXGISwapChain::Present` 直接读 backbuffer 吗？（backbuffer 是 `MISC_SHARED` 的，可直接共享）
   - 还是 hook 纹理创建、让游戏渲进它们自己准备的共享纹理？
   - 我们的目标纹理不是 swapchain，是脚本用 `Graphics.SetRenderTarget` 画的 `RenderTexture`，有没有别的入口能让它天生可共享？
5. Unity 2018.1 多线程渲染（`threaded=1`）下，如果由 **C# 在主线程同步阻塞** 等 NVENC（`nvEncEncodePicture` ~6~8ms），会不会与 Unity 内部的 render thread 争用同一个 immediate context？有没有官方建议的「外部编码器接入 Unity」的做法？

## 8. 关键代码位置

- 原生：`VRLiveNative/VRLiveNative.cpp`（`VrlStreamStart` / `VrlRegisterSource` / `HookCreateTexture2D` / `VrlCreateOwnDevice`）
- C#：`Custom/Scripts/VRLive/src/VRLive.cs`（`StreamStart` / `StreamPushFrame` / `StreamComposeSbs`）
- 探针：`VRLiveNative/ntshare_probe.cpp`、`ntshare_probe2.cpp`、`ntshare_probe3.cpp`（编译脚本同名 `.bat`）
- 日志：VaM 根目录 `VRLiveNative.log`、`AppData/LocalLow/MeshedVR/VaM/output_log.txt`（`[VT]` 埋点）
