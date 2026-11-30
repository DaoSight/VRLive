// VRLive Bootstrap - BepInEx plugin that loads the standalone native DLL.
//
// Why this exists:
//   The VaM script sandbox forbids DllImport / reflection, so VRLive.cs cannot
//   load a native library itself. BepInEx runs outside that sandbox, so this
//   tiny plugin is the one place allowed to call LoadLibrary.
//
// Layout it expects:
//   <VaM>\BepInEx\plugins\VRLiveBootstrap.dll   (this assembly)
//   <VaM>\BepInEx\VRLive\VRLiveNative.dll       (VRL_STANDALONE build)
//
// Self-heal: if VRLiveNative.dll is missing, this plugin copies it from
//   <VaM>\Custom\Scripts\VRLive\dist\VRLiveNative.dll
// and loads it right away (no restart needed). If the copy fails it loads
// straight from dist. This has to live here: the VaM cslist sandbox bans the
// whole System.IO namespace, so VRLive.cs cannot even call File.Exists.
//
// Diagnostics:
//   BepInEx's own disk log turned out to be stale on this install, so this
//   plugin writes its own trace to <VaM>\VRLive_bootstrap.log. If that file is
//   missing after a launch, the plugin was never instantiated at all - which is
//   a different problem from "the native DLL failed to load".

using System;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using UnityEngine;

namespace VRLiveBootstrap
{
    [BepInPlugin("com.vrlive.native", "VRLive Native Loader", "1.0.0")]
    public class Loader : BaseUnityPlugin
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpFileName);

        [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        // VRLive_Init(const char* logPath) - null means "next to the exe"
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate int InitFn(string logPath);

        // Explicit teardown while Unity is still alive (plugin unload).
        // Releases D3D11 / NVENC refs and resets g_inited so Init can run again.
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ShutdownFn();

        // Process-exit only: stops threads and closes sockets, deliberately
        // leaves D3D11 alone. This is the path the old doorstop bootstrap used
        // and it is the one that actually avoided the "VaM hangs on quit" bug.
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DetachFn();

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int PingFn();

        private IntPtr _lib = IntPtr.Zero;
        private ShutdownFn _shutdown;
        private DetachFn _detach;
        private bool _stopped;

        // BepInEx loads plugin assemblies with Assembly.Load(bytes), so
        // Assembly.Location is an empty string here. Application.dataPath is the
        // reliable anchor: it is <VaM>\VaM_Data.
        private static string VamRoot
        {
            get
            {
                string dp = Application.dataPath;
                if (!string.IsNullOrEmpty(dp)) return Path.GetDirectoryName(dp);
                return Directory.GetCurrentDirectory();   // never expected in Unity
            }
        }

        // 这个文件只留**本次运行**：第一次写入用 FileMode.Create 截断，之后追加。
        // 原来是 AppendAllText，日志会随着启动次数一直长下去。
        private static bool _traceStarted;

        private static void Trace(string msg)
        {
            try
            {
                string path = Path.Combine(VamRoot, "VRLive_bootstrap.log");
                FileMode mode = _traceStarted ? FileMode.Append : FileMode.Create;
                using (FileStream fs = new FileStream(path, mode, FileAccess.Write, FileShare.ReadWrite))
                using (StreamWriter sw = new StreamWriter(fs))
                {
                    sw.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg);
                }
                _traceStarted = true;
            }
            catch { }
        }

        private void Awake()
        {
            try
            {
                Trace("awake, dataPath=" + Application.dataPath);

                string dll = Path.Combine(Path.Combine(Path.Combine(VamRoot, "BepInEx"), "VRLive"), "VRLiveNative.dll");
                Trace("native dll=" + dll + " exists=" + File.Exists(dll));
                Logger.LogInfo("native dll: " + dll);

                // ---- 自愈：dll 没到位就从插件目录 dist\ 补一份 ----
                // 这件事只能在 BepInEx 这一侧做：VaM 的 cslist 沙箱用 Cecil 扫 TypeRef，
                // 把 System.IO 整个命名空间禁掉（"The namespace 'System.IO' is
                // prohibited"），托管脚本连 File.Exists 都写不了，更别说复制。
                // 这里在 LoadLibrary **之前**跑，补完当场就能加载，用户不必重启。
                string load = dll;
                if (!File.Exists(dll))
                {
                    string dist = Path.Combine(Path.Combine(Path.Combine(VamRoot, "Custom"), "Scripts"), "VRLive");
                    dist = Path.Combine(Path.Combine(dist, "dist"), "VRLiveNative.dll");
                    Trace("heal: dist=" + dist + " exists=" + File.Exists(dist));
                    if (File.Exists(dist))
                    {
                        try
                        {
                            string dir = Path.GetDirectoryName(dll);
                            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                                Directory.CreateDirectory(dir);
                            File.Copy(dist, dll, false);
                            Trace("heal: copied dist -> " + dll);
                            Logger.LogInfo("healed: copied VRLiveNative.dll from dist");
                        }
                        catch (Exception e)
                        {
                            // 复制失败（权限 / 目标被占）就直接从 dist 加载：
                            // 本次运行照样能用，下次用户重装时自然归位。
                            Trace("heal: copy failed " + e.GetType().Name + " - loading from dist");
                            load = dist;
                        }
                    }
                    else
                    {
                        Trace("ERROR native dll not found and no dist copy");
                        Logger.LogError("native dll not found - run build_bepinex.bat first");
                        return;
                    }
                }

                _lib = LoadLibraryW(load);
                if (_lib == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    Trace("ERROR LoadLibraryW err=" + err + " path=" + load);
                    Logger.LogError("LoadLibrary failed, err=" + err);
                    return;
                }
                Trace("LoadLibraryW ok, path=" + load + " handle=" + _lib.ToInt64().ToString("X"));

                IntPtr pPing = GetProcAddress(_lib, "VRLive_Ping");
                IntPtr pInit = GetProcAddress(_lib, "VRLive_Init");
                IntPtr pShut = GetProcAddress(_lib, "VRLive_Shutdown");
                IntPtr pDet  = GetProcAddress(_lib, "VRLive_Detach");
                Trace("symbols ping=" + pPing.ToInt64().ToString("X")
                      + " init=" + pInit.ToInt64().ToString("X")
                      + " shutdown=" + pShut.ToInt64().ToString("X")
                      + " detach=" + pDet.ToInt64().ToString("X"));

                if (pInit == IntPtr.Zero)
                {
                    // Same source built without VRL_STANDALONE: no explicit init
                    // entry point, and it would also carry the forwarders.
                    Trace("ERROR VRLive_Init missing - proxy build deployed?");
                    Logger.LogError("VRLive_Init missing - this is the proxy build, not the standalone one");
                    return;
                }

                if (pPing != IntPtr.Zero)
                {
                    PingFn ping = (PingFn)Marshal.GetDelegateForFunctionPointer(pPing, typeof(PingFn));
                    int v = ping();
                    Trace("ping -> " + v);
                    Logger.LogInfo("native ping = " + v);
                }

                InitFn init = (InitFn)Marshal.GetDelegateForFunctionPointer(pInit, typeof(InitFn));
                int rc = init(null);
                Trace("VRLive_Init -> " + rc);
                Logger.LogInfo("VRLive_Init -> " + rc);

                if (pShut != IntPtr.Zero)
                    _shutdown = (ShutdownFn)Marshal.GetDelegateForFunctionPointer(pShut, typeof(ShutdownFn));
                if (pDet != IntPtr.Zero)
                    _detach = (DetachFn)Marshal.GetDelegateForFunctionPointer(pDet, typeof(DetachFn));

                Application.quitting += OnQuitting;
                Trace("subscribed Application.quitting");
            }
            catch (Exception e)
            {
                // Otherwise this ends up in a log file we demonstrably cannot read.
                Trace("EXCEPTION " + e.GetType().Name + ": " + e.Message);
                Trace(e.StackTrace);
            }
        }

        private bool _quitting;

        private void OnQuitting()
        {
            _quitting = true;
            Stop();
        }

        private void OnDestroy()
        {
            Stop();
        }

        // Two different teardowns, and picking the wrong one is how VaM ends up
        // hanging on exit:
        //
        //   quitting  -> VRLive_Detach. Threads get told to stop, sockets are
        //                closed, D3D11 is left untouched. At this point Unity is
        //                tearing the graphics device down; releasing it from
        //                here is a use-after-free waiting to happen.
        //   unload    -> VRLive_Shutdown. Unity is still alive, so hand the
        //                device refs back and let the library be Init'd again.
        private void Stop()
        {
            if (_stopped) return;
            _stopped = true;

            try
            {
                if (_quitting)
                {
                    if (_detach != null)
                    {
                        int rc = _detach();
                        Trace("VRLive_Detach -> " + rc);
                        Logger.LogInfo("VRLive_Detach -> " + rc);
                    }
                }
                else if (_shutdown != null)
                {
                    int rc = _shutdown();
                    Trace("VRLive_Shutdown -> " + rc);
                    Logger.LogInfo("VRLive_Shutdown -> " + rc);
                }
            }
            catch (Exception e)
            {
                Trace("EXCEPTION in shutdown: " + e.Message);
            }

            // Deliberately no FreeLibrary: at quit time the native threads may
            // still be unwinding, and unmapping the image under them is exactly
            // the "VaM hangs on exit" we spent a day removing.
        }
    }
}
