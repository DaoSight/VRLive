// VRLive —— 背景视频、URL 加载、接缝贴图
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

        int backgroundStereoLayout;
        public static readonly List<string> STEREO_LAYOUTS = new List<string>() { "Mono", "Left Right", "Right Left", "Bottom Top", "Top Bottom" };

        // 界面上只留这两个。平面预览走「VR相机切换为预览模式」，单眼模式没有任何用处。
        // 存进场景的仍是 renderModeIdx 的老编号（1 = VR180 立体，2 = VR360 立体）。
        private static readonly List<string> RENDERMODE_NAMES_SHORT = new List<string>() {
            "VR180 立体",
            "VR360 立体"
        };

        JSONStorableUrl seamTextureUrl;

        VideoPlayer videoPlayer;
        GameObject go;
        JSONStorableBool loopChooser;
        JSONStorableFloat timeChooser;
        UIDynamicSlider timeSlider;
        JSONStorableUrl videoURL;
        JSONStorableBool unpauseVideoOnRenderChooser;
        bool videoNotPausedYet;
        bool shouldAdvanceVideo;
        bool videoPlayerWasPlaying;

        List<float> timestamps;
        float timeStampCollectionDuration = 20f;

        GameObject sphereObject, targetSphereObject;

        float videoTimeOnRenderBegin;
        bool insideUpdate;
        float oldTimeScale;
        bool videoFrameReady = true;
        int frameWaitedFor;
        float frameWaitStartTime;
        Texture2D seamTexture;
        bool renderEndedLastFrame;
        bool sphereLayerChanged;
        JSONStorableBool leaveEmptySphereVisible;
        JSONStorableBool usePostProcessing;
        JSONStorableBool useCommandBuffers;
        bool handledPre, handledPost;

        JSONStorableBool pauseVideoChooser;
        JSONStorableBool dazBvhScaleChooser;
        JSONStorableBool bvhStartsAtOrigin;
        JSONStorableBool bvhUseUnorientedSkeleton;
        string lastFilename;

        const int BG_MONO = 0;
        const int BG_LEFTRIGHT = 1;
        const int BG_RIGHTLEFT = 2;
        const int BG_DOWNUP = 3;
        const int BG_UPDOWN = 4;

        JSONStorableBool renderBackgroundChooser;
        JSONStorableColor backgroundColor;
        JSONStorableBool hideBackgroundColorOnPreviewOnly;
        JSONStorableBool crosshairChooser;
        JSONStorableBool preserveTransparencyChooser;
        private float previewSize = 0.2f;
        private float previewPadding = 0.005f;
        private int oldCaptureFramerate;
        private float lilyRenderOverlap = 0f;

        string GetVAMPath()
        {
            string dataPath = Application.dataPath.TrimEnd('/', '\\');
            int forwardSlash = dataPath.LastIndexOf('/');
            int backwardSlash = dataPath.LastIndexOf('\\');
            if ((forwardSlash != -1) && (forwardSlash > backwardSlash))
                dataPath = dataPath.Substring(0, forwardSlash);
            else if (forwardSlash != -1)
                dataPath = dataPath.Substring(0, backwardSlash);
            return dataPath;
        }

        void LoadURLVideo(string url)
        {
            try
            {
                ClearBackground();
                if (go == null)
                    go = new GameObject();
                if (go.GetComponent<VideoPlayer>() == null)
                    go.AddComponent<VideoPlayer>();

                if (go.GetComponent<VideoPlayer>() != null)
                {
                    videoPlayer = go.GetComponent<VideoPlayer>();
                    videoPlayer.playOnAwake = false;
                    videoPlayer.url = url.Contains(":/") ? url : (GetVAMPath() + "/" + url);
                    videoPlayer.isLooping = loopChooser.val;
                    videoPlayer.audioOutputMode = VideoAudioOutputMode.None;
                    videoPlayer.errorReceived += VideoErrorEvent;
                    videoPlayer.prepareCompleted += VideoPreparedEvent;
                    videoPlayer.Prepare();
                }
            }
            catch (Exception e)
            {
                SilentErr(e.ToString());
            }
        }

        void PlayPause()
        {
            if (videoPlayer.isPlaying)
                videoPlayer.Pause();
            else
                videoPlayer.Play();
        }

        void PlayVideoAndAnimation()
        {
            PlayPause();
            if (videoPlayer.isPlaying)
            {
                SuperController.singleton.motionAnimationMaster.StartPlayback();
                if (unfreezeOnPlaybackChooser.val)
                {
                    if (SuperController.singleton.freezeAnimation)
                    {
                        SuperController.singleton.SetFreezeAnimation(false);
                        unfrozeOnStart = true;
                    }
                    else
                        unfrozeOnStart = false;
                }
            }
            else
            {
                if (unfreezeOnPlaybackChooser.val && unfrozeOnStart)
                {
                    SuperController.singleton.SetFreezeAnimation(true);
                    unfrozeOnStart = false;
                }
                SuperController.singleton.motionAnimationMaster.StopPlayback();
            }

        }

        void VideoErrorEvent(UnityEngine.Video.VideoPlayer v, string e)
        {
            SilentLog("Unity video player error: " + e);
            videoPlayer = null;
        }

        void VideoPreparedEvent(UnityEngine.Video.VideoPlayer videoPlayer)
        {
            if (previewBackground != null)
                Destroy(previewBackground);
            videoPlayer.renderMode = VideoRenderMode.APIOnly;
            videoPlayer.sendFrameReadyEvents = true;
            videoPlayer.Play();
            videoNotPausedYet = true;
            float videoLength = (float)videoPlayer.frameCount / (float)videoPlayer.frameRate;

            // 背景视频这一整套在 2026-11-20 的 UI 评审里被隐藏了，进度条不再创建。
            if (timeSlider != null)
            {
                timeSlider.slider.value = 0f;
                timeSlider.slider.maxValue = videoLength;
            }
            myNeedSetup = true;
        }

        void ClearBackground()
        {
            if (previewBackground != null)
            {
                Destroy(previewBackground);
                previewBackground = null;
            }
            if (videoPlayer != null)
            {
                videoPlayer = null;
            }
        }

        void PreviewBackgroundLoaded(Texture2D texture)
        {
            ClearBackground();
            previewBackground = texture;
            myNeedSetup = true;
            previewBackgroundChooser.val = ""; // VaM won't load the same image twice in a row?
        }

        void SeamTextureLoaded(Texture2D texture)
        {
            seamTexture = texture;
            seamTextureUrl.val = ""; // VaM won't load the same image twice in a row?
        }

        void ClearSeamTexture()
        {
            Destroy(seamTexture);
            seamTexture = null;
        }
    }
}
