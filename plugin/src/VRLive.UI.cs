// VRLive —— 面板构建与文字刷新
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


        // ---------- 隐藏项辅助：保留 storable，不建界面控件 ----------
        //
        // 2026-11-20 的 UI 评审把界面从 70 项压到 30 项。被拿掉的项并没有删功能：
        // 它们的 JSONStorable 照样创建、照样注册，场景里存的值照样读回来，
        // 代码里 .val 的读取一律不受影响 —— 只是不再 CreateToggle/CreateSlider。
        JSONStorableBool HiddenToggle(string label, bool def)
        {
            JSONStorableBool s = new JSONStorableBool(label, def);
            s.storeType = JSONStorableParam.StoreType.Full;
            RegisterBool(s);
            return s;
        }

        JSONStorableFloat HiddenFloat(string label, float def, float min, float max)
        {
            JSONStorableFloat s = new JSONStorableFloat(label, def, min, max, true, true);
            s.storeType = JSONStorableParam.StoreType.Full;
            RegisterFloat(s);
            return s;
        }

        JSONStorableStringChooser HiddenChooser(string label, List<string> entries, int defIdx)
        {
            string def = (defIdx >= 0 && defIdx < entries.Count) ? entries[defIdx] : "";
            JSONStorableStringChooser s = new JSONStorableStringChooser(label, entries, def, label);
            s.storeType = JSONStorableParam.StoreType.Full;
            RegisterStringChooser(s);
            return s;
        }

        JSONStorableColor HiddenColor(string label, Color color)
        {
            HSVColor hsv = HSVColorPicker.RGBToHSV(color.r, color.g, color.b);
            JSONStorableColor s = new JSONStorableColor(label, hsv);
            s.storeType = JSONStorableParam.StoreType.Full;
            RegisterColor(s);
            return s;
        }

        void BuildUI()
        {
            Utils.OnInitUI(CreateUIElement);

            // ===================== -1. 界面语言（最顶上） =====================
            // 只翻显示层：控件标题走 UIDynamic.label，下拉选项走 displayChoices。
            // storable 的 name 和 choices 一个字都不动，所以老场景的设置全保留。
            // 默认英文 —— VaM 本身是英文软件，Hub 上的读者也是英文用户。
            uiLangChooser = SetupChooserLoc("界面语言", LANG_NAMES, LANG_EN, false, "界面语言");
            uiLangChooser.setCallbackFunction += (string v) => { OnLanguageChanged(); };

            // ===================== 0. 隐藏其他相机（置顶） =====================
            // 勾上把直接画到屏幕的相机 cullingMask 清零（只留 UI 那条路走的是另一套），
            // 取消勾选时按原样恢复。ESC 也会恢复。
            // 放在最上面是因为它决定「渲染时桌面上还看不看得到场景」，属于开工前先定的开关。
            // 显示名比 storable 名短一截：原标签在半宽面板里被截成
            // "Hide Other Cameras (ESC"，"Cameras" 换成 "Cams" 才放得下。
            hideOtherCamsChooser = SetupToggleLoc("隐藏其他相机（ESC 恢复）", false, false, "隐藏其他相机（ESC）");
            hideOtherCamsChooser.setCallbackFunction += (bool v) => { SetOtherCamerasHidden(v); };

            // ===================== 1. 渲染总开关 =====================
            // 这就是原来的「预览」开关。名字骗人：它管的是整条渲染管线 ——
            // 关掉之后 UpdateVRPreview 不再被调用，equirect 不渲，相机也起不来
            // （点开始只会得到一句「先开渲染总开关」）。所以放到最上面并改名。
            previewChooser = SetupToggleLoc("渲染总开关", true, false, "渲染总开关");
            previewChooser.setCallbackFunction += (bool v) =>
            {
                if (!v && streamOn) StreamStop();
                // 打开时强制走一次完整重建。原来只置 myNeedSetup，而 Setup 里
                // BeginVRPreview 还挂在一个「尺寸/参数变了」的条件下：只要这个
                // 条件不成立，renderCamParentObj 就会一直是 null，点了开关什么
                // 都不会发生（渲染闸门第一项就 false）。把 oldPreviewSize 打成
                // -1 让条件必然成立，一次重建把相机和 equirect 全部补齐。
                if (v) oldPreviewSize = -1f;
                myNeedSetup = true;
                UpdateStreamButton();   // 关掉总开关时把「▶ 开始」一起置灰
            };

            // ===================== 2. 显示预览窗口 =====================
            // 只管「桌面右下角那块预览画面画不画」，跟渲染管线无关（那是上面那个
            // 渲染总开关）。勾上就一直画，不管当前选中的是不是本插件依附的 atom；
            // 不勾就完全不画 —— 原来那版是「常开」，不勾还得切走 atom 才消失，
            // 语义绕，改成直白的开关。
            previewStaysOpenChooser = SetupToggleLoc("显示预览窗口", true, false, "显示预览窗口");

            // ===================== 3. 播放 / 停止 =====================
            // 合成一个按钮，文字随状态变。两个 Action 仍然分开注册，
            // 热键和 VaM 的触发器照旧能分别调用。
            Utils.SetupAction(this, "开始相机", StreamStart);
            Utils.SetupAction(this, "停止相机", StreamStop);
            streamToggleButton = Utils.SetupButton(this, "▶ 开始", ToggleStreamFromUi, false);
            LocReg(streamToggleButton, "▶ 开始");

            // 原生层没就绪就把这个按钮锁上：BepInEx 没装、dll 没到位的时候，
            // 点它只会得到一句「连不上 8899」，还得等十几秒超时。原因写在下面那行。
            HealthInit();

            // ===================== 4. 状态两行 + 复制 =====================
            // 第一行：帧率 / 尺寸 / 已送帧数
            // 第二行：推流地址，或存文件的目录（只到目录，不带文件名）
            streamStat = new JSONStorableString("StreamStat", "");
            Utils.SetupInfoOneLine(this, streamStat, false);
            streamStatLine2 = new JSONStorableString("StreamStat2", "");
            UIDynamicTextInfo line2Ui = Utils.SetupInfoTextNoScroll(this, streamStatLine2, 78f, false);
            if (line2Ui != null && line2Ui.text != null)
            {
                // 默认是横向溢出裁掉：半宽下 "F:/Downloads/virt-a-mate" 就占满一行，
                // 后面的 Saves\VrLive 直接被切没了。改成折行。
                line2Ui.text.horizontalOverflow = HorizontalWrapMode.Wrap;
                line2Ui.text.verticalOverflow = VerticalWrapMode.Overflow;
            }
            UIDynamicButton copyAddrButton = Utils.SetupButton(this, "复制地址", CopyStreamTarget, false);
            LocReg(copyAddrButton, "复制地址");
            RefreshStreamTargetLines();

            // ===================== 5. 输出方式（二选一） =====================
            streamTargetChooser = SetupChooserLoc("输出方式", STREAM_TARGET_NAMES, 0, false, "输出方式", "Stream (HTTP Live)", "Record to File");
            streamTargetChooser.setCallbackFunction += (string v) =>
            {
                streamHttp = (v == STREAM_TARGET_NAMES[0]);
                // 换路线就把帧率拨到那一路的正确值：60 / 36 不是口味问题，
                // 是「动画推进方式」和「GPU 吞吐」分别定出来的。
                ApplyTargetDefaults();
                // 顺手把场景里所有 Timeline 的时间基准也拨到这条路线该用的那个
                // （等价于用户自己去点面板上的 All → 按钮）：
                //   存文件 —— Game time。录的时候锁了 Time.captureFramerate，
                //     动画必须跟 deltaTime 走才对得上视频帧；跟墙钟走就是慢放。
                //   推流   —— Real time。没有成片时间轴，音频对齐优先。
                // 场景加载时 storable 的 restore 也会走这个回调，那时 isLoading 为
                // 真 —— 跳过，免得光是打开场景就把别人的时间线改了。
                if (SuperController.singleton == null || !SuperController.singleton.isLoading)
                {
                    if (streamHttp) TimelineAllRealTime();
                    else TimelineAllGameTime();
                }
                RefreshStreamTargetLines();
            };

            // 直播服务器地址：只管推流时的 IP 和端口。默认填本机检测结果 + 默认端口，
            // 换台机器时端口被占就直接在这里改，不用去改代码。
            streamHostChooser = new JSONStorableString("直播服务器地址", GetLanIp() + ":" + DEFAULT_HTTP_PORT);
            RegisterString(streamHostChooser);
            UIDynamicLabelInput hostUi = Utils.SetupTextInput(this, "直播服务器地址", streamHostChooser, false);
            if (hostUi != null) LocRegText(hostUi.label, "直播服务器地址");
            streamHostChooser.setCallbackFunction += (string v) => { RefreshStreamTargetLines(); };

            // ===================== 6. 开相机时恢复播放 =====================
            // 勾上：开始相机时如果 VaM 处于冻结（主界面的 freeze），先解冻；
            // 停止相机时再冻结回去（只在开流前确实是冻结状态时才冻回去，
            // 跟 Eosin 原插件的 unfrozeOnStart 一个路子）。
            // 控件在面板底部的「开关」区（BuildUI 末尾统一创建）。

            // ===================== 7. 预览组 =====================
            // 「VR相机切换为预览模式」：勾上 = 预览走平面透视（每眼 1 遍），
            // 不勾 = 走 cubemap 全景（每眼 5 遍）。默认勾着省资源；
            // 开始相机时自动取消（相机必须要 cubemap），结束后还原。
            // 「VR相机切换为预览模式」勾选框 2026-12-04 起不再建（见 UI.cs 开关区），
            // 这里只剩 FOV 滑块。
            streamPlanarFovChooser = new JSONStorableFloat("预览 FOV", 100, 60, 140, true, true);
            RegisterFloat(streamPlanarFovChooser);
            LocReg(CreateSlider(streamPlanarFovChooser, true), "预览 FOV");

            // ===================== 8. 相机参数 =====================
            // 相机角分辨率（像素/度）。**这是所有渲染源唯一的尺寸旋钮**：
            // 宽 = 水平 FOV × 这个值，高 = 宽 ÷ (tanH/tanV)（相机 aspect 必须
            // 与视锥一致，否则画面拉扁）。方形视锥时它就等于垂直 FOV × 这个值。
            //
            // 为什么不用「边长为 N 像素」：同一个边长在三种相机上意味着三种角分辨率。
            // 立方图每面 90°，单段 140×140，两段 120×90 —— 都叫 2048 的时候，
            // 它们分别是 22.8 / 14.6 / 20.5 px/度。同一个数字调出来三种画质，
            // 换档就失去可比性，也没法照着输出分辨率去定值。
            //
            // 定标：3840 宽铺 180° 是 21.3 px/度，所以 22 = 源图不比 8K 输出软。
            // 下限 10 大约是它的一半（明显糊，但每面面积只剩 1/5）；上限 65 是为了让
            // 90°~150° 九档单面都不欠采样（临界值见 README 那张表：90→29、140→52、150→65）。
            // 代价在显存：res=65 时单面 140° 是 9096²（663 MB），5 面是 5848²×5（1.34 GB），
            // 都是「颜色+深度、无 MSAA」的口径，8GB 卡只在中低 FOV 下宽裕。
            // 超过临界只多出抗锯齿 —— 画布钉死在 22.76 px/度，多出来的源像素全被丢掉。
            angResChooser = new JSONStorableFloat("相机角分辨率", 22f, 10f, 65f, true, true);
            RegisterFloat(angResChooser);
            LocReg(CreateSlider(angResChooser, true), "相机角分辨率");
            // 尺寸变了就得重建 RT。Setup 里靠比较 oldAngRes 决定重建，但那个比较
            // 只有在 myNeedSetup 被置起的时候才会跑 —— 少了这一句，滑块拖动只会
            // 改面板上的数字，画面一直是旧尺寸，而且没有任何提示。
            angResChooser.setCallbackFunction += (float v) =>
            {
                myNeedSetup = true;
                RefreshBitrateInfo();
            };

            // 上限 4096：这张是 180° 等距柱状图，SBS 宽 = 单眼 ×2 = 8192，正好是 NVENC
            // 的宽度上限。再多一个像素不是变慢，是 nvEncInitializeEncoder 直接回
            // NV_ENC_ERR_INVALID_PARAM、会话当场作废，所以不给这个选项。
            // 初值跟路线走（推流 2560 / 存文件 3840），之后由 ApplyTargetDefaults 拨。
            streamEyeSizeChooser = new JSONStorableFloat("相机单眼分辨率",
                streamHttp ? STREAM_EYE_STREAM : STREAM_EYE_FILE, 480, 4096, true, true);
            RegisterFloat(streamEyeSizeChooser);
            streamEyeSizeUi = CreateSlider(streamEyeSizeChooser, true);
            LocReg(streamEyeSizeUi, "相机单眼分辨率");

            // ============ 码率：默认自动 ============
            // 「这次该开多少」不该是个手感问题。码率 = 整幅像素 × 输出帧率 × bpp，
            // 眼宽一改、帧率一改这个数就变了，靠记忆里的值必然一半时间是错的。
            streamAutoBitrateChooser = SetupToggleLoc("码率自动（按分辨率×帧率）", true, false, "码率自动（按分辨率×帧率）");
            streamQualityChooser = SetupChooserLoc("画质档位", STREAM_QUALITY_NAMES, 0, false, "画质档位", "Balanced (recommended)", "Compact (-28%)", "Quality (+45%)");

            streamMbpsChooser = new JSONStorableFloat("相机码率", 100, 10, 400, true, true);
            RegisterFloat(streamMbpsChooser);
            streamMbpsUi = CreateSlider(streamMbpsChooser, true);
            LocReg(streamMbpsUi, "相机码率");

            // ============ 存文件：恒定 QP，码率滑块不参与 ============
            //
            // 为什么不能沿用码率：CBR 的语义是「把额度花掉」，设 400 就一路降 QP
            // 逼近 400，体积由滑块决定而不是由内容决定。实测 7680x3840 额度 400
            // 跑出 0.210 bpp，而同一台机器 VRRenderer 用 libx265 CRF18 只要
            // 0.054 bpp（3 分钟 2GB）—— 差 4 倍，大头是率控模式不是内容。
            // 换成恒定 QP 之后，体积只跟「画面复杂度 × 一个固定量化精度」有关。
            //
            // 档位对照（凭经验，认不准就录 10 秒看体积）：
            //   18~20 接近视觉无损，体积大   22 均衡（默认）
            //   24~26 明显小一截，静态场景几乎看不出   28+ 省空间，暗部会起块
            fileQpChooser = new JSONStorableFloat("存文件画质 QP", 22, 16, 34, true, true);
            RegisterFloat(fileQpChooser);
            LocReg(CreateSlider(fileQpChooser, true), "存文件画质 QP");
            fileQpChooser.setCallbackFunction += (float v) => { RefreshBitrateInfo(); };

            // 录制时长（参考 VRenderer 的 "Seconds To Record"）。
            // 最小值 1、初始最大值 600、默认 300。constrained=false 才能手填超过
            // 当前最大值，再由回调把范围抬上去（不设上限）。
            recordSecondsChooser = new JSONStorableFloat("录制时长（秒）", 300f, 1f, 600f, true, true);
            recordSecondsChooser.constrained = false;
            RegisterFloat(recordSecondsChooser);
            recordSecondsUi = CreateSlider(recordSecondsChooser, true);
            recordSecondsUi.rangeAdjustEnabled = true;   // 参考图里的 Ranges 1X / 10X
            if (recordSecondsUi.slider != null) recordSecondsUi.slider.wholeNumbers = true;
            LocReg(recordSecondsUi, "录制时长（秒）");
            recordSecondsChooser.setCallbackFunction += (float v) => { GrowRecordSecondsMax(v); };

            // 自动档下这个滑块不参与开流，只是保留上次手填的值；实际用多少看下面这行。
            bitrateInfo = new JSONStorableString("BitrateInfo", "");
            bitrateInfoUi = Utils.SetupInfoTextNoScroll(this, bitrateInfo, 110f, false);
            if (bitrateInfoUi != null && bitrateInfoUi.text != null)
            {
                bitrateInfoUi.text.horizontalOverflow = HorizontalWrapMode.Wrap;
                bitrateInfoUi.text.verticalOverflow = VerticalWrapMode.Overflow;
            }

            streamEyeSizeChooser.setCallbackFunction += (float v) => { RefreshBitrateInfo(); };
            streamMbpsChooser.setCallbackFunction += (float v) => { RefreshBitrateInfo(); };
            streamQualityChooser.setCallbackFunction += (string v) => { RefreshBitrateInfo(); };
            streamAutoBitrateChooser.setCallbackFunction += (bool v) => { RefreshBitrateInfo(); };

            // 恒定输出帧率。36 是实测甜点：P4 预设 enc 10ms，2560 眼宽 GPU 71%。
            streamFpsChooser = new JSONStorableFloat("相机帧率（恒定）", 36, 15, 60, true, true);
            RegisterFloat(streamFpsChooser);
            streamFpsUi = CreateSlider(streamFpsChooser, true);
            LocReg(streamFpsUi, "相机帧率（恒定）");
            streamFpsChooser.setCallbackFunction += (float v) => { RefreshBitrateInfo(); };

            // 上面四个控件的值都齐了，这里补一次初始文字
            RefreshBitrateInfo();

            // 全景渲染期间关掉实时阴影。默认勾着 —— 见 UpdateVRPreview 的注释：
            // built-in 管线下每调一次 cam.Render() 都要重算 shadow map，全景一帧
            // 要渲 6~10 遍，等于把同一份 shadow map 重建 6~10 次；而 shadow map
            // 尺寸只由 QualitySettings 决定，跟 cubemap 面分辨率毫无关系，所以
            // 降面分辨率对这块是零收益。觉得画面变平就取消勾选。
            // 默认不关阴影：关了人物没有实时阴影，看着像塑料，比掉几帧更难受。
            // 想要帧率的人自己勾。
            // 「全景渲染时关闭实时阴影」勾选框在底部「开关」区。

            // 音轨只对「存储到文件」有意义：推流那条是裸 HEVC over HTTP，
            // 没有容器可以放音频。勾着但选了推流时，开流会在日志里说明一句然后跳过。
            // 「录制音频」勾选框在底部「开关」区。

            // ============ 8.5 Timeline 时间模式 ============
            // 先扫一遍再建控件：这一块的高度是按条数算的，控件建完再改高度要多绕一圈。
            //
            // 先用自己探一下 TypeDescriptor 在这套沙箱里能不能跑 —— 我们是 MVRScript，
            // 跟 AtomPlugin 一样是 MonoBehaviour。这行日志能直接区分「沙箱把
            // System.ComponentModel 也拦了」和「属性名对不上」两种完全不同的故障。
            try
            {
                int probe = TypeDescriptor.GetProperties(this).Count;
                SilentLog("VRLive: TypeDescriptor 自检 = " + probe + " 个属性"
                    + (probe > 0 ? "（可用）" : "（空，读别的插件必失败）"));
            }
            catch (Exception e)
            {
                SilentErr("VRLive: TypeDescriptor 自检失败 - " + e.Message);
            }
            ScanTimelinePlugins();
            timelineInfo = new JSONStorableString("TimelineModes", BuildTimelineText());
            timelineInfoUi = Utils.SetupInfoTextNoScroll(this, timelineInfo,
                30f * Mathf.Max(1, timelineModes.Count) + 14f, false);
            if (timelineInfoUi != null && timelineInfoUi.text != null)
            {
                timelineInfoUi.text.horizontalOverflow = HorizontalWrapMode.Wrap;
                timelineInfoUi.text.verticalOverflow = VerticalWrapMode.Overflow;
            }
            UIDynamicButton allRealButton = Utils.SetupButton(this, "全部设置为real time", TimelineAllRealTime, false);
            LocReg(allRealButton, "全部设置为real time");
            UIDynamicButton allGameButton = Utils.SetupButton(this, "全部设置为 game time", TimelineAllGameTime, false);
            LocReg(allGameButton, "全部设置为 game time");

            // ===================== 9. 基础 =====================
            // 渲染模式只留 VR180 / VR360 立体：相机只认立体，平面预览另有开关。
            JSONStorableStringChooser renderModeChooser = SetupChooserLoc("渲染模式", RENDERMODE_NAMES_SHORT, 0, true, "渲染模式", "VR180 Stereo", "VR360 Stereo");
            // 立体模式只剩三档：每眼 5 面（立方图，全向准确）、每眼 2 面（分段
            // 球面，重场景明显更快）、每眼 1 面（一遍，正前方一个方形窗口）。
            // 默认档跟着输出方式走（2026-11-29）：
            //   推流 —— 每眼1面。推流帧率定在 36，5 面 ×2 眼一帧要渲十遍，
            //     那张卡上根本跑不到 36；1 面只渲两遍，是唯一能填满帧率的档。
            //   存文件 —— 每眼5面。那条路不限实时，一帧可以慢慢渲，画质优先，
            //     而且立方图是全向准确的，不存在「转头看到黑边」。
            // 初值在这里定一次；之后换输出方式时由 ApplyTargetDefaults 跟着拨，
            // 跟帧率、单眼分辨率是同一个路子。
            stereoModeUI = SetupChooserLoc("立体模式", STEREOMODE_NAMES_SHORT,
                streamHttp ? STEREO_SINGLE140 : STEREO_STATIC, true, "立体模式",
                "5 Cams / Eye", "2 Cams / Eye", "1 Cam / Eye (fixed, FOV below)");
            // 单眼 1 面档的 FOV，紧跟「立体模式」下面，瞳距之前 ——
            // 这两个是同一个话题（这一档怎么拍），瞳距是所有档通用的。
            // 滑块连续，SingleFovDeg() 吸附到 90 + 10k，实际只有 90/100/.../170
            // 九个取值。档距回到 10：细扫那一轮（90~110 步进 1）在 2048² 下
            // 测出来毫无规律，说明那条曲线不是「找拐点」能解决的，
            // 再密的采样也只是把噪声采出来。
            //
            // 默认 140：150 在同样一张源图上把视锥展得更开，中心那块被摊薄，
            // 画面中间会糊；140 是「覆盖」和「中心清晰度」都还能看的那一档。
            // label（storable 名）保留「单眼1面FOV」：它是存档里的键，改名等于把老场景
            // 的 FOV 丢掉；显示名走 key，跟着上面的 Cam 叫法走。
            singleFovChooser = SetupSliderLoc("单眼1面FOV", 140f, 90f, 170f, true, "单眼1相机FOV");
            singleFovChooser.setCallbackFunction += (float v) =>
            {
                float snapped = 90f + Mathf.Round((v - 90f) / 10f) * 10f;
                // 赋值会再进一次回调，第二次就相等了，不会递归。
                if (Mathf.Abs(snapped - v) > 0.01f)
                {
                    singleFovChooser.val = snapped;
                    return;
                }
                // 段布局变了：视锥、segHalfW、_CoverFov 全跟着走，必须重设。
                oldOverlap = -1f;
                myNeedSetup = true;
            };
            JSONStorableFloat ipdChooser = SetupSliderLocRange("瞳距（毫米）", DEFAULT_IPD, 40, 90, true, "瞳距（毫米）");
            JSONStorableStringChooser msaaChooser = SetupChooserLoc("VR 与平面 MSAA", MSAA_NAMES, DEFAULT_MSAA_IDX, true, "VR 与平面 MSAA", "Off", "2x", "4x", "8x");

            // 段纹理 mipmap 紧跟 MSAA 建、**同一侧（rightSide=true）**：
            // 两者互斥（Unity 的 MSAA RT 不能带 mipmap，会静默关掉），所以勾 mip
            // 之前必须把 MSAA 拨到「关闭」。放一起用户才看得见这层关系。
            // ⚠ 第四个参数是 CreateToggle 的 rightSide，不是「默认值」—— 之前建在
            // 下方「渲染开关」组里、且传了 false，结果和 MSAA 一个左一个右（2026-12-03）。
            //
            // 默认**关**，与 v1.4.7 一致。原因：默认输出 8K，每眼 3840 宽铺 180°
            // 是 21.3 px/度，而角分辨率默认 22 → 源/输出比 1.03，复合阶段几乎不缩小，
            // 硬件永远选 mip0，mip 链白建还白占 33% 显存（2026-12-03 实测「勾了一点
            // 变化都没有」就是这条）。它真正起作用要 4K 输出（比值 2.06，正好 mip1）
            // 或把角分辨率抬到 34 以上（比值 1.6，代价是段 RT 填充量涨 2.4 倍）。
            segMipChooser = SetupToggleLoc("段纹理 mipmap（治锯齿，需 MSAA 关闭）", false, true,
                                           "段纹理 mipmap（治锯齿，需 MSAA 关闭）");
            segMipChooser.setCallbackFunction += (bool v) =>
            {
                // 段 RT 尺寸没变，但 descriptor 变了，必须重建 —— 只置 myNeedSetup 的话
                // 下面那条 resize 比较会因为 oldMsaaLevel 没变而跳过。
                oldMsaaLevel = -1;
                myNeedSetup = true;
                // 这一行走 LogMessage 而不是 DebugLog：发行版 DEBUG_LOG=false 时
                // 前者照常落进 output_log，是唯一能在外部确认「到底生没生效」的口子。
                //
                // 判据必须带上「源/输出比」：只看 MSAA 会写出「实际生效 = 是」而实际
                // 一次都采不到 mip —— 2026-12-03 就是这么把人误导了。LOD 要够 0.5
                // 才会真去采 mip1，即比值 ≥ 约 1.4。
                if (SuperController.singleton != null)
                {
                    float src = AngRes();
                    float outp = (lastEqEyeW > 0)
                        ? lastEqEyeW / (b180Degrees ? 180f : 360f) : 0f;
                    string verdict;
                    if (!v) verdict = "关";
                    else if (myMsaaLevel > 1) verdict = "否（MSAA 必须为「关闭」）";
                    else if (outp <= 0f) verdict = "等预览跑起来才能判断";
                    else if (src / outp >= 1.4f)
                        verdict = "是（源 " + src.ToString("F0") + " / 输出 " + outp.ToString("F1")
                            + " px/度，比 " + (src / outp).ToString("F2") + "）";
                    else
                        verdict = "否 —— 源 " + src.ToString("F0") + " / 输出 " + outp.ToString("F1")
                            + " px/度，比 " + (src / outp).ToString("F2")
                            + " < 1.4，复合阶段几乎不缩小，采不到 mip1";
                    SuperController.LogMessage("VRLive: 段纹理 mipmap = " + (v ? "开" : "关")
                        + "，MSAA = " + myMsaaLevel + "，实际生效 = " + verdict);
                }
            };

            List<string> sceneAtoms = new List<string>() { "无" };
            foreach (string id in SuperController.singleton.GetAtomUIDs())
            {
                if (id != null)
                    sceneAtoms.Add(id);
            }

            JSONStorableStringChooser focusObject = new JSONStorableStringChooser("相机目标", sceneAtoms, "无", "相机目标（新增 Atom 后请重载插件）");
            RegisterStringChooser(focusObject);
            CreateFilterablePopup(focusObject, true);
            LocReg(focusObject, "相机目标（新增 Atom 后请重载插件）");

            // ===================== 10. 高级 =====================
            JSONStorableStringChooser frameRateChooser = SetupChooserLoc("目标帧率上限", FRAMERATE_NAMES, DEFAULT_FRAMERATE_IDX, true, "目标帧率上限");
            // 这一组勾选框全部在面板底部的「开关」区统一创建。
            // 预览尺寸（%）：桌面那块预览窗口的大小。2026-12-04 起隐藏 —— 用户的判断是
            // 「无用」，而且它挂在 Setup 的重建条件里（oldPreviewSize != previewSize），
            // 摆在外面只是给「开流中手滑改一下、整条 RT 重建」留了个口子。
            JSONStorableFloat previewSizeChooser = HiddenFloat("预览尺寸（%）", previewSize * 100f, 1f, ((float)(Screen.height * (1 - previewPadding * 3f)) / (float)Screen.width) * 100f);

            // ===================== 只读状态 =====================
            // 这三个只留 storable、不建控件：它们只在 Setup() / 渲染结束时写一次，
            // 值不变就一个字都不会动。摆在面板上永远停在「~1.0 GB / 60 FPS /
            // 开始渲染后显示」，看着像坏了 —— 实际是没东西可刷新。
            // 保留 storable 是因为存档和日志还在用这几个键，删掉会让老场景丢字段。
            myMemoryInfo = new JSONStorableString("MemoryInfo", "");
            effectiveFrameRate = new JSONStorableString("FrameRateInfo", "");
            perfInfo = new JSONStorableString("PerfInfo", "");
            // 每秒一行的运行采样：帧率 / 投影 / 面分辨率 / 输出尺寸 / 全景渲染耗时。
            // 这一条是真在刷新的，留着。
            logInfo = new JSONStorableString("LogSample", "");
            Utils.SetupInfoTextNoScroll(this, logInfo, 56f, false);

            // ===================== 以下全部隐藏（保留 storable） =====================
            // 相机画面上翻：只有 headset 那边看到上下颠倒才需要动，属于一次性调试项。
            streamFlipChooser = HiddenToggle("相机画面上下翻转", true);
            // H.264：3840 宽以上编不了，勾着只会在开流时白跑一次失败的初始化。
            streamH264Chooser = HiddenToggle("编码用 H.264（兼容优先，不勾=HEVC）", false);
            // 画幅比例 / 输出分辨率：只影响非 180 路径与内存估算，界面不露出。
            JSONStorableStringChooser aspectRatioChooser = HiddenChooser("画幅比例", ASPECTRATIO_NAMES, DEFAULT_ASPECTRATIO_IDX);
            JSONStorableStringChooser resolutionChooserOutput = HiddenChooser("输出分辨率", RESOLUTION_NAMES[DEFAULT_ASPECTRATIO_IDX], DEFAULT_RESOLUTION_IDX[DEFAULT_ASPECTRATIO_IDX]);
            JSONStorableFloat framesToSkipChooser = HiddenFloat("每隔 n 帧渲染一次", 1, 1, 10);
            JSONStorableFloat lilyRenderOverlapChooser = HiddenFloat("平滑拼接重叠（%）", 0, 0, 100);
            // 平面三个参数：平面预览走 streamPlanarFovChooser，这三个已经是死代码的入口。
            JSONStorableFloat flatHorizontalFovChooser = HiddenFloat("平面水平视角", flatHorizontalFov, 0.1f, 179.9f);
            JSONStorableFloat flatSupersamplingChooser = HiddenFloat("平面超采样倍数", 1, 1, 8);
            JSONStorableStringChooser kernelModeChooser = HiddenChooser("平面缩放算法", KERNEL_NAMES, myKernelMode);
            // 序列录制用
            preserveTransparencyChooser = HiddenToggle("保留透明通道（仅 PNG）", false);
            // 背景视频 / 图片整套
            renderBackgroundChooser = HiddenToggle("渲染背景到输出", true);
            backgroundColor = HiddenColor("背景颜色", Color.black);
            hideBackgroundColorOnPreviewOnly = HiddenToggle("仅预览时隐藏背景色", false);
            loopChooser = HiddenToggle("循环视频", true);
            timeChooser = HiddenFloat("视频时间", 0, 0, 10000);
            JSONStorableStringChooser backgroundStereoLayoutChooser = HiddenChooser("背景立体布局", STEREO_LAYOUTS, 0);

            TextureSettings textureSettings = new TextureSettings();
            textureSettings.compress = true;
            textureSettings.linearColor = false;
            textureSettings.createMipMaps = false;
            textureSettings.anisoLevel = 0;
            textureSettings.bumpStrength = 0;
            textureSettings.filterMode = FilterMode.Bilinear;

            previewBackgroundChooser = new JSONStorableUrl("加载背景图片", "", (string url) =>
            {
                if (!string.IsNullOrEmpty(url)) Utils.QueueLoadTexture(url, textureSettings, PreviewBackgroundLoaded);
            }, "jpg|png|tif|tiff");
            RegisterUrl(previewBackgroundChooser);

            videoURL = new JSONStorableUrl("背景视频", string.Empty, (string url) => { LoadURLVideo(url); }, "mp4|asf|avi|dv|m4v|mov|mpg|mpeg|ogv|vp8|webm|wmv");
            RegisterUrl(videoURL);

            seamTextureUrl = new JSONStorableUrl("加载接缝贴图", "", (string url) =>
            {
                if (!string.IsNullOrEmpty(url)) Utils.QueueLoadTexture(url, textureSettings, SeamTextureLoaded);
            }, "jpg|png|tif|tiff");
            RegisterUrl(seamTextureUrl);

            // 自检那几个按钮的输出去处：控件不建，但代码到处在往 .val 里写。
            // logInfo 的创建已经提到「只读状态」组里了（那边要建控件显示）。
            nativeInfo = new JSONStorableString("NativeInfo", "");

            focusObject.setCallbackFunction += (string v) =>
            {
                Atom atom = SuperController.singleton.GetAtomByUid(v);
                if (atom != null && atom != containingAtom)
                {
                    if (atom.type == "Person")
                        cameraTarget = atom.GetStorableByID("headControl").transform;
                    else
                        cameraTarget = atom.GetStorableByID("control").transform;

                    Transform t;
                    if ((t = cameraTarget.parent) != null && t.gameObject.name == "reParentObject")
                    {
                        if ((t = t.Find("object")) != null)
                        {
                            if ((t = t.Find("rescaleObject")) != null)
                            {
                                if ((t = t.Find("SphereRender")) != null)
                                {
                                    if (t.gameObject.GetComponent<MeshRenderer>() != null)
                                    {
                                        int layer = LayerMask.NameToLayer("UI");
                                        if (targetSphereObject != null)
                                        {
                                            targetSphereObject.layer ^= layer;
                                            SyncSelectionVisibility();
                                        }

                                        targetSphereObject = t.gameObject;

                                        if ((t.gameObject.layer & layer) != layer)
                                        {
                                            targetSphereObject.layer |= layer;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                else
                {
                    if (targetSphereObject != null)
                    {
                        SyncSelectionVisibility();
                        targetSphereObject.layer ^= LayerMask.NameToLayer("UI");
                    }

                    targetSphereObject = null;
                    cameraTarget = null;
                }
            };

            backgroundStereoLayoutChooser.setCallbackFunction += (string v) =>
            {
                backgroundStereoLayout = STEREO_LAYOUTS.FindIndex((string entry) => { return entry == v; });
                if (backgroundStereoLayout < 0)
                    backgroundStereoLayout = BG_MONO;
            };

            stereoModeUI.setCallbackFunction += (string v) =>
            {
                stereoMode = STEREOMODE_NAMES.FindIndex((string entry) => { return entry == v; });
                if (stereoMode < 0)
                    stereoMode = STEREO_STATIC;

                oldOverlap = -1f;
                myNeedSetup = true;
            };
            // 创建时的默认索引不会触发上面这个回调。不补这一下，界面会写着
            // 「每眼1面」而 stereoMode 还是 0（5 面）—— 开流时按 5 面渲，
            // 两边对不上，而且没有任何报错。
            stereoModeUI.setCallbackFunction(stereoModeUI.val);

            hideBackgroundColorOnPreviewOnly.setCallbackFunction += (bool v) =>
            {
                if (v)
                {
                    previewCamera.backgroundColor = Color.clear;
                }
                else if (!(preserveTransparencyChooser.val && myFileFormat == FORMAT_PNG))
                {
                    Color color = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);
                    previewCamera.backgroundColor = color;
                }
                oldOverlap = -1;
                myNeedSetup = true;
            };

            backgroundColor.setCallbackFunction += (float h, float s, float v) =>
            {
                if (!(preserveTransparencyChooser.val && myFileFormat == FORMAT_PNG) && !hideBackgroundColorOnPreviewOnly.val)
                    previewCamera.backgroundColor = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);

                oldOverlap = -1;
                myNeedSetup = true;
            };

            preserveTransparencyChooser.setCallbackFunction += (bool v) =>
            {
                if (v && myFileFormat == FORMAT_PNG)
                {
                    previewCamera.backgroundColor = Color.clear;
                }
                else if (!hideBackgroundColorOnPreviewOnly.val)
                {
                    Color color = Color.HSVToRGB(backgroundColor.val.H, backgroundColor.val.S, backgroundColor.val.V);
                    previewCamera.backgroundColor = color;
                }

                oldOverlap = -1;
                myNeedSetup = true;
            };

            timeChooser.setCallbackFunction += (float v) =>
            {
                if (insideUpdate)
                    return;
                else if (videoPlayer != null)
                    videoPlayer.time = v;
            };

            loopChooser.setCallbackFunction += (bool v) =>
            {
                if (videoPlayer != null)
                    videoPlayer.isLooping = v;
            };

            lilyRenderOverlapChooser.setCallbackFunction += (float v) =>
            {
                lilyRenderOverlap = v / 100f;

                myNeedSetup = true;
            };

            renderBackgroundChooser.setCallbackFunction += (bool b) =>
            {
                myNeedSetup = true;
            };

            previewSizeChooser.setCallbackFunction += (float v) =>
            {
                previewSize = v / 100f;
                myNeedSetup = true;
            };

            kernelModeChooser.setCallbackFunction += (string v) =>
            {
                myKernelMode = kernelModeChooser.choices.FindIndex((string entry) => { return entry == v; });
            };

            flatSupersamplingChooser.setCallbackFunction += (float v) =>
            {
                if (v != 1 && myConvolutionMaterial == null)
                {
                    flatSupersampling = 1;
                    flatSupersamplingChooser.val = 1;
                }
                else
                    flatSupersampling = (int)v;

                myNeedSetup = true;
            };

            flatHorizontalFovChooser.setCallbackFunction += (float v) =>
            {
                flatHorizontalFov = v;
                myNeedSetup = true;
            };

            framesToSkipChooser.setCallbackFunction += (float v) =>
            {
                framesToSkip = (int)v - 1;

                myNeedSetup = true;
            };

            frameRateChooser.setCallbackFunction += (string v) =>
            {
                frameRateIdx = frameRateChooser.choices.FindIndex((string entry) => { return entry == v; });
                if (frameRateIdx < 0)
                    frameRateIdx = DEFAULT_FRAMERATE_IDX;

                frameRateInt = int.Parse(v);

                myNeedSetup = true;
            };
            ipdChooser.setCallbackFunction += (float v) =>
            {
                ipd = v;
                myNeedSetup = true;
            };

            renderModeChooser.setCallbackFunction += (string v) =>
            {
                renderModeIdx = RENDERMODE_NAMES.FindIndex((string entry) => { return entry == v; });
                if (renderModeIdx < 0)
                    renderModeIdx = DEFAULT_RENDERMODE_IDX;

                bBvhRender = renderModeIdx == 5;
                bStereoRender = renderModeIdx == 1 || renderModeIdx == 2;
                b180Degrees = renderModeIdx == 1 || renderModeIdx == 3;
                bFlatRender = renderModeIdx == 0 || renderModeIdx == 5;

                oldOverlap = -1f;
                myNeedSetup = true;
            };

            aspectRatioChooser.setCallbackFunction += (string v) =>
            {
                int aspectRatioIdx = ASPECTRATIO_NAMES.FindIndex((string entry) => { return entry == v; });
                if (aspectRatioIdx < 0)
                    aspectRatioIdx = DEFAULT_ASPECTRATIO_IDX;
                if (aspectRatioIdx != myAspectRatioIdx)
                {
                    myAspectRatioIdx = aspectRatioIdx;
                    resolutionChooserOutput.choices = RESOLUTION_NAMES[myAspectRatioIdx];
                    resolutionChooserOutput.valNoCallback = RESOLUTION_NAMES[myAspectRatioIdx][DEFAULT_RESOLUTION_IDX[myAspectRatioIdx]];
                    resolutionChooserOutput.setCallbackFunction(resolutionChooserOutput.val);
                }
                myNeedSetup = true;
            };
            resolutionChooserOutput.setCallbackFunction += (string v) =>
            {
                myResolutionIdx = resolutionChooserOutput.choices.FindIndex((string entry) => { return entry == v; });
                if (myResolutionIdx < 0)
                    myResolutionIdx = DEFAULT_RESOLUTION_IDX[myAspectRatioIdx];
                myNeedSetup = true;
            };

            msaaChooser.setCallbackFunction += (string v) =>
            {
                int idx = MSAA_NAMES.FindIndex((string entry) => { return entry == v; });
                if (idx < 0 || idx >= MSAA_VALUES.Count)
                    idx = DEFAULT_MSAA_IDX;
                myMsaaLevel = MSAA_VALUES[idx];
                myNeedSetup = true;
            };

            // ===================== 11. 开关（统一收在面板最下方） =====================
            // 这些勾选框原来散在各组里，跟滑块、下拉混排：调一个数字要跨过三行勾选框，
            // 想找某个开关又得记得它在哪一组。它们都是「一次定好、之后基本不动」的
            // 布尔项，全部收到最下方一列，上面几组就只剩真正需要反复拖的数值。
            //
            // 留在原位的三个是开工前必须先定的：隐藏其他相机（决定桌面上看不看得到）、
            // 渲染总开关（关掉连相机都起不来）、码率自动（决定下面码率滑块算不算数）。
            unpauseVideoOnRenderChooser = SetupToggleLoc("渲染时恢复视频播放", true, false, "渲染时恢复视频播放");
            // 「VR相机切换为预览模式」2026-12-04 起隐藏（用户判断无用）。storable 全保留：
            // StreamStart 仍然会在开流时把它顶成 false、结束后按 planarWasOnBeforeStream 还原，
            // 只是界面上不再有这个勾选框 —— 也就是说「开流时强制退出平面预览」这条逻辑照旧。
            streamPlanarSbsChooser = HiddenToggle("VR相机切换为预览模式", true);
            cubemapSkipShadowChooser = SetupToggleLoc("全景渲染时关闭实时阴影", false, false, "全景渲染时关闭实时阴影");
            shadowBudgetChooser = SetupChooserLoc("录制阴影预算", SHADOW_BUDGET_NAMES, 0, false, "录制阴影预算", "Full", "Balanced (rough far shadows)", "Cheap (near shadows only)");
            // VR180 只有前半球有用，四个侧面各有一半落在后半球。打开后
            // 只渲前半球那块，像素省 40%；遍数不变（shadow map 仍按原样重建）。
            //
            // 默认勾上（2026-11-29）：VR180 里后半球那一半永远不会出现在画面上，
            // 白渲一遍纯属浪费。VR360 不受影响 —— RenderCubemap 里的判据是
            // b180Degrees && !skipSides，渲染模式选 VR360 立体时第一项就是 false，
            // 这个开关整个不参与（见 VRLive.Stereo.cs 的 useHalfFace）。
            halfFaceChooser = SetupToggleLoc("只渲染前半球（VR180 省 40% 像素）", true, false, "只渲染前半球（VR180 省 40% 像素）");
            // 录制中改档位要立刻生效：先还回原值再按新档重设，否则用户拖着
            // 滑块看帧率，怎么改都不动，只会以为这个控件坏了。
            shadowBudgetChooser.setCallbackFunction += (string v) =>
            {
                if (!streamOn) return;
                RestoreShadowBudget();
                ApplyShadowBudget();
            };
            // 两条路的产物不一样：存文件是 .h265 + 同名 .wav（录制期间静音），
            // 推流是 AAC 直接混进 TS（不静音，PC 照样外放）。名字里都写上，
            // 免得有人在推流时找不到那根「多出来的线」。
            recordAudioChooser = SetupToggleLoc("录制音频（存文件写 WAV，推流混 AAC）", true, false, "录制音频（存文件写 WAV，推流混 AAC）");
            usePostProcessing = SetupToggleLoc("使用后处理效果", false, false, "使用后处理效果");
            // 命令缓冲与我们的渲染方式不兼容：SyncCommandBuffers 搬的是 Camera.main
            // 上同一个实例，5 面 ×2 眼就是每帧跑十遍；而且它只认 Camera.main，主相机
            // 一换就整个人失效。控件先收起来，但 storable 照常注册 —— 存档里已有的值
            // 读得回来，SyncCommandBuffers 那段代码一行没动。
            useCommandBuffers = new JSONStorableBool("使用命令缓冲效果", false);
            useCommandBuffers.storeType = JSONStorableParam.StoreType.Full;
            RegisterBool(useCommandBuffers);
            previewAudioFromCamPos = SetupToggleLoc("从相机位置预览音频", true, false, "从相机位置预览音频");
            crosshairChooser = SetupToggleLoc("准星", false, false, "准星");
            leaveEmptySphereVisible = SetupToggleLoc("空物体与目标保持可见", true, false, "空物体与目标保持可见");

            // 两个回调必须跟着控件走：注册时字段已经有了，放回原来的位置会 NRE
            // （原来它们在 BuildUI 中段执行，那时字段还是 null）。
            previewAudioFromCamPos.setCallbackFunction += (bool b) =>
            {
                GameObject currentListener = GameObject.FindObjectOfType<AudioListener>()?.gameObject;
                GameObject newListener = null;

                if (b)
                    newListener = containingAtom.mainController.gameObject;
                else
                    newListener = originalAudioListener;

                if (newListener == null)
                    return;

                if (currentListener != newListener)
                {
                    if (currentListener != null)
                    {
                        currentListener.GetComponent<AudioListener>().enabled = false;
                        Destroy(currentListener.GetComponent<AudioListener>());
                    }
                    newListener.AddComponent<AudioListener>();
                    newListener.GetComponent<AudioListener>().velocityUpdateMode = originalVelocityUpdateMode;
                }
            };

            leaveEmptySphereVisible.setCallbackFunction += (bool b) =>
            {
                SyncSelectionVisibility();
            };

            // ===================== 12. 最下方：隐藏相机时保留 UI =====================
            // 位置是刻意的：它是「隐藏其他相机」（面板最顶上那一项）的补充开关，
            // 但两者中间隔着几十个控件，硬凑在一起会把「开工前先定」那组的顺序
            // 打乱。放在最下方 —— 左列最后一个控件。
            //
            // 默认勾上：隐藏相机是为了让桌面上看不见场景，不是为了看不见面板。
            // 机制（2026-11-29 定稿）：每台屏幕相机的掩码跟 UI 层**取交集** ——
            // 场景层丢掉、原有的 UI 层留着，绝不新增。桌面面板在 UI(5) 层上，
            // 由 MonitorRig 画，交集之后它留下、场景全灭。
            // 前两版都错在"加法"：把掩码整体改写成 1<<UI，等于让本来不认 UI 的
            // ScreenUICamera 也画 UI 层，它就把同一张画布从自己机位又画了一遍。
            // 取消勾选就退回老行为（所有屏幕相机一律清零，只留本插件面板）。
            keepUiOnHideChooser = SetupToggleLoc("隐藏其他相机时保留UI", true, false, "隐藏其他相机时保留UI");
            keepUiOnHideChooser.setCallbackFunction += (bool v) =>
            {
                // 已经在隐藏状态下改这个值要立刻重算掩码，否则得等下次重新勾选。
                if (hideOtherCamsChooser != null && hideOtherCamsChooser.val)
                {
                    SetOtherCamerasHidden(false);
                    SetOtherCamerasHidden(true);
                }
            };

            // ===================== 13. 最下方：双眼 SBS 截图 =====================
            // 存的是编码器真正吃到的那一张（equirectSbs），不是桌面截图 ——
            // 后者是预览相机画面，没有双眼并排，也没法跟推流结果逐像素对齐。
            // 只在开流/录制时可用：equirectSbs 由 StreamStart 创建、StreamStop 销毁。
            //
            // 代价写清楚：一次 5120x2560 的 ReadPixels + PNG 编码是秒级同步操作，
            // 按下去会当场卡一帧。不做降采样 —— 要对照就得是原尺寸。
            // 见 VRLive.Shot.cs。
            UIDynamicButton shotButton = Utils.SetupButton(this, "截图：双眼 SBS（F10）", ShotTake, false);
            LocReg(shotButton, "截图：双眼 SBS（F10）");

            // 控件全部建完、回调都接上之后再整体翻一次。建的过程中每个控件已经
            // 按当前语言写过一次标题，这里重跑是为了兜住「之后 label 又被改回
            // 中文」的情况 —— 真机出现过一个下拉标题停在中文（渲染模式），
            // 而同一批的其他下拉都正常，说明有东西在建完之后覆盖了它。
            // 顺带把每个下拉顶栏那行「当前值」也刷成对应语言。
            ApplyLanguage();
            AuditLabels();
        }

        void SyncSelectionVisibility()
        {
            var selectedController = SuperController.singleton.GetSelectedController();

            if (cameraTarget != null && targetSphereObject != null)
            {
                if (selectedController?.gameObject != cameraTarget.gameObject)
                    targetSphereObject.GetComponent<MeshRenderer>().enabled = false;
                else
                    targetSphereObject.GetComponent<MeshRenderer>().enabled = true;
            }
            if (sphereObject != null)
            {
                if (selectedController?.gameObject != myContainingAtom?.mainController?.gameObject)
                    sphereObject.GetComponent<MeshRenderer>().enabled = false;
                else
                    sphereObject.GetComponent<MeshRenderer>().enabled = true;
            }
        }

        // 条数会变（换场景、加 atom），文字高度跟着走，否则多出来的行会被背景截掉。
        void ResizeTimelineInfoUi()
        {
            if (timelineInfoUi == null || timelineInfoUi.layout == null) return;
            float h = 30f * Mathf.Max(1, timelineModes.Count) + 14f;
            timelineInfoUi.layout.minHeight = h;
            timelineInfoUi.layout.preferredHeight = h;
        }

        // VaM 的 info 框高度是 LayoutElement 上的固定值，文字一超就往下压到
        // 下一个控件上（实测：码率那三行压住了 timeline 状态栏）。所以按内容
        // 估行数 —— 中文按 2 个单位宽、ASCII 按 1 个，半宽面板一行约 30 单位。
        // 下限 3 行是留余量：估少了照样重叠，估多了只是多一块空白。
        void ResizeBitrateInfoUi(string text)
        {
            if (bitrateInfoUi == null || bitrateInfoUi.layout == null) return;

            int lines = 0;
            string[] parts = (text ?? "").Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                float units = 0f;
                string p = parts[i];
                for (int c = 0; c < p.Length; c++)
                    units += (p[c] > 0x2E80) ? 2f : 1f;
                lines += Mathf.Max(1, Mathf.CeilToInt(units / 30f));
            }

            float h = 30f * Mathf.Clamp(lines, 3, 7) + 14f;
            bitrateInfoUi.layout.minHeight = h;
            bitrateInfoUi.layout.preferredHeight = h;
        }

        void UpdateStreamButton()
        {
            if (streamToggleButton == null || streamToggleButton.button == null) return;

            // 冷却期内也算「不可点」：操作虽然已经返回，但那一刻排队的那次
            // 点击还没被派发，得等它过去。
            bool cooling = streamBusyUntil > 0f && Time.realtimeSinceStartup < streamBusyUntil;
            bool busy = streamBusy || cooling;

            // 渲染总开关关着的时候相机根本起不来（equirect 纹理不存在）。
            // 与其让人点了再吃一句「先开渲染总开关」，不如直接把按钮置灰。
            //
            // 原生层不健康时同理：控制端口连不上，点下去要等二十秒超时才报错。
            // 故障原因由 HealthTick 写在按钮下面那行。
            bool usable = !busy && !HealthBlocksStart()
                && (streamOn || previewChooser == null || previewChooser.val);
            streamToggleButton.button.interactable = usable;

            // 不依赖 UIDynamicButton 里那个字段叫什么：从 Button 往下找 Text，
            // 自己身上或子物体上都能命中，找不到就静默不动（不影响开关本身）。
            Text txt = streamToggleButton.button.GetComponentInChildren<Text>();
            if (txt == null) return;
            // 三角 = 开始，方块 = 停止。Arial 里两个字形都有，不用额外字体。
            // 后面挂热键提示：F12 就是这两个状态之间的开关（见 Update 里的热键段）。
            string want = streamBusy && streamBusyLabel != null
                ? streamBusyLabel
                : (streamOn ? T("■ 停止") : T("▶ 开始")) + T("（F12 切换）");
            if (txt.text != want) txt.text = want;
            // 黑体加粗：按钮底色是浅色，白字在浅底上几乎看不见。
            if (txt.fontStyle != FontStyle.Bold) txt.fontStyle = FontStyle.Bold;
            Color wantColor = usable ? Color.black : new Color(0.45f, 0.45f, 0.45f, 1f);
            if (txt.color != wantColor) txt.color = wantColor;
        }

        // 开流期间置灰「单眼分辨率 / 帧率 / 码率」。理由见 VRLive.Stream.cs 里
        // streamEyeSizeUi 那段：这三项在 START 那一刻就写进编码会话了，开流后改滑块
        // 要么只为害（帧率：C# 放开、原生按旧值收，实测丢 26%），要么纯误导
        // （分辨率、码率根本不生效，只让面板上的「设定」和实际对不上）。
        //
        // 分两道：① 把 UI 上能改值的入口都堵住；② 每帧把 storable 按回 START 快照。
        // 只做 ① 不管用 —— 这个控件上不止 Slider 一个入口，见 SetSliderEnabled。
        //
        // 每帧调一次，但堵 UI 只在状态翻转时做 —— 平时就是一次 int 比较。
        int setupLockState = -1;
        int setupSnapCount;

        void LockStreamSetup()
        {
            int want = streamOn ? 1 : 0;
            if (want != setupLockState)
            {
                setupLockState = want;
                bool on = (want == 0);
                SetSliderEnabled(streamEyeSizeUi, on);
                SetSliderEnabled(streamFpsUi, on);
                SetSliderEnabled(streamMbpsUi, on);
                if (on) setupSnapCount = 0;
            }
            if (want == 1) SnapStreamSetup();
        }

        // 置灰只是给眼睛看的，保底在这一段：开流期间不管谁改了 storable ——
        // 数字框回车、快捷按钮、恢复默认、别的脚本、快捷键 —— 下一帧一律按回
        // START 那一刻真正写进编码会话的值。这样「UI 上还有没有漏掉的入口」
        // 不影响正确性，也不再依赖我有没有把四个入口全找齐。
        void SnapStreamSetup()
        {
            if (activeStreamFps <= 0) return;   // 快照还没建立
            SnapChooser(streamFpsChooser, activeStreamFps, "帧率");
            SnapChooser(streamEyeSizeChooser, streamEyeSize, "单眼分辨率");
            SnapChooser(streamMbpsChooser, streamMbps, "码率");
        }

        void SnapChooser(JSONStorableFloat st, int want, string what)
        {
            if (st == null) return;
            if (Mathf.Abs(st.val - want) < 0.5f) return;
            if (setupSnapCount < 3)
            {
                setupSnapCount++;
                DebugLog("VRLive: 开流中改「" + what + "」无效 " + (int)st.val + " → " + want);
            }
            st.val = want;
        }

        // 一个 UIDynamicSlider 上有四个能改值的入口，UGUI 的 interactable 只管第一个：
        //   slider                    手柄/点轨道   ← interactable 挡得住
        //   sliderControl             整条轨道拖/滚轮 ← 要 MonoBehaviour.enabled
        //   sliderValueTextFromFloat  数字框（InputField）← 点进去能直接键入
        //   quickButtonM1..P4         ±1/±4        ← 直接写 storable
        // 前三个在这里关。快捷按钮不关：它可能是 VaM 按 autoSetQuickButtons 自动加的，
        // 关掉再开会把按钮组状态搞乱，交给 SnapStreamSetup 兜。
        //
        // 灰手柄/灰数字是 Unity 按 Selectable 的 disabledColor 自己画的，不用改颜色。
        void SetSliderEnabled(UIDynamicSlider d, bool on)
        {
            if (d == null) return;

            if (d.slider != null && d.slider.interactable != on)
                d.slider.interactable = on;

            if (d.sliderControl != null && d.sliderControl.enabled != on)
                d.sliderControl.enabled = on;

            var stf = d.sliderValueTextFromFloat;
            if (stf != null && stf.UIInputField != null && stf.UIInputField.interactable != on)
                stf.UIInputField.interactable = on;
        }

        void RefreshStreamTargetLines()
        {
            if (streamStatLine2 == null) return;
            StreamUpdateStat();
        }

        void CopyStreamTarget()
        {
            try
            {
                string txt = CurrentStreamTarget();
                GUIUtility.systemCopyBuffer = txt;
                SilentLog("VRLive: 已复制到剪贴板 " + txt);
            }
            catch (Exception e)
            {
                SilentErr("VRLive: 复制失败 - " + e.Message);
            }
        }

        // 面板上那一行：当前会用什么码率、按什么算出来的。
        // 尺寸故意显示成「整幅（SBS）」，因为码率的分母就是它 —— 每眼边长乘 2
        // 才是编码器真正吃进去的像素数。
        void RefreshBitrateInfo()
        {
            if (bitrateInfo == null || streamEyeSizeChooser == null || streamFpsChooser == null)
                return;

            int eye = ((int)streamEyeSizeChooser.val) & ~1;
            int w = eye * 2;
            int fps = Mathf.Max(1, (int)streamFpsChooser.val);
            bool h264 = streamH264Chooser != null && streamH264Chooser.val;
            int auto = CalcStreamMbps(w, eye, fps, h264);
            float bpp = BITRATE_BPP_AT_REF * Mathf.Pow(
                BITRATE_REF_MEGAPIX / Mathf.Max(0.05f, (float)w * eye / 1000000f), BITRATE_BPP_EXPONENT);

            // 三种情形分开写，别让「存文件」顶着「自动」两个字：
            // 存文件走恒定 QP，码率滑块、自动档、画质档位全都不参与 ——
            // 那时体积由「复杂度 × QP」决定，预估码率只能给个量级参考。
            string mb;
            if (!streamHttp)
            {
                int qp = Mathf.Clamp(
                    (int)(fileQpChooser != null ? fileQpChooser.val : 22f), 16, 34);
                // 不在这里猜 Mbps：恒定 QP 下码率完全由画面复杂度决定，猜出来的
                // 数字只会误导（同一 QP，静态房间和快速舞蹈能差三倍）。真实值等
                // 录完由 STOPOK 反推，写在下面第二行。
                mb = "<b>QP " + qp + "</b>" + T("（存文件：恒定质量，体积随内容）");
            }
            else if (AutoBitrateOn())
            {
                mb = "<b>" + auto + " Mbps</b>" + T("（推流自动，忽略滑块）");
            }
            else
            {
                int manual = Mathf.Clamp((int)streamMbpsChooser.val, BITRATE_MIN_MBPS, BITRATE_MAX_MBPS);
                mb = "<b>" + manual + " Mbps</b>"
                    + (IsZh ? "（推流手动，建议 " : " (manual, suggest ")
                    + auto + (IsZh ? "）" : ")");
            }

            string text = mb + "  " + w + "x" + eye + " @" + fps + "fps"
                + (streamHttp ? "  " + bpp.ToString("F3") + " bpp" : "")
                + (h264 ? "  H.264" : "")
                + (lastBitrateNote != null ? "\n" + lastBitrateNote : "");
            bitrateInfo.val = text;
            ResizeBitrateInfoUi(text);
        }

        // ===================== 桌面右下角 HUD =====================
        //
        // 开流期间在显示器右下角打两行小字：画幅 / 实时帧率 / 实际吞吐，
        // 第二行是推流地址（存文件时是目录）。停流立刻消失。
        //
        // 为什么用 OnGUI 而不是往面板上加控件：要的不是「面板上多一个数字」，
        // 而是「全屏的时候不用回头找面板」。OnGUI 画在最后、不占面板高度，
        // 而且不受「隐藏其他相机」影响 —— 那条清的是相机的 cullingMask，
        // IMGUI 根本不经过相机。
        string hudText1 = "";
        string hudText2 = "";
        GUIStyle hudStyle;
        // HUD 抛异常只报一次，避免每帧刷日志
        bool hudErrorLogged;
        // 原生 STAT 的差分基准
        long hudStatHttpBytes, hudStatFileBytes;
        float hudStatSampleTime;
        bool hudStatBase;
        // 老 DLL 不认 STAT。一旦确认就永久停用这条采样，否则每秒白等一次超时。
        bool hudStatUnsupported;
        // 实际吞吐（Mbps）。负数 = 这一秒还没算出有效值。
        float hudRealMbps = -1f;

        // 真正过完编码器的帧率。负数 = 还没有有效值，或者原生没给这个数
        // （v1.5.0 及以前的 dll 只回三段），此时 HUD 显示 —。
        float hudEncFps = -1f;
        long hudStatEncFrames;
        bool hudEncUnsupported;

        // 每秒一次：问原生要累计发出的字节，跟上一秒做差算实际速率。
        //
        // 为什么要问原生：C# 这边只知道「往编码器喂了多少帧」，不知道编码器
        // 吐了多少字节、发出去多少 —— FEED 是只写不读的。设定 100Mbps 实际
        // 跑 27Mbps 这种事，只有原生的字节数能看出来。
        void PollStreamStat()
        {
            if (!streamOn || hudStatUnsupported) return;

            string resp = null;
            try { resp = NativeCommand("STAT", 1); }
            catch (Exception) { return; }   // 通道这次不通，下一秒再试

            if (resp == null || !resp.StartsWith("STATOK "))
            {
                // 老 DLL 回 "ERR 100 unknown command"。这条要一次判死：脚本和
                // dll 不是同一版是常态，不能让它变成每秒一次的卡顿。
                hudStatUnsupported = true;
                SilentLog("VRLive: 原生层没有 STAT 命令（dll 是旧版），HUD 改用设定码率");
                return;
            }

            string[] t = resp.Split(' ');
            long hb, fb;
            int mode;
            if (t.Length < 4) return;
            if (!long.TryParse(t[1], out hb)) return;
            if (!long.TryParse(t[2], out fb)) return;
            if (!int.TryParse(t[3], out mode)) return;

            // 第四段：编码器实际吐出的帧数。缺了就把 hudEncFps 一直留成 -1，
            // HUD 显示 —。**不判死通道、不重试**：这只是一个显示项，面板上少
            // 一个数字远好过让用户以为相机坏了（旧 dll 仍能正常录制）。
            long enc = 0;
            bool haveEnc = t.Length >= 5 && long.TryParse(t[4], out enc);
            if (!haveEnc && !hudEncUnsupported)
            {
                hudEncUnsupported = true;
                SilentLog("VRLive: 原生层 STAT 不含编码帧数（dll 是 v1.5.0 及以前），"
                    + "HUD 的「码流推送」显示 —。要这个数就换 dist\\VRLiveNative.dll。");
            }

            float now = Time.unscaledTime;
            float dt = now - hudStatSampleTime;
            if (hudStatBase && dt > 0.2f)
            {
                // 负数是原生 START 时归零造成的（同一个基准不会跨会话），
                // 直接当 0，别让它算出一个天文数字打到屏幕上。
                long db = (mode == 1) ? (hb - hudStatHttpBytes) : (fb - hudStatFileBytes);
                if (db < 0) db = 0;
                hudRealMbps = (float)(db * 8.0 / dt / 1e6);

                if (haveEnc)
                {
                    long de = enc - hudStatEncFrames;
                    if (de < 0) de = 0;
                    hudEncFps = de / dt;
                }
            }
            hudStatHttpBytes = hb;
            hudStatFileBytes = fb;
            hudStatEncFrames = enc;
            hudStatSampleTime = now;
            hudStatBase = true;
        }

        void UpdateHudText()
        {
            if (!streamOn)
            {
                hudText1 = "";
                hudText2 = "";
                return;
            }

            int eye = streamEyeSize > 0 ? streamEyeSize : 0;
            // 帧率：实测优先，一个 0 都没有的时候（刚开流那半秒）退回目标值 ——
            // 显示 "0.0 fps" 比显示目标值更误导。
            float fps = streamOutFps > 0.05f ? streamOutFps
                : (streamFpsChooser != null ? streamFpsChooser.val : 0f);

            // 两个帧率必须分开写，不能合成一个数：
            //   相机生成 = 渲染出来、真送进喂帧通路的帧（C# 自己数的 streamOutFps）；
            //   码流推送 / 写盘推送 = 原生编完的帧（STAT 的第四段）。
            // 推流时这两个数**本来就差很远**（按设计丢帧，8K 实测 53 送 / 20.8 编），
            // 以前只显示「送」，看着像编码器吃下了全部，才让人误以为帧率没问题。
            // 存文件走 FEEDS，两个数应当相等 —— 不相等就是流水线漏帧。
            string camFps = fps.ToString("F1") + " fps";
            string encFps = hudEncFps >= 0f ? hudEncFps.ToString("F1") + " fps" : "—";
            string lead = (eye * 2) + "x" + eye
                + "   " + T("相机生成：") + camFps
                + "   " + T(streamHttp ? "码流推送：" : "写盘推送：") + encFps;

            if (streamHttp)
            {
                string rate = hudRealMbps >= 0f
                    ? hudRealMbps.ToString("F1") + " Mbps"
                    : T("设定 ") + streamMbps + " Mbps";
                hudText1 = lead + "   " + rate;
                hudText2 = "http://" + GetLiveHost() + "/" + STREAM_URL_PATH;
            }
            else
            {
                int qp = Mathf.Clamp((int)(fileQpChooser != null ? fileQpChooser.val : 22f), 16, 34);
                string rate = hudRealMbps >= 0f
                    ? hudRealMbps.ToString("F1") + " Mbps" + T(" 写盘")
                    : "";
                hudText1 = lead + "   QP " + qp + (rate.Length > 0 ? "   " + rate : "");
                hudText2 = GetVAMPath() + "/Saves/VrLive";

                // 已录 / 目标帧数，接在第一行末尾 —— 不加第三行：HUD 一变高，
                // 预览窗口就得跟着让位（HudBottomReserve），平白多一处联动。
                // 目标按「录制时长 × 目标帧率」现算而不是开流时存快照：录制中
                // 拖滑块改秒数，这里要跟着变，才能和 StreamDurationTick 的判据对齐。
                int tgtFps = Mathf.Max(1, activeStreamFps);
                long total = 1;
                if (recordSecondsChooser != null)
                    total = (long)Mathf.Round(recordSecondsChooser.val * tgtFps);
                if (total < 1) total = 1;
                long pct = streamFed * 100L / total;
                if (pct > 100L) pct = 100L;
                hudText1 += "   " + streamFed + "/" + total + " " + T("帧") + " " + pct + "%";
            }
        }

        // HUD 在屏幕底部实际占掉的高度（两行字 + 底边距 + 和预览窗口之间的缝）。
        // 预览窗口算位置时要减掉这块，否则它的右下角正好压在 HUD 上，
        // 只露出右边一条缝（2026-11-29 实机截图确认）。
        float HudBottomReserve()
        {
            int fs = Mathf.Max(12, Mathf.RoundToInt(Screen.height / 90f));
            float lineH = fs + 6f;
            return lineH * 2f + 6f + 10f + 8f;
        }

        // 只在 Repaint 里画：其它事件阶段调 DrawTexture 会报
        // "DrawTexture can only be called in Repaint events"。
        void DrawDesktopHud()
        {
            if (!streamOn || string.IsNullOrEmpty(hudText1)) return;
            if (Event.current == null || Event.current.type != EventType.Repaint) return;

            if (hudStyle == null)
            {
                // GUI.skin 在 OnGUI 里应该是有效的；真为 null 也不该把整块 HUD
                // 拖死，退到空 style + 内置 Arial。
                GUIStyle src = GUI.skin != null ? GUI.skin.label : null;
                hudStyle = src != null ? new GUIStyle(src) : new GUIStyle();
                hudStyle.fontStyle = FontStyle.Normal;
                hudStyle.wordWrap = false;
                hudStyle.alignment = TextAnchor.MiddleRight;
                hudStyle.normal.textColor = Color.white;
                if (hudStyle.font == null)
                {
                    Font f = Resources.GetBuiltinResource<Font>("Arial.ttf");
                    if (f != null) hudStyle.font = f;
                }
            }

            // 字号跟随窗口高度：1080p 是 12px，1440p 16，2160p 24。
            // 固定 12px 在 4K 上等于针尖大的白点，容易被当成没有。
            int wantFs = Mathf.Max(12, Mathf.RoundToInt(Screen.height / 90f));
            if (hudStyle.fontSize != wantFs) hudStyle.fontSize = wantFs;

            float w1 = hudStyle.CalcSize(new GUIContent(hudText1)).x;
            float w2 = hudStyle.CalcSize(new GUIContent(hudText2)).x;
            float w = Mathf.Max(Mathf.Max(w1, w2), 160f) + 16f;
            float lineH = wantFs + 6f;
            float h = lineH * 2f + 6f;
            Rect box = new Rect(Screen.width - w - 10f, Screen.height - h - 10f, w, h);

            // 底色用内置 whiteTexture + GUI.color：半透明黑，白字压在亮画面上
            // 也看得清。semiTex 是 1x1 自建纹理，换场景时被 Destroy 过就为 null，
            // 传 null 给 DrawTexture 会抛，一抛整块 HUD 连字一起消失。
            Color oldColor = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.6f);
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = oldColor;

            GUI.Label(new Rect(box.x + 6f, box.y + 3f, w - 12f, lineH), hudText1, hudStyle);
            GUI.Label(new Rect(box.x + 6f, box.y + 3f + lineH, w - 12f, lineH), hudText2, hudStyle);
        }

        // 停流或启动失败后，把「VR相机切换为预览模式」还原成用户原来的勾选。
        void RestorePlanarPreviewMode()
        {
            if (!planarWasOnBeforeStream) return;
            planarWasOnBeforeStream = false;
            if (streamPlanarSbsChooser != null) streamPlanarSbsChooser.val = true;
            SilentLog("VRLive: 已恢复「VR相机切换为预览模式」");
        }
    }
}
