// VRLive —— 双眼 SBS 截图（开发期对照用）
// 拆分自 VRLive.cs（partial class）。改这里只需要看这一段职责。
//
// 存什么：编码器真正吃到的那一张 equirectSbs，左半左眼、右半右眼，等距柱状。
// 不是 Unity 的桌面截图 —— 那个拍到的是预览相机 / 主相机画面，没有双眼并排，
// 也没法跟推流出去的东西逐像素对齐。
//
// ===================== 三条硬约束（都是踩过的坑，别试图绕） =====================
//
// 1. 只有开流/录制时 equirectSbs 才有内容：StreamStart 里创建、StreamStop 里
//    Destroy 并置 null。所以没开流时直接拒绝，不去存一张黑图让人以为功能坏了。
//
// 2. 一次 5120x2560 的 ReadPixels + EncodeToPNG 是**秒级同步操作**，按下会当场
//    卡一帧。这是 ReadPixels 的实现决定的（GPU 必须等整条命令队列排空），
//    没有异步版本可用。开发期对照够用，不进发行版流程。
//
// 3. 写盘只能走 FileManagerSecure，白名单是 Saves / Custom / 两者的 PluginData。
//    System.IO 在 DynamicCSharp 沙箱的禁用命名空间里 —— 一旦 using 进去，
//    整个脚本编译失败，面板都不出来。
//
// ===================== 朝向：必须翻一次（2026-12-02 实测） =====================
//
// equirectSbs 里的行序本来就是倒的 —— StreamComposeSbs 用负高度的 src rect
// 把源图翻过来贴，目的是让 NVENC 拿到的画面正立（注释见 Stream.cs:413）。
// ReadPixels 又按纹理行序读，于是读回图像还是倒的。
//
// 证据：Custom/PluginData/VRLive/dn_223009_off_n0.png 就是倒的。Denoise 那段
// 拿它算 PSNR / 频谱，朝向无所谓，所以一直没人管。这里存给人看，逐行对折翻回来。
//
// 另一条容易搞错的：**不用管 R/B 通道**。走 Unity 的 TextureFormat.RGBA32 +
// ImageConversion.EncodeToPNG 时通道是对的（dn_*.png 的肤色正常即可证明）。
// 之前 eval_input.png 缺红是原生探针那条 WIC 路径的问题，跟这里无关。
using System;
using UnityEngine;
using MVR.FileManagementSecure;     // FileManagerSecure：写白名单只有 Custom/PluginData 等

namespace VrLive
{
    public partial class VRLive
    {
        // 和 Denoise 的 dn_*.png 放同一个目录，方便两边直接对照命名排序。
        const string SHOT_DIR = "Custom/PluginData/VRLive";

        bool shotPending;
        float shotQueuedAt;
        int shotSeq;

        // ===================== 入口 =====================

        // 按钮和 F10 热键的统一入口：只置标志。
        // 真正读像素放在 ShotTick 里 —— 那里 equirectSbs 刚被 StreamComposeSbs
        // 和 DnUpdate 写完，是这一帧的终态（见 StreamPushFrame）。
        // 在这里直接读会拿到上一帧还没定稿的内容，或者在渲染线程之外读空。
        void ShotTake()
        {
            if (!streamOn || equirectSbs == null)
            {
                ShotNote("<color=#FFB74D>" + T("截图：先开始录制或推流") + "</color>", 5f);
                SilentLog("VRLive[shot]: 拒绝 —— 没在推流/录文件，equirectSbs 没内容");
                return;
            }
            // 连按两次不排队两次：一次就是一两秒，排两个只会叠着卡。
            if (shotPending) return;
            shotPending = true;
            shotQueuedAt = Time.realtimeSinceStartup;
            ShotNote(T("截图：已排队"), 3f);
        }

        // 每帧在 StreamPushFrame 里、DnUpdate 之后调用。
        void ShotTick()
        {
            if (!shotPending) return;
            shotPending = false;

            // 排队超过 2 秒还没轮到，说明中途停流了（StreamPushFrame 直接 return，
            // 这段根本不跑）。丢掉，免得下次开流凭空多存一张上一场戏的画面 ——
            // 那种图比没有更坏：文件名带时间戳，事后分不清是哪一次。
            if (Time.realtimeSinceStartup - shotQueuedAt > 2f)
            {
                SilentLog("VRLive[shot]: 排队超时（中途停流），丢弃");
                return;
            }

            ShotWrite();
        }

        // ===================== 落盘 =====================

        void ShotWrite()
        {
            RenderTexture rt = equirectSbs;
            if (rt == null) return;

            int w = rt.width;
            int h = rt.height;
            Texture2D tex = null;
            RenderTexture prev = RenderTexture.active;
            try
            {
                RenderTexture.active = rt;
                tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                // recursive=false：不需要 mipmap，省掉一整条生成链。
                tex.ReadPixels(new Rect(0f, 0f, (float)w, (float)h), 0, 0, false);
                tex.Apply(false);

                ShotFlipV(tex, w, h);

                // 静态调用而不是 tex.EncodeToPNG() 扩展方法：两者等价，
                // 但静态形式不依赖扩展方法的命名空间查找，批处理编译器下更稳。
                byte[] png = UnityEngine.ImageConversion.EncodeToPNG(tex);
                RenderTexture.active = prev;

                string name = "sbs_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")
                            + "_" + w + "x" + h + "_" + ShotTag() + ".png";
                string path = ShotDir() + "/" + name;
                FileManagerSecure.WriteAllBytes(path, png);
                shotSeq++;

                DebugLog("VRLive[shot]: " + path + " " + w + "x" + h
                    + " 字节=" + png.Length + " 第 " + shotSeq + " 张");
                ShotNote("<color=#7CFC00>" + T("截图：已保存") + " " + name + "</color>", 8f);
            }
            catch (Exception e)
            {
                // 失败要露出来：截图是用户主动按的动作，静默失败会让人以为按错了。
                ShotNote("<color=#FF5252>" + T("截图失败") + ": " + e.Message + "</color>", 8f);
                SilentErr("VRLive[shot]: 异常 - " + e.Message);
            }
            finally
            {
                RenderTexture.active = prev;
                if (tex != null) Destroy(tex);
            }
        }

        // 逐行对折。用 raw bytes 而不是 GetPixels32：
        // 5120x2560 的 Color32[] 是 1310 万个 struct，GetPixels32 走逐元素拷贝，
        // 量级比 BlockCopy 差一到两个数量级；而这里每行只是 20 KB 的整块搬运。
        // 代价是一次性 52 MB 临时数组（raw 本身），发完 PNG 就还给 GC。
        void ShotFlipV(Texture2D tex, int w, int h)
        {
            byte[] raw = tex.GetRawTextureData();
            int stride = w * 4;
            if (raw == null || raw.Length < stride * h) return;

            byte[] row = new byte[stride];
            for (int y = 0; y < h / 2; y++)
            {
                int a = y * stride;
                int b = (h - 1 - y) * stride;
                Buffer.BlockCopy(raw, a, row, 0, stride);
                Buffer.BlockCopy(raw, b, raw, a, stride);
                Buffer.BlockCopy(row, 0, raw, b, stride);
            }
            tex.LoadRawTextureData(raw);
            tex.Apply(false);
        }

        // 白名单里 PluginData 的上级目录都是现成的，VRLive 子目录要自己建；
        // 建不出来就降到 PluginData 根 —— 不因为一个目录名让整次截图失败。
        string ShotDir()
        {
            string dir = SHOT_DIR;
            if (!ShotDirExists(dir))
            {
                try { FileManagerSecure.CreateDirectory(dir); } catch (Exception) { }
            }
            if (!ShotDirExists(dir)) dir = "Custom/PluginData";
            return dir;
        }

        // DirectoryExists 第二参数是 secure 开关，都用 try 包住 ——
        // 目录不存在时它可能抛也可能返回 false。
        bool ShotDirExists(string p)
        {
            try { return FileManagerSecure.DirectoryExists(p, true); }
            catch (Exception) { return false; }
        }

        // 文件名里带上这次拍摄的有效配置。理由很实在：三张图分不清哪张是哪个档，
        // 靠肉眼和统计反推两次都推错过。写进名字就不用再猜了。
        //   msaa2_mip0_Deferred   = MSAA 2x、mip 关、相机走 Deferred
        //   msaa1_mip1_Forward    = MSAA 关、mip 开、相机走 Forward
        // mip 记的是**实际生效**的值（SegMipsOn），不是勾选框的状态 ——
        // 勾了但 MSAA 没关时它会显示 mip0，那正是要暴露的事。
        string ShotTag()
        {
            string tag = "msaa" + myMsaaLevel + "_mip" + (SegMipsOn() ? "1" : "0");
            if (renderCam != null)
                tag += "_" + renderCam.actualRenderingPath.ToString();
            if (IsSegmentMode())
                tag += "_seg" + segCount;
            return tag;
        }

        // 复用状态第二行的保留位：StreamUpdateStat 只在 hostErrorUntil 到期后
        // 才把地址写回来，所以这里设个 5~8 秒的截止时间就能占住那一行。
        // 选第二行不选 HUD：VR 里看不到，桌面上那一行本来就贴着面板中央，
        // 按完按钮一眼就能看到「存到哪了」。
        void ShotNote(string s, float seconds)
        {
            hostErrorUntil = Time.unscaledTime + seconds;
            if (streamStatLine2 != null) streamStatLine2.val = s;
        }
    }
}
