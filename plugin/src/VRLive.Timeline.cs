// VRLive —— Timeline 插件的探测与时间模式批量切换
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

        // Timeline 时间模式批量开关。存文件时我们要给 Time.captureFramerate 赋值
        // （不锁帧就是三个时钟各走各的，录出来慢放），锁帧之后 Time.deltaTime 恒为
        // 1/fps —— Timeline 的 Game time 正是跟 deltaTime 走，动画和视频帧天然同步；
        // Real time 跟墙钟走，慢速渲染下动画会比画面快一截。开工切 Game time、
        // 收工切回 Real time，是两个固定动作，不该逐个 atom 去点。
        JSONStorableString timelineInfo;             // 面板上那段 timeline#N 列表
        UIDynamicTextInfo timelineInfoUi;            // 留下句柄：条数变了要重设高度
        bool timelineBooted;                         // 场景加载完补扫一次就置位
        bool timelineAccessLogged;                   // 表达式访问失败只记一次，别刷屏
        readonly List<object> timelinePlugins = new List<object>();
        readonly List<int> timelineModes = new List<int>();

        // ===================== Timeline 时间模式 =====================
        //
        // 取值和 VamTimeline.TimeModes 一一对应：
        //   0 = UnityTime（界面上的 "Game time (slows with low fps)"）
        //   1 = RealTimeLegacy（老场景才会出现）
        //   2 = RealTime（"Real time (better for audio sync)"）
        //
        // 怎么在沙箱里按名字访问别的插件：
        //
        //   1. System.Reflection 不行 —— VaM 用 Cecil 扫 IL，三个命名空间整个禁掉
        //      （System.IO / System.Reflection / System.AppDomain），编译期直接报
        //      「namespace is prohibited」。所以 FieldInfo / PropertyInfo / MethodInfo
        //      连声明都过不去。
        //
        //   2. System.Linq.Expressions 也不行 —— 这套引擎的 mscorlib 是 2.0.50727、
        //      System.Core 是 3.5，表达式树里没有 Expression.Assign、PropertyOrField、
        //      Block（都是 .NET 4.0 加的）。3.5 的 Expression.Property/Field 只接受
        //      PropertyInfo/FieldInfo，也就是还是要反射，绕回死路。
        //
        //   3. System.ComponentModel 不在黑名单里。TypeDescriptor 天生就是干这个的：
        //      按名字找描述符，GetValue/SetValue 调 getter/setter。它内部当然用反射，
        //      但那发生在别的程序集里，我们这边的 IL 只出现 System.ComponentModel。
        //
        // 代价：TypeDescriptor 只认**属性**，不认字段。正好，Timeline 这两处都是属性：
        //   AtomPlugin.animation { get; private set; }   —— 只读，读得到就够
        //   AtomAnimation.timeMode { get; set; }         —— 可写
        const int TIME_MODE_GAME = 0;
        const int TIME_MODE_REAL = 2;

        void TimelineAllRealTime() { SetAllTimelineTimeMode(TIME_MODE_REAL); }
        void TimelineAllGameTime() { SetAllTimelineTimeMode(TIME_MODE_GAME); }

        static PropertyDescriptor FindProp(object obj, string name)
        {
            if (obj == null) return null;
            try { return TypeDescriptor.GetProperties(obj).Find(name, false); }
            catch (Exception) { return null; }
        }

        static object GetMember(object obj, string name)
        {
            PropertyDescriptor p = FindProp(obj, name);
            if (p == null) return null;
            try { return p.GetValue(obj); }
            catch (Exception) { return null; }
        }

        static bool SetMember(object obj, string name, object val)
        {
            PropertyDescriptor p = FindProp(obj, name);
            if (p == null) return false;
            try
            {
                if (p.IsReadOnly) return false;
                p.SetValue(obj, val);
                return true;
            }
            catch (Exception) { return false; }
        }

        // 用类型名认插件：AtomPlugin 的 ToString() 就是 "VamTimeline.AtomPlugin"。
        // 不能用 Type.Name —— 那是 System.Reflection.MemberInfo 的成员，引用即编译失败。
        static bool IsTimelinePlugin(object o)
        {
            string tn = o.GetType().ToString();
            return tn.IndexOf("VamTimeline", StringComparison.Ordinal) >= 0
                && tn.IndexOf("AtomPlugin", StringComparison.Ordinal) >= 0;
        }

        static bool ContainsRef(List<object> list, object o)
        {
            for (int i = 0; i < list.Count; i++)
                if (ReferenceEquals(list[i], o)) return true;
            return false;
        }

        // 扫全场景。插件在 atom 上的 storable id 形如 plugin#0 / plugin#3，
        // GetStorableByID 拿回来的就是 MVRScript 本身（MVRScript 继承 JSONStorable）。
        int ScanTimelinePlugins()
        {
            timelinePlugins.Clear();
            timelineModes.Clear();

            // 这两个 API 的返回类型在不同 VaM 版本里或是 List<T> 或是 T[]，
            // 统一按 IList 收，免得为了一个 .Count 去赌类型。
            IList atoms = null;
            try { atoms = SuperController.singleton.GetAtoms(); } catch (Exception) { }
            if (atoms == null) return 0;

            for (int i = 0; i < atoms.Count; i++)
            {
                Atom a = atoms[i] as Atom;
                if (a == null) continue;

                IList ids = null;
                try { ids = a.GetStorableIDs(); } catch (Exception) { }
                if (ids == null) continue;

                for (int j = 0; j < ids.Count; j++)
                {
                    string id = ids[j] as string;
                    if (id == null || !id.StartsWith("plugin#")) continue;

                    object st = null;
                    try { st = a.GetStorableByID(id); } catch (Exception) { }
                    if (st == null) continue;
                    if (!IsTimelinePlugin(st)) continue;
                    // 同一个 atom 上可能同时列出 plugin#0 和 plugin#0_VamTimeline.AtomPlugin
                    // 两条（前者是插件、后者是脚本），去重才不会在列表里出现两遍。
                    if (ContainsRef(timelinePlugins, st)) continue;

                    // GetMember 内部把异常都吞了、找不到就返回 null，所以这里按 null
                    // 判断失败点，并且只记一次 —— 每个 atom 都刷一条会把日志埋掉。
                    int mode = -1;
                    try
                    {
                        object anim = GetMember(st, "animation");
                        if (anim == null)
                        {
                            if (!timelineAccessLogged)
                            {
                                timelineAccessLogged = true;
                                SilentErr("VRLive: 读不到 AtomPlugin.animation（TypeDescriptor 没找到该属性）");
                            }
                        }
                        else
                        {
                            object v = GetMember(anim, "timeMode");
                            if (v == null)
                            {
                                if (!timelineAccessLogged)
                                {
                                    timelineAccessLogged = true;
                                    SilentErr("VRLive: 读不到 AtomAnimation.timeMode（TypeDescriptor 没找到该属性）");
                                }
                            }
                            else mode = Convert.ToInt32(v);
                        }
                    }
                    catch (Exception e)
                    {
                        if (!timelineAccessLogged)
                        {
                            timelineAccessLogged = true;
                            SilentErr("VRLive: 读 Timeline.timeMode 失败 - " + e.Message);
                        }
                    }

                    timelinePlugins.Add(st);
                    timelineModes.Add(mode);
                }
            }
            return timelinePlugins.Count;
        }

        // 去掉了 static：里面要用 T()，而 T() 依赖实例的语言选择。
        string TimelineModeName(int mode)
        {
            if (mode == TIME_MODE_GAME) return "Game time";
            if (mode == TIME_MODE_REAL) return "Real time";
            if (mode == 1) return "Real time (legacy)";
            if (mode < 0) return T("读不到");
            return T("未知") + "(" + mode + ")";
        }

        string BuildTimelineText()
        {
            if (timelinePlugins.Count == 0) return T("场景里没有 Timeline 插件");
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < timelineModes.Count; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append("timeline#").Append(i + 1).Append(' ').Append(TimelineModeName(timelineModes[i]));
            }
            return sb.ToString();
        }

        void RefreshTimelineInfo()
        {
            ScanTimelinePlugins();
            ResizeTimelineInfoUi();
            if (timelineInfo != null) timelineInfo.val = BuildTimelineText();
            SilentLog("VRLive: timeline 扫描 " + timelinePlugins.Count + " 个 | "
                + BuildTimelineText().Replace("\n", " / "));
        }

        void SetAllTimelineTimeMode(int mode)
        {
            ScanTimelinePlugins();      // 重扫：插件可能刚被重建，缓存里的对象已经销毁
            int ok = 0, fail = 0;
            for (int i = 0; i < timelinePlugins.Count; i++)
            {
                object st = timelinePlugins[i];
                // 用 Unity 的 == 判销毁：普通引用比较对已销毁的组件永远为 false。
                UnityEngine.Object uo = st as UnityEngine.Object;
                if (uo == null) { fail++; continue; }
                try
                {
                    object anim = GetMember(st, "animation");
                    if (anim == null) { fail++; continue; }
                    if (!SetMember(anim, "timeMode", mode)) { fail++; continue; }
                    ok++;
                }
                catch (Exception e)
                {
                    fail++;
                    SilentErr("VRLive: 设置 Timeline 时间模式失败 - " + e.Message);
                }
            }
            SilentLog("VRLive: Timeline 时间模式 → " + TimelineModeName(mode)
                + "，成功 " + ok + " 个，失败 " + fail + " 个");
            RefreshTimelineInfo();      // 回读一遍，列表照实显示
        }
    }
}
