// ===================== MF 视频编码后端（A 卡 / Intel 核显）=====================
//
// 为什么需要这一层
// ----------------
// 原生层原来只有 NVENC。A 卡上 `nvEncodeAPI64.dll` 不存在，LoadLibrary 直接失败，
// 推流和存文件两条路都没有编码器。v1.4.8 起面板会显示 NAT_NOGPU 那一档
// （橙字「需要 NVIDIA 显卡」）—— 那是**如实拒绝**，不是支持。
//
// 这一层用 Media Foundation 的硬件编码 MFT 补上。它是 Windows 自带、三家驱动
// 都会注册 MFT 的通用路径：不用 AMF、不用手写 AMFFactory vtable、不用分发额外 dll。
//
// 这个文件里哪些是验过的、哪些不是
// --------------------------------
// 全部依据 `tools/amfprobe/encbench.cpp` 在 Ryzen 5 3500U / Vega 8 / VCN 1.0 上的实测：
//
//   验过：
//     · 能拿到硬件 HEVC MFT（`AMDh265Encoder`，带 MFT_ENUM_HARDWARE_URL 属性）。
//       枚举必须带 MFT_ENUM_FLAG_HARDWARE —— 否则拿到的是软件 MFT，码率慢十倍。
//     · 码率控制是**真的**：4K 静止内容自然 20.9 Mbps，CBR 5 → 13.6，CBR 80 → 107.2。
//       双向都动。（曾经误判成「AMD 的 HEVC 不接 RC」，错在用不可压缩噪声做测试内容。）
//     · 纹理输入比系统内存快 13%（同内容、帧字节守卫通过）。
//     · 码流是 Annex B、VPS/SPS/PPS 内嵌，分段器不用另外塞 sequence header。
//
//   没验过（写这段时还不知道，测试者重点看这几条）：
//     · 8K 到底是不是 level 没协商。encbench 只设过 profile、从没设过
//       MF_MT_MPEG2_LEVEL，所以「硬件拒绝」和「MF 没往上谈」分不开。这里补上
//       MfLevelForSize()，8K 会显式要求 Level 6.2 —— 这一条本身就是一次实验。
//     · RDNA2/3（VCN 2.x/3.x）的吞吐与 8K 能力。3500U 证明不了，也没有别的验证机。
//     · 存文件的固定 QP 在 AMD 驱动上是否生效。N 卡上 IsModifiable / GetParameterRange
//       全是 E_NOTIMPL，等于问不到。这里先只做 CBR，QP 分支留接口。
//     · 4096×2160 是 VCN 1.0 的硬天花板（`0xC00D36B4 = MF_E_INVALIDMEDIATYPE`）。
//       高一级就失败，两种编码器一致。这大概率是 HEVC Level 5.1 的 max luma picture
//       size（8,912,896），但**没有证据**说它是 level 造成的，别当成定论引用。
//
// 和 NVENC 的语义差异（改代码的人必须知道）
// ----------------------------------------
// 1. **NVENC 收 ABGR，MF 只收 NV12。** Unity 侧送来的是 R8G8B8A8_UNORM，
//    所以这条路多一步颜色转换。这一版走 CPU：CopyResource 到 staging → Map →
//    RGBA→NV12（BT.709 limited）。理由不是性能，是**先能跑通**：GPU 侧转 NV12
//    要 D3D11.1 的 plane-slice RTV，驱动支持面不明，出问题只会变成一片绿屏的
//    黑盒。慢的那部分（4K 一次拷回 33MB）测出来再说。
// 2. **MFT 是异步的。** 必须收 METransformNeedInput / METransformHaveOutput 事件，
//    不能像 NVENC 那样「喂一帧、轮询取一帧」。本文件把事件泵封在 MfEncodeOne 里，
//    对外仍然是一次调用编一帧，好让 VrlEncThread 那边一行 if 就切过来。
// 3. **必须设 CODECAPI_AVEncMPVDefaultBPictureCount = 0。** 有 B 帧时 MFT 按解码
//    顺序吐码流，HLS 分段器按 PTS 顺序拼，画面会来回跳。低延迟场景本来也不该有 B 帧。
//
// 调用顺序也是实测来的，别凭文档改
// ------------------------------
//   MFStartup → MFTEnumEx(HARDWARE) → MF_TRANSFORM_ASYNC_UNLOCK（**必须在任何
//   IMFTransform 调用之前**）→ ActivateObject → SET_D3D_MANAGER → SetOutputType
//   → SetInputType → ICodecAPI 设码率 → NOTIFY_BEGIN_STREAMING → 事件泵。
//   「先设码率再设类型」和「先类型再码率」两条顺序在 encbench 里都试过、都能用，
//   这里取后者（设完类型再设码率，读回值才反映真实生效值）。

#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mf.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "ole32.lib")

// 进程级单例：MFStartup 有配额、IMFDXGIDeviceManager 一个设备只能绑一个，
// 所以这两样都只做一次，关流时也不拆（拆了下次开流要重新 MFStartup，慢且易错）。
static bool                   g_mfStarted   = false;
static IMFDXGIDeviceManager*  g_mfMgr       = nullptr;
static UINT32                 g_mfMgrToken  = 0;

struct VrlMfEnc
{
    bool                     on;
    IMFTransform*            tf;
    IMFMediaEventGenerator*  gen;
    bool                     provides;      // MFT 自己出 sample（否则我们要提供缓冲）
    int                      w, h, fps;
    int                      level;
    UINT32                   cbNv12;
    ID3D11Texture2D*         staging;       // CopyResource 目标，CPU 可读
    BYTE*                    nv12;          // 转换结果，送 MFCreateMemoryBuffer
    LONGLONG                 pts;
    bool                     eos;
    unsigned                 outFrames;
    double                   encMs;
    char                     note[160];     // 开流时定下的参数，打在日志里
};
static VrlMfEnc g_mf;

// 前向声明：MfEncodeOne 里要收上一帧的输出，而收输出的函数定义在它后面。
// 顺序换过来也行，但那样 MfOpen 又要反过来声明一次，不如统一写在这里。
static int  MfDrainOutput();
static int  MfPumpUntilOutput(int timeoutMs);
static void MfClose();
static int  MfEncodeOne(ID3D11Texture2D* rgba, char* out, int cap);

// HEVC 的 level 值不是 1/2/3，是「level × 30」（codecapi.h 的 eAVEncH265VLevelN）。
// 按 max luma picture size 选：这是编码器真正会拿来拒收的依据。
//   5.1 → 8,912,896 px（4096×2160 = 8,847,360，刚好在下面）
//   6.0 → 14,929,920  6.1 → 16,711,680  6.2 → 35,651,584（7680×4320 = 33,177,600）
static int MfLevelForSize(int w, int h, int fps)
{
    // 顺带满足每秒 luma 采样率，4K60 / 8K30 都在 6.2 以内，不再细分。
    double px = (double)w * h;
    if (px <= 8912896.0)  return 153;   // Level 5.1
    if (px <= 14929920.0) return 180;   // Level 6.0
    if (px <= 16711680.0) return 183;   // Level 6.1
    return 186;                          // Level 6.2
}

static bool MfUp(char* out, int cap)
{
    if (g_mfStarted && g_mfMgr) return true;

    if (!g_mfStarted)
    {
        HRESULT hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
        if (FAILED(hr))
        {
            sprintf_s(out, cap, "MFStartup -> 0x%08X", (unsigned)hr);
            return false;
        }
        g_mfStarted = true;
    }
    if (!g_mfMgr)
    {
        if (!g_ownDev)
        {
            sprintf_s(out, cap, "no own D3D11 device yet");
            return false;
        }
        HRESULT hr = MFCreateDXGIDeviceManager(&g_mfMgrToken, &g_mfMgr);
        if (FAILED(hr) || !g_mfMgr)
        {
            sprintf_s(out, cap, "MFCreateDXGIDeviceManager -> 0x%08X", (unsigned)hr);
            g_mfMgr = nullptr;
            return false;
        }
        // ResetDevice 的 token 必须是 MFCreateDXGIDeviceManager 给的那个，
        // 自己另编一个数字是经典错法：之后 SET_D3D_MANAGER 一律 E_INVALIDARG。
        hr = g_mfMgr->ResetDevice(g_ownDev, g_mfMgrToken);
        if (FAILED(hr))
        {
            sprintf_s(out, cap, "ResetDevice -> 0x%08X", (unsigned)hr);
            g_mfMgr->Release();
            g_mfMgr = nullptr;
            return false;
        }
    }
    return true;
}

// 找硬件 HEVC MFT。返回 IMFActivate，调用方负责 Release。
// 只要带 MFT_ENUM_HARDWARE_URL 的实例 —— 不带的是软件 MFT（AMD 的 hevc 软编），
// 那种跑 4K 只有个位数 fps，选错了会以为硬件不支持。
static IMFActivate* MfPickHevcActivate()
{
    MFT_REGISTER_TYPE_INFO inInfo  = { MFMediaType_Video, MFVideoFormat_NV12 };
    MFT_REGISTER_TYPE_INFO outInfo = { MFMediaType_Video, MFVideoFormat_HEVC };

    IMFActivate** pp = nullptr;
    UINT32 n = 0;
    HRESULT hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER,
                           MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
                           &inInfo, &outInfo, &pp, &n);
    if (FAILED(hr) || !pp) return nullptr;

    IMFActivate* keep = nullptr;
    for (UINT32 i = 0; i < n; i++)
    {
        LPWSTR url = nullptr;
        UINT32 len = 0;
        if (!keep &&
            SUCCEEDED(pp[i]->GetAllocatedString(MFT_ENUM_HARDWARE_URL_Attribute, &url, &len)) &&
            url && len > 0)
        {
            keep = pp[i];
            pp[i] = nullptr;              // 所有权转移，下面不再 Release
            CoTaskMemFree(url);
        }
        if (pp[i]) pp[i]->Release();
    }
    CoTaskMemFree(pp);
    return keep;
}

static HRESULT MfMakeOutputType(int w, int h, int fps, int kbps, int level, IMFMediaType** pp)
{
    IMFMediaType* mt = nullptr;
    HRESULT hr = MFCreateMediaType(&mt);
    if (FAILED(hr)) return hr;

    mt->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    mt->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_HEVC);
    mt->SetUINT32(MF_MT_AVG_BITRATE, (UINT32)kbps * 1000u);
    mt->SetUINT64(MF_MT_FRAME_SIZE, ((UINT64)(UINT32)w << 32) | (UINT32)h);
    mt->SetUINT64(MF_MT_FRAME_RATE, ((UINT64)fps << 32) | 1);
    mt->SetUINT32(MF_MT_INTERLACE_MODE, 2 /* Progressive */);
    mt->SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, ((UINT64)1 << 32) | 1);
    mt->SetUINT32(MF_MT_MPEG2_PROFILE, 1 /* Main */);
    if (level > 0) mt->SetUINT32(MF_MT_MPEG2_LEVEL, (UINT32)level);

    *pp = mt;
    return S_OK;
}

static HRESULT MfMakeInputType(int w, int h, int fps, IMFMediaType** pp)
{
    IMFMediaType* mt = nullptr;
    HRESULT hr = MFCreateMediaType(&mt);
    if (FAILED(hr)) return hr;

    mt->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    mt->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    mt->SetUINT64(MF_MT_FRAME_SIZE, ((UINT64)(UINT32)w << 32) | (UINT32)h);
    mt->SetUINT64(MF_MT_FRAME_RATE, ((UINT64)fps << 32) | 1);
    mt->SetUINT32(MF_MT_INTERLACE_MODE, 2 /* Progressive */);
    mt->SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, ((UINT64)1 << 32) | 1);

    *pp = mt;
    return S_OK;
}

static HRESULT MfSetUi4(IMFTransform* tf, const GUID& g, ULONG v)
{
    ICodecAPI* api = nullptr;
    if (FAILED(tf->QueryInterface(IID_PPV_ARGS(&api))) || !api) return E_NOINTERFACE;
    VARIANT var;
    VariantInit(&var);
    var.vt = VT_UI4;
    var.ulVal = v;
    HRESULT hr = api->SetValue(&g, &var);
    api->Release();
    return hr;
}

// 开一路 MF HEVC 编码会话。失败时 out 里放一句能直接贴给人看的话。
static int MfOpen(int w, int h, int fps, int kbps, char* out, int cap)
{
    MfClose();

    if (!MfUp(out, cap)) return -1;
    if (!g_ownDev) { sprintf_s(out, cap, "no own D3D11 device"); return -1; }

    IMFActivate* act = MfPickHevcActivate();
    if (!act)
    {
        sprintf_s(out, cap, "no hardware HEVC MFT (A card without HEVC encode?)");
        return -2;
    }

    // 异步解锁必须在任何 IMFTransform 调用之前设到 activate 的 store 上，
    // 否则之后每个调用都回 MF_E_TRANSFORM_ASYNC_LOCKED，看起来像「驱动不支持」。
    act->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);

    IMFTransform* tf = nullptr;
    HRESULT hr = act->ActivateObject(__uuidof(IMFTransform), (void**)&tf);
    act->Release();
    if (FAILED(hr) || !tf)
    {
        sprintf_s(out, cap, "ActivateObject -> 0x%08X", (unsigned)hr);
        return -3;
    }

    IMFAttributes* at = nullptr;
    if (SUCCEEDED(tf->GetAttributes(&at)) && at)
    {
        at->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
        at->Release();
    }

    IMFMediaEventGenerator* gen = nullptr;
    hr = tf->QueryInterface(IID_PPV_ARGS(&gen));
    if (FAILED(hr) || !gen)
    {
        // 同步 MFT 也能用，但事件泵要换一套写法；先明确拒掉，别默默跑成错的。
        sprintf_s(out, cap, "MFT is not async (unsupported configuration)");
        tf->Release();
        return -4;
    }

    MFT_OUTPUT_STREAM_INFO osi;
    ZeroMemory(&osi, sizeof(osi));
    tf->GetOutputStreamInfo(0, &osi);

    // D3D 设备管理器要在设类型之前挂上：低延迟 MFT 会在 SetOutputType 时
    // 就按「有设备」去算可用的 surface 数量。
    hr = tf->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, (ULONG_PTR)g_mfMgr);
    if (FAILED(hr))
    {
        sprintf_s(out, cap, "SET_D3D_MANAGER -> 0x%08X", (unsigned)hr);
        gen->Release(); tf->Release();
        return -5;
    }

    int level = MfLevelForSize(w, h, fps);

    IMFMediaType* ot = nullptr;
    IMFMediaType* it = nullptr;
    hr = MfMakeOutputType(w, h, fps, kbps, level, &ot);
    if (SUCCEEDED(hr)) hr = tf->SetOutputType(0, ot, 0);
    if (ot) ot->Release();
    if (FAILED(hr))
    {
        // 这个失败是最有信息量的一个：0xC00D36B4 = MF_E_INVALIDMEDIATYPE，
        // 就是「这个尺寸/level 编码器不接」，VCN 1.0 上 5K 以上都是它。
        sprintf_s(out, cap, "SetOutputType %dx%d L%d -> 0x%08X", w, h, level, (unsigned)hr);
        gen->Release(); tf->Release();
        return -6;
    }

    hr = MfMakeInputType(w, h, fps, &it);
    if (SUCCEEDED(hr)) hr = tf->SetInputType(0, it, 0);
    if (it) it->Release();
    if (FAILED(hr))
    {
        sprintf_s(out, cap, "SetInputType NV12 -> 0x%08X", (unsigned)hr);
        gen->Release(); tf->Release();
        return -7;
    }

    // 码率：类型设完之后再设，这样读回来的值反映真实生效的那个。
    // CBR = 推流的正确模式（码率就是带宽）。存文件的固定质量模式留到后面，
    // 见文件头「没验过」第三条。
    MfSetUi4(tf, CODECAPI_AVEncCommonRateControlMode,
             eAVEncCommonRateControlMode_CBR);
    MfSetUi4(tf, CODECAPI_AVEncCommonMeanBitRate, (ULONG)kbps * 1000u);
    // 1 秒 VBV。给太小会让码率锯齿，给太大首帧 IPPP 会冲高、播放器起播卡。
    MfSetUi4(tf, CODECAPI_AVEncCommonBufferSize, (ULONG)kbps * 1000u / 8u);
    MfSetUi4(tf, CODECAPI_AVEncMPVGOPSize, (ULONG)fps * 2u);
    // 关键：不许 B 帧。有 B 帧时输出顺序和解码顺序不一致，HLS 分段器按 PTS 拼会跳帧。
    MfSetUi4(tf, CODECAPI_AVEncMPVDefaultBPictureCount, 0);

    tf->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    tf->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

    // staging：GPU 侧的 RGBA 拷贝到这里再 Map 读回。BindFlags 只留 SHADER_RESOURCE
    // 是错的，staging 必须 CPU_ACCESS_READ。
    D3D11_TEXTURE2D_DESC sd;
    ZeroMemory(&sd, sizeof(sd));
    sd.Width = (UINT)w;
    sd.Height = (UINT)h;
    sd.MipLevels = 1;
    sd.ArraySize = 1;
    sd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    sd.SampleDesc.Count = 1;
    sd.Usage = D3D11_USAGE_STAGING;
    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ID3D11Texture2D* stg = nullptr;
    hr = g_ownDev->CreateTexture2D(&sd, nullptr, &stg);
    if (FAILED(hr) || !stg)
    {
        sprintf_s(out, cap, "staging texture %dx%d -> 0x%08X", w, h, (unsigned)hr);
        tf->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        gen->Release(); tf->Release();
        return -8;
    }

    g_mf.on        = true;
    g_mf.tf        = tf;
    g_mf.gen       = gen;
    g_mf.provides  = (osi.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
    g_mf.w         = w;
    g_mf.h         = h;
    g_mf.fps       = fps > 0 ? fps : 30;
    g_mf.level     = level;
    g_mf.cbNv12    = (UINT32)((size_t)w * h * 3 / 2);
    g_mf.staging   = stg;
    g_mf.nv12      = (BYTE*)malloc(g_mf.cbNv12);
    g_mf.pts       = 0;
    g_mf.eos       = false;
    g_mf.outFrames = 0;
    g_mf.encMs     = 0.0;
    if (!g_mf.nv12)
    {
        MfClose();
        sprintf_s(out, cap, "out of memory");
        return -9;
    }

    sprintf_s(g_mf.note, sizeof(g_mf.note), "MF HEVC %dx%d L%d %dMbps", w, h, level, kbps);
    sprintf_s(out, cap, "MF HEVC %dx%d level=%d %dMbps", w, h, level, kbps);
    Log("mf: open %dx%d fps=%d kbps=%d level=%d provides=%d outSize=%u",
        w, h, fps, kbps, level, (int)g_mf.provides, (unsigned)osi.cbSize);
    return 0;
}

// RGBA8 → NV12（BT.709 limited range，4:2:0 下采样取 2×2 平均）。
//
// 为什么是 BT.709 limited 而不是 full range：HLS/H.265 的默认标签就是 709 limited，
// 播放器不会去读 VUI 里的 range 标志，按 full range 喂会整体发灰、黑变亮灰。
static void MfRgbaToNv12(const BYTE* rgba, int srcRowPitch, int w, int h, BYTE* nv12)
{
    BYTE* yp = nv12;
    BYTE* up = nv12 + (size_t)w * h;
    BYTE* vp = up + 1;

    for (int y = 0; y < h; y++)
    {
        const BYTE* row = rgba + (size_t)y * srcRowPitch;
        BYTE* dst = yp + (size_t)y * w;
        for (int x = 0; x < w; x++)
        {
            int r = row[x * 4 + 0], g = row[x * 4 + 1], b = row[x * 4 + 2];
            int Y = ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16;
            dst[x] = (BYTE)(Y < 0 ? 0 : (Y > 255 ? 255 : Y));
        }
    }

    for (int y = 0; y < h; y += 2)
    {
        const BYTE* r0 = rgba + (size_t)y * srcRowPitch;
        const BYTE* r1 = rgba + (size_t)(y + 1) * srcRowPitch;
        BYTE* du = up + (size_t)(y / 2) * w;
        BYTE* dv = vp + (size_t)(y / 2) * w;
        for (int x = 0; x < w; x += 2)
        {
            int ar = 0, ag = 0, ab = 0;
            for (int k = 0; k < 2; k++)
            {
                const BYTE* p0 = r0 + (size_t)(x + k) * 4;
                const BYTE* p1 = r1 + (size_t)(x + k) * 4;
                ar += p0[0] + p1[0];
                ag += p0[1] + p1[1];
                ab += p0[2] + p1[2];
            }
            int r = ar / 4, g = ag / 4, b = ab / 4;
            int U = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
            int V = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
            du[x]     = (BYTE)(U < 0 ? 0 : (U > 255 ? 255 : U));
            dv[x]     = (BYTE)(V < 0 ? 0 : (V > 255 ? 255 : V));
        }
    }
}

// 把一帧 RGBA 纹理编成码流，交给 VrlOutWrite。
// 对外签名和 VrlEncodeOne 一致（一次调用一帧），所以 VrlEncThread 那边只改一行。
static int MfEncodeOne(ID3D11Texture2D* rgba, char* out, int cap)
{
    if (!g_mf.on || !g_mf.tf) { sprintf_s(out, cap, "mf not open"); return -1; }
    if (!rgba)                { sprintf_s(out, cap, "mf: null texture"); return -1; }

    LARGE_INTEGER a, b;
    QueryPerformanceCounter(&a);
    // 自己取一次频率，不依赖 g_st.fq —— 那个只在 VrlStreamStart 里初始化过，
    // 而 ENC/MF 自检这条路根本走不到那里（曾经因此除零崩过一次同类代码）。
    static LARGE_INTEGER mfFq;
    if (!mfFq.QuadPart) QueryPerformanceFrequency(&mfFq);

    // ---- 1. GPU 拷到 staging，再读回 CPU ----
    g_ownCtx->CopyResource(g_mf.staging, rgba);

    D3D11_MAPPED_SUBRESOURCE ms;
    ZeroMemory(&ms, sizeof(ms));
    HRESULT hr = g_ownCtx->Map(g_mf.staging, 0, D3D11_MAP_READ, 0, &ms);
    if (FAILED(hr))
    {
        sprintf_s(out, cap, "Map staging -> 0x%08X", (unsigned)hr);
        return -2;
    }
    MfRgbaToNv12((const BYTE*)ms.pData, (int)ms.RowPitch, g_mf.w, g_mf.h, g_mf.nv12);
    g_ownCtx->Unmap(g_mf.staging, 0);

    // ---- 2. 包成 IMFSample ----
    IMFMediaBuffer* buf = nullptr;
    hr = MFCreateMemoryBuffer(g_mf.cbNv12, &buf);
    if (FAILED(hr) || !buf) { sprintf_s(out, cap, "MFCreateMemoryBuffer -> 0x%08X", (unsigned)hr); return -3; }

    BYTE* p = nullptr;
    DWORD maxLen = 0;
    hr = buf->Lock(&p, &maxLen, nullptr);
    if (FAILED(hr)) { buf->Release(); sprintf_s(out, cap, "buf Lock -> 0x%08X", (unsigned)hr); return -3; }
    memcpy(p, g_mf.nv12, g_mf.cbNv12);
    buf->Unlock();
    buf->SetCurrentLength(g_mf.cbNv12);

    IMFSample* smp = nullptr;
    hr = MFCreateSample(&smp);
    if (SUCCEEDED(hr) && smp)
    {
        smp->AddBuffer(buf);
        LONGLONG dur = 10000000LL / (g_mf.fps > 0 ? g_mf.fps : 30);
        smp->SetSampleTime(g_mf.pts);
        smp->SetSampleDuration(dur);
        g_mf.pts += dur;
    }
    buf->Release();
    if (FAILED(hr) || !smp) { sprintf_s(out, cap, "MFCreateSample -> 0x%08X", (unsigned)hr); return -3; }

    // ---- 3. 等 NeedInput → ProcessInput ----
    //
    // 异步 MFT 不是「喂进去就吐」，必须等它发 METransformNeedInput。硬喂会回
    // MF_E_NOTACCEPTING，那条错误在循环里被吞掉就等于丢帧 —— 而且是静默丢。
    bool fed = false;
    ULONGLONG deadline = GetTickCount64() + 2000;

    while (!fed)
    {
        if (GetTickCount64() > deadline)
        {
            smp->Release();
            sprintf_s(out, cap, "mf: no NeedInput within 2s");
            return -4;
        }
        IMFMediaEvent* ev = nullptr;
        HRESULT ehr = g_mf.gen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
        if (ehr == MF_E_NO_EVENTS_AVAILABLE) { Sleep(0); continue; }
        if (FAILED(ehr)) { smp->Release(); sprintf_s(out, cap, "GetEvent -> 0x%08X", (unsigned)ehr); return -4; }

        MediaEventType met = MEUnknown;
        ev->GetType(&met);
        ev->Release();

        if (met == METransformNeedInput)
        {
            hr = g_mf.tf->ProcessInput(0, smp, 0);
            if (hr == MF_E_NOTACCEPTING) break;     // 换个事件再等
            if (FAILED(hr)) { smp->Release(); sprintf_s(out, cap, "ProcessInput -> 0x%08X", (unsigned)hr); return -5; }
            fed = true;
        }
        else if (met == METransformHaveOutput)
        {
            MfDrainOutput();                        // 上一帧的码流，顺手收掉
        }
    }
    smp->Release();

    // ---- 4. 泵到这一帧的输出出来 ----
    //
    // 低延迟 HEVC MFT 一般 1 帧在途，但按规范可以有 N 帧。这里等到「收到一次输出」
    // 就返回，剩下的留在事件队列里，下次调用接着收 —— 不让编码线程为凑齐时序空转。
    int got = MfPumpUntilOutput(2000);

    QueryPerformanceCounter(&b);
    g_mf.encMs += (b.QuadPart - a.QuadPart) * 1000.0 / (mfFq.QuadPart ? mfFq.QuadPart : 1);
    if (got < 0) { sprintf_s(out, cap, "mf: no output within 2s"); return -6; }

    sprintf_s(out, cap, "%d %u", got, g_mf.outFrames);
    return 0;
}

// 收一次输出。返回字节数，0 = 这次没拿到（不一定是错），<0 = 真错。
static int MfDrainOutput()
{
    MFT_OUTPUT_DATA_BUFFER dob;
    ZeroMemory(&dob, sizeof(dob));
    dob.dwStreamID = 0;

    IMFSample* mine = nullptr;
    if (!g_mf.provides)
    {
        MFT_OUTPUT_STREAM_INFO osi;
        ZeroMemory(&osi, sizeof(osi));
        g_mf.tf->GetOutputStreamInfo(0, &osi);
        UINT32 need = osi.cbSize ? osi.cbSize : (3840u * 2160u);
        if (FAILED(MFCreateSample(&mine))) return -1;
        IMFMediaBuffer* mb = nullptr;
        if (FAILED(MFCreateMemoryBuffer(need, &mb))) { mine->Release(); return -1; }
        mine->AddBuffer(mb);
        mb->Release();
        dob.pSample = mine;
    }

    DWORD status = 0;
    HRESULT hr = g_mf.tf->ProcessOutput(0, 1, &dob, &status);

    int got = 0;
    if (SUCCEEDED(hr) && dob.pSample)
    {
        // GetTotalLength 是可靠的那个；硬件编码器的输出 sample 上
        // ConvertToContiguousBuffer 会报 0（0xC00D36B0 之后才变成长度）。
        DWORD total = 0;
        if (SUCCEEDED(dob.pSample->GetTotalLength(&total)) && total > 0)
        {
            IMFMediaBuffer* cb = nullptr;
            if (SUCCEEDED(dob.pSample->ConvertToContiguousBuffer(&cb)) && cb)
            {
                BYTE* q = nullptr;
                DWORD maxLen = 0;
                if (SUCCEEDED(cb->Lock(&q, &maxLen, nullptr)) && q)
                {
                    VrlOutWrite(q, total);
                    g_st.bytes += total;
                    got = (int)total;
                    cb->Unlock();
                }
                cb->Release();
            }
        }
        if (got > 0) { g_mf.outFrames++; g_st.frames++; QueryPerformanceCounter(&g_st.tLast); }
    }
    else if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
    {
        got = 0;                                  // 正常：编码器还要更多输入
    }
    else
    {
        got = -1;
        Log("mf: ProcessOutput -> 0x%08X status=%u", (unsigned)hr, (unsigned)status);
    }

    if (dob.pSample) dob.pSample->Release();
    if (dob.pEvents) dob.pEvents->Release();
    if (mine && dob.pSample != mine) mine->Release();
    return got;
}

static int MfPumpUntilOutput(int timeoutMs)
{
    ULONGLONG deadline = GetTickCount64() + (ULONGLONG)timeoutMs;
    while (GetTickCount64() <= deadline)
    {
        IMFMediaEvent* ev = nullptr;
        HRESULT ehr = g_mf.gen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
        if (ehr == MF_E_NO_EVENTS_AVAILABLE) { Sleep(0); continue; }
        if (FAILED(ehr)) return -1;

        MediaEventType met = MEUnknown;
        ev->GetType(&met);
        ev->Release();

        if (met == METransformHaveOutput)
        {
            int n = MfDrainOutput();
            if (n > 0) return n;
            if (n < 0) return -1;
        }
        else if (met == METransformNeedInput)
        {
            // 当前没有待喂的帧（上一帧已经喂过了）—— 不喂，只是记一笔。
            // 出现频繁的 NeedInput 说明编码器在等我们的渲染线程，属于正常背压。
        }
    }
    return -1;
}

static void MfClose()
{
    if (!g_mf.on && !g_mf.tf) return;

    if (g_mf.tf)
    {
        // 先 EOS 再抽干，否则最后 1~2 帧留在编码器里，录完会少一截。
        g_mf.tf->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        for (int i = 0; i < 64; i++)
        {
            if (MfDrainOutput() <= 0) break;
        }
        g_mf.tf->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
    }
    if (g_mf.nv12)    { free(g_mf.nv12);    g_mf.nv12 = nullptr; }
    if (g_mf.staging) { g_mf.staging->Release(); g_mf.staging = nullptr; }
    if (g_mf.gen)     { g_mf.gen->Release();     g_mf.gen = nullptr; }
    if (g_mf.tf)      { g_mf.tf->Release();      g_mf.tf = nullptr; }
    g_mf.on = false;
}

// 8899 的自检入口：不经过渲染线程，直接喂若干帧纯色/渐变，报 fps 与码率。
// 这个存在的理由和 ENC 一样 —— 让测试者一条命令就能判断「这台机器能不能编」，
// 不用先开流、不用连播放器、不用猜 HLS 那一段有没有问题。
static int MfSelfTest(int w, int h, int frames, int kbps, char* out, int cap)
{
    if (!g_ownDev || !g_ownCtx) { sprintf_s(out, cap, "no D3D11 device - send PTR first"); return -1; }

    char err[256] = {0};
    int rc = MfOpen(w, h, 30, kbps, err, sizeof(err));
    if (rc != 0) { sprintf_s(out, cap, "MfOpen: %s", err); return rc; }

    // 一张 RGBA 输入纹理，**每帧内容相同**。
    //
    // 这是故意的：静止内容的自然码率只有 20 Mbps 上下，目标 5 和 80 都够得着，
    // 所以「设 5 出 5、设 80 出 80」才能证明码率控制真的在工作。换成每帧都变的
    // 内容就测不出来了 —— 那种内容在最高 QP 下仍需 1.36 bpp，任何低目标都到不了，
    // 看起来和「码率控制失效」一模一样。encbench 上正是这个坑害我判断反了两版。
    D3D11_TEXTURE2D_DESC td;
    ZeroMemory(&td, sizeof(td));
    td.Width = (UINT)w; td.Height = (UINT)h;
    td.MipLevels = 1; td.ArraySize = 1;
    td.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    ID3D11Texture2D* tex = nullptr;
    if (FAILED(g_ownDev->CreateTexture2D(&td, nullptr, &tex)) || !tex)
    {
        MfClose();
        sprintf_s(out, cap, "CreateTexture2D %dx%d failed", w, h);
        return -2;
    }

    unsigned long long bytes0 = (unsigned long long)g_st.bytes;
    VrlHiResTimer();
    // g_st.fq 只在 VrlStreamStart 里取过。自检不经过那条路，直接用它会除零。
    LARGE_INTEGER fq;
    QueryPerformanceFrequency(&fq);
    LARGE_INTEGER t0, t1;
    QueryPerformanceCounter(&t0);

    int ok = 0;
    for (int i = 0; i < frames; i++)
    {
        char msg[128] = {0};
        if (MfEncodeOne(tex, msg, sizeof(msg)) != 0) { sprintf_s(out, cap, "frame %d: %s", i, msg); break; }
        ok++;
    }

    QueryPerformanceCounter(&t1);
    double ms = (t1.QuadPart - t0.QuadPart) * 1000.0 / (fq.QuadPart ? fq.QuadPart : 1);
    unsigned long long used = (unsigned long long)g_st.bytes - bytes0;

    tex->Release();
    MfClose();

    sprintf_s(out, cap, "%dx%d %d frames / %.1f ms = %.1f fps  %.2f MB -> %.1f Mbps",
              w, h, ok, ms, ms > 0.0 ? ok * 1000.0 / ms : 0.0,
              used / 1048576.0, ms > 0.0 ? (used * 8.0 / 1000000.0) / (ms / 1000.0) : 0.0);
    return ok == frames ? 0 : -3;
}
