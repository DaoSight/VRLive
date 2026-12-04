// VRLiveNative.cpp
// ---------------------------------------------------------------------------
// VRLive 原生层。
//
// 为什么改成「自己起线程 + 走 TCP」而不是 P/Invoke 导出函数：
//   VaM 的脚本沙箱用 Mono.Cecil 扫编译产物，见到 ModuleRef（DllImport 产生的
//   非托管引用）就直接拒绝：
//       Security Check Failed (ModuleReference) : Unmanaged dll references not allowed
//   而且本机没有可用的托管编译器（csc.exe 在命令黑名单里），没法把 P/Invoke
//   挪进一个预编译的托管 DLL 绕开检查。
//
//   所以换个方向：这个 DLL 自己启动一个线程监听 127.0.0.1，C# 侧用
//   System.Net.Sockets 连上来（该命名空间在沙箱里是放行的，之前推原始帧就用的它）。
//   关键点：纹理指针**不需要跨进程**——DLL 就住在 VaM 进程里，
//   C# 把它当普通整数发过来即可，DLL 收到后在本进程内解引用，合法有效。
//
// 设备获取不用 UnityPluginLoad / IUnityGraphicsD3D11：
//   VaM 是打包后的游戏，本机没有 Unity 的 PluginAPI 头文件，手抄 interface GUID
//   错一位就静默失败，后续直接 AccessViolation 且无堆栈。改为从纹理指针的
//   vtable 反推设备：ID3D11DeviceChild::GetDevice 固定在索引 3
//   （IUnknown 占 0/1/2）。稳定 ABI，不受 Unity 版本影响；GetDevice 会 AddRef。
//
// 控制通道：127.0.0.1:8899
// ---------------------------------------------------------------------------

#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <timeapi.h>
#include <d3d11.h>
#include <d3d11_1.h>
#include <dxgi.h>
#include <dxgi1_2.h>
#include <iphlpapi.h>
// Media Foundation：TS 里的音频要用 Windows 自带的 AAC-LC 编码器 MFT，
// 它是系统组件（Win7 起就有），不引入任何第三方库。
// 顺序要紧：mfapi.h 必须在 windows.h 之后。
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <stdio.h>
#include <stdlib.h>
#include <stdarg.h>
#include <string.h>

#include "third_party/nvEncodeAPI.h"

#pragma comment(lib, "ws2_32.lib")
#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "winmm.lib")
#pragma comment(lib, "iphlpapi.lib")
#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "ole32.lib")

// 取码流是「轮询 + Sleep(1)」，而 Windows 默认时钟粒度是 15.6 ms ——
// 不把粒度提到 1 ms，Sleep(1) 实际会睡掉一整帧，小分辨率下帧率被死死钉在 60 fps。
// 进进程只提一次，退出时系统自己恢复，不配对 end。
static void VrlHiResTimer()
{
    static volatile bool done = false;
    if (!done) { done = true; timeBeginPeriod(1); }
}

#define VRLIVE_API extern "C" __declspec(dllexport)
#define CONTROL_PORT 8899
#define HTTP_PORT    8898     // 直播拉流端口，和上一条错开
#define MAX_CLIENTS  4

// 原生层接口版本。**必须与托管侧 VRLive.Health.cs 的 NATIVE_API_VER 相同。**
//
// 它不是 HELLO 里的 version=101 —— 那是协议版本，恒定不变，判不了新旧。
// 这个数字专门回答「这份 dll 和这份脚本是不是同一次发的」：改命令集、
// 改回包格式、改某个命令的语义，两边一起 +1。健康面板据此决定
// `Native DLL:` 那一行能不能标绿。
//
// 108：加 FEEDS（同步喂帧，存文件逐帧录制）与 HELLO 的 api= 字段。
// 109：FEEDS 语义改成「投递即返回」，新增 FEEDW（覆盖某一格之前等它上一次
//      编完）。目的是让 3D 引擎和编码器并行，而不是串行 —— 108 上 8K 存文件
//      只有 18 fps，其中 35 ms 是 GPU 在空等编码。
#define VRLIVE_API_VER 109

// ---------------------------------------------------------------- 全局状态

static HINSTANCE            g_hInst = nullptr;
static char                 g_dir[MAX_PATH] = { 0 };
static char                 g_logPath[MAX_PATH] = { 0 };
static CRITICAL_SECTION     g_logLock;
static bool                 g_logLockReady = false;
static HANDLE               g_logFile = INVALID_HANDLE_VALUE;

// 进程正在退出。DllMain(DLL_PROCESS_DETACH) 置位后：
//   - Log 立刻变成空操作（不再碰 CRT / 文件系统）
//   - 控制线程的 accept/recv 被下面的 closesocket 打断，尽快返回
// 这是「关 VaM 卡死」的修复核心，详见 DllMain 处的说明。
static volatile LONG        g_exiting = 0;
static SOCKET               g_srvSock = INVALID_SOCKET;
static SOCKET               g_cliSock = INVALID_SOCKET;
static HANDLE               g_ctrlThread = nullptr;

static ID3D11Device*        g_device = nullptr;
static ID3D11DeviceContext* g_context = nullptr;

// 本 DLL 自己的 D3D11 设备/上下文（2026-11-17 16:07 起）。
//
// 之前 NVENC 直接挂在 Unity 的 g_device 上，每帧要把 C# 侧拼好的纹理
// CopyResource 到编码纹理 —— 哪怕只是 CopyResource，也是**在 Unity 的立即上下文
// 上执行 D3D 命令**。实测三次冻结，全都停在 CopyTexture/GetNativeTexturePtr
// 这个强制 flush 点上（[VT] 埋点：push#2 2.copied 之后没有 3.ptr）。
//
// 现在改成：NVENC 只认 g_ownDev/g_ownCtx，像素通过 socket 以 CPU 字节送进来，
// 用 UpdateSubresource 上传到本设备自己的纹理。Unity 的设备和上下文一次都不碰，
// 与进程内其它线程彻底无共享，这是唯一能根除 ABBA 死锁的形态。
static ID3D11Device*        g_ownDev = nullptr;
static ID3D11DeviceContext* g_ownCtx = nullptr;

static char                 g_adapter[256] = { 0 };
static char                 g_error[512] = { 0 };

static UINT                 g_texW = 0, g_texH = 0;
static DXGI_FORMAT          g_texFormat = DXGI_FORMAT_UNKNOWN;
static UINT                 g_texMips = 0, g_texArraySize = 0;

// ---------------------------------------------------------------- 日志

// 日志改成只用 kernel32 的 WriteFile 写一个常驻句柄。
//
// 原来是 fopen_s/fprintf/fclose，每写一行都要走一遍 CRT 与文件系统初始化。
// 进程退出时加载器持有 loader 锁，而 CRT 首次初始化某个 locale/编码可能反过来
// 去 LoadLibrary —— 两条路撞在一起就是退出无限挂起。现在这条路径上不再有
// 任何 CRT 依赖，detach 之后更是直接返回。
static void Log(const char* fmt, ...)
{
    if (g_exiting) return;
    if (g_logPath[0] == '\0') return;
    if (g_logLockReady) EnterCriticalSection(&g_logLock);

    if (g_logFile == INVALID_HANDLE_VALUE)
    {
        // CREATE_ALWAYS：每次进程启动、第一条日志落盘时截断。
        // 句柄整个进程只打开一次，所以「截断」只会发生一次 —— 效果就是
        // VRLiveNative.log 里永远只有**本次运行**，不会随着启动次数无限变长。
        g_logFile = CreateFileA(g_logPath, GENERIC_WRITE,
                                FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                                CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    }

    if (g_logFile != INVALID_HANDLE_VALUE)
    {
        char buf[2048];
        SYSTEMTIME st;
        GetLocalTime(&st);
        int n = sprintf_s(buf, sizeof(buf), "[%02d:%02d:%02d.%03d] ",
                          st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);

        va_list ap;
        va_start(ap, fmt);
        int m = _vsnprintf_s(buf + n, sizeof(buf) - (size_t)n - 2, _TRUNCATE, fmt, ap);
        va_end(ap);
        if (m > 0) n += m;

        buf[n++] = '\r';
        buf[n++] = '\n';

        DWORD written = 0;
        WriteFile(g_logFile, buf, (DWORD)n, &written, nullptr);
        FlushFileBuffers(g_logFile);   // 进程被强杀时也留得下尾巴
    }

    if (g_logLockReady) LeaveCriticalSection(&g_logLock);
}

static void SetError(const char* msg)
{
    strncpy_s(g_error, sizeof(g_error), msg ? msg : "", _TRUNCATE);
}

static void WideToUtf8(const wchar_t* src, char* dst, int dstLen)
{
    if (!src || !dst || dstLen <= 0) return;
    int n = WideCharToMultiByte(CP_UTF8, 0, src, -1, dst, dstLen - 1, nullptr, nullptr);
    if (n <= 0) { dst[0] = '\0'; return; }
    dst[dstLen - 1] = '\0';
}

// -------------------------------------------------- 从纹理指针反推 D3D11 设备

typedef HRESULT (__stdcall *PFN_GetDevice)(ID3D11DeviceChild*, ID3D11Device**);

static ID3D11Device* DeviceFromTexture(void* texPtr)
{
    if (!texPtr) return nullptr;

    void** vtbl = *reinterpret_cast<void***>(texPtr);
    if (!vtbl) { SetError("纹理指针的 vtable 为空"); return nullptr; }

    PFN_GetDevice getDevice = reinterpret_cast<PFN_GetDevice>(vtbl[3]);

    ID3D11Device* dev = nullptr;
    HRESULT hr = getDevice(reinterpret_cast<ID3D11DeviceChild*>(texPtr), &dev);
    if (FAILED(hr))
    {
        char buf[128];
        sprintf_s(buf, sizeof(buf), "GetDevice 失败 hr=0x%08X", (unsigned)hr);
        SetError(buf);
        return nullptr;
    }
    return dev;   // 已 AddRef，调用方持有
}

// 建一个**独立于 Unity** 的 D3D11 设备：按 g_device 所在适配器的 LUID 精确匹配，
// 保证还是同一块物理 GPU（多 GPU 机器上不会跑到核显去），但 device/context 是全新的。
//
// 这一步是整个防冻结方案的地基：NVENC 之后所有操作都只在这个上下文里发生，
// 与 Unity 渲染线程没有任何共享状态，也就不存在互相等待的可能。
static bool OwnLuidMatches(IDXGIAdapter* a, const LUID& want)
{
    DXGI_ADAPTER_DESC d;
    if (FAILED(a->GetDesc(&d))) return false;
    return d.AdapterLuid.LowPart == want.LowPart && d.AdapterLuid.HighPart == want.HighPart;
}

static void VrlDestroyOwnDevice()
{
    if (g_ownCtx)
    {
        // 清掉可能残留的绑定/命令，再放。设备上若有未完成的 GPU 工作，
        // Release 会等它跑完，所以先 Flush。
        g_ownCtx->ClearState();
        g_ownCtx->Flush();
        g_ownCtx->Release();
        g_ownCtx = nullptr;
    }
    if (g_ownDev) { g_ownDev->Release(); g_ownDev = nullptr; }
}

// 退出阶段专用的「只还引用」版本。
//
// VrlDestroyOwnDevice 里那句 ClearState + Flush 会去等 GPU 把命令缓冲区跑完，
// 进程正在退出、设备状态不明的时候等这个，很可能就把退出拖成死等。这里只把
// 我们 AddRef 的那一份还掉，剩下的交给内核回收。
static void VrlReleaseOwnDevice()
{
    if (g_ownCtx) { g_ownCtx->Release(); g_ownCtx = nullptr; }
    if (g_ownDev) { g_ownDev->Release(); g_ownDev = nullptr; }
}

static int VrlCreateOwnDevice(char* out, int cap)
{
    if (g_ownDev && g_ownCtx) return 0;

    if (!g_device)
    {
        sprintf_s(out, cap, "no Unity device yet (send PTR first)");
        return -1;
    }

    // 关键：adapter 直接从 Unity 设备上取（IDXGIDevice::GetAdapter），
    // **不再**用 CreateDXGIFactory + EnumAdapters 按 LUID 找。
    //
    // 18:34 的实测：两条路拿到的 adapter 报出来的 LUID 都是 0000CD80，
    // 但「按 LUID 枚举出来的那台设备」在 OpenSharedResource1 上永远
    // E_INVALIDARG；而现场用 texDev->GetAdapter() 得到的 adapter 建出来的
    // 设备（probe fresh/adapter+bgra）能开。设备参数一模一样（UNKNOWN +
    // BGRA + 11_1/11_0），唯一变量就是这个 adapter 实例的来源。
    IDXGIDevice* dxdev = nullptr;
    IDXGIAdapter* target = nullptr;

    if (FAILED(g_device->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxdev)) || !dxdev)
    {
        sprintf_s(out, cap, "QueryInterface(IDXGIDevice) failed");
        return -2;
    }
    if (FAILED(dxdev->GetAdapter(&target)) || !target)
    {
        dxdev->Release();
        sprintf_s(out, cap, "IDXGIDevice::GetAdapter failed");
        return -3;
    }
    dxdev->Release();

    DXGI_ADAPTER_DESC want;
    ZeroMemory(&want, sizeof(want));
    target->GetDesc(&want);

    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    D3D_FEATURE_LEVEL got = D3D_FEATURE_LEVEL_11_0;
    D3D_FEATURE_LEVEL wantLevels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };

    HRESULT hr = D3D11CreateDevice(target, D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags,
        wantLevels, ARRAYSIZE(wantLevels), D3D11_SDK_VERSION, &g_ownDev, &got, &g_ownCtx);
    if (FAILED(hr))
    {
        // 11_1 在某些系统上不支持，退回只请求 11_0
        hr = D3D11CreateDevice(target, D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags,
            &wantLevels[1], 1, D3D11_SDK_VERSION, &g_ownDev, &got, &g_ownCtx);
    }
    target->Release();

    if (FAILED(hr) || !g_ownDev || !g_ownCtx)
    {
        sprintf_s(out, cap, "D3D11CreateDevice(own) failed hr=0x%08X", (unsigned)hr);
        g_ownDev = nullptr;
        g_ownCtx = nullptr;
        return -6;
    }

    Log("own device: created on adapter luid %08X:%08X (feature level 0x%X)",
        (unsigned)want.AdapterLuid.HighPart, (unsigned)want.AdapterLuid.LowPart, (unsigned)got);
    return 0;
}

static void QueryAdapter(ID3D11Device* dev)
{
    IDXGIDevice* dxgiDev = nullptr;
    if (FAILED(dev->QueryInterface(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&dxgiDev))) || !dxgiDev)
    {
        SetError("QueryInterface(IDXGIDevice) 失败");
        return;
    }

    IDXGIAdapter* adapter = nullptr;
    if (FAILED(dxgiDev->GetAdapter(&adapter)) || !adapter)
    {
        dxgiDev->Release();
        SetError("IDXGIDevice::GetAdapter 失败");
        return;
    }

    DXGI_ADAPTER_DESC desc;
    ZeroMemory(&desc, sizeof(desc));
    if (SUCCEEDED(adapter->GetDesc(&desc)))
    {
        WideToUtf8(desc.Description, g_adapter, sizeof(g_adapter));
        Log("adapter: %s  vendor=0x%04X device=0x%04X vram=%lluMB luid=%08X:%08X",
            g_adapter, desc.VendorId, desc.DeviceId,
            (unsigned long long)(desc.DedicatedVideoMemory / (1024ULL * 1024ULL)),
            desc.AdapterLuid.HighPart, desc.AdapterLuid.LowPart);
    }
    else
    {
        SetError("IDXGIAdapter::GetDesc 失败");
    }

    adapter->Release();
    dxgiDev->Release();
}

static void QueryTexture(void* texPtr)
{
    ID3D11Texture2D* tex = reinterpret_cast<ID3D11Texture2D*>(texPtr);

    D3D11_TEXTURE2D_DESC desc;
    ZeroMemory(&desc, sizeof(desc));
    tex->GetDesc(&desc);

    g_texW = desc.Width;
    g_texH = desc.Height;
    g_texFormat = desc.Format;
    g_texMips = desc.MipLevels;
    g_texArraySize = desc.ArraySize;

    Log("texture: %ux%u fmt=%d mips=%u array=%u samples=%u bind=0x%X",
        desc.Width, desc.Height, (int)desc.Format, desc.MipLevels,
        desc.ArraySize, desc.SampleDesc.Count, desc.BindFlags);
}

// ------------------------------------------------------- 纹理创建 hook
//
// 为什么需要它：设备必须分开（NVENC 挂 Unity 设备两次死在第 5 帧），而设备
// 分开之后的零拷贝只剩共享纹理一条路。可 Unity 的 CreateExternalTexture 只
// 接受「Unity 自己设备上的纹理指针」，喂共享句柄会当场 AV（17:00 那次）。
//
// 那就反过来：让 Unity 自己创建的那两张纹理**天生带 MISC_SHARED_NTHANDLE**。
// 原生用 IDXGIResource1::CreateSharedHandle 取 NT handle，在自己设备上
// OpenSharedResource1 打开，注册给 NVENC。Unity 完全不知情，写法不变。
//
// hook 面压到最小：只有宽高等于当前串流目标、格式 R8G8B8A8_UNORM、单 mip
// 单 sample 的创建请求才会被加标志，其余一律原样转发。
typedef HRESULT (STDMETHODCALLTYPE *PFN_CreateTexture2D)(
    ID3D11Device*, const D3D11_TEXTURE2D_DESC*,
    const D3D11_SUBRESOURCE_DATA*, ID3D11Texture2D**);

static PFN_CreateTexture2D g_origCreateTex2D = nullptr;
static volatile LONG       g_shareW = 0, g_shareH = 0;

static HRESULT STDMETHODCALLTYPE HookCreateTexture2D(
    ID3D11Device* self, const D3D11_TEXTURE2D_DESC* desc,
    const D3D11_SUBRESOURCE_DATA* init, ID3D11Texture2D** outTex)
{
    D3D11_TEXTURE2D_DESC d;
    LONG w = g_shareW, h = g_shareH;
    if (desc && w > 0 && h > 0 && g_origCreateTex2D
        && (LONG)desc->Width == w && (LONG)desc->Height == h
        && desc->Format == DXGI_FORMAT_R8G8B8A8_UNORM
        && desc->MipLevels == 1 && desc->ArraySize == 1
        && desc->SampleDesc.Count == 1
        // 共享句柄只对 DEFAULT 的 GPU 纹理成立。Unity 建 `new Texture2D` 时
        // 会顺带建一张同尺寸的 STAGING 中转纹理（usage=3 cpu=0x10000），
        // 给它加共享标志必挂 0x80070057 —— 之前每次启动都白撞两次，这里直接跳过。
        && desc->Usage == D3D11_USAGE_DEFAULT)
    {
        d = *desc;
        // 正确的 NT handle 共享组合是 SHARED | SHARED_NTHANDLE（0x802）。
        //
        // 之前用的 SHARED_NTHANDLE|SHARED_KEYEDMUTEX（0x900）是错的：
        // 单独 NTHANDLE(0x800) 被拒建（0x80070057）不代表只能配 KEYEDMUTEX，
        // 而是漏了必须同用的 MISC_SHARED —— 文档上 NTHANDLE 必须与 SHARED 或
        // SHARED_KEYEDMUTEX 之一组合。
        //
        // 而带 KEYEDMUTEX 的代价是致命的（2026-11-17 20:21 实测）：
        //   - Unity 不知道这纹理有 keyed mutex，写入时不 AcquireSync，
        //     结果读回 Unity 自己的纹理是全黑 (0,0,0)；
        //   - 原生侧 CopyResource 死等 20 秒（Map 超时才回来），主线程卡住；
        //   - 编码侧读到的既不是黑也不是画面，是未初始化的灰。
        // KEYEDMUTEX 不是「让驱动放行的通行证」，它是有强制语义的同步对象。
        d.MiscFlags |= D3D11_RESOURCE_MISC_SHARED
                     | D3D11_RESOURCE_MISC_SHARED_NTHANDLE;
        Log("hook: CreateTexture2D %ux%u usage=%u bind=0x%X cpu=0x%X misc=0x%X -> SHARED|NTHANDLE",
            d.Width, d.Height, (unsigned)d.Usage, (unsigned)d.BindFlags,
            (unsigned)d.CPUAccessFlags, (unsigned)d.MiscFlags);

        HRESULT hr = g_origCreateTex2D(self, &d, init, outTex);
        if (SUCCEEDED(hr))
        {
            Log("hook: CreateTexture2D ok hr=0x%08X tex=%p", (unsigned)hr, outTex ? *outTex : nullptr);
            return hr;
        }

        // 加标志被拒：必须记下 HRESULT，并且退回原参数再建一次，
        // 否则 Unity 拿不到纹理（GetNativeTexturePtr 返回 0，串流直接起不来）。
        Log("hook: CreateTexture2D FAILED hr=0x%08X with SHARED_NTHANDLE, retry plain",
            (unsigned)hr);
        return g_origCreateTex2D(self, desc, init, outTex);
    }
    return g_origCreateTex2D(self, desc, init, outTex);
}

static void InstallTexHook(ID3D11Device* dev)
{
    if (g_origCreateTex2D || !dev) return;

    void** vtbl = *reinterpret_cast<void***>(dev);
    if (!vtbl) return;

    // ID3D11Device 的槽序：IUnknown 占 0/1/2，CreateBuffer 3，
    // CreateTexture1D 4，CreateTexture2D 5。稳定 ABI。
    void** slot = &vtbl[5];
    DWORD old = 0;
    if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &old))
    {
        Log("hook: VirtualProtect failed err=%lu", GetLastError());
        return;
    }
    g_origCreateTex2D = reinterpret_cast<PFN_CreateTexture2D>(*slot);
    *slot = reinterpret_cast<void*>(&HookCreateTexture2D);
    DWORD dummy = 0;
    VirtualProtect(slot, sizeof(void*), old, &dummy);
    Log("hook: CreateTexture2D installed");
}

// 收到指针后完成「设备 + 纹理」的解析。首次成功后缓存设备。
static int AttachToTexture(void* texPtr)
{
    if (!g_device)
    {
        g_device = DeviceFromTexture(texPtr);
        if (!g_device) return -2;

        g_device->GetImmediateContext(&g_context);
        if (!g_context)
        {
            g_device->Release();
            g_device = nullptr;
            SetError("GetImmediateContext 返回空");
            return -3;
        }
        QueryAdapter(g_device);
        // 设备一拿到就把 CreateTexture2D 挂上 —— C# 之后创建的那两张喂帧
        // 纹理才会带上共享标志。晚一步就白挂。
        InstallTexHook(g_device);
    }

    QueryTexture(texPtr);
    return 0;
}

// ---------------------------------------------------------------- 控制通道

// recv 前先 select 一下，超时就回来看看进程是不是在退出。
// 退出阶段绝不能让这条线程卡在内核里：ExitProcess 去杀一个正阻塞在 winsock
// 调用里的线程时，如果它握着运行时锁，整个进程就退不出去 —— 这就是「关 VaM
// 之后进程不消失、必须杀」的直接原因。
static int RecvByte(SOCKET s, char* out)
{
    for (;;)
    {
        if (g_exiting) return -1;

        fd_set rd;
        FD_ZERO(&rd);
        FD_SET(s, &rd);

        timeval tv;
        tv.tv_sec = 0;
        tv.tv_usec = 200000;   // 200 ms

        int sel = select(0, &rd, nullptr, nullptr, &tv);
        if (sel == SOCKET_ERROR) return -1;
        if (sel == 0) continue;

        return recv(s, out, 1, 0);
    }
}

// 逐行读。>0 读到一行，0 对端关闭，<0 出错
static int RecvLine(SOCKET s, char* buf, int cap)
{
    int len = 0;
    while (len < cap - 1)
    {
        char c;
        int n = RecvByte(s, &c);
        if (n == 0) { buf[len] = '\0'; return 0; }
        if (n < 0) return -1;
        if (c == '\n') { buf[len] = '\0'; return len; }
        if (c != '\r') buf[len++] = c;
    }
    buf[cap - 1] = '\0';
    return len;
}

static bool SendAll(SOCKET s, const char* data, int len)
{
    int sent = 0;
    while (sent < len)
    {
        int n = send(s, data + sent, len - sent, 0);
        if (n <= 0) return false;
        sent += n;
    }
    return true;
}

static void SendLine(SOCKET s, const char* fmt, ...)
{
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    _vsnprintf_s(buf, sizeof(buf), _TRUNCATE, fmt, ap);
    va_end(ap);

    int len = (int)strlen(buf);
    if (len < (int)sizeof(buf) - 1) { buf[len++] = '\n'; buf[len] = '\0'; }
    SendAll(s, buf, len);
}

// ---------------------------------------------------------------- NVENC 自检
//
// 这一步只回答一个问题：**NVENC 在这台机器上能不能编 HEVC**。
// 所以输入是自己建的一张 R8G8B8A8_UNORM 纹理，不碰 Unity。
//
// 为什么不直接用 Unity 的 RenderTexture：它报 DXGI_FORMAT_R8G8B8A8_TYPELESS(27)，
// NVENC 的输入纹理不接受 typeless。真实管线里必须先 blit 到一张 typed 纹理上，
// 那是下一步的事，不混在这里一起调。

static const char* NvStatusStr(NVENCSTATUS s)
{
    switch (s)
    {
    case NV_ENC_SUCCESS: return "SUCCESS";
    case NV_ENC_ERR_NO_ENCODE_DEVICE: return "NO_ENCODE_DEVICE";
    case NV_ENC_ERR_UNSUPPORTED_DEVICE: return "UNSUPPORTED_DEVICE";
    case NV_ENC_ERR_INVALID_ENCODERDEVICE: return "INVALID_ENCODERDEVICE";
    case NV_ENC_ERR_INVALID_DEVICE: return "INVALID_DEVICE";
    case NV_ENC_ERR_DEVICE_NOT_EXIST: return "DEVICE_NOT_EXIST";
    case NV_ENC_ERR_INVALID_PTR: return "INVALID_PTR";
    case NV_ENC_ERR_INVALID_PARAM: return "INVALID_PARAM";
    case NV_ENC_ERR_INVALID_CALL: return "INVALID_CALL";
    case NV_ENC_ERR_OUT_OF_MEMORY: return "OUT_OF_MEMORY";
    case NV_ENC_ERR_ENCODER_NOT_INITIALIZED: return "ENCODER_NOT_INITIALIZED";
    case NV_ENC_ERR_UNSUPPORTED_PARAM: return "UNSUPPORTED_PARAM";
    case NV_ENC_ERR_LOCK_BUSY: return "LOCK_BUSY";
    case NV_ENC_ERR_NOT_ENOUGH_BUFFER: return "NOT_ENOUGH_BUFFER";
    case NV_ENC_ERR_INVALID_VERSION: return "INVALID_VERSION";
    case NV_ENC_ERR_MAP_FAILED: return "MAP_FAILED";
    case NV_ENC_ERR_NEED_MORE_INPUT: return "NEED_MORE_INPUT";
    case NV_ENC_ERR_ENCODER_BUSY: return "ENCODER_BUSY";
    case NV_ENC_ERR_RESOURCE_REGISTER_FAILED: return "RESOURCE_REGISTER_FAILED";
    case NV_ENC_ERR_RESOURCE_NOT_REGISTERED: return "RESOURCE_NOT_REGISTERED";
    case NV_ENC_ERR_RESOURCE_NOT_MAPPED: return "RESOURCE_NOT_MAPPED";
    case NV_ENC_ERR_GENERIC: return "GENERIC";
    default: return "UNKNOWN";
    }
}

// 画一个会动的测试图：竖向彩条 + 随帧移动的亮块。
// 有运动才能看出 GOP / 码率是否正常工作。
static void FillTestPattern(unsigned char* px, int w, int h, int frame)
{
    static const unsigned char bars[7][3] = {
        {255,255,255}, {255,255,0}, {0,255,255}, {0,255,0},
        {255,0,255}, {255,0,0},        {0,0,255}
    };
    int barW = w / 7;
    if (barW < 1) barW = 1;
    for (int y = 0; y < h; y++)
    {
        unsigned char* row = px + (size_t)y * w * 4;
        int b = (y * 7) / h;
        if (b > 6) b = 6;
        for (int x = 0; x < w; x++)
        {
            unsigned char* p = row + (size_t)x * 4;
            if (x < 7 * barW)
            {
                p[0] = bars[b][0]; p[1] = bars[b][1]; p[2] = bars[b][2];
            }
            else
            {
                p[0] = 32; p[1] = 32; p[2] = 32;
            }
            p[3] = 255;
        }
    }
    // 运动的方块：验证帧间差分确实在动
    int box = w / 16;
    int bx = (frame * w / 60) % (w - box);
    int by = h / 2 - box / 2;
    for (int y = by; y < by + box && y < h; y++)
    {
        unsigned char* row = px + (size_t)y * w * 4;
        for (int x = bx; x < bx + box && x < w; x++)
        {
            unsigned char* p = row + (size_t)x * 4;
            p[0] = 0; p[1] = 255; p[2] = 128;
        }
    }
}

static void GuidToStr(const GUID& g, char* out, int cap)
{
    sprintf_s(out, cap, "%08lX-%04X-%04X-%02X%02X-%02X%02X%02X%02X%02X%02X",
        (unsigned long)g.Data1, (unsigned)g.Data2, (unsigned)g.Data3,
        g.Data4[0], g.Data4[1], g.Data4[2], g.Data4[3],
        g.Data4[4], g.Data4[5], g.Data4[6], g.Data4[7]);
}

// ===================== 存文件专用的恒定质量模式（CONSTQP）=====================
//
// 推流必须 CBR —— 码率就是带宽，多一比特都不行。存文件完全相反：约束不是
// 带宽，而是「体积别浪费」。而 CBR 的语义恰恰是「把额度花掉」：它会把 QP 一路
// 降下去逼近 averageBitRate。于是体积由**滑块**决定，而不是由内容决定。
//
// 实测证据（2026-11-20 那次 7680x3840）：额度给 400 -> 实际 372Mbps / 0.210 bpp。
// 同一台机器上 VRRenderer 用 libx265 CRF18 出的 8K 成片只要 0.054 bpp
// （3 分钟 2GB）。差 4 倍，其中大头不是内容、不是分辨率，是率控模式：
//   CBR 追求「花满额度」，CRF/CONSTQP 追求「给定画质用最少比特」。
// NVENC 没有 CRF，最接近的等价物就是 CONSTQP。
//
// 换成 CONSTQP 之后：体积跟着内容和 QP 走，跟码率滑块彻底解耦。
// 0 = 推流（走 CBR），>0 = 存文件（用这个 QP，由 START 的第八个参数传入）。
static int g_fileQP = 0;

// 配一次编码器：取预设 -> 改参数 -> 初始化。HEVC / H264 共用。
static NVENCSTATUS NvInitCodec(const NV_ENCODE_API_FUNCTION_LIST* nv, void* session,
                               GUID codecGuid, bool isHevc,
                               int w, int h, int mbps, int fps, NV_ENC_CONFIG* cfg)
{
    if (fps <= 0) fps = 30;
    NV_ENC_PRESET_CONFIG preset;
    ZeroMemory(&preset, sizeof(preset));
    preset.version = NV_ENC_PRESET_CONFIG_VER;
    preset.presetCfg.version = NV_ENC_CONFIG_VER;

    // 默认 P4 + HIGH_QUALITY。
    //
    // 演变：P5 + LOW_LATENCY（压延迟，但 AQ / multipass 全关，掉一档画质）
    //   -> P6 + HIGH_QUALITY（画质优先）
    //   -> P4 + HIGH_QUALITY（实测 P6 在 3840x1920 上单帧 30.3ms，吃掉 33.3ms
    //      预算的 91%，编码器自己就是墙；P4 快 1.5~2 倍，代价是压缩效率略低，
    //      而我们实际只用到 19Mbps（上限 171），码率余量足够补回来）
    //
    // tuning 仍保持 HIGH_QUALITY —— 换的是"速度档"，不是"质量调优策略"，
    // P4/HQ 依旧保留 AQ 与 multipass，只是搜索范围收窄。
    //
    // 想打回更慢的档位可以用环境变量覆盖：VRL_PRESET=1..7。
    // 注意：环境变量只有在 VaM 进程继承到它时才有效（改完要重启 explorer
    // 或注销重登），所以默认值直接写在代码里，不赌继承。
    GUID               presetGuid = NV_ENC_PRESET_P4_GUID;
    NV_ENC_TUNING_INFO tuning = NV_ENC_TUNING_INFO_HIGH_QUALITY;
    const char*        presetName = "P4";

    {
        char pv[8] = {0};
        if (GetEnvironmentVariableA("VRL_PRESET", pv, sizeof(pv)) > 0)
        {
            switch (atoi(pv))
            {
            case 1: presetGuid = NV_ENC_PRESET_P1_GUID; presetName = "P1"; break;
            case 2: presetGuid = NV_ENC_PRESET_P2_GUID; presetName = "P2"; break;
            case 3: presetGuid = NV_ENC_PRESET_P3_GUID; presetName = "P3"; break;
            case 4: presetGuid = NV_ENC_PRESET_P4_GUID; presetName = "P4"; break;
            case 5: presetGuid = NV_ENC_PRESET_P5_GUID; presetName = "P5"; break;
            case 6: presetGuid = NV_ENC_PRESET_P6_GUID; presetName = "P6"; break;
            case 7: presetGuid = NV_ENC_PRESET_P7_GUID; presetName = "P7"; break;
            default: break;
            }
            Log("  preset override: %s", presetName);
        }
    }

    NVENCSTATUS st = nv->nvEncGetEncodePresetConfigEx(session, codecGuid,
        presetGuid, tuning, &preset);
    if (st != NV_ENC_SUCCESS)
    {
        Log("  presetConfigEx(%s/HQ) -> %s, retry P5/HQ", presetName, NvStatusStr(st));
        presetGuid = NV_ENC_PRESET_P5_GUID;
        presetName = "P5";
        memset(&preset, 0, sizeof(preset));
        preset.version = NV_ENC_PRESET_CONFIG_VER;
        preset.presetCfg.version = NV_ENC_CONFIG_VER;
        st = nv->nvEncGetEncodePresetConfigEx(session, codecGuid,
            presetGuid, tuning, &preset);
    }
    if (st != NV_ENC_SUCCESS)
    {
        Log("  presetConfigEx(P5/HQ) -> %s, retry legacy LOW_LATENCY", NvStatusStr(st));
        presetGuid = NV_ENC_PRESET_P5_GUID;
        presetName = "P5";
        tuning = NV_ENC_TUNING_INFO_LOW_LATENCY;
        memset(&preset, 0, sizeof(preset));
        preset.version = NV_ENC_PRESET_CONFIG_VER;
        preset.presetCfg.version = NV_ENC_CONFIG_VER;
        st = nv->nvEncGetEncodePresetConfig(session, codecGuid, presetGuid, &preset);
    }
    if (st != NV_ENC_SUCCESS) return st;

    *cfg = preset.presetCfg;
    Log("  preset ok: %s / tuning=%d", presetName, (int)tuning);

    // 控制实验：完全不改预设，直接初始化，用来判断是不是我们改的参数把编码器弄坏了
    char emin[16];
    if (GetEnvironmentVariableA("VRL_MINIMAL", emin, sizeof(emin)) > 0)
    {
        NV_ENC_INITIALIZE_PARAMS ip0;
        ZeroMemory(&ip0, sizeof(ip0));
        ip0.version = NV_ENC_INITIALIZE_PARAMS_VER;
        ip0.encodeGUID = codecGuid;
        ip0.presetGUID = NV_ENC_PRESET_P5_GUID;
        ip0.encodeWidth = (uint32_t)w;
        ip0.encodeHeight = (uint32_t)h;
        ip0.frameRateNum = fps;
        ip0.frameRateDen = 1;
        ip0.tuningInfo = NV_ENC_TUNING_INFO_LOW_LATENCY;   // 与取预设时一致，否则 INVALID_PARAM
        ip0.enablePTD = 1;
        ip0.encodeConfig = cfg;
        Log("minimal init: preset untouched");
        return nv->nvEncInitializeEncoder(session, &ip0);
    }

    char skip[32] = {0};
    GetEnvironmentVariableA("VRL_SKIP", skip, sizeof(skip));
    bool sk_p = strchr(skip, 'p') != nullptr;
    bool sk_g = strchr(skip, 'g') != nullptr;
    bool sk_f = strchr(skip, 'f') != nullptr;
    bool sk_r = strchr(skip, 'r') != nullptr;
    bool sk_s = strchr(skip, 's') != nullptr;
    bool sk_i = strchr(skip, 'i') != nullptr;

    if (!sk_p) cfg->profileGUID = isHevc ? NV_ENC_HEVC_PROFILE_MAIN_GUID : NV_ENC_H264_PROFILE_HIGH_GUID;
    // 试验开关：用环境变量快速扫参数组合，找到能出码流的那一组
    char ev[32];
    if (!sk_g) cfg->gopLength = fps * 2;      // 2 秒一个 IDR，跟声明帧率一致
    if (!sk_f) cfg->frameIntervalP = 1;       // 无 B 帧，PTS == DTS
    if (GetEnvironmentVariableA("VRL_FIP", ev, sizeof(ev)) > 0) cfg->frameIntervalP = atoi(ev);
    if (GetEnvironmentVariableA("VRL_GOP", ev, sizeof(ev)) > 0) cfg->gopLength = atoi(ev);
    if (GetEnvironmentVariableA("VRL_CONSTQP", ev, sizeof(ev)) > 0)
        cfg->rcParams.rateControlMode = NV_ENC_PARAMS_RC_CONSTQP;
    if (!sk_r && g_fileQP > 0)
    {
        // 存文件：恒定 QP。帧大小完全由内容决定，VBV 不设限（设了会反过来
        // 抬高 QP，那就不是恒定 QP 了）。I 帧比 P 帧低 2，B 帧高 2 —— 沿用
        // x265 的默认梯度，让关键帧多花一点比特换掉扩散到后面几百帧的误差。
        int qp = g_fileQP;
        if (qp > 51) qp = 51;
        cfg->rcParams.rateControlMode = NV_ENC_PARAMS_RC_CONSTQP;
        cfg->rcParams.constQP.qpIntra = (uint32_t)(qp > 2 ? qp - 2 : 0);
        cfg->rcParams.constQP.qpInterP = (uint32_t)qp;
        cfg->rcParams.constQP.qpInterB = (uint32_t)(qp + 2 > 51 ? 51 : qp + 2);
        cfg->rcParams.vbvBufferSize = 0;
        cfg->rcParams.vbvInitialDelay = 0;
        cfg->rcParams.multiPass = NV_ENC_MULTI_PASS_DISABLED;   // CONSTQP 下无效，省掉一遍
        cfg->rcParams.enableAQ = 1;
        cfg->rcParams.aqStrength = 8;        // 默认档；10 会把比特往平坦区推、体积变大

        // GOP 从 2 秒放到 4 秒：IDR 帧在 8K 下是 5.7MB 一个，3202 帧里 27 个
        // 就占 154MB（6.5%）。整段是给 ffmpeg 转封装的，seek 精度不敏感。
        if (!sk_g) cfg->gopLength = fps * 4;

        Log("  rate control: CONSTQP intra=%d p=%d b=%d (file mode, gop=%u)",
            qp - 2, qp, qp + 2, (unsigned)cfg->gopLength);
    }
    else if (!sk_r)
    {
        cfg->rcParams.rateControlMode = NV_ENC_PARAMS_RC_CBR;
        cfg->rcParams.averageBitRate = (uint32_t)mbps * 1000 * 1000;
        cfg->rcParams.maxBitRate = cfg->rcParams.averageBitRate;
        // VBV 从 0.5 秒放宽到 1 秒：复杂帧（转身、大片毛发/半透明）允许瞬时
        // 多花码率，再由后面的静态帧补回来。CBR 均值不变，观感更稳。
        cfg->rcParams.vbvBufferSize = cfg->rcParams.averageBitRate;
        cfg->rcParams.vbvInitialDelay = cfg->rcParams.vbvBufferSize;

        // 注意：这里的 averageBitRate 是「上限」，不是写盘速率。
        // NVENC 只有在 NV_ENC_CONFIG_HEVC::enableFillerDataInsertion = 1 时才会
        // 往码流里塞填充 NAL 把速率硬撑到 CBR 目标；该位默认 0，我们不碰它，
        // 所以内容简单时编码器花不完额度就收手 —— 实测 3840x1920 设 100Mbps，
        // 2425 帧只写了 454.70MB（1.57 Mbit/帧，额度的 54%），文件里全是真实
        // 编码数据，没有一个填充字节（ffprobe 逐包大小 avg 192KB / max 1.16MB，
        // 没有恒定尺寸的填充帧）。**录文件不要开 filler**，那是给实时推流保
        // 恒速传输用的，开了只是往磁盘里写无意义的零。
    }

    // 画质三件套：自适应量化 + 二次编码预分析 + 关前瞻。
    // 这三项在 LOW_LATENCY tuning 下是硬关的，所以之前同码率画质吃亏。
    if (tuning == NV_ENC_TUNING_INFO_HIGH_QUALITY)
    {
        cfg->rcParams.enableAQ = 1;
        // 0~15，默认 8；推流的 VR 画面细节密度高，取偏上补一补。
        // 存文件走 CONSTQP，AQ 强度就是纯体积开销了，回默认值。
        cfg->rcParams.aqStrength = (g_fileQP > 0) ? 8 : 10;
        // 二次分析是「朝目标码率靠」用的。CONSTQP 没有目标码率，跑一遍纯属浪费
        // 编码时间（8K 下每帧 43.5ms 里就有它一份）。
        cfg->rcParams.multiPass = (g_fileQP > 0) ? NV_ENC_MULTI_PASS_DISABLED
                                                 : NV_ENC_TWO_PASS_QUARTER_RESOLUTION;
        cfg->rcParams.enableLookahead = 0;  // 前瞻会把帧攒起来再吐，HLS 分段节奏会乱
    }

    if (!sk_s)
    {
        if (isHevc)
        {
            if (!sk_i) cfg->encodeCodecConfig.hevcConfig.idrPeriod = cfg->gopLength;
            cfg->encodeCodecConfig.hevcConfig.repeatSPSPPS = 1;
        }
        else
        {
            if (!sk_i) cfg->encodeCodecConfig.h264Config.idrPeriod = cfg->gopLength;
            cfg->encodeCodecConfig.h264Config.repeatSPSPPS = 1;
        }
    }

    NV_ENC_INITIALIZE_PARAMS ip;
    ZeroMemory(&ip, sizeof(ip));
    ip.version = NV_ENC_INITIALIZE_PARAMS_VER;
    ip.encodeGUID = codecGuid;
    ip.presetGUID = presetGuid;
    ip.encodeWidth = (uint32_t)w;
    ip.encodeHeight = (uint32_t)h;
    ip.darWidth = (uint32_t)w;
    ip.darHeight = (uint32_t)h;
    ip.frameRateNum = fps;
    ip.frameRateDen = 1;
    ip.enablePTD = 1;
    if (GetEnvironmentVariableA("VRL_PTD", ev, sizeof(ev)) > 0) ip.enablePTD = atoi(ev);
    // tuningInfo 必须和取预设时用的一致，否则 INVALID_PARAM
    ip.tuningInfo = tuning;
    ip.encodeConfig = cfg;
    return nv->nvEncInitializeEncoder(session, &ip);
}

static char g_envbuf[64];

int NvSelfTest(int w, int h, int frames, int mbps, char* out, int cap)
{
    VrlHiResTimer();
    if (!g_device || !g_context)
    {
        sprintf_s(out, cap, "no D3D11 device - send PTR <texture ptr> first");
        return -1;
    }

    HMODULE lib = LoadLibraryA("nvEncodeAPI64.dll");
    if (!lib)
    {
        sprintf_s(out, cap, "LoadLibrary(nvEncodeAPI64) failed err=%lu", GetLastError());
        return -2;
    }

    typedef NVENCSTATUS (NVENCAPI *PFN_CREATE_INSTANCE)(NV_ENCODE_API_FUNCTION_LIST*);
    typedef NVENCSTATUS (NVENCAPI *PFN_GET_MAX_VER)(uint32_t*);

    PFN_CREATE_INSTANCE create = (PFN_CREATE_INSTANCE)GetProcAddress(lib, "NvEncodeAPICreateInstance");
    PFN_GET_MAX_VER getMax = (PFN_GET_MAX_VER)GetProcAddress(lib, "NvEncodeAPIGetMaxSupportedVersion");
    if (!create)
    {
        sprintf_s(out, cap, "GetProcAddress(NvEncodeAPICreateInstance) failed");
        return -3;
    }

    uint32_t driverVer = 0;
    if (getMax) getMax(&driverVer);
    Log("header API %d.%d  driver max API %d.%d  nvEncodeAPI64=%s",
        NVENCAPI_MAJOR_VERSION, NVENCAPI_MINOR_VERSION,
        driverVer >> 24, driverVer & 0xFFFF, "system32");

    NV_ENCODE_API_FUNCTION_LIST nv;
    ZeroMemory(&nv, sizeof(nv));
    nv.version = NV_ENCODE_API_FUNCTION_LIST_VER;

    NVENCSTATUS st = create(&nv);
    if (st != NV_ENC_SUCCESS)
    {
        sprintf_s(out, cap, "NvEncodeAPICreateInstance -> %s (header %d.%d, driver max %d.%d)",
            NvStatusStr(st), NVENCAPI_MAJOR_VERSION, NVENCAPI_MINOR_VERSION,
            driverVer >> 24, driverVer & 0xFFFF);
        return -4;
    }

    void* session = nullptr;
    ID3D11Texture2D* tex = nullptr;
    NV_ENC_REGISTERED_PTR reg = nullptr;
    NV_ENC_OUTPUT_PTR bitstream = nullptr;
    FILE* f = nullptr;
    unsigned char* px = nullptr;
    NV_ENC_INPUT_PTR sysIn = nullptr;
    bool useSysmem = (GetEnvironmentVariableA("VRL_SYSMEM", g_envbuf, sizeof(g_envbuf)) > 0);
    int rc = 0;
    char path[MAX_PATH];

    NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS op;
    ZeroMemory(&op, sizeof(op));
    op.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
    op.device = g_device;
    op.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
    op.apiVersion = NVENCAPI_VERSION;
    st = nv.nvEncOpenEncodeSessionEx(&op, &session);
    if (st != NV_ENC_SUCCESS)
    {
        sprintf_s(out, cap, "nvEncOpenEncodeSessionEx -> %s", NvStatusStr(st));
        return -5;
    }

    // ---- 枚举驱动声称支持的编码器，全部写进日志（出问题就看这一截）----
    GUID guids[64];
    ZeroMemory(guids, sizeof(guids));
    {
        uint32_t declared = 0, listed = 0;
        NVENCSTATUS est = nv.nvEncGetEncodeGUIDCount(session, &declared);
        Log("nvEncGetEncodeGUIDCount -> %s count=%u", NvStatusStr(est), declared);
        est = nv.nvEncGetEncodeGUIDs(session, guids, 64, &listed);
        if (listed > 64) listed = 64;
        Log("nvEncGetEncodeGUIDs -> %s listed=%u (数组上限，非真实数量)", NvStatusStr(est), listed);
        char gs[64];
        bool hevcListed = false, h264Listed = false;
        for (uint32_t i = 0; i < listed; i++)
        {
            static const GUID zero = { 0 };
            if (memcmp(&guids[i], &zero, sizeof(GUID)) == 0) continue;   // 尾部空位不刷日志
            GuidToStr(guids[i], gs, sizeof(gs));
            Log("  codec[%u] %s", i, gs);
            if (memcmp(&guids[i], &NV_ENC_CODEC_HEVC_GUID, sizeof(GUID)) == 0) hevcListed = true;
            if (memcmp(&guids[i], &NV_ENC_CODEC_H264_GUID, sizeof(GUID)) == 0) h264Listed = true;
        }
        Log("HEVC listed=%d  H264 listed=%d", (int)hevcListed, (int)h264Listed);
    }

    // ---- 先 HEVC，失败退 H264。列表不可信时也照试（有驱动列不全但能编）----
    NV_ENC_CONFIG cfg;
    ZeroMemory(&cfg, sizeof(cfg));
    GUID usedCodec;
    ZeroMemory(&usedCodec, sizeof(usedCodec));
    bool usedHevc = true;
    bool inited = false;
    NVENCSTATUS lastSt = NV_ENC_SUCCESS;
    for (int attempt = 0; attempt < 2; attempt++)
    {
        bool isHevc = (attempt == 0);
        {
            char env[16];
            if (GetEnvironmentVariableA("VRL_CODEC", env, sizeof(env)) > 0 && _stricmp(env, "h264") == 0)
                isHevc = !isHevc;
        }
        GUID c = isHevc ? NV_ENC_CODEC_HEVC_GUID : NV_ENC_CODEC_H264_GUID;

        if (attempt > 0)
        {
            // 上一次初始化失败后 session 状态不可信，重开一个再试
            nv.nvEncDestroyEncoder(session);
            session = nullptr;
            op.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
            lastSt = nv.nvEncOpenEncodeSessionEx(&op, &session);
            if (lastSt != NV_ENC_SUCCESS)
            {
                Log("reopen session -> %s", NvStatusStr(lastSt));
                break;
            }
        }

        char gs[64];
        GuidToStr(c, gs, sizeof(gs));
        ZeroMemory(&cfg, sizeof(cfg));
        lastSt = NvInitCodec(&nv, session, c, isHevc, w, h, mbps, 30, &cfg);
        Log("init %s -> %s", gs, NvStatusStr(lastSt));
        if (lastSt == NV_ENC_SUCCESS)
        {
            usedCodec = c;
            usedHevc = isHevc;
            inited = true;
            break;
        }
    }

    if (!inited)
    {
        const char* last = nv.nvEncGetLastErrorString ? nv.nvEncGetLastErrorString(session) : "";
        sprintf_s(out, cap, "encoder init failed -> %s%s%s (see VRLiveNative.log)",
            NvStatusStr(lastSt), (last && *last) ? " : " : "", (last && *last) ? last : "");
        rc = -9;
        goto done;
    }

    // 初始化后立刻要一次 SPS/PPS：能拿到说明编码器内部状态正常
    {
        NV_ENC_SEQUENCE_PARAM_PAYLOAD sp;
        ZeroMemory(&sp, sizeof(sp));
        sp.version = NV_ENC_SEQUENCE_PARAM_PAYLOAD_VER;
        static unsigned char seqBuf[4096];
        uint32_t spsSize = 0;
        sp.inBufferSize = sizeof(seqBuf);
        sp.spsppsBuffer = seqBuf;
        sp.outSPSPPSPayloadSize = &spsSize;
        NVENCSTATUS sst = nv.nvEncGetSequenceParams(session, &sp);
        Log("getSequenceParams -> %s size=%u", NvStatusStr(sst), spsSize);
    }

    // 自己建输入纹理（typed，R8G8B8A8_UNORM）
    {
        D3D11_TEXTURE2D_DESC d;
        ZeroMemory(&d, sizeof(d));
        d.Width = (UINT)w;
        d.Height = (UINT)h;
        d.MipLevels = 1;
        d.ArraySize = 1;
        d.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        d.SampleDesc.Count = 1;
        d.Usage = D3D11_USAGE_DEFAULT;
        d.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        HRESULT hr = g_device->CreateTexture2D(&d, nullptr, &tex);
        if (FAILED(hr))
        {
            sprintf_s(out, cap, "CreateTexture2D %dx%d failed hr=0x%08X", w, h, (unsigned)hr);
            rc = -10;
            goto done;
        }
    }

    if (useSysmem)
    {
        NV_ENC_CREATE_INPUT_BUFFER cib;
        ZeroMemory(&cib, sizeof(cib));
        cib.version = NV_ENC_CREATE_INPUT_BUFFER_VER;
        cib.width = (uint32_t)w;
        cib.height = (uint32_t)h;
        cib.bufferFmt = NV_ENC_BUFFER_FORMAT_ABGR;
        cib.memoryHeap = NV_ENC_MEMORY_HEAP_SYSMEM_CACHED;
        st = nv.nvEncCreateInputBuffer(session, &cib);
        Log("createInputBuffer(sysmem) -> %s", NvStatusStr(st));
        if (st != NV_ENC_SUCCESS) { rc = -11; goto done; }
        sysIn = cib.inputBuffer;
        reg = sysIn;
    }
    else
    {
        NV_ENC_REGISTER_RESOURCE rr;
        ZeroMemory(&rr, sizeof(rr));
        rr.version = NV_ENC_REGISTER_RESOURCE_VER;
        rr.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
        rr.width = (uint32_t)w;
        rr.height = (uint32_t)h;
        rr.pitch = 0;
        rr.subResourceIndex = 0;
        rr.resourceToRegister = tex;
        // R8G8B8A8 的内存字节序是 R,G,B,A —— NVENC 里对应 ABGR，不是 ARGB
        rr.bufferFormat = NV_ENC_BUFFER_FORMAT_ABGR;
        rr.bufferUsage = NV_ENC_INPUT_IMAGE;
        st = nv.nvEncRegisterResource(session, &rr);
        if (st != NV_ENC_SUCCESS)
        {
            sprintf_s(out, cap, "nvEncRegisterResource -> %s", NvStatusStr(st));
            rc = -11;
            goto done;
        }
        reg = rr.registeredResource;
    }

    {
        NV_ENC_CREATE_BITSTREAM_BUFFER cb;
        ZeroMemory(&cb, sizeof(cb));
        cb.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
        {
            char env[16];
            if (GetEnvironmentVariableA("VRL_BSZERO", env, sizeof(env)) > 0) cb.size = 0;
            else cb.size = 48u * 1024 * 1024;   // 8K 的 IDR 帧能到十几 MB，16MB 会 Lock 不出来
            if (GetEnvironmentVariableA("VRL_BSHEAP", env, sizeof(env)) > 0)
                cb.memoryHeap = NV_ENC_MEMORY_HEAP_SYSMEM_CACHED;
        }
        st = nv.nvEncCreateBitstreamBuffer(session, &cb);
        if (st != NV_ENC_SUCCESS)
        {
            sprintf_s(out, cap, "nvEncCreateBitstreamBuffer -> %s", NvStatusStr(st));
            rc = -12;
            goto done;
        }
        bitstream = cb.bitstreamBuffer;
        Log("bitstream buffer size=%u handle=%p", cb.size, bitstream);
    }

    sprintf_s(path, sizeof(path), "%sVRLive_test.%s", g_dir, usedHevc ? "h265" : "h264");
    if (fopen_s(&f, path, "wb") != 0 || !f)
    {
        sprintf_s(out, cap, "cannot open %s", path);
        rc = -13;
        goto done;
    }

    px = (unsigned char*)malloc((size_t)w * h * 4);
    if (!px)
    {
        sprintf_s(out, cap, "malloc %d bytes failed", w * h * 4);
        rc = -14;
        goto done;
    }

    {
        LARGE_INTEGER freq, t0, t1;
        QueryPerformanceFrequency(&freq);
        QueryPerformanceCounter(&t0);

        long long totalBytes = 0;
        int encoded = 0;
        LARGE_INTEGER fq; QueryPerformanceFrequency(&fq);
        double tFill = 0, tUpload = 0, tEncode = 0, tLock = 0;
        #define NOW() _qi()
        LARGE_INTEGER _a, _b;

        for (int i = 0; i < frames; i++)
        {
            QueryPerformanceCounter(&_a);
            FillTestPattern(px, w, h, i);
            QueryPerformanceCounter(&_b);
            tFill += (_b.QuadPart - _a.QuadPart) * 1000.0 / fq.QuadPart;
            tUpload += 0;
            uint32_t pitch = (uint32_t)w * 4;
            if (useSysmem)
            {
                NV_ENC_LOCK_INPUT_BUFFER lib;
                ZeroMemory(&lib, sizeof(lib));
                lib.version = NV_ENC_LOCK_INPUT_BUFFER_VER;
                lib.inputBuffer = sysIn;
                NVENCSTATUS lst = nv.nvEncLockInputBuffer(session, &lib);
                if (lst != NV_ENC_SUCCESS)
                {
                    Log("lockInputBuffer frame %d -> %s", i, NvStatusStr(lst));
                    rc = -17;
                    break;
                }
                pitch = lib.pitch;
                for (int y = 0; y < h; y++)
                    memcpy((unsigned char*)lib.bufferDataPtr + (size_t)y * pitch, px + (size_t)y * w * 4, (size_t)w * 4);
                nv.nvEncUnlockInputBuffer(session, sysIn);
            }
            else
            {
                QueryPerformanceCounter(&_a);
                g_context->UpdateSubresource(tex, 0, nullptr, px, (UINT)w * 4, 0);
                QueryPerformanceCounter(&_b);
                tUpload += (_b.QuadPart - _a.QuadPart) * 1000.0 / fq.QuadPart;
            }

            NV_ENC_PIC_PARAMS pp;
            ZeroMemory(&pp, sizeof(pp));
            pp.version = NV_ENC_PIC_PARAMS_VER;
            pp.inputWidth = (uint32_t)w;
            pp.inputHeight = (uint32_t)h;
            pp.inputPitch = useSysmem ? pitch : 0;
            pp.inputBuffer = reg;
            pp.outputBitstream = bitstream;
            pp.bufferFmt = NV_ENC_BUFFER_FORMAT_ABGR;
            pp.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
            pp.frameIdx = (uint32_t)i;
            pp.inputTimeStamp = (uint64_t)(i * 1000 / 60);
            pp.inputDuration = 1000 / 60;
            if (i == 0 && GetEnvironmentVariableA("VRL_NOSPSPPS", g_envbuf, sizeof(g_envbuf)) == 0)
                pp.encodePicFlags = NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;

            QueryPerformanceCounter(&_a);
            st = nv.nvEncEncodePicture(session, &pp);
            QueryPerformanceCounter(&_b);
            tEncode += (_b.QuadPart - _a.QuadPart) * 1000.0 / fq.QuadPart;
            if (i < 3) Log("encodePicture frame %d -> %s", i, NvStatusStr(st));
            if (st != NV_ENC_SUCCESS && st != NV_ENC_ERR_NEED_MORE_INPUT)
            {
                sprintf_s(out, cap, "nvEncEncodePicture frame %d -> %s", i, NvStatusStr(st));
                rc = -15;
                break;
            }

            if (i < 2)
            {
                NV_ENC_STAT stt;
                ZeroMemory(&stt, sizeof(stt));
                stt.version = NV_ENC_STAT_VER;
                stt.outputBitStream = bitstream;
                NVENCSTATUS gs = nv.nvEncGetEncodeStats(session, &stt);
                Log("stats frame %d -> %s size=%u picType=%u picIdx=%u", i, NvStatusStr(gs),
                    stt.bitStreamSize, stt.picType, stt.picIdx);
            }

            // 把已经准备好的码流取走：轮询有限次，不阻塞（阻塞会在没输出时永久卡住）
            for (int poll = 0; poll < 200; poll++)
            {
                NV_ENC_LOCK_BITSTREAM lb;
                ZeroMemory(&lb, sizeof(lb));
                lb.version = NV_ENC_LOCK_BITSTREAM_VER;
                lb.outputBitstream = bitstream;
                lb.doNotWait = 1;

                st = nv.nvEncLockBitstream(session, &lb);
                if (st == NV_ENC_ERR_NEED_MORE_INPUT || st == NV_ENC_ERR_LOCK_BUSY)
                {
                    if (poll == 0 && i < 3) Log("  lock frame %d: %s", i, NvStatusStr(st));
                    Sleep(2);
                    continue;
                }
                if (st == NV_ENC_ERR_OUT_OF_MEMORY && poll < 20)
                {
                    // 先当成「还没准备好」重试：有些驱动不发 LOCK_BUSY 而回 OUT_OF_MEMORY
                    if (poll < 3) Log("  lock frame %d poll %d -> OUT_OF_MEMORY, retry", i, poll);
                    Sleep(1);
                    continue;
                }
                if (st != NV_ENC_SUCCESS)
                {
                    const char* last = nv.nvEncGetLastErrorString ? nv.nvEncGetLastErrorString(session) : "";
                    Log("lockBitstream frame %d poll %d -> %s(raw %d)%s%s (size %u)",
                        i, poll, NvStatusStr(st), (int)st, (last && *last) ? " : " : "", (last && *last) ? last : "",
                        (unsigned)lb.bitstreamSizeInBytes);
                    sprintf_s(out, cap, "nvEncLockBitstream frame %d -> %s", i, NvStatusStr(st));
                    rc = -16;
                    break;
                }
                if (lb.bitstreamSizeInBytes > 0)
                {
                    fwrite(lb.bitstreamBufferPtr, 1, lb.bitstreamSizeInBytes, f);
                    totalBytes += lb.bitstreamSizeInBytes;
                    encoded++;
                    if (i < 3) Log("  got %u bytes at frame %d", (unsigned)lb.bitstreamSizeInBytes, i);
                }
                nv.nvEncUnlockBitstream(session, bitstream);
                break;
            }
            if (rc != 0) break;
        }

        // 不做 EOS 冲刷：这个驱动的 nvEncLockBitstream 即使 doNotWait=1 也会在 EOS 之后
        // 永久阻塞（实测挂死）。实时编码里本来也不需要 EOS —— 停就停。

        QueryPerformanceCounter(&t1);
        double ms = (t1.QuadPart - t0.QuadPart) * 1000.0 / freq.QuadPart;
        Log("timing: fill=%.1f upload=%.1f encode=%.1f total=%.1f ms  (%d frames)",
            tFill, tUpload, tEncode, ms, encoded);

        if (rc == 0)
        {
            sprintf_s(out, cap, "%s %dx%d %dMbps  %d frames / %.1f ms = %.1f fps  %.2f MB  -> %s",
                usedHevc ? "HEVC" : "H264", w, h, mbps, encoded, ms,
                encoded * 1000.0 / (ms > 0 ? ms : 1),
                totalBytes / 1048576.0, path);
        }
    }

done:
    Log("cleanup: begin (rc=%d)", rc);
    if (px) free(px);
    if (f) { Log("cleanup: fclose"); fclose(f); }
    if (bitstream && nv.nvEncDestroyBitstreamBuffer) { Log("cleanup: destroy bitstream"); nv.nvEncDestroyBitstreamBuffer(session, bitstream); }
    if (sysIn && nv.nvEncDestroyInputBuffer) { Log("cleanup: destroy input"); nv.nvEncDestroyInputBuffer(session, sysIn); }
    else if (reg && nv.nvEncUnregisterResource) nv.nvEncUnregisterResource(session, reg);
    if (tex) { Log("cleanup: release tex"); tex->Release(); }
    if (session && nv.nvEncDestroyEncoder) { Log("cleanup: destroy encoder"); nv.nvEncDestroyEncoder(session); }
    Log("cleanup: done");
    return rc;
}

// ---------------------------------------------------------------- 实时输入通路
//
// 把 Unity 渲染出来的纹理每帧喂给住在同一进程里的 NVENC，全程不经过 CPU。
//
// 两个已知事实决定了做法：
//   1. Unity 的 RenderTexture 报 DXGI 格式 27（R8G8B8A8_TYPELESS）。typeless 只是
//      「还没定下按哪种类型解释」，位布局和 R8G8B8A8 完全一致，所以能直接复制。
//   2. NVENC 的 registerResource 要的是 typed 纹理，typeless 不接受。
//
// 于是每帧做一次 GPU 内 CopyResource：Unity 纹理 -> 我们自己建的 UNORM 纹理，
// 后者在 START 时注册给 NVENC，之后一直复用。5120x2560 一次复制约 52MB 读写，
// 按 3070 的带宽算零点几毫秒。
//
// 指针不跨进程：DLL 就在 VaM 进程里，C# 传过来的整数原样解引用就是合法指针。

struct VrlStream
{
    void*  session;
    NV_ENCODE_API_FUNCTION_LIST nv;
    NV_ENC_CONFIG cfg;
    ID3D11Texture2D* copyTex[2];
    NV_ENC_REGISTERED_PTR reg[2];
    NV_ENC_OUTPUT_PTR bitstream;
    FILE*  f;
    int    w, h, mbps, fps;
    bool   hevc;
    int    useH264;           // 1 = H.264（兼容优先），0 = HEVC（体积小）
    long long bytes;
    unsigned frames;          // 已编码帧数
    double encMs;
    double copyMs;

    // 翻转 blit 用的管线（见下方 VrlBlit 的说明）
    bool                     useBlit;
    ID3D11VertexShader*      vs;
    ID3D11PixelShader*       ps;
    ID3D11SamplerState*      samp;
    ID3D11Buffer*            cb;
    ID3D11RenderTargetView*  rtv[2];
    ID3D11RasterizerState*   rs;
    ID3D11DepthStencilState* dss;
    ID3D11BlendState*        bs;
    ID3D11ShaderResourceView* srv[2];
    ID3D11Texture2D*         srvKey[2];   // 只做指针比较，不持有引用
    int                      srvNext;

    // ---- 投递式喂帧 + 独立编码线程 ---------------------------------------
    //
    // 渲染线程只把一个纹理指针写进邮箱（纯内存写，0 次 D3D 调用）就返回。
    // 拷贝和编码都在下面这条线程上串行完成。
    //
    // 但**拷贝本身仍然碰立即上下文**，所以 C# 侧必须先自己用 Unity API 把
    // 双眼拼成一张 SBS、顺便上下翻转好，这里只剩一次 CopyResource。
    // 原生层自己的 blit 着色器已经删掉：它会改 OMSetRenderTargets / viewport /
    // shader，跟 Unity 渲染线程抢同一个上下文，几十帧内必冻结
    // （2026-11-17 15:12 与 15:26 两次实测）。
    // ---- 直挂 Unity 纹理（2026-11-17 15:40 起的唯一通路）-------------------
    //
    // 教训：只要本 DLL 的线程在这一帧里**碰一次立即上下文**（blit 也好，
    // CopyResource 也好），就会与 Unity 渲染线程撞死。实测两次冻结，码流都停在
    // 第一帧（102400 B / 45056 B），CPU 占用掉到 0 —— 是阻塞死锁，不是卡循环。
    //
    // 所以现在本 DLL 每帧只做两件纯内存的事：收指针、SetEvent。
    // 送进编码器的纹理由 C# 侧产出：Unity 的 RenderTexture 是 TYPELESS(27)，
    // NVENC 明确拒收（regprobe: TYPELESS+ABGR -> UNSUPPORTED_PARAM），而
    // `new Texture2D(w,h,RGBA32,false,true)` 是 typed 的 R8G8B8A8_UNORM(28)，
    // NVENC 直接收。C# 用 Graphics.CopyTexture 把拼好的 SBS 搬进去（GPU 内搬，
    // 走 Unity 自己的渲染线程，安全），然后把指针发过来。
    ID3D11Texture2D*      srcTex[2];      // 只有指针，**不持有引用**，绝不 Release
    // 通过 NT handle 在 g_ownDev 上打开的那份（同一块显存）。这个是我们自己
    // OpenSharedResource1 得到的，引用归我们，必须 Release。
    ID3D11Texture2D*      ownSrcTex[2];
    NV_ENC_REGISTERED_PTR regSrc[2];
    volatile LONG64       srcPtr[2];

    HANDLE        feedEvt;

    // ---- 两格流水线（2026-12-04）-----------------------------------------
    //
    // 上一版是「投递后等编完」（encDoneEvt）。能保证一帧不丢，但把 GPU 的
    // 两套引擎串起来了：主线程在 Update 里等编码，等的时候本帧的渲染命令
    // 还没提交，3D 引擎空转。实测 8K 存文件 enc 35.3 ms / 18.0 fps，帧时间
    // 55.5 ms —— 那 35 ms 里 GPU 的 3D 部分完全闲着（用户看到「3D 占用连
    // 一半都跑不满」）。而编码器是独立硬件，本该和 3D 并行。
    //
    // 现在改成：**换格之前**才等这一格上一次的编码结束（FEEDW），投递
    // （FEEDS）立刻返回。两格轮转，等于深度 2 的流水线：
    //   编第 N 帧的同时，主线程已经把第 N+1 帧渲完、搬进另一格。
    // 帧时间从「编码 + 渲染」变成「max(编码, 渲染)」。
    //
    // 有序性靠队列：投递顺序 = 编码顺序，绝不能按格号排序（两格是交替用的，
    // 按格号排会把帧序搅乱，成片里画面会来回跳）。
    HANDLE        slotDone[2];        // 每格一个：这格的编码结束（自动复位）
    volatile LONG slotBusy[2];        // 这格正被编码线程读着，不能覆盖
    CRITICAL_SECTION qLock;           // 只保护下面四个字段，持锁时间是几条指令
    volatile LONG qInit;
    int           qSlot[4];           // 环形队列，容量 4（只有 2 格，够用）
    int           qHead, qTail;
    HANDLE        thread;
    volatile bool running;
    int           writeIdx;
    volatile LONG64 feedL;
    unsigned      dropped;
    unsigned      fedFrames;
    unsigned      throttled;          // 被帧率闸门挡掉的帧（渲染 44fps、只发 30fps）
    double        nextFeedSec;        // 下一帧允许进入的时刻
    LARGE_INTEGER fq, t0;
    LARGE_INTEGER tLast;      // 最后一帧编码完成时刻，用来算真实输出帧率

    // ---- 原生长度字节通道（2026-11-17 16:07 起）--------------------------
    //
    // C# 把 SBS 用 Texture2D.ReadPixels 读成 CPU 字节，走这条独立 socket 送进来，
    // 本线程 UpdateSubresource 上传到 g_ownDev 上的 copyTex，再编码。
    // 全程不碰 Unity 的设备/上下文。
    SOCKET        frameListen;
    SOCKET        frameSock;
    int           framePort;
    unsigned char* frameBuf;
    unsigned char* frameFlip;     // 行序翻转后的暂存（ReadPixels 给的是底部优先）
    int           frameBytes;     // w*h*4
    int           frameStride;    // w*4
    volatile LONG frameReady;     // 端口已就绪，C# 可以连
    unsigned      pulledFrames;   // 通过字节通道收到的帧数

    // ---- 跨设备共享纹理（2026-11-17 16:47 起）----------------------------
    //
    // 目标：NVENC 挂在自建设备 g_ownDev 上（不再拖累 Unity 的 device），
    // 但像素仍然留在显存里，一次 CPU 拷贝都不做。
    //
    // 做法：原生在 g_ownDev 上创建 MISC_SHARED 纹理，注册给 NVENC（编码侧）；
    // 同一个 handle 再用 **Unity 的设备** g_device 调 OpenSharedResource 打开一次，
    // 得到属于 Unity 设备的 ID3D11Texture2D*（同一块显存，零拷贝）。
    //
    // 交给 C# 的必须是后者那个**指针**，不是 handle：
    // Texture2D.CreateExternalTexture 在 D3D11 下直接把它当 ID3D11Texture2D*
    // 解引用，传 handle 会立刻 AV 崩溃（2026-11-17 17:00 那次主程序被杀）。
    ID3D11Texture2D*      sharedTex[2];
    HANDLE                sharedHandle[2];
    ID3D11Texture2D*      unityTex[2];     // OpenSharedResource 在 Unity 设备上开出来的
    NV_ENC_REGISTERED_PTR sharedReg[2];
    int                   sharedW, sharedH;

    // ---- 输出通道：本地文件 or HTTP 直播（2026-11-17 21:30 起）------------
    //
    // outMode = 0：写 <VaM 根>/Save/VrLive/日期_时分秒.h265，事后再看。
    // outMode = 1：起 HTTP 服务，播放器拉 http://<本机 IP>:8898/vrlive.h265。
    //
    // HTTP 走的是「裸 HEVC over HTTP」：不分片、不 Range，一条连接一直灌。
    // 播放器一断就得重连，所以新客户端接入时把 forceIdr 置起来，让编码器
    // 立刻吐一个 IDR 当起点 —— 否则要干等一个 GOP（10 秒）。
    int           outMode;
    char          outPath[MAX_PATH];
    SOCKET        httpListen;
    SOCKET        httpClient;
    HANDLE        httpThread;
    volatile bool httpRun;
    volatile LONG forceIdr;       // 下一帧强制 IDR
    volatile LONG httpKeyed;      // 0 = 还在等 IDR，先别发
    unsigned      httpBytes;      // 本次连接已发字节
    DWORD         httpTick;       // 最后一次成功发送的 GetTickCount，用来判断连接是否还活着
    int           httpKind;       // 1 = 裸 HEVC，2 = MPEG-TS
    int           httpPort;
};

static VrlStream g_st;

// ---- 实时吞吐统计（给 C# 的桌面 HUD 用）--------------------------------
//
// 为什么不复用 g_st.httpBytes：那个是「本次连接已发字节」，新播放器一接上
// 就归零（见 VrlHttpThread 里 g_st.httpBytes = 0）。HUD 每秒取一次做差分，
// 一归零就会算出个天文数字。所以另开一对累计量，跨重连不清、只在 START
// 时归零。
//
// 用 Interlocked 加而不是 +=：写文件的在编码线程、发分片的在 HTTP 线程、
// 读的在控制线程，三边不是同一个线程。
static volatile LONG64 g_totalHttpBytes;
static volatile LONG64 g_totalFileBytes;

static DWORD WINAPI VrlEncThread(LPVOID);
static void VrlHttpStop();

// ---------------------------------------------------------------- 输出通道
//
// 一帧码流编完之后只往这里交：要么落盘，要么灌给正在拉的播放器。
//
// HTTP 这条是「裸 HEVC over HTTP」—— 不分片、不 Range、不重传，一条连接
// 从头灌到尾。播放器断了就重连，重连之后从下一个 IDR 开始，所以新客户端
// 接入时把 forceIdr 置起来，让编码器立刻吐关键帧；否则要干等一个 GOP。

// 这一坨 NAL 里有没有 IDR/CRA/BLA。HEVC 的 nal_unit_type 在首字节的 bit1..6：
//   type = (b >> 1) & 0x3F，16..21 是 BLA/IDR/CRA（都能当解码起点）。
// NVENC 每帧输出的顺序是 AUD/VPS/SPS/PPS 之后才轮到片数据，所以扫前几个 NAL。
static bool VrlHevcIsKeyframe(const unsigned char* d, unsigned n)
{
    if (!d || n < 5) return false;
    unsigned i = 0, seen = 0;
    while (i + 4 < n && seen < 8)
    {
        if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
        {
            unsigned b = d[i + 3];
            if (g_st.hevc)
            {
                unsigned t = (b >> 1) & 0x3F;
                if (t >= 16 && t <= 21) return true;
            }
            else
            {
                // H.264：nal_unit_type 在低 5 位，5 = IDR 切片
                if ((b & 0x1F) == 5) return true;
            }
            seen++;
            i += 3;
            continue;
        }
        if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 0 && d[i + 3] == 1)
        {
            unsigned b = d[i + 4];
            if (g_st.hevc)
            {
                unsigned t = (b >> 1) & 0x3F;
                if (t >= 16 && t <= 21) return true;
            }
            else
            {
                if ((b & 0x1F) == 5) return true;
            }
            seen++;
            i += 4;
            continue;
        }
        i++;
    }
    return false;
}

// ---------------------------------------------------------------- MPEG-TS / HLS
//
// 头显自带播放器只吃容器，不吃裸 HEVC（实测：能连上、能收 54MB，画面却一直
// 停在缓冲）。所以这里把码流封成 MPEG-TS，给出两条路：
//   http://ip:8898/live.m3u8   HLS 直播清单（1 秒一段，窗口 4 段）
//   http://ip:8898/live.ts     连续 TS，不分片，给直接吃 .ts 的播放器
// 分片和清单跟客户端无关：编码线程一直在切段，播放器来拿哪一段都行。

#define TS_PID_PMT   0x0FF0
#define TS_PID_VID   0x0100
#define TS_PID_AUD   0x0101   // AAC-LC（stream_type 0x0F），和视频同一个 program
// 窗口 16 段 ≈ 16 秒。原来 8 段时，播放器只要慢 8 秒再去取分片就是 404：
// 清单里列着的段已经被下一轮覆盖掉了，表现成缓冲→追赶→再缓冲的循环。
#define HLS_SEG_MAX  16
#define HLS_SEG_CAP  (32u * 1024u * 1024u)
#define HLS_SEG_SEC  1.0

typedef struct
{
    unsigned char* p;
    unsigned       cap;          // 实际容量，按需增长，不预先吃满 HLS_SEG_CAP
    unsigned       len;
    unsigned       idx;
    double         startSec;
    unsigned       frameAt;      // 这一段第一帧的全局帧号，用来算 EXTINF
} HlsSeg;

static HlsSeg        g_hls[HLS_SEG_MAX];
static int           g_hlsCur = -1;
static unsigned      g_hlsIdx = 0;
static unsigned char g_tscc = 0;                    // 视频 PID 的连续计数
static unsigned char g_psicc = 0;                   // PAT/PMT 的连续计数
static unsigned char g_atcc = 0;                    // 音频 PID 的连续计数
static uint64_t      g_tsClock = 0;                 // 90kHz PTS
static unsigned      g_tsFrames = 0;
static unsigned char g_tsbuf[24 * 1024 * 1024];
static unsigned char g_atsbuf[512 * 1024];          // 音频 PES 的临时 TS 输出
// 分片缓冲有两路写者：编码线程写视频、控制线程写音频（AUDIO 命令就在那条线程上）。
// SRWLOCK 静态初始化，不用管 Init/Delete，进程退出也不报泄漏。
static SRWLOCK       g_tsLock = SRWLOCK_INIT;       // 保护 g_hls[] 与上面这几个计数器
static SRWLOCK       g_sendLock = SRWLOCK_INIT;     // 保护 live.ts 那条 socket 的整包发送
static double        g_tsStartSec = 0.0;            // 本次直播的 PTS 零点
static int           g_tsNeedTables = 1;            // 新分片开头必须再塞一次 PAT/PMT
static int           g_audTsOn = 0;                 // 音频编码器已就绪 → PMT 挂第二条 ES

// 音频去向：0 = 同目录 .wav（存文件），1 = 编成 AAC 塞进 TS（推流）。
//
// 在 VrlAudioOpen 那一刻按 outMode 定死，之后整段录音都只看它，不再回头看
// outMode —— outMode 会在 START/STOP 之间变，而一次录音从开到关必须走同一条路：
// 写 WAV 和写 TS 用的是两套完全不同的资源（文件句柄 vs 编码器），中途换路
// 就是两边都残。这个变量就是「选本地录制走原版、选推流走新版」的那个开关。
static int           g_audSink = 0;

// ---- 音频编码器的状态（HlsReset 要清，所以放在这里；实现见下面的 AAC 段） ----
#define VRL_AAC_SAMPLES 1024                 // AAC-LC 一帧固定 1024 个采样
#define VRL_AAC_BPS     16000                // 128 kbps
static IMFTransform* g_aac = nullptr;
static int           g_aacRate = 0;
static int           g_aacCh = 0;
static int           g_aacInBytes = 0;       // 一帧 PCM 的字节数 = 1024*ch*2
static volatile LONG g_mfStarted = 0;
static uint64_t      g_audPts = 0;           // 下一帧 AAC 的 PTS（90kHz）
static int           g_audPrimed = 0;        // 已经和视频时钟对过点
static unsigned char* g_audPcm = nullptr;    // PCM 攒够 1024 采样才编
static unsigned      g_audPcmLen = 0;
static unsigned      g_audPcmCap = 0;
static unsigned      g_audDrop = 0;          // 视频还没起来时丢掉的 PCM 字节
static unsigned      g_audFrames = 0;        // 已送出的 AAC 帧数
static uint64_t      g_aacFedSamples = 0;    // 已喂给编码器的采样数（只用来造时间戳）
static int           g_audFirstErr = 0;

// 参数集缓存。HLS 要求每个分片能独立解码，但驱动只在偶尔的 IDR 前吐一次
// VPS/SPS/PPS，甚至整段都不带 —— 头显从中间段起播时拿不到分辨率信息，
// 解码器初始化不了，表现就是无限「缓冲中」。这里自己留一份，段首补上。
static unsigned char g_psVps[256]; static unsigned g_psVpsLen = 0;
static unsigned char g_psSps[256]; static unsigned g_psSpsLen = 0;
static unsigned char g_psPps[256]; static unsigned g_psPpsLen = 0;
static unsigned char g_psJoin[2 * 1024 * 1024];

// 扫一帧里的 VPS(32)/SPS(33)/PPS(34)，顺手更新缓存。返回这一帧自己带没带。
static int VrlScanParams(const unsigned char* d, unsigned n)
{
    if (!d || n < 6 || !g_st.hevc) return 1;    // H.264 走另一套，不处理
    int have = 0;
    unsigned i = 0;
    while (i + 4 < n)
    {
        if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
        {
            unsigned t = (d[i + 3] >> 1) & 0x3F;
            if (t == 32 || t == 33 || t == 34)
            {
                unsigned j = i + 3;
                while (j + 3 < n && !(d[j] == 0 && d[j + 1] == 0 && d[j + 2] == 1)) j++;
                unsigned end = (j + 3 <= n) ? j : n;
                unsigned len = end - i;
                if (len > 0 && len <= 256)
                {
                    unsigned char* dst = (t == 32) ? g_psVps : (t == 33) ? g_psSps : g_psPps;
                    unsigned* pl = (t == 32) ? &g_psVpsLen : (t == 33) ? &g_psSpsLen : &g_psPpsLen;
                    memcpy(dst, d + i, len);
                    *pl = len;
                    have = 1;
                }
                i = (end > i) ? end - 1 : i;
            }
        }
        i++;
    }
    return have;
}

static double VrlNowSec()
{
    LARGE_INTEGER t;
    QueryPerformanceCounter(&t);
    LONGLONG f = g_st.fq.QuadPart ? g_st.fq.QuadPart : 1;
    return (double)t.QuadPart / (double)f;
}

static unsigned TsCrc(const unsigned char* d, unsigned n)
{
    unsigned crc = 0xFFFFFFFFu;
    for (unsigned i = 0; i < n; i++)
    {
        crc ^= (unsigned)d[i] << 24;
        for (int k = 0; k < 8; k++)
            crc = (crc & 0x80000000u) ? ((crc << 1) ^ 0x04C11DB7u) : (crc << 1);
    }
    return crc;
}

// 打一个 188 字节的 TS 包。pcr90 非 0 时在自适应字段里带 PCR。
static unsigned TsPacket(unsigned char* out, unsigned pid, int pusi, unsigned char cc,
                         const unsigned char* p, unsigned n, int withPcr, uint64_t pcr90)
{
    out[0] = 0x47;
    out[1] = (unsigned char)((pusi ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
    out[2] = (unsigned char)(pid & 0xFF);

    unsigned payload = n > 184 ? 184 : n;
    if (withPcr && payload > 176) payload = 176;

    unsigned o = 4;
    int needAf = withPcr || (payload < 184);
    if (needAf)
    {
        // AF 长度 = 183 - payload（含 flags 与 PCR），随后用 0xFF 填满
        unsigned afLen = 183 - payload;
        out[3] = (unsigned char)(0x30 | (cc & 0x0F));
        out[o++] = (unsigned char)afLen;
        if (afLen > 0)
        {
            out[o++] = (unsigned char)(withPcr ? 0x10 : 0x00);
            if (withPcr)
            {
                uint64_t base = pcr90 & 0x1FFFFFFFFull;
                out[o++] = (unsigned char)((base >> 25) & 0xFF);
                out[o++] = (unsigned char)((base >> 17) & 0xFF);
                out[o++] = (unsigned char)((base >> 9) & 0xFF);
                out[o++] = (unsigned char)((base >> 1) & 0xFF);
                out[o++] = (unsigned char)(((base & 1) << 7) | 0x7E);
                out[o++] = 0x00;
            }
            while (o < 5 + afLen) out[o++] = 0xFF;
        }
    }
    else
    {
        out[3] = (unsigned char)(0x10 | (cc & 0x0F));
    }

    if (payload) memcpy(out + o, p, payload);
    o += payload;
    while (o < 188) out[o++] = 0xFF;
    return 188;
}

// PAT + PMT，共 2 个包。每段开头和每秒各塞一次，播放器随时能开始解。
static unsigned TsTables(unsigned char* out)
{
    unsigned char sec[64];
    unsigned char pay[64];
    unsigned o = 0;

    // PAT
    unsigned p = 0;
    sec[p++] = 0x00;                       // table_id
    sec[p++] = 0xB0; sec[p++] = 0x0D;      // section_length = 13
    sec[p++] = 0x00; sec[p++] = 0x01;      // transport_stream_id
    sec[p++] = 0xC1; sec[p++] = 0x00; sec[p++] = 0x00;
    sec[p++] = 0x00; sec[p++] = 0x01;      // program_number
    sec[p++] = (unsigned char)(0xE0 | ((TS_PID_PMT >> 8) & 0x1F));
    sec[p++] = (unsigned char)(TS_PID_PMT & 0xFF);
    unsigned crc = TsCrc(sec, p);
    sec[p++] = (unsigned char)(crc >> 24); sec[p++] = (unsigned char)(crc >> 16);
    sec[p++] = (unsigned char)(crc >> 8);  sec[p++] = (unsigned char)crc;
    {
        unsigned q = 0;
        pay[q++] = 0x00;                   // pointer_field
        memcpy(pay + q, sec, p); q += p;
        o += TsPacket(out + o, 0x0000, 1, (unsigned char)(g_psicc++ & 0x0F), pay, q, 0, 0);
    }

    // PMT
    //
    // 有音频时挂第二条 ES（AAC-LC，stream_type 0x0F），section_length 18 → 23。
    // 两条路共用这段：推送模式音频一起进流，存文件模式音频走 WAV，PMT 只有一条。
    // PMT 的 version 位跟着音频有无翻转（0 → 1），严格的播放器会重新解析 PMT；
    // 不改版本也能播，但改了更保险 —— 音频是在开流后几百毫秒才就绪的，
    // 早于它切出的分片只有一条 ES，之后才变成两条。
    p = 0;
    sec[p++] = 0x02;
    if (g_audTsOn)
    {
        sec[p++] = 0xB0; sec[p++] = 0x17;  // section_length = 23
    }
    else
    {
        sec[p++] = 0xB0; sec[p++] = 0x12;  // section_length = 18
    }
    sec[p++] = 0x00; sec[p++] = 0x01;      // program_number
    sec[p++] = (unsigned char)(0xC1 | (g_audTsOn ? 0x02 : 0x00));   // version 0/1
    sec[p++] = 0x00; sec[p++] = 0x00;
    sec[p++] = (unsigned char)(0xE0 | ((TS_PID_VID >> 8) & 0x1F));   // PCR_PID
    sec[p++] = (unsigned char)(TS_PID_VID & 0xFF);
    sec[p++] = 0xF0; sec[p++] = 0x00;      // program_info_length
    sec[p++] = g_st.hevc ? 0x24 : 0x1B;    // stream_type：0x24=HEVC，0x1B=H.264
    sec[p++] = (unsigned char)(0xE0 | ((TS_PID_VID >> 8) & 0x1F));
    sec[p++] = (unsigned char)(TS_PID_VID & 0xFF);
    sec[p++] = 0xF0; sec[p++] = 0x00;      // ES_info_length
    if (g_audTsOn)
    {
        sec[p++] = 0x0F;                   // stream_type：0x0F = ADTS AAC
        sec[p++] = (unsigned char)(0xE0 | ((TS_PID_AUD >> 8) & 0x1F));
        sec[p++] = (unsigned char)(TS_PID_AUD & 0xFF);
        sec[p++] = 0xF0; sec[p++] = 0x00;  // ES_info_length
    }
    crc = TsCrc(sec, p);
    sec[p++] = (unsigned char)(crc >> 24); sec[p++] = (unsigned char)(crc >> 16);
    sec[p++] = (unsigned char)(crc >> 8);  sec[p++] = (unsigned char)crc;
    {
        unsigned q = 0;
        pay[q++] = 0x00;
        memcpy(pay + q, sec, p); q += p;
        o += TsPacket(out + o, TS_PID_PMT, 1, (unsigned char)(g_psicc++ & 0x0F), pay, q, 0, 0);
    }
    return o;
}

// 一帧码流 -> PES -> TS 包，写进 g_tsbuf，返回字节数。
// out 是调用方给的写入位置：HlsFeed 先在里面放 PAT/PMT，本函数必须从 out
// 接着往后写。早先这里写死 g_tsbuf[0]，把刚写好的 PAT/PMT 整个覆盖掉，
// 每个分片只剩裸视频包 —— 播放器找不到 PMT，不知道 PID 0x100 是什么编码，
// 表现就是一直「缓冲中」。ffplay 能播是因为它会自己猜，头显播放器不猜。
static unsigned TsFrame(unsigned char* out, const unsigned char* nal, unsigned n, uint64_t pts90)
{
    // 一帧码流太大就整帧丢掉，绝不越界写 g_tsbuf（4MB 缓冲区，留 5% 余量）
    if (n + 14 > sizeof(g_tsbuf) - sizeof(g_tsbuf) / 20) return 0;

    unsigned char hdr[14];
    unsigned pesLen = n + 8;
    if (pesLen > 65535) pesLen = 0;        // 视频流允许 0 表示不定长
    hdr[0] = 0x00; hdr[1] = 0x00; hdr[2] = 0x01; hdr[3] = 0xE0;
    hdr[4] = (unsigned char)(pesLen >> 8);
    hdr[5] = (unsigned char)(pesLen & 0xFF);
    hdr[6] = 0x80;                          // '10' + 无附加字段
    hdr[7] = 0x80;                          // 只有 PTS
    hdr[8] = 0x05;
    hdr[9]  = (unsigned char)(0x21 | ((pts90 >> 29) & 0x0E));
    hdr[10] = (unsigned char)((pts90 >> 22) & 0xFF);
    hdr[11] = (unsigned char)(0x01 | ((pts90 >> 14) & 0xFE));
    hdr[12] = (unsigned char)((pts90 >> 7) & 0xFF);
    hdr[13] = (unsigned char)(0x01 | ((pts90 << 1) & 0xFE));

    unsigned total = 14 + n;
    unsigned off = 0, o = 0;
    int first = 1;
    while (off < total)
    {
        unsigned cap = first ? 176 : 184;   // 第一个包要给 PCR 腾位置
        unsigned chunk = total - off;
        if (chunk > cap) chunk = cap;

        unsigned char tmp[184];
        unsigned copied = 0;
        while (copied < chunk)
        {
            unsigned g = off + copied;
            if (g < 14) { tmp[copied] = hdr[g]; copied++; }
            else
            {
                unsigned k = chunk - copied;
                memcpy(tmp + copied, nal + (g - 14), k);
                copied += k;
            }
        }
        o += TsPacket(out + o, TS_PID_VID, first, (unsigned char)(g_tscc++ & 0x0F),
                      tmp, chunk, first, pts90);
        off += chunk;
        first = 0;
    }
    return o;
}

static void HlsReset()
{
    g_hlsCur = -1;
    g_hlsIdx = 0;
    g_tsClock = 0;
    g_tsFrames = 0;
    g_tscc = 0;
    g_psicc = 0;
    g_atcc = 0;
    g_tsNeedTables = 1;
    g_tsStartSec = 0.0;
    g_psVpsLen = g_psSpsLen = g_psPpsLen = 0;
    // 音频时间轴跟着重来：新一次开流视频时钟从 0 起，旧的 PTS 不能留
    g_audPts = 0;
    g_audPrimed = 0;
    g_audPcmLen = 0;
    g_audDrop = 0;
    for (int i = 0; i < HLS_SEG_MAX; i++)
    {
        g_hls[i].len = 0;
        g_hls[i].idx = 0;
        g_hls[i].startSec = 0.0;
    }
}

static void HlsRotate(double now)
{
    g_hlsCur = (g_hlsCur + 1) % HLS_SEG_MAX;
    HlsSeg* s = &g_hls[g_hlsCur];
    // 这里**不**预先 malloc 满 HLS_SEG_CAP：16 段 × 32MB = 512MB 常驻，
    // 而静止画面一段实测只有 200~300KB。容量留着复用，由 HlsAppend 按需长。
    s->len = 0;
    s->idx = ++g_hlsIdx;
    s->startSec = now;
    s->frameAt = g_tsFrames;     // PTS 现在按帧号算，EXTINF 也得按帧号算
    g_tsNeedTables = 1;      // 每个分片开头都带 PAT/PMT，从任意段起播都能解
}

static void HlsAppend(const unsigned char* d, unsigned n)
{
    if (g_hlsCur < 0) return;
    HlsSeg* s = &g_hls[g_hlsCur];
    if (s->len + n > HLS_SEG_CAP) return;   // 段写满就丢，绝不让它越界

    if (s->len + n > s->cap)
    {
        unsigned need = s->cap ? s->cap : (1u << 20);   // 从 1MB 起步，翻倍长
        while (need < s->len + n) need <<= 1;
        if (need > HLS_SEG_CAP) need = HLS_SEG_CAP;
        unsigned char* np = (unsigned char*)realloc(s->p, need);
        if (!np) return;            // 长不动就丢这一帧，下一帧接着试
        s->p = np;
        s->cap = need;
    }
    memcpy(s->p + s->len, d, n);
    s->len += n;
}

// live.ts 那条常连接：发一坨 TS 出去
//
// 两条线程都会调它（视频帧、AAC 帧）。188 字节的包必须整包成串发出去，
// 交叉写会让播放器收到半包交错的数据 —— 所以这里整段持锁，不只锁计数。
static void VrlLiveTsSend(const unsigned char* d, unsigned n, int key)
{
    if (g_st.httpKind != 2) return;
    SOCKET c = g_st.httpClient;
    if (c == INVALID_SOCKET) return;
    if (!g_st.httpKeyed)
    {
        if (!key) return;
        InterlockedExchange(&g_st.httpKeyed, 1);
    }
    AcquireSRWLockExclusive(&g_sendLock);
    int sent = 0;
    while (sent < (int)n)
    {
        int r = send(c, (const char*)d + sent, (int)n - sent, 0);
        if (r <= 0)
        {
            Log("TS client gone (send=%d wsa=%d), sent %u bytes",
                r, WSAGetLastError(), g_st.httpBytes);
            closesocket(c);
            g_st.httpClient = INVALID_SOCKET;
            InterlockedExchange(&g_st.httpKeyed, 0);
            ReleaseSRWLockExclusive(&g_sendLock);
            return;
        }
        sent += r;
    }
    g_st.httpBytes += n;
    InterlockedAdd64(&g_totalHttpBytes, (LONG64)n);
    g_st.httpTick = GetTickCount();
    ReleaseSRWLockExclusive(&g_sendLock);
}

// 一帧进来：封 TS、切段、顺手喂 live.ts
//
// 整段在 g_tsLock 里做：音频线程（AUDIO 命令所在的控制线程）会同时往同一个
// 分片里追加音频 PES。发送放到锁外，否则一次阻塞的 send 会把编码线程钉住。
static void HlsFeed(const unsigned char* nal, unsigned n, int key)
{
    double now = VrlNowSec();

    AcquireSRWLockExclusive(&g_tsLock);

    if (g_hlsCur < 0) HlsRotate(now);

    // 段满 1 秒就要切。GOP 是 120 帧，等自然 IDR 会有 2~4 秒一段，
    // 延迟太高，所以过点就直接跟编码器要一个 IDR，下一帧就切段。
    //
    // 另外还要按字节切：100Mbps 下 1 秒就是 12.5MB，而段缓冲只有 16MB，
    // 一个带大 IDR 的段很容易顶到上限 —— HlsAppend 在写不下时是直接丢帧的，
    // 一丢 GOP 就断，播放器拿到的是残段。所以剩不到 1/4 就提前要 IDR 切段。
    double segAge = now - g_hls[g_hlsCur].startSec;
    unsigned segLen = g_hls[g_hlsCur].len;
    int segNearlyFull = (segLen + n > HLS_SEG_CAP - HLS_SEG_CAP / 4);

    if (!key && (segAge >= HLS_SEG_SEC || segNearlyFull))
        InterlockedExchange(&g_st.forceIdr, 1);

    if (key && segLen > 0 && (segAge >= HLS_SEG_SEC || segNearlyFull))
        HlsRotate(now);

    // 先看这一帧自己带没带参数集，再判是不是分片第一帧（HlsRotate 会置这个位）。
    int frameHasPs = VrlScanParams(nal, n);
    int segStart = g_tsNeedTables;

    const unsigned char* feedP = nal;
    unsigned feedN = n;

    // 段首帧没参数集就补一份，否则播放器从这一段起播时不知道分辨率。
    if (!frameHasPs && segStart)
    {
        unsigned psLen = g_psVpsLen + g_psSpsLen + g_psPpsLen;
        if (psLen > 0 && psLen + n < sizeof(g_psJoin))
        {
            unsigned k = 0;
            memcpy(g_psJoin + k, g_psVps, g_psVpsLen); k += g_psVpsLen;
            memcpy(g_psJoin + k, g_psSps, g_psSpsLen); k += g_psSpsLen;
            memcpy(g_psJoin + k, g_psPps, g_psPpsLen); k += g_psPpsLen;
            memcpy(g_psJoin + k, nal, n);
            feedP = g_psJoin;
            feedN = k + n;
        }
    }

    unsigned o = 0;
    if (g_tsNeedTables || g_tsFrames < 2 || (g_tsFrames % 30) == 0)
    {
        o += TsTables(g_tsbuf + o);
        g_tsNeedTables = 0;
    }

    // PTS 按帧计数匀速递增，和 SPS 里声明的帧率严格一致。
    //
    // 早先用墙钟算，渲染抖动直接进到 PTS 里：实测段内间隔在 39.7~55.2ms
    // 之间乱跳（平均 20fps），而 SPS 写死 60fps。软件解码器只看 PTS 所以
    // ffplay 能播，但头显的硬件解码器按 SPS 排时间轴，两边越走越偏，
    // 缓冲永远填不满。匀速之后播放器拿到的时间轴是稳定的。
    {
        int fr = g_st.fps > 0 ? g_st.fps : 30;
        g_tsClock = 9000 + (uint64_t)g_tsFrames * (uint64_t)(90000 / fr);
    }

    o += TsFrame(g_tsbuf + o, feedP, feedN, g_tsClock);
    g_tsFrames++;

    HlsAppend(g_tsbuf, o);
    ReleaseSRWLockExclusive(&g_tsLock);

    VrlLiveTsSend(g_tsbuf, o, key);
}

// ---------------------------------------------------------------- TS 里的音频
//
// 视频那边是 NVENC 给的现成 HEVC，这边什么都没有：Unity 只给 PCM s16le，
// 要进 TS 必须先编成 AAC-LC。用 Windows 自带的编码器（Media Foundation 的
// AAC MFT），不引第三方库、不碰许可证。
//
// 为什么不是 PCM 直塞 TS：标准 TS 里 LPCM 走 stream_type 0x83，但 ffmpeg 自己
// 写出来都是 0x06 private，播放器支持面窄。AAC-LC（0x0F，ADTS）是这条路上
// 唯一「谁都放」的选择。128 kbps 相对 100 Mbps 的视频是零头。
//
// 时间轴：视频 PTS 是帧号 × 90000/fps（见 HlsFeed），音频 PTS 只能按采样数走，
// 两个时钟不同源。所以每一帧都拿视频时钟当基准做慢速校正，见 VrlAudNextPts。

static unsigned TsAudioPes(unsigned char* out, const unsigned char* d, unsigned n, uint64_t pts90)
{
    if (n + 14 > sizeof(g_atsbuf) - sizeof(g_atsbuf) / 8) return 0;

    unsigned char hdr[14];
    unsigned pesLen = n + 8;
    if (pesLen > 65535) pesLen = 0;        // 不定长，和视频那条一个写法
    hdr[0] = 0x00; hdr[1] = 0x00; hdr[2] = 0x01; hdr[3] = 0xC0;   // audio stream
    hdr[4] = (unsigned char)(pesLen >> 8);
    hdr[5] = (unsigned char)(pesLen & 0xFF);
    hdr[6] = 0x80;                          // '10' + 无附加字段
    hdr[7] = 0x80;                          // 只有 PTS（音频不需要 DTS）
    hdr[8] = 0x05;
    hdr[9]  = (unsigned char)(0x21 | ((pts90 >> 29) & 0x0E));
    hdr[10] = (unsigned char)((pts90 >> 22) & 0xFF);
    hdr[11] = (unsigned char)(0x01 | ((pts90 >> 14) & 0xFE));
    hdr[12] = (unsigned char)((pts90 >> 7) & 0xFF);
    hdr[13] = (unsigned char)(0x01 | ((pts90 << 1) & 0xFE));

    unsigned total = 14 + n;
    unsigned off = 0, o = 0;
    int first = 1;
    while (off < total)
    {
        unsigned chunk = total - off;
        if (chunk > 184) chunk = 184;

        unsigned char tmp[184];
        unsigned copied = 0;
        while (copied < chunk)
        {
            unsigned g = off + copied;
            if (g < 14) { tmp[copied] = hdr[g]; copied++; }
            else
            {
                unsigned k = chunk - copied;
                memcpy(tmp + copied, d + (g - 14), k);
                copied += k;
            }
        }
        o += TsPacket(out + o, TS_PID_AUD, first, (unsigned char)(g_atcc++ & 0x0F),
                      tmp, chunk, 0, 0);
        off += chunk;
        first = 0;
    }
    return o;
}

// MS AAC Encoder MFT 的 CLSID。系统自带（Win7 起），不用装任何东西。
static const GUID CLSID_VrlAacMft =
    { 0x93AF0C51, 0x2275, 0x45d2, { 0xA3, 0x5B, 0xF2, 0xBA, 0x21, 0xCA, 0xED, 0x00 } };

static void VrlAacDestroy()
{
    if (g_aac)
    {
        g_aac->Release();
        g_aac = nullptr;
    }
    g_aacRate = g_aacCh = g_aacInBytes = 0;
    g_audPrimed = 0;
    g_audPcmLen = 0;
    g_audTsOn = 0;
}

// 一帧 AAC 的 PTS：以视频时钟为准做慢速校正。
//
// 相差 44ms 以内不动 —— 音频回调的抖动本来就在这个量级，动了反而把抖动当漂移。
// 超出就按 1/8 靠拢：每块 21.3ms，三四块追平，听感上只是一次极小的重采样，
// 而不是「咔」一声的跳变。漂移的根源是采样时钟和帧率计时器不同源（0.01% 就是
// 0.36 s/小时），不可能靠一次对齐解决，只能持续跟。
static uint64_t VrlAudNextPts()
{
    if (!g_audPrimed)
    {
        if (g_tsClock == 0) return 0;         // 视频第一帧还没来
        g_audPts = g_tsClock;
        g_audPrimed = 1;
    }
    int64_t err = (int64_t)g_tsClock - (int64_t)g_audPts;
    if (err > 4000 || err < -4000)
        g_audPts = (uint64_t)((int64_t)g_audPts + err / 8);

    uint64_t pts = g_audPts;
    g_audPts += (uint64_t)((uint64_t)VRL_AAC_SAMPLES * 90000ull / (uint64_t)g_aacRate);
    return pts;
}

// 一帧 ADTS -> PES -> TS，直接追加进当前分片（调用方不持锁，这里自己拿）
static void VrlTsPushAdts(const unsigned char* d, unsigned n)
{
    if (g_hlsCur < 0) return;                 // 还没开段，丢掉

    unsigned o = 0;
    AcquireSRWLockExclusive(&g_tsLock);
    // 视频线程可能在这几微秒里切了段，锁内再看一次
    if (g_hlsCur >= 0)
    {
        // 分片头必须先是 PAT/PMT：音频有可能抢在视频那一帧之前落到新段里，
        // 那样分片会以一条 PES 开头，严格的播放器会找不到 PMT。谁先到谁写。
        if (g_tsNeedTables)
        {
            o += TsTables(g_atsbuf + o);
            g_tsNeedTables = 0;
        }
        uint64_t pts = VrlAudNextPts();
        if (pts) o += TsAudioPes(g_atsbuf + o, d, n, pts);
        if (o) HlsAppend(g_atsbuf, o);
    }
    ReleaseSRWLockExclusive(&g_tsLock);

    if (o) VrlLiveTsSend(g_atsbuf, o, 0);
}

static int VrlAacEncodeBlock(const unsigned char* pcm)
{
    IMFSample* inS = nullptr;
    IMFMediaBuffer* inB = nullptr;
    if (FAILED(MFCreateSample(&inS)) || FAILED(MFCreateMemoryBuffer((DWORD)g_aacInBytes, &inB)))
    {
        if (inS) inS->Release();
        return -1;
    }
    BYTE* p = nullptr;
    inB->Lock(&p, nullptr, nullptr);
    memcpy(p, pcm, (size_t)g_aacInBytes);
    inB->Unlock();
    inB->SetCurrentLength((DWORD)g_aacInBytes);
    inS->AddBuffer(inB);
    inB->Release();

    // 这个 MFT 强制要求样本带时间戳，不带就 ProcessInput 直接回
    // MF_E_NO_SAMPLE_TIMESTAMP (0xC00D36C8) —— 一句话都没有的声音消失。
    // 时间值本身不参与编码（PES 里的 PTS 是另一套，见 VrlAudNextPts），
    // 只要单调递增：按已喂进去的采样数换算成 100ns 即可。
    inS->SetSampleTime((LONGLONG)(g_aacFedSamples * 10000000ull / (uint64_t)g_aacRate));
    inS->SetSampleDuration((LONGLONG)(VRL_AAC_SAMPLES * 10000000ull / (uint64_t)g_aacRate));
    g_aacFedSamples += VRL_AAC_SAMPLES;

    HRESULT hr = g_aac->ProcessInput(0, inS, 0);
    inS->Release();
    if (FAILED(hr))
    {
        if (!g_audFirstErr)
        {
            g_audFirstErr = 1;
            Log("aac ProcessInput 0x%08X", (unsigned)hr);
        }
        return -2;
    }

    for (;;)
    {
        MFT_OUTPUT_DATA_BUFFER ob;
        ZeroMemory(&ob, sizeof(ob));
        IMFMediaBuffer* outB = nullptr;
        if (FAILED(MFCreateMemoryBuffer(16384, &outB))) return -3;
        if (FAILED(MFCreateSample(&ob.pSample)))
        {
            outB->Release();
            return -3;
        }
        ob.pSample->AddBuffer(outB);
        outB->Release();

        DWORD status = 0;
        hr = g_aac->ProcessOutput(0, 1, &ob, &status);
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
        {
            ob.pSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            break;                             // 吃满了，等下一块
        }
        if (FAILED(hr))
        {
            ob.pSample->Release();
            if (ob.pEvents) ob.pEvents->Release();
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE) continue;   // 让它再试一次
            if (!g_audFirstErr)
            {
                g_audFirstErr = 1;
                Log("aac ProcessOutput 0x%08X", (unsigned)hr);
            }
            return -4;
        }

        IMFMediaBuffer* buf = nullptr;
        if (SUCCEEDED(ob.pSample->ConvertToContiguousBuffer(&buf)) && buf)
        {
            BYTE* q = nullptr;
            DWORD clen = 0;
            if (SUCCEEDED(buf->Lock(&q, nullptr, &clen)) && q && clen)
            {
                VrlTsPushAdts(q, (unsigned)clen);
                buf->Unlock();
            }
            buf->Release();
        }
        ob.pSample->Release();
        if (ob.pEvents) ob.pEvents->Release();
        g_audFrames++;
    }
    return 0;
}

static int VrlAacCreate(int rate, int ch, char* out, int cap)
{
    if (g_aac) VrlAacDestroy();

    if (InterlockedCompareExchange(&g_mfStarted, 1, 0) == 0)
    {
        HRESULT hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
        if (FAILED(hr))
        {
            InterlockedExchange(&g_mfStarted, 0);
            sprintf_s(out, cap, "MFStartup 失败 0x%08X", (unsigned)hr);
            return -1;
        }
    }
    // 控制线程可能还没初始化过 COM。已经初始化过会返回 S_FALSE，不算错。
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);

    IMFTransform* mft = nullptr;
    HRESULT hr = CoCreateInstance(CLSID_VrlAacMft, nullptr, CLSCTX_INPROC_SERVER,
                                  IID_IMFTransform, (void**)&mft);
    if (FAILED(hr) || !mft)
    {
        sprintf_s(out, cap, "AAC 编码器不可用 0x%08X", (unsigned)hr);
        return -1;
    }

    IMFMediaType* ot = nullptr;
    IMFMediaType* it = nullptr;
    MFCreateMediaType(&ot);
    ot->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
    ot->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC);
    ot->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
    ot->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, (UINT32)rate);
    ot->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, (UINT32)ch);
    ot->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, VRL_AAC_BPS);
    ot->SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 1);                  // 1 = ADTS，正好是 0x0F
    ot->SetUINT32(MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29);   // AAC-LC L2
    hr = mft->SetOutputType(0, ot, 0);
    ot->Release();
    if (FAILED(hr))
    {
        mft->Release();
        sprintf_s(out, cap, "AAC 输出类型被拒 0x%08X（%dHz %dch）", (unsigned)hr, rate, ch);
        return -1;
    }

    MFCreateMediaType(&it);
    it->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
    it->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM);
    it->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
    it->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, (UINT32)rate);
    it->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, (UINT32)ch);
    it->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, (UINT32)(ch * 2));
    it->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (UINT32)(rate * ch * 2));
    it->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, 1);
    hr = mft->SetInputType(0, it, 0);
    it->Release();
    if (FAILED(hr))
    {
        mft->Release();
        sprintf_s(out, cap, "AAC 输入类型被拒 0x%08X（%dHz %dch）", (unsigned)hr, rate, ch);
        return -1;
    }

    mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
    mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

    g_aac = mft;
    g_aacRate = rate;
    g_aacCh = ch;
    g_aacInBytes = VRL_AAC_SAMPLES * ch * 2;
    g_audPts = 0;
    g_audPrimed = 0;
    g_audPcmLen = 0;
    g_audDrop = 0;
    g_audFrames = 0;
    g_aacFedSamples = 0;
    g_audFirstErr = 0;

    if (g_audPcmCap < (unsigned)(g_aacInBytes * 32))
    {
        unsigned char* np = (unsigned char*)realloc(g_audPcm, (size_t)g_aacInBytes * 32);
        if (np)
        {
            g_audPcm = np;
            g_audPcmCap = (unsigned)g_aacInBytes * 32;
        }
    }
    if (!g_audPcm)
    {
        mft->Release();
        g_aac = nullptr;
        sprintf_s(out, cap, "PCM 缓冲分配失败");
        return -1;
    }

    g_audTsOn = 1;
    // 音频是在开流之后才起来的，当前这个分片的 PMT 里还没有这条 ES。
    // 让下一帧重写一次 PAT/PMT（version 已翻到 1），播放器不用等下个分片
    // 才知道有音轨 —— 否则「开头几秒没声音」会被当成毛病。
    AcquireSRWLockExclusive(&g_tsLock);
    g_tsNeedTables = 1;
    ReleaseSRWLockExclusive(&g_tsLock);
    Log("audio open (ts) %dHz %dch aac-lc %dk -> pid 0x%03X", rate, ch, VRL_AAC_BPS * 8 / 1000, TS_PID_AUD);
    sprintf_s(out, cap, "aac %dHz %dch %dk pid 0x%03X", rate, ch, VRL_AAC_BPS * 8 / 1000, TS_PID_AUD);
    return 0;
}

// PCM 进来：攒够 1024 采样编一帧。攒的缓冲最多 32 帧（约 0.7 秒），
// 再多说明编码线程被卡住了，丢最老的 —— 宁可少一段声音，不要越积越久。
static int VrlTsAudioWrite(const unsigned char* d, int n)
{
    if (!g_aac || n <= 0) return -1;

    if (g_tsClock == 0)
    {
        g_audDrop += (unsigned)n;             // 视频还没出第一帧，先不铺时间轴
        return 0;
    }

    if (g_audPcmLen + (unsigned)n > g_audPcmCap)
    {
        unsigned keep = g_aacInBytes * 4;
        if (g_audPcmLen > keep)
        {
            memmove(g_audPcm, g_audPcm + (g_audPcmLen - keep), keep);
            g_audPcmLen = keep;
        }
        if (g_audPcmLen + (unsigned)n > g_audPcmCap) return 0;   // 还是放不下，丢这次
    }
    memcpy(g_audPcm + g_audPcmLen, d, (size_t)n);
    g_audPcmLen += (unsigned)n;

    int rc = 0;
    while (g_audPcmLen >= (unsigned)g_aacInBytes)
    {
        rc = VrlAacEncodeBlock(g_audPcm);
        memmove(g_audPcm, g_audPcm + g_aacInBytes, g_audPcmLen - g_aacInBytes);
        g_audPcmLen -= g_aacInBytes;
        if (rc != 0)
        {
            if (!g_audFirstErr)
            {
                g_audFirstErr = 1;
                Log("aac encode rc=%d（后续同类错误不再打印）", rc);
            }
            break;
        }
    }
    return 0;
}

static HlsSeg* HlsFind(unsigned idx)
{
    for (int i = 0; i < HLS_SEG_MAX; i++)
        if (g_hls[i].p && g_hls[i].idx == idx && g_hls[i].len > 0)
            return &g_hls[i];
    return nullptr;
}

static int HlsPlaylist(char* dst, int cap)
{
    // 正在写的那一段绝对不能列进清单：播放器会把「还没写完的分片」当成完整
    // 片段去解，解出半截就报错、然后不停重下，表现就是一直在缓冲。
    unsigned curIdx = (g_hlsCur >= 0) ? g_hls[g_hlsCur].idx : 0;

    unsigned first = 0, last = 0;
    for (int i = 0; i < HLS_SEG_MAX; i++)
    {
        if (!g_hls[i].p || g_hls[i].len == 0) continue;
        if (g_hls[i].idx == curIdx) continue;          // 跳过在写的
        if (first == 0 || g_hls[i].idx < first) first = g_hls[i].idx;
        if (g_hls[i].idx > last) last = g_hls[i].idx;
    }

    int fr = g_st.fps > 0 ? g_st.fps : 30;

    // 段时长按帧号算，跟 PTS 用同一把尺子。先扫一遍拿最大值：
    // EXT-X-TARGETDURATION 必须 >= 最大段长向上取整，写成固定 2 的话，
    // 一旦某段被拉长（等 IDR 的时候）清单就是非法的，严格的播放器直接拒绝。
    double maxDur = HLS_SEG_SEC;
    for (unsigned k = first; first != 0 && k <= last; k++)
    {
        HlsSeg* s = HlsFind(k);
        if (!s) continue;
        unsigned endF;
        if (k < last)
        {
            HlsSeg* nx = HlsFind(k + 1);
            if (!nx) continue;
            endF = nx->frameAt;
        }
        else
        {
            endF = curIdx ? g_hls[g_hlsCur].frameAt : g_tsFrames;
        }
        double dur = (endF > s->frameAt) ? (double)(endF - s->frameAt) / fr : HLS_SEG_SEC;
        if (dur > maxDur) maxDur = dur;
    }
    unsigned td = (unsigned)(maxDur + 0.999);
    if (td < 1) td = 1;

    int n = sprintf_s(dst, cap,
        "#EXTM3U\r\n#EXT-X-VERSION:3\r\n#EXT-X-TARGETDURATION:%u\r\n", td);
    if (first == 0) return n;                            // 还没有完整分片，先给个空清单

    n += sprintf_s(dst + n, cap - n,
        "#EXT-X-MEDIA-SEQUENCE:%u\r\n#EXT-X-INDEPENDENT-SEGMENTS\r\n", first);

    for (unsigned k = first; k <= last && n < cap - 128; k++)
    {
        HlsSeg* s = HlsFind(k);
        if (!s) continue;
        unsigned endF;
        if (k < last)
        {
            HlsSeg* nx = HlsFind(k + 1);
            if (!nx) continue;
            endF = nx->frameAt;
        }
        else
        {
            endF = curIdx ? g_hls[g_hlsCur].frameAt : g_tsFrames;
        }
        double dur = (endF > s->frameAt) ? (double)(endF - s->frameAt) / fr : HLS_SEG_SEC;
        if (dur < 0.2) dur = HLS_SEG_SEC;
        n += sprintf_s(dst + n, cap - n, "#EXTINF:%.3f,\r\nseg%u.ts\r\n", dur, k);
    }
    return n;
}

static void VrlOutWrite(const void* data, unsigned size)
{
    if (size == 0) return;

    if (g_st.outMode == 1)
    {
        const unsigned char* d = (const unsigned char*)data;
        int key = VrlHevcIsKeyframe(d, size) ? 1 : 0;

        // HLS 分片一直在产，跟有没有客户端无关：播放器什么时候来拿都行。
        HlsFeed(d, size, key);

        SOCKET c = g_st.httpClient;
        if (c == INVALID_SOCKET) return;
        if (g_st.httpKind == 2) return;   // live.ts 已经由 HlsFeed 发掉了

        // 裸 HEVC 那条：播放器必须从关键帧开始解码，不是关键帧就不发。
        if (!g_st.httpKeyed)
        {
            if (!key) return;
            InterlockedExchange(&g_st.httpKeyed, 1);
            Log("HTTP: first keyframe %u bytes, feeding", size);
        }

        int sent = 0;
        while (sent < (int)size)
        {
            int n = send(c, (const char*)data + sent, (int)size - sent, 0);
            if (n <= 0)
            {
                // 播放器跟不上或者已经走了。踢掉，等它重连 —— 绝不能在这里
                // 重试等待，编码线程一停整条链路就跟着停。
                Log("HTTP client gone (send=%d wsa=%d), sent %u bytes",
                    n, WSAGetLastError(), g_st.httpBytes);
                closesocket(c);
                g_st.httpClient = INVALID_SOCKET;
                InterlockedExchange(&g_st.httpKeyed, 0);
                return;
            }
            sent += n;
        }
        g_st.httpBytes += size;
        InterlockedAdd64(&g_totalHttpBytes, (LONG64)size);
        g_st.httpTick = GetTickCount();
        return;
    }

    if (g_st.f)
    {
        fwrite(data, 1, size, g_st.f);
        InterlockedAdd64(&g_totalFileBytes, (LONG64)size);
    }
}

// 阻塞 socket 的 send 也不保证一次把 n 字节都塞进去，尤其是十几 MB 的分片。
// 少发了客户端就一直等 Content-Length 剩下的字节，表现同样是「缓冲中」。
static bool VrlSendAll(SOCKET c, const void* d, int n)
{
    const char* p = (const char*)d;
    while (n > 0)
    {
        int r = send(c, p, n, 0);
        if (r <= 0) return false;
        p += r;
        n -= r;
    }
    return true;
}

static DWORD WINAPI VrlHttpThread(LPVOID)
{
    while (g_st.httpRun)
    {
        fd_set rd;
        FD_ZERO(&rd);
        FD_SET(g_st.httpListen, &rd);
        timeval tv;
        tv.tv_sec = 0;
        tv.tv_usec = 200000;
        int s = select(0, &rd, nullptr, nullptr, &tv);
        if (!g_st.httpRun) break;
        if (s <= 0) continue;

        SOCKET c = accept(g_st.httpListen, nullptr, nullptr);
        if (c == INVALID_SOCKET) continue;

        // 只读一次请求头，够判断是不是 GET 就行（这里只提供一种资源）。
        char req[1024];
        int got = recv(c, req, sizeof(req) - 1, 0);
        if (got <= 0) { closesocket(c); continue; }
        req[got] = '\0';

        if (strncmp(req, "GET ", 4) != 0)
        {
            const char* nf =
                "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            send(c, nf, (int)strlen(nf), 0);
            closesocket(c);
            continue;
        }

        // ---- 路由 ----------------------------------------------------
        //   /live.m3u8      HLS 清单（头显自带播放器基本都吃这个）
        //   /seg<N>.ts      单个分片
        //   /live.ts        连续 MPEG-TS
        //   其它            裸 HEVC（mpv / ffplay 用）
        char path[160] = {0};
        sscanf_s(req, "%*s %159s", path, (unsigned)sizeof(path));
        // 每来一个请求记一行：头显到底在拉什么、拉得到拉不到，全靠这行判断。
        Log("HTTP GET %s", path);

        if (strstr(path, ".m3u8"))
        {
            char pl[4096];
            int pn = HlsPlaylist(pl, sizeof(pl));
            char hh[256];
            int hn = sprintf_s(hh, sizeof(hh),
                "HTTP/1.1 200 OK\r\n"
                "Content-Type: application/vnd.apple.mpegurl\r\n"
                "Cache-Control: no-store\r\n"
                "Content-Length: %d\r\n"
                "Connection: close\r\n"
                "Access-Control-Allow-Origin: *\r\n\r\n", pn);
            send(c, hh, hn, 0);
            VrlSendAll(c, pl, pn);
            closesocket(c);
            continue;
        }

        if (strstr(path, "seg") && strstr(path, ".ts"))
        {
            const char* sp = strstr(path, "seg");
            unsigned want = (unsigned)atoi(sp + 3);
            HlsSeg* sg = HlsFind(want);
            if (!sg)
            {
                Log("HTTP 404 seg%u (cur=%u, live window older)", want, g_hlsIdx);
                const char* nf =
                    "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                send(c, nf, (int)strlen(nf), 0);
                closesocket(c);
                continue;
            }
            char hh[256];
            int hn = sprintf_s(hh, sizeof(hh),
                "HTTP/1.1 200 OK\r\n"
                "Content-Type: video/mp2t\r\n"
                "Cache-Control: no-store\r\n"
                "Content-Length: %u\r\n"
                "Connection: close\r\n"
                "Access-Control-Allow-Origin: *\r\n\r\n", sg->len);
            DWORD sndTo2 = 8000;
            setsockopt(c, SOL_SOCKET, SO_SNDTIMEO, (const char*)&sndTo2, sizeof(sndTo2));
            send(c, hh, hn, 0);

            // 记录这一段的实际传输耗时。头显那边「缓冲一阵快进一阵」时，
            // 直接看这行就知道无线带宽到底够不够：段时长 1 秒，传输必须
            // 明显小于 1 秒才有缓冲余量。括号里是折算出的 Mbps。
            DWORD t0 = GetTickCount();
            bool sndOk = VrlSendAll(c, sg->p, (int)sg->len);
            DWORD dt = GetTickCount() - t0;
            if (dt == 0) dt = 1;
            Log("HTTP seg%u %uKB %lums %.0fMbps%s", want, sg->len / 1024, dt,
                (double)sg->len * 8.0 / (double)dt / 1000.0, sndOk ? "" : " (send failed)");
            g_st.httpBytes += sg->len;
            InterlockedAdd64(&g_totalHttpBytes, (LONG64)sg->len);
            g_st.httpTick = GetTickCount();

            closesocket(c);
            continue;
        }

        // 裸流是 catch-all：凡是没匹配上的路径都会被当成「要一路 HEVC」，
        // 挂上去就白占一路带宽（浏览器、系统探活、误敲地址都会命中）。
        // 明确是误访问的直接 404，不占带宽。
        if (strstr(path, "/api/") || strstr(path, "index.") ||
            strstr(path, "favicon") || strstr(path, "robots"))
        {
            const char* nf =
                "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            send(c, nf, (int)strlen(nf), 0);
            closesocket(c);
            Log("HTTP 404 %s (not a stream path)", path);
            continue;
        }

        int kind = (strstr(path, ".ts") != nullptr) ? 2 : 1;

        // 同时只服务一个播放器。
        //
        // 播放器（安卓 ExoPlayer / 头显自带播放器）经常会先开一条连接探路、
        // 再开第二条去拉流。所以规则分两种：
        //   老连接**已经在收流**（发过字节且 3 秒内还活着）-> 回 503 拒新的，
        //       免得两条互相顶，谁也等不到关键帧；
        //   老连接只是连上了还没收到任何数据（等关键帧中 / 探路连接）->
        //       直接让位给新的，不然新的一直被拒，播放器就报连不上了。
        if (g_st.httpClient != INVALID_SOCKET)
        {
            bool streaming = (g_st.httpBytes > 0)
                          && ((GetTickCount() - g_st.httpTick) < 3000);
            if (streaming)
            {
                const char* busy =
                    "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n"
                    "Connection: close\r\n\r\n";
                send(c, busy, (int)strlen(busy), 0);
                closesocket(c);
                Log("HTTP: extra client rejected (one already streaming)");
                continue;
            }
            closesocket(g_st.httpClient);
            g_st.httpClient = INVALID_SOCKET;
        }

        // 长连接（/live.ts）的发送超时。原来 5 秒：客户端跟不上时 send 是在**编码
        // 线程**上同步阻塞的，最坏能把整条流卡 5 秒。压到 200ms —— 一帧才 20~40KB，
        // 局域网里 200ms 塞不进去就是真跟不上了，直接踢掉让客户端重连，别拖着编码。
        DWORD sndTo = 200;
        setsockopt(c, SOL_SOCKET, SO_SNDTIMEO, (const char*)&sndTo, sizeof(sndTo));

        // 关掉 Nagle：每帧就是一坨 20~40KB 的 NAL，攒包只会白白加几十毫秒延迟，
        // VR 里这点延迟是能感觉到的。
        int nodelay = 1;
        setsockopt(c, IPPROTO_TCP, TCP_NODELAY, (const char*)&nodelay, sizeof(nodelay));

        // 头必须先于任何码流字节发出去。之前这里先把 httpClient 挂上再发头，
        // 编码线程抢在中间塞了一坨 HEVC 数据，播放器收到的第一段是乱码，
        // 直接判成连不上。顺序不能反。
        const char* hdr =
            "HTTP/1.1 200 OK\r\n"
            "Content-Type: video/mp2t\r\n"
            "Cache-Control: no-store\r\n"
            "Pragma: no-cache\r\n"
            "Connection: close\r\n"
            "Access-Control-Allow-Origin: *\r\n"
            "\r\n";
        if (kind == 1)
            hdr =
            "HTTP/1.1 200 OK\r\n"
            "Content-Type: video/h265\r\n"
            "Cache-Control: no-store\r\n"
            "Pragma: no-cache\r\n"
            "Connection: close\r\n"
            "Access-Control-Allow-Origin: *\r\n"
            "\r\n";
        if (send(c, hdr, (int)strlen(hdr), 0) <= 0)
        {
            closesocket(c);
            continue;
        }

        // 头发完了才挂牌，编码线程从这里开始才可能往这条连接写。
        g_st.httpKind = kind;
        g_st.httpClient = c;
        g_st.httpBytes = 0;
        g_st.httpTick = GetTickCount();
        InterlockedExchange(&g_st.httpKeyed, 0);   // 等关键帧
        InterlockedExchange(&g_st.forceIdr, 1);    // 让编码器马上吐一个
        Log("HTTP client connected (kind=%d), waiting for IDR", kind);
    }
    return 0;
}

static int VrlHttpStart(int port)
{
    VrlHttpStop();

    g_st.httpPort = port;
    g_st.httpListen = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (g_st.httpListen == INVALID_SOCKET)
    {
        Log("HTTP socket() failed %d", WSAGetLastError());
        return -1;
    }

    int yes = 1;
    setsockopt(g_st.httpListen, SOL_SOCKET, SO_REUSEADDR, (const char*)&yes, sizeof(yes));

    sockaddr_in a;
    ZeroMemory(&a, sizeof(a));
    a.sin_family = AF_INET;
    a.sin_addr.s_addr = INADDR_ANY;   // 头显在别的机器上，必须监听所有网卡
    a.sin_port = htons((u_short)port);

    if (bind(g_st.httpListen, (sockaddr*)&a, sizeof(a)) != 0)
    {
        Log("HTTP bind failed %d (port %d 被占用? 防火墙?)", WSAGetLastError(), port);
        closesocket(g_st.httpListen);
        g_st.httpListen = INVALID_SOCKET;
        return -2;
    }

    listen(g_st.httpListen, 4);
    g_st.httpRun = true;
    g_st.httpThread = CreateThread(nullptr, 0, VrlHttpThread, nullptr, 0, nullptr);
    if (!g_st.httpThread)
    {
        Log("HTTP CreateThread failed %lu", GetLastError());
        g_st.httpRun = false;
        closesocket(g_st.httpListen);
        g_st.httpListen = INVALID_SOCKET;
        return -3;
    }

    Log("HTTP live on 0.0.0.0:%d/vrlive.h265", port);
    return 0;
}

static void VrlHttpStop()
{
    g_st.httpRun = false;
    if (g_st.httpThread)
    {
        WaitForSingleObject(g_st.httpThread, 2000);
        CloseHandle(g_st.httpThread);
        g_st.httpThread = nullptr;
    }
    if (g_st.httpClient != INVALID_SOCKET)
    {
        closesocket(g_st.httpClient);
        g_st.httpClient = INVALID_SOCKET;
    }
    if (g_st.httpListen != INVALID_SOCKET)
    {
        closesocket(g_st.httpListen);
        g_st.httpListen = INVALID_SOCKET;
    }
    InterlockedExchange(&g_st.httpKeyed, 0);
}

static void VrlStreamClose()
{
    // 先停编码线程，再动它的资源
    if (g_st.thread)
    {
        // 编码线程的循环是「队列空 且 running=false」才退出，所以这里只要
        // 踢它一下，剩下的帧会被它编完再走（STOP 之前已经 drain 过一次）。
        g_st.running = false;
        if (g_st.feedEvt) SetEvent(g_st.feedEvt);
        WaitForSingleObject(g_st.thread, 3000);
        CloseHandle(g_st.thread);
        g_st.thread = nullptr;
    }
    if (g_st.feedEvt) { CloseHandle(g_st.feedEvt); g_st.feedEvt = nullptr; }
    for (int i = 0; i < 2; i++)
    {
        if (g_st.slotDone[i]) { CloseHandle(g_st.slotDone[i]); g_st.slotDone[i] = nullptr; }
    }
    if (g_st.qInit)
    {
        DeleteCriticalSection(&g_st.qLock);
        g_st.qInit = 0;
    }

    // 帧通道：线程已停，再关 socket 和缓冲
    if (g_st.frameListen && g_st.frameListen != INVALID_SOCKET)
    {
        closesocket(g_st.frameListen);
        g_st.frameListen = INVALID_SOCKET;
    }
    if (g_st.frameSock && g_st.frameSock != INVALID_SOCKET)
    {
        closesocket(g_st.frameSock);
        g_st.frameSock = INVALID_SOCKET;
    }
    if (g_st.frameBuf)
    {
        VirtualFree(g_st.frameBuf, 0, MEM_RELEASE);
        g_st.frameBuf = nullptr;
    }
    if (g_st.frameFlip)
    {
        VirtualFree(g_st.frameFlip, 0, MEM_RELEASE);
        g_st.frameFlip = nullptr;
    }

    if (g_st.f) { fclose(g_st.f); g_st.f = nullptr; }
    VrlHttpStop();
    if (g_st.bitstream && g_st.nv.nvEncDestroyBitstreamBuffer)
        g_st.nv.nvEncDestroyBitstreamBuffer(g_st.session, g_st.bitstream);
    for (int i = 0; i < 2; i++)
    {
        if (g_st.reg[i] && g_st.nv.nvEncUnregisterResource)
            g_st.nv.nvEncUnregisterResource(g_st.session, g_st.reg[i]);
        if (g_st.copyTex[i]) { g_st.copyTex[i]->Release(); }
    }

    for (int i = 0; i < 2; i++)
        if (g_st.srv[i]) { g_st.srv[i]->Release(); g_st.srv[i] = nullptr; }
    for (int i = 0; i < 2; i++)
        if (g_st.rtv[i]) { g_st.rtv[i]->Release(); }
    if (g_st.rs)  { g_st.rs->Release();  g_st.rs = nullptr; }
    if (g_st.dss) { g_st.dss->Release(); g_st.dss = nullptr; }
    if (g_st.bs)  { g_st.bs->Release();  g_st.bs = nullptr; }
    if (g_st.cb)  { g_st.cb->Release();  g_st.cb = nullptr; }
    if (g_st.samp){ g_st.samp->Release();g_st.samp = nullptr; }
    if (g_st.ps)  { g_st.ps->Release();  g_st.ps = nullptr; }
    if (g_st.vs)  { g_st.vs->Release();  g_st.vs = nullptr; }

    for (int i = 0; i < 2; i++)
    {
        if (g_st.regSrc[i] && g_st.nv.nvEncUnregisterResource)
            g_st.nv.nvEncUnregisterResource(g_st.session, g_st.regSrc[i]);
        // srcTex 是 Unity 的资源，只清指针，绝不能 Release
        g_st.srcTex[i] = nullptr;
        g_st.srcPtr[i] = 0;
        // 但在 g_ownDev 上 OpenSharedResource1 开出来的那份是我们自己的引用
        if (g_st.ownSrcTex[i]) { g_st.ownSrcTex[i]->Release(); g_st.ownSrcTex[i] = nullptr; }
    }

    // 共享纹理是本进程在自建设备上建的，要自己收。
    // CloseHandle 之后 Unity 侧的 external texture 仍然有效（它已 OpenSharedResource
    // 拿到自己的引用），只是不再有新的共享方。
    for (int i = 0; i < 2; i++)
    {
        if (g_st.sharedReg[i] && g_st.nv.nvEncUnregisterResource)
            g_st.nv.nvEncUnregisterResource(g_st.session, g_st.sharedReg[i]);
        g_st.sharedReg[i] = nullptr;
        if (g_st.sharedHandle[i]) { CloseHandle(g_st.sharedHandle[i]); g_st.sharedHandle[i] = nullptr; }
        if (g_st.sharedTex[i]) { g_st.sharedTex[i]->Release(); g_st.sharedTex[i] = nullptr; }
        // Unity 设备上那份也要放。C# 必须先 Destroy 掉 external texture，
        // 否则这里 Release 之后它手里就是一个悬垂指针。
        if (g_st.unityTex[i]) { g_st.unityTex[i]->Release(); g_st.unityTex[i] = nullptr; }
    }
    g_st.sharedW = 0;
    g_st.sharedH = 0;

    if (g_st.session && g_st.nv.nvEncDestroyEncoder)
        g_st.nv.nvEncDestroyEncoder(g_st.session);
    ZeroMemory(&g_st, sizeof(g_st));
}

// ---------------------------------------------------------------- 翻转 blit
//
// 实测：CopyResource 直搬出来的 h265 是上下颠倒的。原因是两边对「第 0 行」
// 的约定相反 —— Unity 的 RenderTexture row0 是画面顶部，而编码出来的码流
// 被播放器按 row0 = 底部解释。CopyResource 只搬字节，翻不过来。
//
// 所以每帧改成画一次全屏三角形：源纹理当贴图，UV 的 v 取反，落到 copyTex。
// 顺手把奇数尺寸的裁切也解决了 —— UV 乘一个 w/srcW、h/srcH 的缩放就行，
// 不必再用 CopySubresourceRegion 抠左上角。
//
// 着色器在运行时用 d3dcompiler_47.dll 编译，构建时不需要 fxc 参与。
// 编译或建 SRV 失败就退回原来的 CopyResource（画面颠倒但至少能出图）。

static const char* kFlipVS =
    "struct VSO { float4 pos : SV_Position; float2 uv : TEXCOORD0; };\n"
    "VSO VSMain(uint id : SV_VertexID)\n"
    "{\n"
    "    VSO o;\n"
    "    float2 p = float2((id << 1) & 2, id & 2);\n"
    "    o.pos = float4(p.x * 2.0 - 1.0, 1.0 - p.y * 2.0, 0.0, 1.0);\n"
    "    o.uv  = float2(p.x, 1.0 - p.y);\n"
    "    return o;\n"
    "}\n";

static const char* kFlipPS =
    "struct VSO { float4 pos : SV_Position; float2 uv : TEXCOORD0; };\n"
    "cbuffer Cb : register(b0) { float2 g_uvScale; float2 g_pad; };\n"
    "Texture2D    g_tex : register(t0);\n"
    "SamplerState g_smp : register(s0);\n"
    "float4 PSMain(VSO i) : SV_Target\n"
    "{\n"
    "    return g_tex.Sample(g_smp, i.uv * g_uvScale);\n"
    "}\n";

typedef HRESULT (WINAPI *PFN_D3DCOMPILE)(LPCVOID, SIZE_T, LPCSTR, const D3D_SHADER_MACRO*,
                                        ID3DInclude*, LPCSTR, LPCSTR, UINT, UINT,
                                        ID3DBlob**, ID3DBlob**);

static ID3DBlob* VrlCompileShader(const char* src, const char* entry, const char* target)
{
    static PFN_D3DCOMPILE fn = nullptr;
    static bool tried = false;
    if (!tried)
    {
        tried = true;
        HMODULE dc = LoadLibraryA("d3dcompiler_47.dll");
        if (dc) fn = (PFN_D3DCOMPILE)GetProcAddress(dc, "D3DCompile");
        if (!fn) Log("blit: d3dcompiler_47.dll / D3DCompile unavailable");
    }
    if (!fn) return nullptr;

    ID3DBlob* code = nullptr;
    ID3DBlob* err = nullptr;
    HRESULT hr = fn(src, strlen(src), nullptr, nullptr, nullptr, entry, target,
                    0x8000 /* D3DCOMPILE_OPTIMIZATION_LEVEL3, 定义在 d3dcompiler.h */,
                    0, &code, &err);
    if (FAILED(hr))
    {
        if (err)
        {
            Log("blit: compile %s failed: %s", entry,
                (const char*)err->GetBufferPointer());
            err->Release();
        }
        if (code) { code->Release(); }
        return nullptr;
    }
    if (err) err->Release();
    return code;
}

static bool VrlBlitInit(int w, int h)
{
    g_st.useBlit = false;
    if (!g_device || !g_context || !g_st.copyTex[0]) return false;

    ID3DBlob* vsb = VrlCompileShader(kFlipVS, "VSMain", "vs_5_0");
    if (!vsb) return false;
    ID3DBlob* psb = VrlCompileShader(kFlipPS, "PSMain", "ps_5_0");
    if (!psb) { vsb->Release(); return false; }

    HRESULT hr = g_device->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(),
                                              nullptr, &g_st.vs);
    if (SUCCEEDED(hr))
        hr = g_device->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(),
                                         nullptr, &g_st.ps);
    vsb->Release();
    psb->Release();
    if (FAILED(hr)) { Log("blit: CreateShader hr=0x%08X", (unsigned)hr); return false; }

    D3D11_SAMPLER_DESC smp;
    ZeroMemory(&smp, sizeof(smp));
    smp.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT;   // 1:1 搬运，别插值
    smp.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
    smp.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
    smp.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    smp.MaxLOD = D3D11_FLOAT32_MAX;
    if (FAILED(g_device->CreateSamplerState(&smp, &g_st.samp)))
    { Log("blit: CreateSamplerState failed"); return false; }

    D3D11_BUFFER_DESC cbd;
    ZeroMemory(&cbd, sizeof(cbd));
    cbd.ByteWidth = 16;                            // float2 + float2，凑够 16 字节对齐
    cbd.Usage = D3D11_USAGE_DEFAULT;
    cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    if (FAILED(g_device->CreateBuffer(&cbd, nullptr, &g_st.cb)))
    { Log("blit: CreateBuffer failed"); return false; }

    for (int i = 0; i < 2; i++)
    {
        if (FAILED(g_device->CreateRenderTargetView(g_st.copyTex[i], nullptr, &g_st.rtv[i])))
        { Log("blit: CreateRenderTargetView[%d] failed", i); return false; }
    }

    // Unity 上次留下的 state 不能信：混合、深度、剔除任何一样开着都会毁掉这一趟。
    D3D11_RASTERIZER_DESC rd;
    ZeroMemory(&rd, sizeof(rd));
    rd.FillMode = D3D11_FILL_SOLID;
    rd.CullMode = D3D11_CULL_NONE;
    rd.DepthClipEnable = TRUE;
    rd.ScissorEnable = FALSE;
    if (FAILED(g_device->CreateRasterizerState(&rd, &g_st.rs)))
    { Log("blit: CreateRasterizerState failed"); return false; }

    D3D11_DEPTH_STENCIL_DESC dsd;
    ZeroMemory(&dsd, sizeof(dsd));
    dsd.DepthEnable = FALSE;
    dsd.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ZERO;
    dsd.StencilEnable = FALSE;
    if (FAILED(g_device->CreateDepthStencilState(&dsd, &g_st.dss)))
    { Log("blit: CreateDepthStencilState failed"); return false; }

    D3D11_BLEND_DESC bd;
    ZeroMemory(&bd, sizeof(bd));
    bd.RenderTarget[0].BlendEnable = FALSE;
    bd.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    if (FAILED(g_device->CreateBlendState(&bd, &g_st.bs)))
    { Log("blit: CreateBlendState failed"); return false; }

    g_st.useBlit = true;
    Log("blit: ready (%dx%d, uv flip)", w, h);
    return true;
}

// vpX / vpW 指定画到目标纹理的哪一条竖带（用来把左右眼并排拼到同一张里）。
static bool VrlBlit(ID3D11Texture2D* src, UINT sw, UINT sh,
                    ID3D11RenderTargetView* target, int vpX, int vpW)
{
    if (!g_st.useBlit || !target) return false;

    // SRV 按源指针缓存两张（左右眼各一张）。原来只有一格槽位，SBS 下左右眼每帧
    // 交替，等于每帧都要 CreateShaderResourceView 两次 —— 那正是在 Unity 渲染
    // 途中创建 D3D 资源、把渲染线程和自己一起锁死的那条路径。
    ID3D11ShaderResourceView* srvCache = nullptr;
    int slot = -1;
    for (int i = 0; i < 2; i++)
    {
        if (g_st.srvKey[i] == src && g_st.srv[i]) { slot = i; break; }
    }
    if (slot < 0)
    {
        slot = g_st.srvNext;
        g_st.srvNext = (g_st.srvNext + 1) & 1;
        if (g_st.srv[slot]) { g_st.srv[slot]->Release(); g_st.srv[slot] = nullptr; }
        D3D11_SHADER_RESOURCE_VIEW_DESC sd;
        ZeroMemory(&sd, sizeof(sd));
        sd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;   // typeless 资源建 SRV 时必须指定具体格式
        sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        sd.Texture2D.MipLevels = 1;
        HRESULT hr = g_device->CreateShaderResourceView(src, &sd, &g_st.srv[slot]);
        if (FAILED(hr))
        {
            Log("blit: CreateSRV hr=0x%08X -> fallback to CopyResource", (unsigned)hr);
            g_st.srvKey[slot] = nullptr;
            g_st.useBlit = false;
            return false;
        }
        g_st.srvKey[slot] = src;
    }
    srvCache = g_st.srv[slot];

    float uv[4];
    uv[0] = (float)vpW / (float)sw;
    uv[1] = (float)g_st.h / (float)sh;
    uv[2] = 0.0f;
    uv[3] = 0.0f;
    g_context->UpdateSubresource(g_st.cb, 0, nullptr, uv, 0, 0);

    // 存下 Unity 的绑定，画完还回去
    ID3D11RenderTargetView* oldRtv = nullptr;
    ID3D11DepthStencilView* oldDsv = nullptr;
    g_context->OMGetRenderTargets(1, &oldRtv, &oldDsv);

    D3D11_VIEWPORT oldVp;
    ZeroMemory(&oldVp, sizeof(oldVp));
    UINT nVp = 1;
    g_context->RSGetViewports(&nVp, &oldVp);

    D3D11_VIEWPORT vp;
    ZeroMemory(&vp, sizeof(vp));
    vp.TopLeftX = (float)vpX;
    vp.Width = (float)vpW;
    vp.Height = (float)g_st.h;
    vp.MaxDepth = 1.0f;

    ID3D11ShaderResourceView* srv = srvCache;
    ID3D11SamplerState* samp = g_st.samp;
    ID3D11Buffer* cb = g_st.cb;
    ID3D11RenderTargetView* rtv = target;

    g_context->IASetInputLayout(nullptr);
    g_context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    g_context->VSSetShader(g_st.vs, nullptr, 0);
    g_context->PSSetShader(g_st.ps, nullptr, 0);
    g_context->PSSetShaderResources(0, 1, &srv);
    g_context->PSSetSamplers(0, 1, &samp);
    g_context->PSSetConstantBuffers(0, 1, &cb);
    g_context->RSSetState(g_st.rs);
    g_context->RSSetViewports(1, &vp);
    g_context->OMSetDepthStencilState(g_st.dss, 0);
    g_context->OMSetBlendState(g_st.bs, nullptr, 0xFFFFFFFF);
    g_context->OMSetRenderTargets(1, &rtv, nullptr);
    g_context->Draw(3, 0);

    ID3D11ShaderResourceView* none = nullptr;
    g_context->PSSetShaderResources(0, 1, &none);
    g_context->OMSetRenderTargets(1, &oldRtv, oldDsv);
    if (nVp > 0) g_context->RSSetViewports(1, &oldVp);
    if (oldRtv) oldRtv->Release();
    if (oldDsv) oldDsv->Release();
    return true;
}

// 建 NVENC 会话 + 初始化编码器 + 码流缓冲 + 输出文件（幂等）。
//
// 调用时机是 VrlRegisterSource 的**最后一步**：两张共享纹理都已经在 g_ownDev 上
// OpenSharedResource1 成功之后。反过来做（先建会话再 open）实测必挂
// E_INVALIDARG 0x80070057 —— 见 VrlStreamStart 里的 bisect 记录。
static int VrlNvencUp(char* out, int cap)
{
    if (g_st.session) return 0;
    if (!g_st.nv.nvEncOpenEncodeSessionEx)
    {
        sprintf_s(out, cap, "nvEncodeAPI not loaded");
        return -1;
    }
    if (!g_ownDev)
    {
        sprintf_s(out, cap, "no own device");
        return -2;
    }
    if (g_st.w < 64 || g_st.h < 64)
    {
        sprintf_s(out, cap, "bad stream size %dx%d", g_st.w, g_st.h);
        return -3;
    }

    NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS op;
    ZeroMemory(&op, sizeof(op));
    op.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
    op.device = g_ownDev;          // NVENC 挂自建设备：Unity 的设备一次都不碰
    op.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
    op.apiVersion = NVENCAPI_VERSION;
    NVENCSTATUS st = g_st.nv.nvEncOpenEncodeSessionEx(&op, &g_st.session);
    if (st != NV_ENC_SUCCESS)
    {
        g_st.session = nullptr;
        sprintf_s(out, cap, "OpenSessionEx -> %s", NvStatusStr(st));
        return -4;
    }
    Log("NVENC session up on ownDev=%p (after shared-resource open)", g_ownDev);

    // H.264 的帧尺寸上限是 4096x4096（Level 5.2），7680x3840 这种尺寸它编不了。
    // 这种时候直接走 HEVC，**不要**先去试 H.264 —— 见下面那段关于会话作废的注释。
    if (g_st.w > 4096 || g_st.h > 4096)
    {
        if (g_st.useH264) Log("size %dx%d exceeds H.264 limit, forcing HEVC", g_st.w, g_st.h);
        g_st.useH264 = 0;
    }

    ZeroMemory(&g_st.cfg, sizeof(g_st.cfg));
    {
        bool first264 = (g_st.useH264 != 0);
        NVENCSTATUS s1 = NvInitCodec(&g_st.nv, g_st.session,
            first264 ? NV_ENC_CODEC_H264_GUID : NV_ENC_CODEC_HEVC_GUID, !first264,
            g_st.w, g_st.h, g_st.mbps, g_st.fps, &g_st.cfg);
        if (s1 == NV_ENC_SUCCESS)
        {
            g_st.hevc = !first264;
            Log("codec: %s", g_st.hevc ? "HEVC" : "H.264");
        }
        else
        {
            Log("init %s -> %s, reopening session to try the other codec",
                first264 ? "H.264" : "HEVC", NvStatusStr(s1));

            // NVENC 的硬性规定：nvEncInitializeEncoder 一旦失败，这个会话就作废了。
            // 在同一个会话上再调一次初始化，驱动会直接访问空指针把进程打掉
            // —— 2026-11-18 21:01 崩的就是这里（nvEncodeAPI64.dll 0xc0000005）。
            // 所以必须先销毁会话，重新 Open，再试另一种编码。
            if (g_st.session) { g_st.nv.nvEncDestroyEncoder(g_st.session); g_st.session = nullptr; }
            st = g_st.nv.nvEncOpenEncodeSessionEx(&op, &g_st.session);
            if (st != NV_ENC_SUCCESS)
            {
                g_st.session = nullptr;
                sprintf_s(out, cap, "reopen session -> %s", NvStatusStr(st));
                return -5;
            }

            ZeroMemory(&g_st.cfg, sizeof(g_st.cfg));
            NVENCSTATUS s2 = NvInitCodec(&g_st.nv, g_st.session,
                first264 ? NV_ENC_CODEC_HEVC_GUID : NV_ENC_CODEC_H264_GUID, first264,
                g_st.w, g_st.h, g_st.mbps, g_st.fps, &g_st.cfg);
            if (s2 != NV_ENC_SUCCESS)
            {
                sprintf_s(out, cap, "init codec -> %s / %s", NvStatusStr(s1), NvStatusStr(s2));
                return -6;
            }
            g_st.hevc = first264;
            Log("codec: %s (fallback)", g_st.hevc ? "HEVC" : "H.264");
        }
        st = NV_ENC_SUCCESS;
    }

    {
        NV_ENC_CREATE_BITSTREAM_BUFFER cb;
        ZeroMemory(&cb, sizeof(cb));
        cb.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
        cb.size = 48u * 1024 * 1024;   // 8K 的 IDR 帧能到十几 MB，16MB 会 Lock 不出来
        st = g_st.nv.nvEncCreateBitstreamBuffer(g_st.session, &cb);
        if (st != NV_ENC_SUCCESS)
        {
            sprintf_s(out, cap, "CreateBitstreamBuffer -> %s", NvStatusStr(st));
            return -6;
        }
        g_st.bitstream = cb.bitstreamBuffer;
    }

    if (g_st.outMode == 1)
    {
        int hp = g_st.httpPort > 0 ? g_st.httpPort : HTTP_PORT;
        if (VrlHttpStart(hp) != 0)
        {
            sprintf_s(out, cap, "HTTP 服务起不来（端口 %d 被占用 / 被防火墙拦了？）", hp);
            return -7;
        }
        sprintf_s(out, cap, "%s %dx%d %dMbps http:%d",
            g_st.hevc ? "HEVC" : "H264", g_st.w, g_st.h, g_st.mbps, hp);
    }
    else
    {
        // 文件按时间戳存：<VaM>/Saves/VrLive/2026-11-17_213045.h265
        // 目录名是 VaM 自己的 Saves（带 s）。CreateDirectoryA 不建中间层，
        // 所以 Saves 下再建 VrLive 这一级就够 —— Saves 本身一定存在。
        char dir[MAX_PATH];
        sprintf_s(dir, sizeof(dir), "%sSaves\\VrLive", g_dir);
        if (!CreateDirectoryA(dir, nullptr))
        {
            DWORD de = GetLastError();
            if (de != ERROR_ALREADY_EXISTS)
                Log("WARN CreateDirectory(%s) err=%lu", dir, de);
        }

        SYSTEMTIME lt;
        GetLocalTime(&lt);
        sprintf_s(g_st.outPath, sizeof(g_st.outPath),
            "%s\\%04d-%02d-%02d_%02d%02d%02d.%s",
            dir, lt.wYear, lt.wMonth, lt.wDay, lt.wHour, lt.wMinute, lt.wSecond,
            g_st.hevc ? "h265" : "h264");

        if (fopen_s(&g_st.f, g_st.outPath, "wb") != 0 || !g_st.f)
        {
            sprintf_s(out, cap, "cannot open %s", g_st.outPath);
            g_st.f = nullptr;
            return -7;
        }
        Log("recording to %s", g_st.outPath);
        sprintf_s(out, cap, "%s %dx%d %dMbps file",
            g_st.hevc ? "HEVC" : "H264", g_st.w, g_st.h, g_st.mbps);
    }
    return 0;
}

static int VrlStreamStart(int w, int h, int mbps, int mode, int codec, int fps, int port, char* out, int cap)
{
    VrlHiResTimer();
    VrlStreamClose();

    // 每轮直播从第 0 段、0 时钟重新开始，别把上一轮的段号带到新清单里
    HlsReset();

    // mode: 0 = 存本地文件，1 = HTTP 直播。默认存文件（不传就是文件）。
    g_st.outMode = (mode == 1) ? 1 : 0;
    g_st.useH264 = (codec == 1) ? 1 : 0;
    g_st.fps = (fps > 0 && fps <= 120) ? fps : 30;
    g_st.nextFeedSec = 0.0;
    g_st.throttled = 0;
    // 端口由 C# 传（界面上的「直播服务器地址」）。传 0 或不合法就用默认 8898，
    // 这样老版本 C# 不带这个参数时行为不变。
    g_st.httpPort = (port >= 1024 && port <= 65535) ? port : HTTP_PORT;

    // 每次 START 都换一台全新的自有设备。
    //
    // 对应「建会话 → 关会话 → 再 open」那组对照：上一轮即使已经 destroy 了
    // NVENC 会话，这台设备对象也未必回到干净状态（跨轮复用同一台设备是唯一
    // 没被 bisect 排除过的变量）。换新设备成本几乎为零，先把这个变量掐掉。
    VrlDestroyOwnDevice();

    if (!g_device || !g_context)
    {
        sprintf_s(out, cap, "no D3D11 device - send PTR <texture ptr> first");
        return -1;
    }

    // NVENC 一律挂在自建设备上。2026-11-17 16:41 的实测证明挂在 Unity 的
    // g_device 上跑 300 帧就会把整个设备拖丢（DXGI_ERROR_DEVICE_REMOVED
    // 0x887A0005 刷屏 201 次，画面静止但主线程还活着）。NVENC 内部有自己的
    // 提交线程，哪怕我们在渲染线程同步调用，它也会和 Unity 的队列撞在一起。
    //
    // 设备分开之后，像素靠共享纹理过河：原生在自建设备上建 MISC_SHARED 纹理，
    // 把 handle 交给 C# 包装成 Unity 纹理，两边共享同一块显存，零 CPU 拷贝。
    {
        char emsg[256];
        emsg[0] = '\0';
        if (VrlCreateOwnDevice(emsg, sizeof(emsg)) != 0)
        {
            sprintf_s(out, cap, "own device: %s", emsg);
            return -1;
        }
    }
    // HEVC 4:2:0 要求宽高偶数。Unity 的预览纹理常常是奇数（实测 385x385），
    // 所以不拒绝，内部向下取偶，发送时用 CopySubresourceRegion 裁掉多出来的一行一列。
    w &= ~1;
    h &= ~1;
    if (w < 64 || h < 64)
    {
        sprintf_s(out, cap, "bad size after rounding: %dx%d", w, h);
        return -1;
    }

    // 只加载函数表，**不建会话**。
    //
    // 2026-11-17 18:2x 的 bisect 结论：同一份 NT handle、同一个 LUID，
    //   OpenSharedResource1(Unity 设备)      -> S_OK
    //   OpenSharedResource1(全新默认设备)     -> S_OK
    //   OpenSharedResource1(全新 适配器+BGRA) -> S_OK
    //   OpenSharedResource1(g_ownDev)        -> E_INVALIDARG
    // 唯一变量是 g_ownDev 上挂了 nvEncOpenEncodeSessionEx。也就是说这条会话
    // 会把设备标成「编码设备」，之后驱动拒收共享资源的 open。
    //
    // 于是顺序倒过来：先在 g_ownDev 上把所有共享纹理 open 完（此时设备是干净的），
    // 再建 NVENC 会话、再注册。会话建立放到 VrlNvencUp()。
    HMODULE lib = LoadLibraryA("nvEncodeAPI64.dll");
    if (!lib) { sprintf_s(out, cap, "LoadLibrary(nvEncodeAPI64) failed"); return -2; }

    typedef NVENCSTATUS (NVENCAPI *PFN_CREATE_INSTANCE)(NV_ENCODE_API_FUNCTION_LIST*);
    PFN_CREATE_INSTANCE create = (PFN_CREATE_INSTANCE)GetProcAddress(lib, "NvEncodeAPICreateInstance");
    if (!create) { sprintf_s(out, cap, "NvEncodeAPICreateInstance missing"); return -3; }

    g_st.nv.version = NV_ENCODE_API_FUNCTION_LIST_VER;
    NVENCSTATUS st = create(&g_st.nv);
    if (st != NV_ENC_SUCCESS)
    {
        sprintf_s(out, cap, "CreateInstance -> %s", NvStatusStr(st));
        VrlStreamClose();
        return -4;
    }

    g_st.w = w;
    g_st.h = h;
    g_st.mbps = mbps;
    g_st.hevc = true;

    // NVENC 会话、编码器初始化、码流缓冲、输出文件全部推迟到 VrlNvencUp()，
    // 由 SRC 在「所有共享纹理都 open 完」之后触发。原因见上面 OpenSharedResource1
    // 的 bisect 结论：会话一建，这台设备就再也 open 不了共享资源。
    //
    // 编码纹理同样不在这里建。像素住在 C# 的 Texture2D 里，由 SRC 命令注册进来
    // （VrlRegisterSource），NVENC 直接读那张 Unity 纹理。

    QueryPerformanceFrequency(&g_st.fq);
    QueryPerformanceCounter(&g_st.t0);
    g_st.writeIdx = 0;
    // 这里不能覆盖 g_st.fps：上面已经按 START 参数定好了。早先写死 60，
    // 结果用户选 30 也没用，SPS 永远声明 60fps，和真实帧率对不上。

    g_st.feedEvt = CreateEvent(nullptr, FALSE, FALSE, nullptr);
    if (!g_st.feedEvt)
    {
        sprintf_s(out, cap, "CreateEvent failed err=%lu", GetLastError());
        VrlStreamClose();
        return -11;
    }

    // 自动复位、初始无信号。每格一个：投递方在覆盖这一格之前等它，
    // 编码线程编完这一格 Set 它。两格互不干扰，所以「编 A 的同时用 B」
    // 不会被对方的信号串台（上一版用同一个 encDoneEvt，一旦有残留信号，
    // 等待会提前返回，同步等于没开）。
    for (int i = 0; i < 2; i++)
    {
        g_st.slotDone[i] = CreateEvent(nullptr, FALSE, TRUE, nullptr);   // 初始有信号 = 空着
        if (!g_st.slotDone[i])
        {
            sprintf_s(out, cap, "CreateEvent(slotDone%d) failed err=%lu", i, GetLastError());
            VrlStreamClose();
            return -11;
        }
        g_st.slotBusy[i] = 0;
    }
    InitializeCriticalSection(&g_st.qLock);
    g_st.qInit = 1;
    g_st.qHead = 0;
    g_st.qTail = 0;

    // 独立编码线程。它只调 NVENC 会话函数（EncodePicture / LockBitstream），
    // **一次都不碰 D3D 上下文**，所以和 Unity 的渲染线程没有互等可言。
    //
    // 之前「跨线程 → 死锁」的结论只对「原生在别的线程上调用 Unity 的立即
    // 上下文」成立（blit / CopyResource 都是那种死法）。NVENC 直接用设备对象
    // 读纹理，走的是硬件编码引擎，不经过 D3D 命令队列。
    g_st.running = true;
    g_st.thread = CreateThread(nullptr, 0, VrlEncThread, nullptr, 0, nullptr);
    if (!g_st.thread)
    {
        sprintf_s(out, cap, "CreateThread failed err=%lu", GetLastError());
        g_st.running = false;
        VrlStreamClose();
        return -11;
    }

    // HUD 的差分基准：每开一次流从零算起。
    InterlockedExchange64(&g_totalHttpBytes, 0);
    InterlockedExchange64(&g_totalFileBytes, 0);

    Log("stream start: %dx%d %dMbps HEVC, 2 buffers, enc session deferred to SRC", w, h, mbps);
    sprintf_s(out, cap, "HEVC %dx%d %dMbps session-pending", w, h, mbps);
    return 0;
}

// ---------------------------------------------------------------- 编码 / 喂帧

// 把一张已注册的纹理编成一帧码流，写进文件。
// 只调 NVENC 会话函数，**不碰 D3D 上下文**。
static int VrlEncodeOne(NV_ENC_REGISTERED_PTR buf, char* out, int cap)
{
    int fps = g_st.fps ? g_st.fps : 60;

    NV_ENC_PIC_PARAMS pp;
    ZeroMemory(&pp, sizeof(pp));
    pp.version = NV_ENC_PIC_PARAMS_VER;
    pp.inputWidth = (uint32_t)g_st.w;
    pp.inputHeight = (uint32_t)g_st.h;
    pp.inputPitch = 0;
    pp.inputBuffer = buf;
    pp.outputBitstream = g_st.bitstream;   // 漏了这个就是 INVALID_PARAM
    pp.bufferFmt = NV_ENC_BUFFER_FORMAT_ABGR;
    pp.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
    pp.frameIdx = g_st.frames;
    pp.inputTimeStamp = (uint64_t)(g_st.frames * 1000 / fps);
    pp.inputDuration = 1000 / fps;

    // 有新的播放器接上了：这一帧强制 IDR，当作它的解码起点。
    // 置位之后立刻清零，只影响一帧。FORCEIDR 要求 enablePTD==1（NvInitCodec 里是 1）。
    bool thisIsIdr = (InterlockedExchange(&g_st.forceIdr, 0) != 0);
    if (thisIsIdr) pp.encodePicFlags |= NV_ENC_PIC_FLAG_FORCEIDR;

    LARGE_INTEGER a, b;
    QueryPerformanceCounter(&a);
    bool trace = (g_st.frames < 5);
    if (trace) Log("enc#%u enter", g_st.frames);
    NVENCSTATUS st = g_st.nv.nvEncEncodePicture(g_st.session, &pp);
    if (trace) Log("enc#%u leave st=%d", g_st.frames, (int)st);

    if (st != NV_ENC_SUCCESS)
    {
        sprintf_s(out, cap, "EncodePicture -> %s", NvStatusStr(st));
        return -3;
    }

    // 取码流：这台驱动的 LockBitstream 在输出没就绪时回 OUT_OF_MEMORY 而不是
    // LOCK_BUSY，所以把它当「还没好」重试。绝不阻塞等（会永久卡死）。
    unsigned got = 0;
    for (int poll = 0; poll < 100; poll++)
    {
        NV_ENC_LOCK_BITSTREAM lb;
        ZeroMemory(&lb, sizeof(lb));
        lb.version = NV_ENC_LOCK_BITSTREAM_VER;
        lb.outputBitstream = g_st.bitstream;
        lb.doNotWait = 1;

        NVENCSTATUS ls = g_st.nv.nvEncLockBitstream(g_st.session, &lb);
        if (ls == NV_ENC_ERR_OUT_OF_MEMORY || ls == NV_ENC_ERR_LOCK_BUSY
            || ls == NV_ENC_ERR_NEED_MORE_INPUT)
        {
            Sleep(1);
            continue;
        }
        if (ls != NV_ENC_SUCCESS)
        {
            sprintf_s(out, cap, "LockBitstream -> %s", NvStatusStr(ls));
            return -4;
        }
        if (lb.bitstreamSizeInBytes > 0)
        {
            VrlOutWrite(lb.bitstreamBufferPtr, lb.bitstreamSizeInBytes);
            got = lb.bitstreamSizeInBytes;
            g_st.bytes += lb.bitstreamSizeInBytes;
        }
        g_st.nv.nvEncUnlockBitstream(g_st.session, g_st.bitstream);

        break;
    }
    QueryPerformanceCounter(&b);   // 真正等编码完成的是上面这个轮询，不是 EncodePicture
    if (trace) Log("enc#%u bitstream %u bytes", g_st.frames, got);

    g_st.frames++;
    QueryPerformanceCounter(&g_st.tLast);
    g_st.encMs += (b.QuadPart - a.QuadPart) * 1000.0 / g_st.fq.QuadPart;
    sprintf_s(out, cap, "%u %.1f", got, g_st.encMs / g_st.frames);
    return 0;
}

// 同步版：blit + 编码一次做完。C# 的「喂纹理测试」走这条，用来验证通路。
static int VrlStreamSend(unsigned long long ptr, char* out, int cap)
{
    if (!g_st.session || !g_st.reg[0] || !g_st.copyTex[0])
    {
        sprintf_s(out, cap, "stream not started");
        return -1;
    }

    ID3D11Texture2D* src = reinterpret_cast<ID3D11Texture2D*>((uintptr_t)ptr);
    D3D11_TEXTURE2D_DESC sd;
    ZeroMemory(&sd, sizeof(sd));
    src->GetDesc(&sd);
    if ((int)sd.Width < g_st.w || (int)sd.Height < g_st.h)
    {
        sprintf_s(out, cap, "size mismatch: stream %dx%d texture %ux%u",
            g_st.w, g_st.h, sd.Width, sd.Height);
        return -2;
    }

    LARGE_INTEGER a, b;
    QueryPerformanceCounter(&a);
    if (!VrlBlit(src, sd.Width, sd.Height, g_st.rtv[0], 0, g_st.w))
    {
        // blit 管线没建起来：退回直搬。画面方向是反的，但至少能出图。
        if ((int)sd.Width == g_st.w && (int)sd.Height == g_st.h)
        {
            g_context->CopyResource(g_st.copyTex[0], src);
        }
        else
        {
            D3D11_BOX box;
            box.left = 0;
            box.right = (UINT)g_st.w;
            box.top = 0;
            box.bottom = (UINT)g_st.h;
            box.front = 0;
            box.back = 1;
            g_context->CopySubresourceRegion(g_st.copyTex[0], 0, 0, 0, 0, src, 0, &box);
        }
    }
    QueryPerformanceCounter(&b);
    g_st.copyMs += (b.QuadPart - a.QuadPart) * 1000.0 / g_st.fq.QuadPart;

    return VrlEncodeOne(g_st.reg[0], out, cap);
}

// 投递队列：两条线程，一条只 push（8899 的命令线程），一条只 pop（编码线程）。
//
// 为什么必须是有序队列、不能像以前那样只存一个「当前槽号」：
// 两格是交替用的（0,1,0,1…）。如果编码线程按格号挑，或者邮箱被新帧覆盖，
// 帧序就会乱 —— 成片里画面来回跳。队列保证「投递顺序 = 编码顺序」。
//
// 锁的范围只有几条赋值。**绝不能把等编码（WaitForSingleObject）放进锁里**：
// 那会变成「生产者持锁等消费者，消费者等锁取帧」，必死。
static void VrlFeedPush(int slot)
{
    if (!g_st.qInit) return;
    EnterCriticalSection(&g_st.qLock);
    if (g_st.qTail - g_st.qHead >= 4)
    {
        // 理论上到不了这里（只有 2 格）。真到了就丢最老的一格，
        // 保住最新帧 —— 实时流的正确取舍。
        g_st.qHead++;
        g_st.dropped++;
    }
    g_st.qSlot[g_st.qTail & 3] = slot;
    g_st.qTail++;
    LeaveCriticalSection(&g_st.qLock);
    if (g_st.feedEvt) SetEvent(g_st.feedEvt);
}

// 取一帧，同时把这一格标成「正在读」。**必须和出队在同一把锁里**：
// 分两步做（先出队、再置 busy）中间有一个微秒级的窗口，那时这一格既不在
// 队列里、busy 又是 0，FEEDW 会误判成「空着」直接放行，把正在编的帧盖掉。
static int VrlFeedPopBusy()
{
    if (!g_st.qInit) return -1;
    int slot = -1;
    EnterCriticalSection(&g_st.qLock);
    if (g_st.qHead != g_st.qTail)
    {
        slot = g_st.qSlot[g_st.qHead & 3];
        g_st.qHead++;
        if (slot >= 0 && slot <= 1) InterlockedExchange(&g_st.slotBusy[slot], 1);
    }
    LeaveCriticalSection(&g_st.qLock);
    return slot;
}

// 这一格是否「在飞」（已排队或正在编）。判定和 VrlFeedPopBusy 用同一把锁，
// 所以两者之间没有可插入的窗口。
static bool VrlFeedSlotInUse(int slot)
{
    if (!g_st.qInit) return false;
    bool inUse = false;
    EnterCriticalSection(&g_st.qLock);
    if (InterlockedCompareExchange(&g_st.slotBusy[slot], 0, 0) != 0) inUse = true;
    else
    {
        for (int i = g_st.qHead; i < g_st.qTail; i++)
            if (g_st.qSlot[i & 3] == slot) { inUse = true; break; }
    }
    LeaveCriticalSection(&g_st.qLock);
    return inUse;
}

static int VrlFeedPending()
{
    if (!g_st.qInit) return -1;
    EnterCriticalSection(&g_st.qLock);
    int n = g_st.qTail - g_st.qHead;
    LeaveCriticalSection(&g_st.qLock);
    return n;
}

// 等这一格上一次的编码结束（= 现在可以安全覆盖它了）。
// 返回 0 = 可以写，-1 = 超时（编码器卡住或会话被回收）。
//
// 判据必须是「**没排队 且 没在编**」，不能只看 slotBusy：帧刚 push 进队列、
// 编码线程还没轮到它的时候 busy 仍是 0，那时放行等于覆盖一个还没编的帧 ——
// 那一帧编出来会是后一帧的内容，成片里出现重复帧和跳帧。
static int VrlFeedWaitSlot(int slot)
{
    if (slot < 0 || slot > 1) return -1;
    if (!g_st.slotDone[slot]) return -1;

    DWORD t0 = GetTickCount();
    for (;;)
    {
        bool inUse = VrlFeedSlotInUse(slot);
        if (!inUse)
        {
            // 空着。把可能残留的信号吃掉（初始就是有信号的），保证下一次
            // 等待等的是新的一轮，而不是被上一次的 SetEvent 骗过去。
            WaitForSingleObject(g_st.slotDone[slot], 0);
            return 0;
        }
        DWORD spent = GetTickCount() - t0;
        if (spent >= 30000)
        {
            Log("FEEDW: 等 slot%d 空出来超时 30s", slot);
            return -1;
        }
        DWORD left = 30000 - spent;
        WaitForSingleObject(g_st.slotDone[slot], left > 50 ? 50 : left);
    }
}

// STOP 之前把队里剩的帧编完。不然最后 1~2 帧被扔，成片比 fed 记的少。
static void VrlFeedDrain()
{
    if (!g_st.thread || !g_st.qInit) return;
    DWORD t0 = GetTickCount();
    for (;;)
    {
        bool busy;
        EnterCriticalSection(&g_st.qLock);
        busy = (g_st.qHead != g_st.qTail);
        LeaveCriticalSection(&g_st.qLock);
        if (!busy && InterlockedCompareExchange(&g_st.slotBusy[0], 0, 0) == 0
                  && InterlockedCompareExchange(&g_st.slotBusy[1], 0, 0) == 0)
            break;
        if (GetTickCount() - t0 > 10000)
        {
            Log("drain: 10s 还没排空，放弃（剩 %d 帧）", VrlFeedPending());
            break;
        }
        Sleep(1);
    }
}

// 独立编码线程。只做三件事：等事件、取槽号、调 VrlEncodeOne。
//
// 关键：它**一次都不碰 D3D 立即上下文**。之前查到的「跨线程必冻」只对
// 「原生线程去调用 Unity 的立即上下文」成立（blit、CopyResource 都是那种死法）；
// NVENC 的设备级函数走的是硬件编码引擎，不经过 D3D 命令队列，因此不会和
// Unity 的渲染线程互等。C# 侧也就不需要每帧回读或中转像素。
static DWORD WINAPI VrlEncThread(LPVOID)
{
    // 退出条件是「队列空 且 不再收帧」，不是「不再收帧」就立刻走 ——
    // 否则 STOP 那一刻还在队里的 1~2 帧会被扔掉，成片少 1~2 帧，
    // 而 .info 里记的 frames 是投递数，时长就对不上了。
    for (;;)
    {
        WaitForSingleObject(g_st.feedEvt, 100);

        int slot = VrlFeedPopBusy();
        if (slot < 0)
        {
            if (!g_st.running) break;
            continue;
        }
        if (slot > 1 || !g_st.regSrc[slot])
        {
            g_st.dropped++;
            if (slot >= 0 && slot <= 1)
            {
                InterlockedExchange(&g_st.slotBusy[slot], 0);
                SetEvent(g_st.slotDone[slot]);
            }
            continue;
        }

        char msg[256];
        msg[0] = '\0';
        if (VrlEncodeOne(g_st.regSrc[slot], msg, sizeof(msg)) != 0)
        {
            // 只记前几次：设备一旦出事，后面每帧都会失败，刷屏没意义
            if (g_st.fedFrames < 8) Log("enc[%d]: %s", slot, msg);
        }

        // 编完就放行 —— 不管成功还是失败。失败了让 STAT/STOP 里的计数去暴露，
        // 在这里死等没有意义（同步喂帧的语义是「这一帧处理过了」，不是「成功了」）。
        InterlockedExchange(&g_st.slotBusy[slot], 0);
        SetEvent(g_st.slotDone[slot]);
    }
    return 0;
}

// 实时版：只把槽号投进邮箱，**一次 D3D 调用都不做**，立刻返回。
//
// 2026-11-17 两次冻结（15:12 用 blit、15:26 用 CopyResource）的共同点：本 DLL 的
// 线程在这一帧里碰了 D3D11 立即上下文。Unity 的渲染线程正用同一个上下文，只要
// 我们的调用需要跟它在飞的命令同步，两边就撞死 —— 实测码流都停在第一帧
// （102400 B / 45056 B），进程 CPU 掉到 0，是阻塞死锁。
//
// 所以这里连 CopyResource 都不做了：C# 把拼好的 SBS 用 Graphics.CopyTexture 搬进
// 一张 typed 的 Texture2D（R8G8B8A8_UNORM），走 Unity 自己的渲染线程；本函数只
// 记下「该编哪张」并 SetEvent。
// 同步编码：在**调用线程**里直接把一帧编出来。
//
// 这是整个方案的核心。调用者是 C# 的 Unity 渲染线程，所以在 VrlEncodeOne
// 返回之前，NVENC 会话、Unity 的立即上下文、发起调用的人，三者是同一个线程。
// 没有任何跨线程共享，也就不存在「A 等 B 释放上下文、B 等 A 放行」的环。
//
// 因此不需要把像素读回 CPU，也不需要额外的 D3D 设备：
// C# 用 Graphics.CopyTexture 把 SBS 搬进 typed UNORM 纹理，注册过就直接编。
static int VrlEncodeNow(int slot, char* out, int cap)
{
    if (!g_st.session || !g_st.running)
    {
        sprintf_s(out, cap, "stream not started");
        return -1;
    }
    if (slot < 0 || slot > 1)
    {
        sprintf_s(out, cap, "slot %d out of range", slot);
        return -2;
    }
    // 优先用共享纹理（设备分开的那条路），没建就退回 SRC 注册的 Unity 纹理。
    NV_ENC_REGISTERED_PTR res = g_st.sharedReg[slot] ? g_st.sharedReg[slot] : g_st.regSrc[slot];
    if (!res)
    {
        sprintf_s(out, cap, "slot %d not registered (send MKSHARED or SRC first)", slot);
        return -3;
    }

    // 共享纹理没有 keyed mutex：Unity 刚在它自己的设备上提交完 CopyTexture，
    // 我们这边就要读同一块显存。D3D11 不会替跨设备共享资源做同步，所以给
    // Unity 的 GPU 队列留一个执行窗口（3070 上 7.4 MB 的拷贝约 0.5 ms）。
    //
    // 这段等待不额外拖慢帧率：C# 本来就在 ENCNOW 上同步等回包，等待只是从
    // 「编码 7.6 ms」变成「2 ms + 编码 7.6 ms」，渲染线程的总阻塞时间不变。
    // 严格的解法是 keyed mutex（需要 NT handle，Unity 的 CreateExternalTexture
    // 只吃 legacy handle，走不通），所以先用时间窗把撕裂窗口压到最小。
    if (g_st.sharedReg[slot]) Sleep(2);

    int rc = VrlEncodeOne(res, out, cap);
    if (rc == 0) g_st.fedFrames++;
    return rc;}

static int VrlStreamFeed(unsigned long long ptr, char* out, int cap, bool sync)
{
    if (!g_st.session || !g_st.running)
    {
        sprintf_s(out, cap, "stream not started");
        return -1;
    }

    int slot = -1;
    for (int i = 0; i < 2; i++)
    {
        if (g_st.srcPtr[i] && (unsigned long long)g_st.srcPtr[i] == ptr)
        {
            slot = i;
            break;
        }
    }
    if (slot < 0)
    {
        sprintf_s(out, cap, "unregistered texture %llX", ptr);
        return -2;
    }

    // 帧率闸门：把「渲染出来的帧」压成「恒定目标帧率」再送编码器。
    //
    // 不压的话，VaM 跑多少帧就发多少帧（44~50 之间摇摆），而 SPS 里声明的帧率
    // 是个定值。播放器按声明帧率排播放时间轴，收到的却少于预期 —— 时间轴一直
    // 欠账，缓冲就永远填不满（Pico 那个「一直缓冲」很可能就是这个）。压成恒定
    // 帧率后，时间轴稳定，解码器也不再被不规律间隔折腾。
    //
    // 同步喂帧（FEEDS）必须跳过这段：它的节奏由编码器决定，一秒一帧也好，
    // 按墙钟算出来的 nextFeedSec 只会在下一次投递时把这一帧判成「太早」丢掉。
    if (!sync && g_st.fps > 0)
    {
        double nowSec = VrlNowSec();
        double step = 1.0 / (double)g_st.fps;
        if (nowSec < g_st.nextFeedSec)
        {
            g_st.throttled++;
            return 0;                      // 这一帧直接丢，连邮箱都不进
        }
        // 正常就往后推一格；落后超过两格（卡过一次）就重新对齐，别追帧
        if (nowSec - g_st.nextFeedSec > step * 2.0) g_st.nextFeedSec = nowSec + step;
        else g_st.nextFeedSec += step;
    }

    // 投递。**这里不等编码**（2026-12-04 改）。
    //
    // 上一版在这里 WaitForSingleObject 等这一帧编完，一行代码把 GPU 的两套
    // 引擎串成了串行：主线程在 Update 里等编码期间，本帧的渲染命令还没提交，
    // 3D 引擎空转。实测 8K：enc 35.3 ms、18.0 fps（55.5 ms/帧），而 35 ms 里
    // GPU 的 3D 部分是闲着的。现在「等」挪到了 C# 覆盖这一格之前（FEEDW），
    // 编 A 的同时主线程已经在渲下一帧，帧时间变成 max(编码, 渲染)。
    //
    // 顺序仍然是一帧不丢：队列保证投递顺序 = 编码顺序；C# 在覆盖某一格之前
    // 必须等这一格上一轮编完，所以不会被覆盖掉还在读的纹理。
    if (sync)
    {
        VrlFeedPush(slot);
    }
    else
    {
        // 异步（推流）：这一格正在被编码线程读，或者已经排在队里 —— 这一帧
        // 丢掉。**不能覆盖正在读的纹理**，否则编码器读到一半像素被改写，
        // 成片里会出现半帧撕裂。实时流丢帧无所谓，撕裂很难看。
        if (VrlFeedSlotInUse(slot))
        {
            g_st.dropped++;
        }
        else
        {
            VrlFeedPush(slot);
        }
    }
    g_st.fedFrames++;

    sprintf_s(out, cap, "%u %u", g_st.fedFrames, g_st.dropped);
    return 0;
}

// 诊断用：打印某台设备所在适配器的名字与 LUID。
//
// OpenSharedResource1 返回 E_INVALIDARG 时，除了「handle 不是 NT handle」，另一条
// documented 原因是「资源与目标设备不在同一块适配器上」。而 VrlCreateOwnDevice
// 里打印的是 Unity 那边的 LUID（want.AdapterLuid），自建设备真正落在哪块卡上
// 从来没验证过，所以这里补上真凭实据。
static void VrlLogAdapterOf(const char* tag, ID3D11Device* dev)
{
    if (!dev) { Log("%s adapter: (null device)", tag); return; }

    IDXGIDevice* dx = nullptr;
    if (FAILED(dev->QueryInterface(__uuidof(IDXGIDevice), (void**)&dx)) || !dx)
    {
        Log("%s adapter: no IDXGIDevice", tag);
        return;
    }
    IDXGIAdapter* ad = nullptr;
    if (FAILED(dx->GetAdapter(&ad)) || !ad)
    {
        dx->Release();
        Log("%s adapter: GetAdapter failed", tag);
        return;
    }
    DXGI_ADAPTER_DESC ds;
    ZeroMemory(&ds, sizeof(ds));
    if (SUCCEEDED(ad->GetDesc(&ds)))
    {
        char name[256] = { 0 };
        WideToUtf8(ds.Description, name, sizeof(name));
        Log("%s adapter: %s vendor=0x%04X dev=0x%04X luid=%08X:%08X",
            tag, name, (unsigned)ds.VendorId, (unsigned)ds.DeviceId,
            (unsigned)ds.AdapterLuid.HighPart, (unsigned)ds.AdapterLuid.LowPart);
    }
    else
    {
        Log("%s adapter: GetDesc failed", tag);
    }
    ad->Release();
    dx->Release();
}

// 用一台指定的设备去开同一份共享 handle，只记 HRESULT。
// 用来分辨「handle 有问题」还是「这台设备的构造方式有问题」。
static void VrlProbeOpen(const char* tag, ID3D11Device* opener, HANDLE hs)
{
    if (!opener || !hs) { Log("probe %s: (no device or handle)", tag); return; }

    ID3D11Device1* d1 = nullptr;
    if (FAILED(opener->QueryInterface(__uuidof(ID3D11Device1), (void**)&d1)) || !d1)
    {
        Log("probe %s: no ID3D11Device1", tag);
        return;
    }
    ID3D11Texture2D* t = nullptr;
    HRESULT hr = d1->OpenSharedResource1(hs, __uuidof(ID3D11Texture2D), (void**)&t);
    Log("probe %s: hr=0x%08X", tag, (unsigned)hr);
    if (t) t->Release();
    d1->Release();
}

// 在某台设备上打开共享纹理，成功则把引用交出去（调用者负责 Release）。
static HRESULT VrlOpenSharedOn(ID3D11Device* dev, HANDLE hs, ID3D11Texture2D** out)
{
    *out = nullptr;
    if (!dev || !hs) return E_POINTER;

    ID3D11Device1* d1 = nullptr;
    if (FAILED(dev->QueryInterface(__uuidof(ID3D11Device1), (void**)&d1)) || !d1)
        return E_NOINTERFACE;

    HRESULT hr = d1->OpenSharedResource1(hs, __uuidof(ID3D11Texture2D), (void**)out);
    d1->Release();
    return hr;
}

// 「不指定 adapter」的默认设备。和 SRC 里 probe fresh/default 完全同一条路径，
// 实测每次都能打开共享纹理。只在主路径失败时作为退路，单卡机器上它和指定
// adapter 建出来的设备落在同一块 GPU 上。
static int VrlCreateDefaultDevice(char* out, int cap)
{
    if (g_ownDev && g_ownCtx) return 0;

    D3D_FEATURE_LEVEL got = D3D_FEATURE_LEVEL_11_0;
    ID3D11Device* d = nullptr;
    ID3D11DeviceContext* c = nullptr;

    // 第一发精确复刻 probe fresh/default 的调用参数（flags=0、不给 feature level
    // 数组）—— 那是目前唯一 100% 打开过共享纹理的建法。设备层不需要 BGRA_SUPPORT，
    // 我们的纹理是 RGBA8。
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0,
        nullptr, 0, D3D11_SDK_VERSION, &d, &got, &c);

    if (FAILED(hr) || !d || !c)
    {
        if (d) { d->Release(); d = nullptr; }
        if (c) { c->Release(); c = nullptr; }
        // 再退一步：带 BGRA + 11_1/11_0
        D3D_FEATURE_LEVEL lv[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
        got = D3D_FEATURE_LEVEL_11_0;
        hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, lv, ARRAYSIZE(lv), D3D11_SDK_VERSION,
            &d, &got, &c);
    }
    if (FAILED(hr) || !d || !c)
    {
        if (d) d->Release();
        if (c) c->Release();
        sprintf_s(out, cap, "D3D11CreateDevice(default) failed hr=0x%08X", (unsigned)hr);
        return -1;
    }

    g_ownDev = d;
    g_ownCtx = c;
    Log("own device: created DEFAULT (no adapter) feature level 0x%X", (unsigned)got);
    return 0;
}

// 把一张 Unity 侧的 textured 纹理注册给 NVENC。START 之后由 C# 发
// `SRC <hex ptr>` 调用，两次（双缓冲）。返回槽号，失败为负。
//
// 必须是 typed 的 R8G8B8A8_UNORM(28)：NVENC 拒收 typeless（实测 TYPELESS+ABGR
// -> UNSUPPORTED_PARAM），而 Unity 的 RenderTexture 天生是 typeless(27)，
// 所以 C# 要先 CopyTexture 到 `new Texture2D(w,h,RGBA32,false,true)`。
static int VrlRegisterSource(unsigned long long ptr, char* out, int cap)
{
    // 注意：这里**不能**要求 g_st.session 已存在。方向 1 的整个要点就是
    // 「先 open 共享资源、后建 NVENC 会话」，第一张 SRC 时 session 必然还是空的。
    if (!g_st.running || g_st.w < 64 || g_st.h < 64)
    {
        sprintf_s(out, cap, "stream not started");
        return -1;
    }

    ID3D11Texture2D* tex = reinterpret_cast<ID3D11Texture2D*>((uintptr_t)ptr);
    if (!tex)
    {
        sprintf_s(out, cap, "SRC <null>");
        return -2;
    }

    for (int i = 0; i < 2; i++)
        if (g_st.srcPtr[i] && (unsigned long long)g_st.srcPtr[i] == ptr)
            return i;

    D3D11_TEXTURE2D_DESC d;
    ZeroMemory(&d, sizeof(d));
    tex->GetDesc(&d);
    if (d.Format != DXGI_FORMAT_R8G8B8A8_UNORM)
    {
        sprintf_s(out, cap, "SRC fmt=%u %ux%u (need R8G8B8A8_UNORM=28)",
            (unsigned)d.Format, d.Width, d.Height);
        return -3;
    }
    if ((int)d.Width != g_st.w || (int)d.Height != g_st.h)
    {
        sprintf_s(out, cap, "SRC %ux%u != stream %dx%d",
            d.Width, d.Height, g_st.w, g_st.h);
        return -4;
    }

    int slot = -1;
    for (int i = 0; i < 2; i++)
        if (!g_st.ownSrcTex[i]) { slot = i; break; }
    if (slot < 0)
    {
        sprintf_s(out, cap, "SRC slots full");
        return -5;
    }

    // 纹理必须带 MISC_SHARED_NTHANDLE（InstallTexHook 打的标志）。没有就说明
    // hook 没生效 —— 那就不能退回「用 Unity 设备的纹理注册」，那条路两次
    // 死在第 5 帧（15:44、17:52），直接报错比撞死好。
    if (!(d.MiscFlags & D3D11_RESOURCE_MISC_SHARED_NTHANDLE))
    {
        sprintf_s(out, cap, "no SHARED_NTHANDLE (hook 未生效, MiscFlags=0x%X)", d.MiscFlags);
        return -7;
    }
    if (!g_ownDev)
    {
        sprintf_s(out, cap, "no own device");
        return -8;
    }

    // 取 NT handle，在自建设备上开一份，注册给 NVENC。两份指向同一块显存：
    // Unity 那份照原样写，NVENC 那份照原样读，中间没有任何拷贝。
    ID3D11Texture2D* ownTex = nullptr;
    {
        ID3D11Device* texDev = nullptr;
        tex->GetDevice(&texDev);
        Log("SRC: tex=%p unityDev=%p ownDev=%p", tex, texDev, g_ownDev);
        VrlLogAdapterOf("unity", texDev);
        VrlLogAdapterOf("own", g_ownDev);

        IDXGIResource1* r1 = nullptr;
        if (FAILED(tex->QueryInterface(__uuidof(IDXGIResource1), (void**)&r1)) || !r1)
        {
            if (texDev) texDev->Release();
            sprintf_s(out, cap, "no IDXGIResource1");
            return -9;
        }
        HANDLE hs = nullptr;
        HRESULT hr = r1->CreateSharedHandle(nullptr,
            DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &hs);
        r1->Release();
        if (FAILED(hr) || !hs)
        {
            if (texDev) texDev->Release();
            sprintf_s(out, cap, "CreateSharedHandle hr=0x%08X", (unsigned)hr);
            return -10;
        }
        Log("SRC: CreateSharedHandle ok handle=%p", hs);

        // 先在同一台设备（Unity 的）上开一次。这一步成功、下一步失败，
        // 就说明 handle 是好的、锅在跨设备/跨适配器；两步都失败就是 handle 本身有问题。
        if (texDev)
        {
            ID3D11Device1* sd = nullptr;
            if (SUCCEEDED(texDev->QueryInterface(__uuidof(ID3D11Device1), (void**)&sd)) && sd)
            {
                ID3D11Texture2D* probe = nullptr;
                HRESULT h1 = sd->OpenSharedResource1(hs, __uuidof(ID3D11Texture2D), (void**)&probe);
                Log("SRC: OpenSharedResource1(same dev) hr=0x%08X tex=%p", (unsigned)h1, probe);
                if (probe) probe->Release();
                sd->Release();
            }
        }

        ID3D11Texture2D* got = nullptr;
        HRESULT hr2 = VrlOpenSharedOn(g_ownDev, hs, &got);
        Log("SRC: open on ownDev hr=0x%08X tex=%p", (unsigned)hr2, got);

        if (FAILED(hr2) || !got)
        {
            // 退路：换成「不指定 adapter」的默认设备再开一次。probe 里
            // fresh/default 每次都能开，说明这条建法对这份 handle 是通的。
            // 只有在还没建 NVENC 会话时才允许换设备（会话是绑在设备上的），
            // 所以这张必须是第一张。
            if (!g_st.session)
            {
                Log("SRC: retrying with fresh DEFAULT device as g_ownDev");
                VrlDestroyOwnDevice();
                char dmsg[160];
                dmsg[0] = '\0';
                if (VrlCreateDefaultDevice(dmsg, sizeof(dmsg)) == 0)
                    hr2 = VrlOpenSharedOn(g_ownDev, hs, &got);
                else
                    Log("SRC: default device create failed: %s", dmsg);
                Log("SRC: open on default device hr=0x%08X tex=%p", (unsigned)hr2, got);
            }
        }

        if (FAILED(hr2) || !got)
        {
            // 两种建法都开不了，再打一轮对照把「handle 坏」和「设备建法」分开。
            Log("SRC: both openers failed, bisecting...");

            D3D_FEATURE_LEVEL pf = D3D_FEATURE_LEVEL_11_0;
            ID3D11Device* pd = nullptr;
            ID3D11DeviceContext* pc = nullptr;
            if (SUCCEEDED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0,
                nullptr, 0, D3D11_SDK_VERSION, &pd, &pf, &pc)) && pd)
            {
                VrlProbeOpen("fresh/default", pd, hs);
                pd->Release();
            }
            if (pc) pc->Release();

            {
                IDXGIAdapter* ad = nullptr;
                if (texDev)
                {
                    IDXGIDevice* dx = nullptr;
                    if (SUCCEEDED(texDev->QueryInterface(__uuidof(IDXGIDevice), (void**)&dx)) && dx)
                    {
                        dx->GetAdapter(&ad);
                        dx->Release();
                    }
                }
                if (ad)
                {
                    D3D_FEATURE_LEVEL lv[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
                    ID3D11Device* pe = nullptr;
                    ID3D11DeviceContext* pec = nullptr;
                    pf = D3D_FEATURE_LEVEL_11_0;
                    if (SUCCEEDED(D3D11CreateDevice(ad, D3D_DRIVER_TYPE_UNKNOWN, nullptr,
                        D3D11_CREATE_DEVICE_BGRA_SUPPORT, lv, 2, D3D11_SDK_VERSION,
                        &pe, &pf, &pec)) && pe)
                    {
                        VrlProbeOpen("fresh/adapter+bgra", pe, hs);
                        pe->Release();
                    }
                    if (pec) pec->Release();
                    ad->Release();
                }
            }

            Log("bisect done");
            if (texDev) texDev->Release();
            CloseHandle(hs);
            sprintf_s(out, cap, "OpenSharedResource1 hr=0x%08X (own+default both failed)",
                (unsigned)hr2);
            return -12;
        }

        ownTex = got;
        if (texDev) texDev->Release();
        CloseHandle(hs);
    }

    g_st.ownSrcTex[slot] = ownTex;
    g_st.srcTex[slot] = tex;
    g_st.srcPtr[slot] = (LONG64)ptr;
    g_st.regSrc[slot] = nullptr;

    Log("SRC[%d]: opened on ownDev (no NVENC session yet), pending register", slot);

    // 两张都 open 完之后才建会话。C# 固定发两条 SRC（双缓冲），所以第二条一定
    // 是在两张纹理都已 open 的状态下到达这里的。
    int opened = (g_st.ownSrcTex[0] ? 1 : 0) + (g_st.ownSrcTex[1] ? 1 : 0);
    if (opened < 2)
    {
        sprintf_s(out, cap, "%d", slot);
        return slot;
    }

    char emsg[256];
    emsg[0] = '\0';
    if (VrlNvencUp(emsg, sizeof(emsg)) != 0)
    {
        sprintf_s(out, cap, "nvenc up: %s", emsg);
        return -14;
    }

    // 会话就绪，把两张共享纹理一起注册。注册之后 NVENC 直接读这两块显存。
    for (int i = 0; i < 2; i++)
    {
        if (!g_st.ownSrcTex[i] || g_st.regSrc[i]) continue;

        NV_ENC_REGISTER_RESOURCE rr;
        ZeroMemory(&rr, sizeof(rr));
        rr.version = NV_ENC_REGISTER_RESOURCE_VER;
        rr.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
        rr.width = (uint32_t)g_st.w;
        rr.height = (uint32_t)g_st.h;
        rr.pitch = 0;
        rr.subResourceIndex = 0;
        rr.resourceToRegister = g_st.ownSrcTex[i];
        rr.bufferFormat = NV_ENC_BUFFER_FORMAT_ABGR;   // R8G8B8A8 在 NVENC 里是 ABGR
        rr.bufferUsage = NV_ENC_INPUT_IMAGE;
        NVENCSTATUS st = g_st.nv.nvEncRegisterResource(g_st.session, &rr);
        if (st != NV_ENC_SUCCESS)
        {
            sprintf_s(out, cap, "RegisterResource[%d] -> %s", i, NvStatusStr(st));
            return -13;
        }
        g_st.regSrc[i] = rr.registeredResource;
        Log("SRC[%d]: registered to NVENC ok", i);
    }

    sprintf_s(out, cap, "%d", slot);
    return slot;
}

// 独立编码线程已删除：编码改为 C# 在同一帧里通过 ENCNOW 同步触发，
// 不再有第二个线程碰 D3D 上下文。

// ---------------------------------------------------------------- 内容诊断
//
// 码流全是纯灰（68 字节/帧）时要分清两种可能：
//   A. Unity 写进 feedTex 的内容就是灰的（渲染 / CopyTexture 没生效）；
//   B. Unity 写得没问题，但 ownDev 那一侧读不到（跨设备共享的同步问题）。
//
// 所以做两条读回：`DUMPU <slot>` 用 Unity 自己的设备读 Unity 纹理，
// `DUMP <slot>` 用自建设备读 OpenSharedResource1 打开的那份。
// 两份 BMP 都写到 g_dir，直接对比即可定性。
//
// DUMPU 会用到 g_context（Unity 的立即上下文），因此只能由 C# 在渲染线程上
// 同步调用 —— 和 ENCNOW 同一个安全前提，绝不能在别的线程里调。
static int VrlDumpSwizzle(int slot, int useUnity, char* out, int cap)
{
    if (slot < 0 || slot > 1)
    {
        sprintf_s(out, cap, "slot %d out of range", slot);
        return -1;
    }

    ID3D11Texture2D* tex = useUnity ? g_st.srcTex[slot] : g_st.ownSrcTex[slot];
    ID3D11Device* dev = useUnity ? g_device : g_ownDev;
    ID3D11DeviceContext* ctx = useUnity ? g_context : g_ownCtx;

    if (!tex) { sprintf_s(out, cap, "slot %d not bound", slot); return -2; }
    if (!dev || !ctx) { sprintf_s(out, cap, "no device/context"); return -3; }

    D3D11_TEXTURE2D_DESC d;
    ZeroMemory(&d, sizeof(d));
    tex->GetDesc(&d);

    D3D11_TEXTURE2D_DESC sd = d;
    sd.Usage = D3D11_USAGE_STAGING;
    sd.BindFlags = 0;
    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    sd.MiscFlags = 0;
    sd.MipLevels = 1;
    sd.ArraySize = 1;
    sd.SampleDesc.Count = 1;
    sd.SampleDesc.Quality = 0;

    ID3D11Texture2D* stg = nullptr;
    HRESULT hr = dev->CreateTexture2D(&sd, nullptr, &stg);
    if (FAILED(hr) || !stg)
    {
        sprintf_s(out, cap, "CreateTexture2D(staging) hr=0x%08X", (unsigned)hr);
        return -4;
    }

    ctx->CopyResource(stg, tex);

    D3D11_MAPPED_SUBRESOURCE m;
    ZeroMemory(&m, sizeof(m));
    hr = ctx->Map(stg, 0, D3D11_MAP_READ, 0, &m);
    if (FAILED(hr) || !m.pData)
    {
        stg->Release();
        sprintf_s(out, cap, "Map hr=0x%08X", (unsigned)hr);
        return -5;
    }

    // 粗采样算平均，顺便看极值：全灰画面的 max-min 会是 0
    const unsigned char* p = (const unsigned char*)m.pData;
    unsigned long long sr = 0, sg = 0, sb = 0;
    unsigned n = 0;
    unsigned char mn = 255, mx = 0;
    UINT stepX = d.Width / 64 ? d.Width / 64 : 1;
    UINT stepY = d.Height / 64 ? d.Height / 64 : 1;

    for (UINT y = 0; y < d.Height; y += stepY)
    {
        const unsigned char* row = p + (size_t)y * m.RowPitch;
        for (UINT x = 0; x < d.Width; x += stepX)
        {
            const unsigned char* q = row + (size_t)x * 4;
            sr += q[0]; sg += q[1]; sb += q[2];
            if (q[0] < mn) mn = q[0];
            if (q[0] > mx) mx = q[0];
            n++;
        }
    }

    // 存一份 32bpp BMP，肉眼/截图都能直接看
    char path[MAX_PATH];
    sprintf_s(path, sizeof(path), "%sVRLive_dump_%c%d.bmp", g_dir,
        useUnity ? 'u' : 'o', slot);

    bool wrote = false;
    {
        DWORD rowBytes = d.Width * 4;
        DWORD imgBytes = rowBytes * d.Height;
        BITMAPFILEHEADER fh;
        BITMAPINFOHEADER ih;
        ZeroMemory(&fh, sizeof(fh));
        ZeroMemory(&ih, sizeof(ih));
        fh.bfType = 0x4D42;
        fh.bfOffBits = sizeof(fh) + sizeof(ih);
        fh.bfSize = fh.bfOffBits + imgBytes;
        ih.biSize = sizeof(ih);
        ih.biWidth = (LONG)d.Width;
        ih.biHeight = -(LONG)d.Height;   // top-down
        ih.biPlanes = 1;
        ih.biBitCount = 32;
        ih.biCompression = BI_RGB;
        ih.biSizeImage = imgBytes;

        FILE* f = nullptr;
        if (fopen_s(&f, path, "wb") == 0 && f)
        {
            fwrite(&fh, sizeof(fh), 1, f);
            fwrite(&ih, sizeof(ih), 1, f);
            for (UINT y = 0; y < d.Height; y++)
                fwrite((const unsigned char*)m.pData + (size_t)y * m.RowPitch, 1, rowBytes, f);
            fclose(f);
            wrote = true;
        }
        else if (f)
        {
            fclose(f);
        }
    }

    ctx->Unmap(stg, 0);
    stg->Release();

    sprintf_s(out, cap, "%s avg=(%u,%u,%u) rmin=%u rmax=%u bmp=%s",
        useUnity ? "unity" : "shared",
        n ? (unsigned)(sr / n) : 0u,
        n ? (unsigned)(sg / n) : 0u,
        n ? (unsigned)(sb / n) : 0u,
        mn, mx, wrote ? path : "(write failed)");
    return 0;
}

// 在自建设备上建两张共享纹理，把 shared handle 交出去。
//
// 这是「设备分开 + 零拷贝」的接缝：原生在 g_ownDev 上建 MISC_SHARED 纹理并
// 注册给 NVENC，C# 拿 handle 用 Texture2D.CreateExternalTexture 包装成 Unity
// 纹理（Unity 内部 OpenSharedResource，映射到同一块显存），之后照常
// Graphics.CopyTexture 写入。像素全程没离开显存，Unity 的 device 也不再被
// NVENC 牵连。
static int VrlMkShared(int w, int h, char* out, int cap)
{
    if (!g_st.session || !g_st.nv.nvEncRegisterResource)
    {
        sprintf_s(out, cap, "stream not started");
        return -1;
    }
    if (!g_ownDev)
    {
        sprintf_s(out, cap, "own device missing");
        return -2;
    }
    if (w < 64 || h < 64 || (w & 1) || (h & 1))
    {
        sprintf_s(out, cap, "bad size %dx%d (need even, >=64)", w, h);
        return -3;
    }

    for (int i = 0; i < 2; i++)
    {
        D3D11_TEXTURE2D_DESC d;
        ZeroMemory(&d, sizeof(d));
        d.Width = (UINT)w;
        d.Height = (UINT)h;
        d.MipLevels = 1;
        d.ArraySize = 1;
        d.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        d.SampleDesc.Count = 1;
        d.Usage = D3D11_USAGE_DEFAULT;
        d.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        d.MiscFlags = D3D11_RESOURCE_MISC_SHARED;   // legacy handle，Unity 的 OpenSharedResource 认

        HRESULT hr = g_ownDev->CreateTexture2D(&d, nullptr, &g_st.sharedTex[i]);
        if (FAILED(hr))
        {
            sprintf_s(out, cap, "CreateShared[%d] hr=0x%08X", i, (unsigned)hr);
            VrlStreamClose();
            return -4;
        }

        IDXGIResource* res = nullptr;
        if (FAILED(g_st.sharedTex[i]->QueryInterface(__uuidof(IDXGIResource), (void**)&res)) || !res)
        {
            sprintf_s(out, cap, "QueryInterface(IDXGIResource)[%d] failed", i);
            VrlStreamClose();
            return -5;
        }
        HANDLE hs = nullptr;
        hr = res->GetSharedHandle(&hs);
        res->Release();
        if (FAILED(hr) || !hs)
        {
            sprintf_s(out, cap, "GetSharedHandle[%d] hr=0x%08X", i, (unsigned)hr);
            VrlStreamClose();
            return -6;
        }
        g_st.sharedHandle[i] = hs;

        NV_ENC_REGISTER_RESOURCE rr;
        ZeroMemory(&rr, sizeof(rr));
        rr.version = NV_ENC_REGISTER_RESOURCE_VER;
        rr.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
        rr.width = (uint32_t)w;
        rr.height = (uint32_t)h;
        rr.pitch = 0;
        rr.subResourceIndex = 0;
        rr.resourceToRegister = g_st.sharedTex[i];
        rr.bufferFormat = NV_ENC_BUFFER_FORMAT_ABGR;   // R8G8B8A8 在 NVENC 里是 ABGR
        rr.bufferUsage = NV_ENC_INPUT_IMAGE;
        NVENCSTATUS st = g_st.nv.nvEncRegisterResource(g_st.session, &rr);
        if (st != NV_ENC_SUCCESS)
        {
            sprintf_s(out, cap, "RegisterResource[%d] -> %s", i, NvStatusStr(st));
            VrlStreamClose();
            return -7;
        }
        g_st.sharedReg[i] = rr.registeredResource;
    }

    g_st.sharedW = w;
    g_st.sharedH = h;

    // 第二份：在 Unity 的设备上把同一个 handle 打开成本设备的纹理对象。
    // 这一步是「零拷贝」能落到 Unity 手里的唯一合法途径 —— 跨设备的资源
    // 必须各自 OpenSharedResource，直接把资源指针递过去 D3D11 会拒绝。
    if (!g_device)
    {
        sprintf_s(out, cap, "no Unity device (send PTR first)");
        VrlStreamClose();
        return -8;
    }
    for (int i = 0; i < 2; i++)
    {
        HRESULT hr = g_device->OpenSharedResource(g_st.sharedHandle[i],
            __uuidof(ID3D11Texture2D), (void**)&g_st.unityTex[i]);
        if (FAILED(hr) || !g_st.unityTex[i])
        {
            sprintf_s(out, cap, "OpenSharedResource[%d] hr=0x%08X", i, (unsigned)hr);
            VrlStreamClose();
            return -9;
        }
    }

    Log("shared texture: %dx%d, handles %llX %llX, unity tex %llX %llX", w, h,
        (unsigned long long)(uintptr_t)g_st.sharedHandle[0],
        (unsigned long long)(uintptr_t)g_st.sharedHandle[1],
        (unsigned long long)(uintptr_t)g_st.unityTex[0],
        (unsigned long long)(uintptr_t)g_st.unityTex[1]);
    sprintf_s(out, cap, "%llX %llX",
        (unsigned long long)(uintptr_t)g_st.unityTex[0],
        (unsigned long long)(uintptr_t)g_st.unityTex[1]);
    return 0;
}

static int VrlStreamStop(char* out, int cap)
{
    if (!g_st.session)
    {
        sprintf_s(out, cap, "stream not started");
        return -1;
    }

    // 先把队里剩的帧编完再统计。流水线深度是 2，STOP 那一刻最多还有 2 帧
    // 在途 —— 不排空的话成片比 fed 记的少 1~2 帧，容器时长和音频对不上。
    VrlFeedDrain();

    unsigned n = g_st.frames;
    unsigned fed = g_st.fedFrames;
    unsigned drop = g_st.dropped;
    unsigned skip = g_st.throttled;
    long long by = g_st.bytes;
    double em = n ? g_st.encMs / n : 0.0;
    double cm = (n || fed) ? g_st.copyMs / (n > fed ? n : fed) : 0.0;

    LARGE_INTEGER t1;
    if (g_st.tLast.QuadPart) t1 = g_st.tLast;
    else QueryPerformanceCounter(&t1);
    double secs = (g_st.fq.QuadPart && g_st.t0.QuadPart)
        ? (double)(t1.QuadPart - g_st.t0.QuadPart) / (double)g_st.fq.QuadPart : 0.0;

    // 边车文件：真实帧数 / 真实耗时 / 真实平均帧率。
    //
    // 视频是按「帧号 × 1/串流帧率」记时的，而真实渲染速度未必等于面板上那个
    // 串流帧率 —— 尤其不开 Time.captureFramerate 时，动画和音频都按真实时间
    // 走，只有视频时间轴按固定帧率算，两边会差出一个比例（实测 18.4fps 渲染、
    // 帧率写 60，视频比音频快 3.2 倍）。封装 mp4 时拿这里的 fps 当 -r，
    // 速度就自动对上，不用用户去猜该填多少。
    if (g_st.outMode == 0 && g_st.outPath[0])
    {
        char side[MAX_PATH];
        strcpy_s(side, sizeof(side), g_st.outPath);
        char* sdot = strrchr(side, '.');
        if (sdot) *sdot = '\0';
        strcat_s(side, sizeof(side), ".info");

        FILE* sf = nullptr;
        if (fopen_s(&sf, side, "wb") == 0 && sf)
        {
            // fps  = 真实渲染速度（帧数 / 墙钟）。开 Time.captureFramerate 之前，
            //        封装时就该用它当 -r，成片速度和音频自然对上。
            // nominal = 录制时锁定的帧率（START 传进来的那个）。开了帧率锁定之后，
            //        动画是按这个速率一帧一帧推的，视频时间轴也是「帧号 × 1/nominal」，
            //        所以容器帧率必须用 nominal —— 用 fps 会把 53 秒的动画摊成 187 秒，
            //        表现为 3.5 倍慢放（2026-11-20 18:10 那次就是这么录坏的）。
            fprintf(sf, "frames=%u\nseconds=%.3f\nfps=%.6f\nnominal=%d\n",
                n, secs, secs > 0.001 ? n / secs : 0.0, g_st.fps);
            fclose(sf);
        }
    }

    VrlStreamClose();
    sprintf_s(out, cap,
        "%u frames %.2f MB enc %.1f ms blit %.2f ms | fed %u drop %u skip %u  %.1f fps out",
        n, by / 1048576.0, em, cm, fed, drop, skip,
        secs > 0.0 ? n / secs : 0.0);
    return 0;
}

// 直接从 Unity 纹理读回一小块像素，用来确认「数据真的到了 GPU 上」。
// 全 0 就是没内容（纹理是黑的，或者 Unity 还没渲染）。
static int VrlTexProbe(unsigned long long ptr, char* out, int cap)
{
    if (!g_device || !g_context)
    {
        sprintf_s(out, cap, "no D3D11 device");
        return -1;
    }

    ID3D11Texture2D* src = reinterpret_cast<ID3D11Texture2D*>((uintptr_t)ptr);
    D3D11_TEXTURE2D_DESC sd;
    ZeroMemory(&sd, sizeof(sd));
    src->GetDesc(&sd);

    const UINT PW = 64, PH = 64;
    if (sd.Width < PW || sd.Height < PH)
    {
        sprintf_s(out, cap, "texture too small %ux%u", sd.Width, sd.Height);
        return -2;
    }

    D3D11_TEXTURE2D_DESC d;
    ZeroMemory(&d, sizeof(d));
    d.Width = PW;
    d.Height = PH;
    d.MipLevels = 1;
    d.ArraySize = 1;
    d.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    d.SampleDesc.Count = 1;
    d.Usage = D3D11_USAGE_STAGING;
    d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;

    ID3D11Texture2D* stage = nullptr;
    HRESULT hr = g_device->CreateTexture2D(&d, nullptr, &stage);
    if (FAILED(hr))
    {
        sprintf_s(out, cap, "CreateTexture2D(staging) hr=0x%08X", (unsigned)hr);
        return -3;
    }

    D3D11_BOX box;
    box.left = sd.Width / 2 - PW / 2;
    box.right = box.left + PW;
    box.top = sd.Height / 2 - PH / 2;
    box.bottom = box.top + PH;
    box.front = 0;
    box.back = 1;

    g_context->CopySubresourceRegion(stage, 0, 0, 0, 0, src, 0, &box);

    D3D11_MAPPED_SUBRESOURCE m;
    ZeroMemory(&m, sizeof(m));
    hr = g_context->Map(stage, 0, D3D11_MAP_READ, 0, &m);
    if (FAILED(hr))
    {
        stage->Release();
        sprintf_s(out, cap, "Map(staging) hr=0x%08X", (unsigned)hr);
        return -4;
    }

    unsigned long long sum[3] = { 0, 0, 0 };
    int mn[3] = { 255, 255, 255 }, mx[3] = { 0, 0, 0 };
    for (UINT y = 0; y < PH; y++)
    {
        const unsigned char* row = (const unsigned char*)m.pData + (size_t)y * m.RowPitch;
        for (UINT x = 0; x < PW; x++)
        {
            for (int c = 0; c < 3; c++)
            {
                int v = row[x * 4 + c];
                sum[c] += v;
                if (v < mn[c]) mn[c] = v;
                if (v > mx[c]) mx[c] = v;
            }
        }
    }
    g_context->Unmap(stage, 0);
    stage->Release();

    int n = (int)(PW * PH);
    sprintf_s(out, cap, "%ux%u fmt=%d | center %dx%d  R %d..%d avg %d  G %d..%d avg %d  B %d..%d avg %d",
        sd.Width, sd.Height, (int)sd.Format, PW, PH,
        mn[0], mx[0], (int)(sum[0] / n),
        mn[1], mx[1], (int)(sum[1] / n),
        mn[2], mx[2], (int)(sum[2] / n));
    return 0;
}

// ── 退出唤醒器 ────────────────────────────────────────────────────────────
//
// 2026-11-20 实机定位：VaM 退出卡死（窗口不响应、CPU 冻结、句柄每秒 +30）
// 的现场是 mono_unity_jit_cleanup -> mono_thread_suspend_all_other_threads
// 永远等不齐，因为场景里 VAMLaunch 插件（hazmhox.vamlaunch.2）的收包线程
// 永久停在 UdpClient.Receive -> WS2_32!recvfrom 上。那条线程只有
// VAMLaunch.OnDestroy -> VAMLaunchNetwork.Stop() 才会被关掉，而实测退出时
// 那个 OnDestroy 一次都没跑（日志里没有 "Shutting down VAM Launch network."）。
//
// 只要往它监听的 UDP 端口发一个包，recvfrom 就会返回，线程回到托管代码，
// mono 立刻能挂起它，进程当场退出 —— 这个机制实测复现了两次。
//
// 补充证据（13:46 那次）：C# 侧编译失败、插件根本没加载，VaM 照样卡死在同一个
// 位置（UDP 15600 开着、零 TCP、线程停在 recvfrom）。所以这是那个插件 + VaM
// 退出流程自身的问题，不是我们引入的；我们只是「顺手」把它救出来。
//
// 因此这里不针对任何具体插件、不写死端口、也不去改别人的状态（早先那版反射调
// VAMLaunch.OnDestroy 的做法已删除）。做法是枚举本进程自己的全部 UDP 套接字，
// 各发一个空包 —— 通用，而且对功能零影响。
//
// 为什么用原生线程发起：mono 请求挂起时会把所有托管线程一起停掉，托管侧
// 的定时器/线程正好会在需要发包的那一刻被冻住，形成二次死锁。原生线程不受
// 影响，最可靠。
static volatile LONG g_kickStarted = 0;

// 把本进程持有的每一个 UDP 套接字各捅一个空包，返回捅到的个数。
//
// 目的不是通信，是让所有停在 WS2_32!recvfrom 上的线程立刻返回。收包方对这个
// 包的处理要么直接丢弃，要么只在 Update 里读一眼，而此刻正在退出，没有任何
// 副作用 —— 它关不掉的功能一点也不会被影响，我们只是把它那条卡住的读操作
// 推回托管代码，好让 mono 能挂起它。
//
// 不写死端口：本机实测踩雷的是 VAMLaunch 的 15600，但同类插件不少，逐个枚举
// 自己进程的套接字更通用，也不需要去碰别人的代码。
static int KickOwnUdpSockets(int extraPort)
{
    int kicked = 0;
    const char payload = 0;

    SOCKET s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (s == INVALID_SOCKET) return 0;

    DWORD size = 0;
    GetExtendedUdpTable(nullptr, &size, FALSE, AF_INET, UDP_TABLE_OWNER_PID, 0);
    if (size > 0)
    {
        BYTE* buf = (BYTE*)HeapAlloc(GetProcessHeap(), 0, size);
        if (buf != nullptr)
        {
            if (GetExtendedUdpTable(buf, &size, FALSE, AF_INET, UDP_TABLE_OWNER_PID, 0) == NO_ERROR)
            {
                DWORD pid = GetCurrentProcessId();
                MIB_UDPTABLE_OWNER_PID* t = (MIB_UDPTABLE_OWNER_PID*)buf;

                for (DWORD i = 0; i < t->dwNumEntries; i++)
                {
                    if (t->table[i].dwOwningPid != pid) continue;

                    u_short port = (u_short)ntohs((u_short)t->table[i].dwLocalPort);
                    if (port == 0) continue;

                    sockaddr_in to;
                    ZeroMemory(&to, sizeof(to));
                    to.sin_family = AF_INET;
                    to.sin_port = htons(port);
                    // 绑在 0.0.0.0 的走回环；绑在具体地址的按原地址发。
                    to.sin_addr.s_addr = (t->table[i].dwLocalAddr != 0)
                        ? t->table[i].dwLocalAddr
                        : htonl(INADDR_LOOPBACK);

                    sendto(s, &payload, 1, 0, (sockaddr*)&to, sizeof(to));
                    kicked++;
                }
            }
            HeapFree(GetProcessHeap(), 0, buf);
        }
    }

    if (extraPort > 0 && extraPort <= 65535)
    {
        sockaddr_in to;
        ZeroMemory(&to, sizeof(to));
        to.sin_family = AF_INET;
        to.sin_port = htons((u_short)extraPort);
        to.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        sendto(s, &payload, 1, 0, (sockaddr*)&to, sizeof(to));
        kicked++;
    }

    closesocket(s);
    return kicked;
}

static DWORD WINAPI QuitKickThread(LPVOID param)
{
    int extraPort = (int)(INT_PTR)param;

    // 40 秒 / 150ms。进程真退了线程随进程消失，收尾交给内核。
    // 反复捅而不是只捅一次：mono 的挂起请求可能晚于我们第一轮，而 recvfrom
    // 只要还在阻塞，后面的轮次就能接上。
    int first = 0;
    for (int i = 0; i < 260; i++)
    {
        int n = KickOwnUdpSockets(extraPort);
        if (i == 0) first = n;
        Sleep(150);
    }

    Log("QUITKICK finished (first round kicked %d socket(s))", first);
    return 0;
}

static void StartQuitKick(int extraPort)
{
    if (InterlockedExchange(&g_kickStarted, 1) != 0) return;   // 只起一次

    HANDLE h = CreateThread(nullptr, 0, QuitKickThread, (LPVOID)(INT_PTR)extraPort, 0, nullptr);
    if (h != nullptr) CloseHandle(h);

    Log("QUITKICK started (extraPort=%d, 260 rounds / 40s)", extraPort);
}

// ---------------------------------------------------------------- 音轨（WAV）
//
// C# 侧用 AudioRenderer 逐帧取 PCM（float），转成 s16le 后按
//     AUDIO <n>\n <n 字节裸数据>
// 灌过来，这里直接追加到与录像同名的 .wav。
//
// 为什么不在 C# 写文件：VaM 沙箱整命名空间禁掉 System.IO；FileManagerSecure
// 每写一次都要用户点确认（2026-11-17 就是被它逼得把日志整个废掉的）。原生层
// 不受这些限制。
//
// 头 44 字节先按 dataBytes=0 写出去，关闭时 fseek 回开头整块重写 —— 中途
// 进程没了也只是长度字段不对，PCM 数据还在，能修。
static FILE*  g_wav;
static char   g_wavPath[MAX_PATH];
static double g_wavBytes;
static int    g_wavRate;
static int    g_wavCh;
static unsigned char* g_audioChunk;
static int    g_audioChunkCap;

static void VrlAudioHeader(unsigned char* h, unsigned dataBytes)
{
    unsigned riff = dataBytes + 36;
    unsigned fmtSize = 16;
    unsigned short pcm = 1;
    unsigned short ch = (unsigned short)g_wavCh;
    unsigned rate = (unsigned)g_wavRate;
    unsigned bytesPerSec = (unsigned)(g_wavRate * g_wavCh * 2);
    unsigned short align = (unsigned short)(g_wavCh * 2);
    unsigned short bits = 16;

    memcpy(h + 0, "RIFF", 4);
    memcpy(h + 4, &riff, 4);
    memcpy(h + 8, "WAVEfmt ", 8);
    memcpy(h + 16, &fmtSize, 4);
    memcpy(h + 20, &pcm, 2);
    memcpy(h + 22, &ch, 2);
    memcpy(h + 24, &rate, 4);
    memcpy(h + 28, &bytesPerSec, 4);
    memcpy(h + 32, &align, 2);
    memcpy(h + 34, &bits, 2);
    memcpy(h + 36, "data", 4);
    memcpy(h + 40, &dataBytes, 4);
}

static void VrlAudioClose()
{
    if (g_audSink == 1)
    {
        if (g_audTsOn)
        {
            double secs = (g_aacRate > 0) ? (double)g_audFrames * VRL_AAC_SAMPLES / g_aacRate : 0.0;
            Log("audio close (ts) %d 帧 aac  %.2f s  起播前丢弃 %u 字节",
                g_audFrames, secs, g_audDrop);
        }
        VrlAacDestroy();
        g_audSink = 0;
        return;
    }
    g_audSink = 0;
    if (!g_wav) return;

    unsigned dataBytes = (unsigned)g_wavBytes;
    unsigned char h[44];
    VrlAudioHeader(h, dataBytes);
    if (fseek(g_wav, 0, SEEK_SET) == 0)
        fwrite(h, 1, sizeof(h), g_wav);
    fclose(g_wav);
    g_wav = nullptr;

    double secs = (g_wavRate > 0 && g_wavCh > 0) ? g_wavBytes / (g_wavRate * g_wavCh * 2.0) : 0.0;
    Log("audio close %s  %u bytes  %.2f s", g_wavPath, dataBytes, secs);
}

static int VrlAudioOpen(int rate, int ch, char* out, int cap)
{
    if (g_wav) VrlAudioClose();

    if (ch != 1 && ch != 2)
    {
        sprintf_s(out, cap, "只支持单/双声道（收到 %d 声道）", ch);
        return -1;
    }
    if (rate < 8000 || rate > 192000)
    {
        sprintf_s(out, cap, "采样率超出范围: %d", rate);
        return -1;
    }
    // 推流模式：音频不进文件，编成 AAC 塞进 TS 的同一个 program 里。
    // 头显从 m3u8 拉视频时顺便就拿到声音，不需要第二个 URL、也不需要事后合并。
    g_audSink = (g_st.outMode == 1) ? 1 : 0;
    if (g_audSink == 1)
        return VrlAacCreate(rate, ch, out, cap);

    if (g_st.outPath[0] == '\0')
    {
        sprintf_s(out, cap, "还没有输出路径");
        return -1;
    }

    // 录像叫 2026-11-20_153709.h265，音轨就是同名 .wav，成对出现。
    strcpy_s(g_wavPath, sizeof(g_wavPath), g_st.outPath);
    char* dot = strrchr(g_wavPath, '.');
    if (dot) *dot = '\0';
    strcat_s(g_wavPath, sizeof(g_wavPath), ".wav");

    g_wavRate = rate;
    g_wavCh = ch;
    g_wavBytes = 0;

    if (fopen_s(&g_wav, g_wavPath, "wb") != 0 || !g_wav)
    {
        g_wav = nullptr;
        sprintf_s(out, cap, "cannot open %s", g_wavPath);
        return -1;
    }

    // 默认缓冲 4KB，而一帧 3~6KB，等于每帧都 WriteFile。给到 64KB 少几次系统调用。
    static char wavBuf[65536];
    setvbuf(g_wav, wavBuf, _IOFBF, sizeof(wavBuf));

    unsigned char h[44];
    VrlAudioHeader(h, 0);
    fwrite(h, 1, sizeof(h), g_wav);

    Log("audio open %s  %dHz %dch", g_wavPath, rate, ch);
    sprintf_s(out, cap, "%s %dHz %dch", g_wavPath, rate, ch);
    return 0;
}

static int VrlAudioWrite(const unsigned char* d, int n)
{
    if (g_audSink == 1) return VrlTsAudioWrite(d, n);
    if (!g_wav) return -1;
    size_t w = fwrite(d, 1, (size_t)n, g_wav);
    g_wavBytes += (double)w;
    return (w == (size_t)n) ? 0 : -2;
}

// 读满 n 个字节。用 select 分片等，和 RecvByte 一个路子 —— 纯阻塞 recv
// 在退出阶段会让线程挂不起来（2026-11-20 那次退出卡死就是这么来的）。
static int RecvExact(SOCKET s, void* out, int n)
{
    int got = 0;
    unsigned char* p = (unsigned char*)out;
    while (got < n)
    {
        if (g_exiting) return -1;

        fd_set rd;
        FD_ZERO(&rd);
        FD_SET(s, &rd);

        timeval tv;
        tv.tv_sec = 0;
        tv.tv_usec = 200000;

        int sel = select(0, &rd, nullptr, nullptr, &tv);
        if (sel == SOCKET_ERROR) return -1;
        if (sel == 0) continue;

        int r = recv(s, (char*)p + got, n - got, 0);
        if (r <= 0) return -1;
        got += r;
    }
    return got;
}

// ---------------------------------------------------------------- NVENC 可用性
//
// 只回答一个问题：这台机器上有没有 NVIDIA 那套编码 API（= 是不是 N 卡）。
// 影子见 HELLO 的 nvenc= 字段，托管侧重在健康面板上显示「需要 NVIDIA 显卡」
// 并且把开始按钮灰掉 —— 没有它，点开始只会等来一句 LoadLibrary 失败。
//
// 判据刻意只到「DLL 能加载 + 能拿到 NvEncodeAPICreateInstance」：
//   - A 卡 / 纯核显：system32 里没有 nvEncodeAPI64.dll，直接判 0。
//   - 判不了「N 卡太老不支持 HEVC」（Kepler 及以前）。要判那个得建设备 + 开会话，
//     几百毫秒，为一行状态不值；那种卡会让 START 回一句明确的 open session 错误。
//   - 判不了「驱动太旧」。同理：真到那一步 START 的报错更具体。
// 宁可漏判也不要误判 —— 误判一次就是把能用的机器锁死。
//
// 结果缓存：HELLO 每来一个客户端发一次，不能每次都 LoadLibrary。
// -1 未探过 / 0 没有 / 1 有
static int g_nvAvail = -1;

static int NvApiAvailable()
{
    if (g_nvAvail >= 0) return g_nvAvail;

    HMODULE lib = LoadLibraryA("nvEncodeAPI64.dll");
    if (!lib)
    {
        g_nvAvail = 0;
        Log("nvenc: nvEncodeAPI64.dll 不在（非 N 卡或没装驱动）");
        return g_nvAvail;
    }
    bool ok = GetProcAddress(lib, "NvEncodeAPICreateInstance") != nullptr;
    // 故意不 FreeLibrary：这个模块一旦被 LoadLibrary 过就跟着进程活着，
    // 反复加载/卸载没有意义，反而在退出时多一个卸载顺序的坑。
    g_nvAvail = ok ? 1 : 0;
    Log("nvenc: nvEncodeAPI64.dll 在，NvEncodeAPICreateInstance=%s", ok ? "有" : "缺");
    return g_nvAvail;
}

// 命令：
//   PING           -> OK
//   PTR <hex指针>  -> 解析设备与纹理，回 ADAPTER / TEX / OK
//   QUITKICK [端口]-> 退出唤醒器：捅醒本进程所有卡在 recvfrom 的收包线程
//   SHUTDOWN       -> BYE 并断开
static void ServeClient(SOCKET client)
{
    Log("client connected");
    // api= 是给托管侧健康面板做版本比对的（见 VRLIVE_API_VER）。老脚本不认
    // 这个字段也不会被它影响：它们只 StartsWith("HELLO")。
    // nvenc= 同理：0 = 这台机器没有 NVENC（A 卡/核显），托管侧据此拒绝开始并
    // 提示「需要 NVIDIA 显卡」。老脚本不读它，多了也不影响。
    SendLine(client, "HELLO VRLiveNative version=%d api=%d nvenc=%d",
             101, VRLIVE_API_VER, NvApiAvailable());

    char line[512];
    for (;;)
    {
        int r = RecvLine(client, line, sizeof(line));
        if (r <= 0) break;

        if (_strnicmp(line, "PING", 4) == 0)
        {
            SendLine(client, "OK");
        }
        else if (_strnicmp(line, "PTR ", 4) == 0)
        {
            unsigned long long raw = _strtoui64(line + 4, nullptr, 16);
            void* texPtr = reinterpret_cast<void*>((uintptr_t)raw);
            Log("PTR 0x%llX", raw);

            if (!texPtr)
            {
                SetError("PTR 收到空指针");
                SendLine(client, "ERR -5 PTR <null>: texture not created yet");
                continue;
            }

            int rc = AttachToTexture(texPtr);
            if (rc != 0)
            {
                SendLine(client, "ERR %d %s", rc, g_error);
            }
            else
            {
                SendLine(client, "ADAPTER %s", g_adapter[0] ? g_adapter : "(unknown)");
                SendLine(client, "TEX %u %u %d %u %u", g_texW, g_texH, (int)g_texFormat, g_texMips, g_texArraySize);
                SendLine(client, "OK");
            }
        }
        else if (_strnicmp(line, "ENC ", 4) == 0)
        {
            int ew = 0, eh = 0, ef = 0, eb = 0;
            if (sscanf_s(line + 4, "%d %d %d %d", &ew, &eh, &ef, &eb) != 4)
            {
                SendLine(client, "ERR 101 ENC <w> <h> <frames> <mbps>");
                continue;
            }
            char msg[1024];
            msg[0] = '\0';
            int rc = NvSelfTest(ew, eh, ef, eb, msg, sizeof(msg));
            Log("ENC rc=%d %s", rc, msg);
            if (rc == 0) SendLine(client, "ENCOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "START ", 6) == 0)
        {
            int sw = 0, sh = 0, sb = 0, sm = 0, sc = 0, sf = 0, sp = 0, sq = 0;
            if (sscanf_s(line + 6, "%d %d %d %d %d %d %d %d",
                         &sw, &sh, &sb, &sm, &sc, &sf, &sp, &sq) < 3)
            {
                SendLine(client, "ERR 101 START <w> <h> <mbps> [file|http] [HEVC|H264] [fps] [port] [qp]");
                continue;
            }
            // 第八个参数只有存文件时才有意义：>0 就让编码器走恒定 QP，
            // 体积跟着内容走。推流（sm==1）无论传什么都是 CBR。
            g_fileQP = (sm == 0 && sq > 0) ? sq : 0;
            char msg[512];
            msg[0] = '\0';
            int rc = VrlStreamStart(sw, sh, sb, sm, sc, sf, sp, msg, sizeof(msg));
            Log("START %dx%d %dMbps mode=%d codec=%d fps=%d port=%d qp=%d rc=%d %s",
                sw, sh, sb, sm, sc, sf, sp, sq, rc, msg);
            if (rc == 0) SendLine(client, "STARTOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "LOG ", 4) == 0)
        {
            // C# 那边要留痕的事件写到这里，只进 VRLiveNative.log，不碰 VaM 的消息记录。
            Log("C#: %s", line + 4);
            SendLine(client, "OK");
        }
        else if (_strnicmp(line, "SEND ", 5) == 0)
        {
            unsigned long long raw = _strtoui64(line + 5, nullptr, 16);
            char msg[512];
            msg[0] = '\0';
            int rc = VrlStreamSend(raw, msg, sizeof(msg));
            if (rc == 0) SendLine(client, "FRAMED %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "SHAREPREP ", 10) == 0)
        {
            int sw = 0, sh = 0;
            if (sscanf_s(line + 10, "%d %d", &sw, &sh) != 2 || sw < 64 || sh < 64)
            {
                SendLine(client, "ERR 102 SHAREPREP <w> <h>");
                continue;
            }
            InterlockedExchange(&g_shareW, sw);
            InterlockedExchange(&g_shareH, sh);
            Log("shareprep: %dx%d  (CreateTexture2D hook armed)", sw, sh);
            SendLine(client, "PREPOK %d %d", sw, sh);
        }
        else if (_strnicmp(line, "SRC ", 4) == 0)
        {
            unsigned long long raw = _strtoui64(line + 4, nullptr, 16);
            char msg[512];
            msg[0] = '\0';
            int rc = VrlRegisterSource(raw, msg, sizeof(msg));
            Log("SRC 0x%llX rc=%d %s", raw, rc, msg);
            if (rc >= 0) SendLine(client, "SRCOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "DUMPU ", 6) == 0 || _strnicmp(line, "DUMP ", 5) == 0)
        {
            int useUnity = (line[4] == 'U' || line[4] == 'u');
            int slot = 0;
            if (sscanf_s(line + (useUnity ? 6 : 5), "%d", &slot) != 1)
            {
                SendLine(client, "ERR 102 DUMPU|DUMP <slot>");
                continue;
            }
            char msg[768];
            msg[0] = '\0';
            int rc = VrlDumpSwizzle(slot, useUnity, msg, sizeof(msg));
            Log("DUMP%c %d rc=%d %s", useUnity ? 'U' : 'O', slot, rc, msg);
            if (rc == 0) SendLine(client, "DUMPOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "FEED ", 5) == 0)
        {
            unsigned long long pl = 0;
            if (sscanf_s(line + 5, "%llx", &pl) != 1)
            {
                SendLine(client, "ERR 102 FEED <hex ptr>");
                continue;
            }
            char msg[512];
            msg[0] = '\0';
            int rc = VrlStreamFeed(pl, msg, sizeof(msg), false);
            // 这条是每帧一次的路径：成功**不回包**，C# 侧不读也不等。
            // 失败也不回包（否则 ERR 会积在缓冲里，被下一条命令当成回复读走），只记日志。
            if (rc != 0) Log("FEED rc=%d %s", rc, msg);
            // 前 8 帧逐帧记账：能立刻分出「C# 那边停了」还是「编码器卡住了」
            else if (g_st.fedFrames <= 8)
                Log("FEED#%u queued=%d", g_st.fedFrames, VrlFeedPending());
        }
        else if (_strnicmp(line, "FEEDW ", 6) == 0)
        {
            // 「这一格可以覆盖了吗」。C# 在 Graphics.CopyTexture **之前**调它，
            // 拿到 SLOTOK 才写那一格 —— 这是两格流水线不撕裂、又不串行的关键：
            // 只有真要覆盖的那一格还被编码器读着时才等，其余时间立刻返回。
            int slot = -1;
            if (sscanf_s(line + 6, "%d", &slot) != 1)
            {
                SendLine(client, "ERR 102 FEEDW <slot>");
                continue;
            }
            int rc = VrlFeedWaitSlot(slot);
            if (rc == 0) SendLine(client, "SLOTOK %d", slot);
            else SendLine(client, "ERR %d slot %d wait timeout", rc, slot);
        }
        else if (_strnicmp(line, "FEEDS ", 6) == 0)
        {
            // 同步喂帧：**投递即返回**，不再等编完（2026-12-04 改，见
            // VrlStreamFeed 里的说明）。等编码的责任挪到了下一帧的 FEEDW。
            unsigned long long pl = 0;
            if (sscanf_s(line + 6, "%llx", &pl) != 1)
            {
                SendLine(client, "ERR 102 FEEDS <hex ptr>");
                continue;
            }
            char msg[512];
            msg[0] = '\0';
            int rc = VrlStreamFeed(pl, msg, sizeof(msg), true);
            if (rc == 0) SendLine(client, "FEDOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "MKSHARED ", 9) == 0)
        {
            int w = 0, h = 0;
            if (sscanf_s(line + 9, "%d %d", &w, &h) != 2)
            {
                SendLine(client, "ERR 103 MKSHARED <w> <h>");
                continue;
            }
            char msg[512];
            msg[0] = '\0';
            int rc = VrlMkShared(w, h, msg, sizeof(msg));
            if (rc == 0) SendLine(client, "SHAREDOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "ENCNOW ", 7) == 0)
        {
            int slot = -1;
            if (sscanf_s(line + 7, "%d", &slot) != 1)
            {
                SendLine(client, "ERR 102 ENCNOW <slot>");
                continue;
            }
            char msg[512];
            msg[0] = '\0';
            int rc = VrlEncodeNow(slot, msg, sizeof(msg));
            if (rc == 0) SendLine(client, "ENCOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "AUDIOCLOSE", 10) == 0)
        {
            VrlAudioClose();
            SendLine(client, "AUDIOCOK");
        }
        else if (_strnicmp(line, "AUDIOOPEN ", 10) == 0)
        {
            int ar = 0, ac = 0;
            if (sscanf_s(line + 10, "%d %d", &ar, &ac) != 2)
            {
                SendLine(client, "ERR 104 AUDIOOPEN <rate> <ch>");
                continue;
            }
            char msg[512];
            msg[0] = '\0';
            int rc = VrlAudioOpen(ar, ac, msg, sizeof(msg));
            if (rc == 0) SendLine(client, "AUDIOOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "AUDIO ", 6) == 0)
        {
            // 只写不读：和 FEED 一样**绝对不回包**。每帧都回一句的话，C# 那边
            // 不读，回复就积在接收缓冲里，被下一条命令当成结果读走 —— 整个
            // 文本协议当场错位，而且错得毫无提示。
            int n = 0;
            if (sscanf_s(line + 6, "%d", &n) != 1 || n <= 0 || n > 4194304)
            {
                Log("AUDIO bad header [%s] -> 断开控制通道", line);
                break;      // 协议已错位，继续读只会把音频数据当命令解析
            }
            if (n > g_audioChunkCap)
            {
                unsigned char* nb = (unsigned char*)realloc(g_audioChunk, (size_t)n);
                if (!nb)
                {
                    Log("AUDIO realloc %d failed", n);
                    break;
                }
                g_audioChunk = nb;
                g_audioChunkCap = n;
            }
            if (RecvExact(client, g_audioChunk, n) != n)
            {
                Log("AUDIO recv %d bytes failed", n);
                break;
            }
            int aw = VrlAudioWrite(g_audioChunk, n);
            if (aw != 0) Log("AUDIO write rc=%d n=%d", aw, n);
        }
        else if (_strnicmp(line, "STOP", 4) == 0)
        {
            char msg[512];
            msg[0] = '\0';
            int rc = VrlStreamStop(msg, sizeof(msg));
            Log("STOP rc=%d %s", rc, msg);
            if (rc == 0) SendLine(client, "STOPOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_stricmp(line, "STAT") == 0)
        {
            // 桌面 HUD 用的实时吞吐。只回累计字节，速率由 C# 那边按秒差算 ——
            // 原生这边不存时间窗，也就不会有「窗口多长」这种需要同步的约定。
            // outMode 一起回去：C# 拿到 0 就知道该看 fileBytes 而不是 httpBytes。
            //
            // 第四段是**真正过完编码器**的帧数（g_st.frames，每拿到一份码流 +1），
            // 和 C# 自己数的「相机生成了多少帧」是两个数：推流按设计丢帧，两个数
            // 差得远是正常的；存文件走 FEEDS，两者应当相等，差一帧就是流水线漏了。
            // **追加在末尾、不改前三段**：老脚本只读前三个字段，新字段对它无害；
            // 反过来老 dll 只回三段，C# 那边按「缺字段」降级显示 —，不判死通道。
            SendLine(client, "STATOK %llu %llu %d %u",
                (unsigned long long)g_totalHttpBytes,
                (unsigned long long)g_totalFileBytes, g_st.outMode,
                (unsigned)g_st.frames);
        }
        else if (_strnicmp(line, "PROBE ", 6) == 0)
        {
            unsigned long long raw = _strtoui64(line + 6, nullptr, 16);
            char msg[512];
            msg[0] = '\0';
            int rc = VrlTexProbe(raw, msg, sizeof(msg));
            if (rc == 0) SendLine(client, "PROBEOK %s", msg);
            else SendLine(client, "ERR %d %s", rc, msg);
        }
        else if (_strnicmp(line, "QUITKICK", 8) == 0)
        {
            // 退出时把本进程里卡在 recvfrom 上的收包线程捅醒，见 KickOwnUdpSockets 上方说明。
            // 参数可省：不写就是「枚举本进程全部 UDP 套接字」。
            int kp = 0;
            sscanf_s(line + 8, "%d", &kp);
            StartQuitKick(kp);
            SendLine(client, "KICKOK");
        }
        else if (_strnicmp(line, "SHUTDOWN", 8) == 0)
        {
            SendLine(client, "BYE");
            break;
        }
        else
        {
            SendLine(client, "ERR 100 unknown command");
        }
    }

    Log("client disconnected");
    closesocket(client);
}

static DWORD WINAPI ControlThread(LPVOID)
{
    // 必须等 DllMain 返回、加载器锁释放，否则 WSAStartup 会死锁
    Sleep(3000);

    // 这 3 秒里进程可能已经要退了。此时再往下走会调 WSAStartup ->
    // LoadLibrary(ws2_32)，正好撞在进程终止持有的加载器锁上，直接挂死。
    if (g_exiting) return 0;

    // version.dll 是通用代理位，VaM 拉起的所有子进程都会加载我们
    // （实测一次启动有 3 个进程写日志）。只有宿主 VaM.exe 才该监听，
    // 否则多个进程争同一个端口，C# 连上的可能是没有 D3D11 纹理的那个。
    {
        char exe[MAX_PATH] = { 0 };
        GetModuleFileNameA(nullptr, exe, MAX_PATH);
        const char* base = strrchr(exe, '\\');
        base = base ? base + 1 : exe;
        if (_stricmp(base, "VaM.exe") != 0)
        {
            Log("host is %s, not VaM.exe -> no listener", base);
            return 0;
        }
    }

    Log("control thread started, port=%d", CONTROL_PORT);

    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0)
    {
        Log("WSAStartup failed");
        return 0;
    }

    SOCKET srv = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (srv == INVALID_SOCKET) { Log("socket() failed %d", WSAGetLastError()); return 0; }

    // SO_EXCLUSIVEADDRUSE 而不是 SO_REUSEADDR：后者在 Windows 上允许别的进程
    // 抢同一个端口，抢到的人收走新连接。这里要的是独占，抢不到就明确失败。
    BOOL excl = TRUE;
    setsockopt(srv, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (const char*)&excl, sizeof(excl));

    sockaddr_in addr;
    ZeroMemory(&addr, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_port = htons(CONTROL_PORT);
    inet_pton(AF_INET, "127.0.0.1", &addr.sin_addr);

    if (bind(srv, (sockaddr*)&addr, sizeof(addr)) == SOCKET_ERROR)
    {
        Log("bind failed %d (port %d busy?)", WSAGetLastError(), CONTROL_PORT);
        closesocket(srv);
        return 0;
    }
    if (listen(srv, MAX_CLIENTS) == SOCKET_ERROR)
    {
        Log("listen failed %d", WSAGetLastError());
        closesocket(srv);
        return 0;
    }

    g_srvSock = srv;
    Log("listening on 127.0.0.1:%d", CONTROL_PORT);

    while (!g_exiting)
    {
        // 同样不能死等 accept：退出时 select 超时即可发现 g_exiting。
        fd_set rd;
        FD_ZERO(&rd);
        FD_SET(srv, &rd);
        timeval tv;
        tv.tv_sec = 0;
        tv.tv_usec = 200000;

        int sel = select(0, &rd, nullptr, nullptr, &tv);
        if (sel == SOCKET_ERROR)
        {
            if (g_exiting) break;
            Log("select(srv) failed %d", WSAGetLastError());
            Sleep(200);
            continue;
        }
        if (sel == 0) continue;

        SOCKET client = accept(srv, nullptr, nullptr);
        if (client == INVALID_SOCKET)
        {
            if (g_exiting) break;
            Log("accept failed %d", WSAGetLastError());
            Sleep(200);
            continue;
        }
        // 每帧都要走这条连接。不开 NODELAY 的话 Nagle 会把小命令攒着，
        // 往返延迟能到 40 ms 以上，实时流立刻废掉。
        {
            int nd = 1;
            setsockopt(client, IPPROTO_TCP, TCP_NODELAY, (const char*)&nd, sizeof(nd));
        }
        g_cliSock = client;
        ServeClient(client);
        g_cliSock = INVALID_SOCKET;
        if (g_exiting) break;
    }

    Log("control thread exit");
    if (g_srvSock != INVALID_SOCKET) { closesocket(g_srvSock); g_srvSock = INVALID_SOCKET; }
    // 退出阶段不调 WSACleanup：它要等所有线程离开 winsock，而进程正在终止，
    // 等的那些线程可能永远不会再回来。
    if (!g_exiting) WSACleanup();
    return 0;
}

// ---------------------------------------------------------------- 生命周期
//
// 这些事原来全写在 DllMain 里。走 BepInEx 时 DLL 是托管侧 LoadLibrary 拉起来的，
// DllMain 会跑，但在 VRL_STANDALONE 下我们刻意不用它 —— 于是日志锁、目录、
// socket 初值就都没人做了。抽成显式函数，两条路径共用（幂等）。
static LONG g_oneTime = 0;

static void VrlOneTimeInit(const char* logPath)
{
    if (InterlockedCompareExchange(&g_oneTime, 1, 0) != 0) return;

    InitializeCriticalSection(&g_logLock);
    g_logLockReady = true;

    // 基准目录一律取 **exe 目录**，不取 DLL 目录。
    //   代理模式：DLL 就在 VaM 根目录，两者相同，取哪个都行。
    //   Plugins 模式：DLL 在 VaM_Data\Plugins 下，取 DLL 目录会把
    //                 Saves\VrLive 和日志建到 Plugins 里去。
    // 所以统一取 exe 目录，两种加载位置都对。
    char self[MAX_PATH] = { 0 };
    GetModuleFileNameA(nullptr, self, MAX_PATH);
    char* slash = strrchr(self, '\\');
    if (slash) *(slash + 1) = '\0';
    strncpy_s(g_dir, sizeof(g_dir), self, _TRUNCATE);

    if (logPath && logPath[0])
        strncpy_s(g_logPath, sizeof(g_logPath), logPath, _TRUNCATE);
    else
        sprintf_s(g_logPath, sizeof(g_logPath), "%sVRLiveNative.log", g_dir);

    // g_st 是零初始化的，而 0 恰好是个合法的 SOCKET 值；不显式置成
    // INVALID_SOCKET 的话，第一次清理会拿 0 去 closesocket。
    g_st.httpListen = INVALID_SOCKET;
    g_st.httpClient = INVALID_SOCKET;

    const char* mode =
#ifdef VRL_STANDALONE
        "standalone";
#else
        "proxy";
#endif
    Log("=== loaded, pid=%lu, mode=%s, dir=%s ===", GetCurrentProcessId(), mode, g_dir);
}

// 退出/卸载的统一路径：先置位让线程自己看到，再打断阻塞的 socket，最后等它们
// 真的结束。不等的话 ExitProcess 会在它们还蹲在 select/recv/nvEnc 里的时候直接
// TerminateThread —— 这正是「关 VaM 卡住、必须杀进程」的机制。
//
// fromDetach=true（DLL_PROCESS_DETACH）：不 Release D3D11。Unity 可能已经先
// 销毁了设备，这时候再去 Release 是踩空。
// 返回 false 表示有线程在 500 ms 内没退干净。
static bool VrlStopAll(bool fromDetach)
{
    bool allExited = true;

    InterlockedExchange(&g_exiting, 1);

    if (g_cliSock != INVALID_SOCKET)
    {
        shutdown(g_cliSock, SD_BOTH);
        closesocket(g_cliSock);
        g_cliSock = INVALID_SOCKET;
    }
    if (g_srvSock != INVALID_SOCKET)
    {
        // 只 closesocket 不够：它是并发关闭的，另一个线程可能正阻塞在
        // accept/recv 上。先 shutdown 才能保证那边立刻拿到返回，
        // 而不是在内核里挂着等一个再也不会来的数据。
        shutdown(g_srvSock, SD_BOTH);
        closesocket(g_srvSock);
        g_srvSock = INVALID_SOCKET;
    }

    // 编码线程：叫醒它，它会自己看到 running=false 然后退出
    g_st.running = false;
    if (g_st.feedEvt) SetEvent(g_st.feedEvt);

    // 音轨：C# 那边进程退出时故意不发 AUDIOCLOSE（退出阶段每多发一条命令
    // 就多一次卡住的机会），所以在这里补一次 —— 否则 wav 头里的两个长度
    // 永远是 0，文件是废的。幂等，正常路径已经关过就直接返回。
    VrlAudioClose();

    // 上限 500 ms：万一它们卡住了，宁可放过去也不能把退出拖成死等。
    if (g_ctrlThread && WaitForSingleObject(g_ctrlThread, 500) != WAIT_OBJECT_0) allExited = false;
    if (g_st.thread && WaitForSingleObject(g_st.thread, 500) != WAIT_OBJECT_0) allExited = false;

    // HTTP 线程同理：先打断 accept/select，再等它退出
    g_st.httpRun = false;
    if (g_st.httpClient != INVALID_SOCKET)
    {
        closesocket(g_st.httpClient);
        g_st.httpClient = INVALID_SOCKET;
    }
    if (g_st.httpListen != INVALID_SOCKET)
    {
        closesocket(g_st.httpListen);
        g_st.httpListen = INVALID_SOCKET;
    }
    if (g_st.httpThread && WaitForSingleObject(g_st.httpThread, 500) != WAIT_OBJECT_0) allExited = false;

    // 线程全停了才动设备。显式卸载时 Unity 还活着，整条清理都做；退出阶段
    // 只还「别人的引用」，我们自己的独立设备留给进程回收。
    if (!fromDetach && allExited)
    {
        VrlStreamClose();        // 幂等：session 为空时内部每一步都会跳过
        VrlDestroyOwnDevice();
        if (g_context) { g_context->Release(); g_context = nullptr; }
        if (g_device) { g_device->Release(); g_device = nullptr; }
    }
    else
    {
        // 这里原来是把两个指针直接置空 —— 等于把 DeviceFromTexture 和
        // GetImmediateContext 各自给我们加的那一次 AddRef 扔掉了。
        //
        // 后果：Unity 销毁自己的 D3D11 device 时引用计数永远降不到 0，DXGI
        // 不完成销毁，主线程卡在 WaitForSingleObject 上，进程就停在「Kapow!」
        // 之后再也出不去（CPU 冻结、句柄继续涨、窗口无响应）。
        // 只有真的开过流（g_device/g_context 被初始化过）才会踩到，没开流
        // 直接关正常 —— 所以表现得像偶发。
        //
        // 不动 g_ownDev 里 ClearState/Flush 那一套（见 VrlReleaseOwnDevice），
        // 但引用本身要还：串流开起来之后这块独立设备一直活着，Unity 拆自己的
        // 图形设备时同一张卡上的驱动侧状态并不会因为「不是同一个 device」就
        // 互不相干，实测退出会卡在这里。
        VrlReleaseOwnDevice();
        __try
        {
            if (g_context) { g_context->Release(); g_context = nullptr; }
            if (g_device)  { g_device->Release();  g_device = nullptr; }
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            // Unity 已经把设备拆干净了的话，Release 会踩空。那种情况下它自己
            // 的引用也早就没了，不需要我们补。
            g_context = nullptr;
            g_device = nullptr;
        }
    }

    if (g_logFile != INVALID_HANDLE_VALUE)
    {
        CloseHandle(g_logFile);
        g_logFile = INVALID_HANDLE_VALUE;
    }
    return allExited;
}

// ---------------------------------------------------------------- 导出（保留）

VRLIVE_API int __stdcall VRLive_Version() { return 101; }

VRLIVE_API int __stdcall VRLive_AdapterName(char* buf, int bufLen)
{
    if (!buf || bufLen <= 0) return 0;
    int n = (int)strlen(g_adapter);
    if (n > bufLen - 1) n = bufLen - 1;
    memcpy(buf, g_adapter, n);
    buf[n] = '\0';
    return n;
}

VRLIVE_API const char* __stdcall VRLive_Error() { return g_error; }

VRLIVE_API int __stdcall VRLive_Port() { return CONTROL_PORT; }

// 真正的初始化入口。**不要**在 DllMain 里起线程做 WSAStartup：
// DllMain 期间持有加载器锁，线程里 WSAStartup 会去 LoadLibrary(ws2_32)，
// 撞上加载器锁直接死锁。所以 DllMain 只做一次性状态初始化，线程由宿主
// （代理模式下是 DllMain 自己，独立模式下是托管侧 P/Invoke）显式拉起。
static LONG g_inited = 0;

VRLIVE_API int __stdcall VRLive_Init(const char* logPath)
{
    // 独立模式下这里是唯一的一次性初始化时机；代理模式下 DllMain 已经跑过，
    // 靠 g_oneTime 保证幂等。
    VrlOneTimeInit(logPath);

    if (InterlockedCompareExchange(&g_inited, 1, 0) != 0)
    {
        Log("init called again, ignored");
        return 1;
    }

    // 上一次 Shutdown 没退干净的情况下不要接着起线程，否则两套线程会抢端口。
    if (g_exiting)
    {
        Log("init refused: previous shutdown did not finish");
        InterlockedExchange(&g_inited, 0);
        return 0;
    }

    Log("init from managed side, dir=%s", g_dir);
    g_ctrlThread = CreateThread(nullptr, 0, ControlThread, nullptr, 0, nullptr);
    if (!g_ctrlThread)
    {
        // 必须回滚：留着 g_inited=1 的话，后面每次重试都会被当成「已经初始化」
        // 直接返回 1，然后谁都没在监听，症状是连不上 8899 且日志里一片安静。
        Log("CreateThread failed %lu", GetLastError());
        InterlockedExchange(&g_inited, 0);
        return 0;
    }
    return 1;
}

VRLIVE_API int __stdcall VRLive_Ping() { return 12345; }

// 显式退出：停线程、关 socket、还掉 D3D11/NVENC 引用，而不是把清理全押在
// DllMain(DLL_PROCESS_DETACH) 上。托管侧在 Application.quitting 里调用。
//
// 返回 1 = 干净停止（可以再次 Init）；0 = 有线程没退干净，不要再 Init。
VRLIVE_API int __stdcall VRLive_Shutdown()
{
    bool clean = VrlStopAll(false);

    if (clean)
    {
        if (g_ctrlThread) { CloseHandle(g_ctrlThread); g_ctrlThread = nullptr; }
        if (g_st.httpThread) { CloseHandle(g_st.httpThread); g_st.httpThread = nullptr; }
        if (g_st.thread) { CloseHandle(g_st.thread); g_st.thread = nullptr; }
        WSACleanup();                        // 所有 socket 都已关闭，此时清理是安全的
        InterlockedExchange(&g_exiting, 0);  // 允许重新 Init；也让 Log 能继续写
        InterlockedExchange(&g_inited, 0);
    }

    Log("shutdown, clean=%d", (int)clean);
    return clean ? 1 : 0;
}

// 进程退出专用的轻量版：只停线程、关 socket，**不动 D3D11**。
//
// 为什么要单独一个：走 Doorstop 托管入口时已经没有 DllMain(DETACH) 了，
// 进程退出前必须自己把线程停掉，否则 ExitProcess 会在它们蹲在 select/recv
// 里的时候 TerminateThread —— 那正是「关 VaM 卡住、必须杀进程」的成因。
// 但退出时 Unity 的 D3D11 设备可能已经销毁，这时候去 Release 就是踩空，
// 所以这条路径只做「让线程自己退出」，资源交给进程回收。
VRLIVE_API int __stdcall VRLive_Detach()
{
    bool clean = VrlStopAll(true);
    Log("detach, clean=%d", (int)clean);
    return clean ? 1 : 0;
}

#ifndef VRL_STANDALONE
// 独立构建（VRL_STANDALONE）整段不参与编译：那时我们不是 version.dll，
// 既没有要转发的导入，也不该往模块导出表里塞这 17 个符号 —— 只定义宏
// 而不隔离代码的话，它们照样会被 __pragma(comment(linker, "/EXPORT:..."))
// 写进导出表，BepInEx 加载到的就是个身份混乱的 DLL。

// ---------------------------------------------------------------- version.dll 代理
//
// 为什么要当 version.dll：
//   托管侧已经完全没法加载原生 DLL（System.Reflection 被沙箱整个禁掉，DllImport 也禁），
//   所以加载动作只能由 Windows 自己完成。UnityPlayer.dll 的导入表里有 VERSION.dll，
//   而游戏目录里没有这个文件 —— 在 VaM.exe 旁边放一个同名 DLL，进程启动时必然被加载。
//
// 为什么不用 .def 转发：
//   link.exe 对 "X = mod.X" 的识别不稳定（同样写法 Sleep 认、VerQueryValueA 不认），
//   干脆写显式桩函数：导出名由 dllexport 提供，函数体 GetProcAddress 转给系统原版。
//
// 泛型签名是安全的：x64 参数统一走 RCX/RDX/R8/R9 + 栈，多传的参数被callee忽略，
// 返回值统一放 RAX。BOOL/DWORD/指针都能原样带回来。
typedef void* (*VRL_GENERIC)(void*, void*, void*, void*, void*, void*, void*, void*);

static HMODULE g_origVer = nullptr;

static VRL_GENERIC OrigVer(const char* name)
{
    if (!g_origVer)
    {
        char sysDir[MAX_PATH] = { 0 };
        GetSystemDirectoryA(sysDir, MAX_PATH);
        char full[MAX_PATH * 2];
        sprintf_s(full, sizeof(full), "%s\\version.dll", sysDir);
        g_origVer = LoadLibraryA(full);
        Log("proxy loaded system version.dll: %s -> %p", full, (void*)g_origVer);
    }
    if (!g_origVer) return nullptr;
    return (VRL_GENERIC)GetProcAddress(g_origVer, name);
}

// windows.h 里已经声明过这 17 个函数（winver.h），同名重定义会报 C2733。
// 所以内部用 vfw_ 前缀，导出名靠链接器 /EXPORT 别名指回去。
#define VRL_FORWARD(NAME)                                                          \
    extern "C" void* __stdcall vfw_##NAME(void* a, void* b, void* c, void* d,   \
                               void* e, void* f, void* g, void* h)                 \
    {                                                                              \
        static VRL_GENERIC fn = nullptr;                                            \
        if (!fn) fn = OrigVer(#NAME);                                               \
        if (!fn) return nullptr;                                                    \
        return fn(a, b, c, d, e, f, g, h);                                          \
    }                                                                              \
    __pragma(comment(linker, "/EXPORT:" #NAME "=vfw_" #NAME))

VRL_FORWARD(GetFileVersionInfoA)
VRL_FORWARD(GetFileVersionInfoW)
VRL_FORWARD(GetFileVersionInfoByHandle)
VRL_FORWARD(GetFileVersionInfoExA)
VRL_FORWARD(GetFileVersionInfoExW)
VRL_FORWARD(GetFileVersionInfoSizeA)
VRL_FORWARD(GetFileVersionInfoSizeW)
VRL_FORWARD(GetFileVersionInfoSizeExA)
VRL_FORWARD(GetFileVersionInfoSizeExW)
VRL_FORWARD(VerFindFileA)
VRL_FORWARD(VerFindFileW)
VRL_FORWARD(VerInstallFileA)
VRL_FORWARD(VerInstallFileW)
VRL_FORWARD(VerLanguageNameA)
VRL_FORWARD(VerLanguageNameW)
VRL_FORWARD(VerQueryValueA)
VRL_FORWARD(VerQueryValueW)

#endif // VRL_STANDALONE

// ---------------------------------------------------------------- 入口

#ifndef VRL_STANDALONE
BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_hInst = (HINSTANCE)hModule;
        DisableThreadLibraryCalls(hModule);

        // 日志锁、目录、socket 初值都收在 VrlOneTimeInit 里（幂等）。
        // 走代理时 DLL 目录就是 VaM 根目录，Saves 和日志都靠它。
        VrlOneTimeInit(nullptr);

        // 作为 version.dll 代理被 UnityPlayer 的导入表拉起来时，DllMain 已经是
        // 唯一的加载时机（托管侧不可能再 P/Invoke 我们）。这里起线程，
        // 但线程里必须先 Sleep 让 DllMain 返回 —— 加载器锁期间做 WSAStartup
        // 会去 LoadLibrary(ws2_32)，直接死锁。
        if (InterlockedCompareExchange(&g_inited, 1, 0) == 0)
        {
            g_ctrlThread = CreateThread(nullptr, 0, ControlThread, nullptr, 0, nullptr);
            if (!g_ctrlThread) Log("CreateThread failed %lu", GetLastError());
        }
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        // 退出路径的全部顺序都收在 VrlStopAll 里，别在这儿再复制一份 ——
        // 两份迟早会走偏，而这条路径上一旦走偏就是「关 VaM 卡死」。
        VrlStopAll(true);
    }
    return TRUE;
}
#endif // VRL_STANDALONE
